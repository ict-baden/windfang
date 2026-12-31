# SPDX-License-Identifier: MIT
<#
  Prüft die MSI auf einem Windows-Rechner, der danach weggeworfen wird (CI): neu, aktualisieren, ältere Fassung ablehnen, entfernen, Daten behalten.
    installer/test.ps1 -Old alt\windfang-win-x64.msi -New publish\windfang-win-x64.msi
  Braucht Administratorrechte und legt einen echten Dienst an. Protokolle: msi-*.log in RUNNER_TEMP oder TEMP.
#>
param(
    [Parameter(Mandatory)] [string] $Old,
    [Parameter(Mandatory)] [string] $New
)
$ErrorActionPreference = 'Stop'
$service = 'ictbaden-windfang'
$program = Join-Path $env:ProgramFiles 'ICT Baden\Windfang'
$data = Join-Path $env:ProgramData 'ICT-Baden\Windfang'
$shortcut = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\Windfang.url'
$rules = [ordered]@{ '9341' = 'Windfang: Office (TCP 9341)'; '9342' = 'Windfang: Plant (TCP 9342)' }
$source = "HKLM:\SYSTEM\CurrentControlSet\Services\EventLog\Application\$service"
$logs = if ($env:RUNNER_TEMP) { $env:RUNNER_TEMP } else { $env:TEMP }
$script:run = 0

function Step([string] $text) { Write-Host "== $text" }
function Assert($condition, [string] $text) { if (-not $condition) { throw "Nicht erfüllt: $text" } }

# Mit Zeitgrenze: Auf den Rechnern von GitHub blieb msiexec schon hängen, wenn der Neustart-Manager fremde Prozesse beenden wollte
function Invoke-Msi([string[]] $Arguments, [int[]] $Expected = @(0)) {
    $script:run++
    $log = Join-Path $logs "msi-$($script:run).log"
    $all = $Arguments + @('/qn', '/norestart', 'MSIRMSHUTDOWN=2', '/l*v', "`"$log`"")
    Write-Host "msiexec $($all -join ' ')"
    $process = Start-Process msiexec.exe -ArgumentList $all -PassThru
    $null = $process.Handle # sonst fehlt danach der ExitCode
    if (-not $process.WaitForExit(240000)) {
        $process.Kill()
        Get-Content $log -Tail 60 | Write-Host
        throw 'msiexec wird nicht fertig.'
    }
    if ($process.ExitCode -notin $Expected) {
        Get-Content $log | Select-String 'Return value 3|WixQuietExec|error' -Context 4, 1 | Out-String | Write-Host
        throw "msiexec endet mit $($process.ExitCode) statt $($Expected -join ' oder ')."
    }
}

function Wait-Ready {
    foreach ($i in 1..60) {
        try {
            if ((Invoke-WebRequest 'http://127.0.0.1:9340/health/ready' -TimeoutSec 5).StatusCode -eq 200) { return }
        } catch { Start-Sleep -Seconds 1 }
    }
    Get-ChildItem (Join-Path $data 'logs') -ErrorAction SilentlyContinue | Get-Content -Tail 40 | Write-Host
    throw 'Der Server wird nicht bereit.'
}
function Get-Windfang { Get-CimInstance Win32_Service -Filter "Name='$service'" }
function Get-Entry { Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*' | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -eq 'Windfang' } }
function Get-Rules { Get-NetFirewallRule -DisplayName 'Windfang:*' -ErrorAction SilentlyContinue }

$Old = (Resolve-Path $Old).Path
$New = (Resolve-Path $New).Path
Assert (-not (Get-Windfang)) 'Vor der Prüfung gibt es den Dienst nicht'
Assert (-not (Test-Path $data)) 'Vor der Prüfung gibt es den Datenordner nicht'

Step 'Neu'
Invoke-Msi '/i', "`"$Old`""
Wait-Ready
$state = Get-Windfang
Assert ($state.State -eq 'Running') 'Der Dienst läuft'
Assert ($state.StartName -eq "NT SERVICE\$service") "Der Dienst hat sein eigenes Konto (ist: $($state.StartName))"
Assert ($state.StartMode -eq 'Auto' -and $state.DelayedAutoStart) 'Der Dienst startet verzögert von selbst'
Assert ($state.PathName -like "*$program\windfang.exe*") "Der Dienst benutzt das Programm der MSI (ist: $($state.PathName))"
# Texte von sc.exe sind übersetzt, RESTART ist es auf den Rechnern der CI nicht
Assert ((sc.exe qfailure $service | Select-String 'RESTART').Count -eq 3) 'Nach Fehlern startet der Dienst dreimal neu'
$code = Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw
Assert $code 'Den Einrichtungscode gibt es'
Assert (Test-Path $source) 'Die Quelle in der Ereignisanzeige gibt es'
$events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $service } -ErrorAction SilentlyContinue | ForEach-Object { $_.ToXml() }
Assert (-not ($events | Where-Object { $_.Contains($code.Trim()) })) 'Der Einrichtungscode steht nicht in der Ereignisanzeige'
$open = (Get-Acl $data).Access | ForEach-Object { try { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value } catch { "$($_.IdentityReference)" } } |
    Where-Object { $_ -in 'S-1-1-0', 'S-1-5-11', 'S-1-5-32-545' }
Assert (-not $open) "Der Datenordner ist für allgemeine Gruppen geschlossen (offen für: $open)"
foreach ($port in $rules.Keys) {
    $rule = Get-NetFirewallRule -DisplayName $rules[$port] -ErrorAction SilentlyContinue
    Assert ($rule.Enabled -eq 'True' -and $rule.Direction -eq 'Inbound' -and $rule.Action -eq 'Allow') "Die Firewallregel für $port gilt"
    Assert (($rule | Get-NetFirewallPortFilter).LocalPort -eq $port) "Die Firewallregel öffnet nur $port"
}
Assert (@(Get-Rules).Count -eq 2) 'Für die Verwaltung gibt es keine Firewallregel'
Assert ((Get-Content $shortcut) -contains 'URL=http://127.0.0.1:9340/') 'Der Eintrag im Startmenü öffnet die Verwaltung'

Step 'Befehle des Administrators'
$exe = Join-Path $program 'windfang.exe'
function Invoke-Program([string[]] $Arguments) {
    & $exe @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "windfang $($Arguments -join ' ') endet mit $LASTEXITCODE." }
}
function Assert-Account([string] $path) {
    $rights = (Get-Acl $path).Access | Where-Object { $_.IdentityReference.Value -eq "NT SERVICE\$service" }
    Assert $rights "Der Dienst kommt an $path"
}
# Der Anschluss ist von Anfang an offen, damit ein ausgestelltes Zertifikat ohne Neustart gilt. Bis dahin legt er gleich wieder auf.
$answered = try { $null = Invoke-WebRequest 'https://127.0.0.1:9341/' -SkipCertificateCheck -SkipHttpErrorCheck -TimeoutSec 5; $true } catch { $false }
Assert (-not $answered) 'Ohne Zertifikat ist die Büroseite zu'
Invoke-Program 'certificate', 'access', '--name', 'transfer.example.com'
Invoke-Program 'backup'
Assert-Account (Join-Path $data 'backup')
Assert-Account (Join-Path $data 'zertifikate')
Stop-Service $service
Invoke-Program 'restore', (Get-ChildItem (Join-Path $data 'backup') -Filter 'windfang-*.zip' | Select-Object -Last 1).FullName
Start-Service $service
Wait-Ready
foreach ($side in @{ port = 9341; name = 'office' }, @{ port = 9342; name = 'plant' }) {
    $info = Invoke-RestMethod "https://127.0.0.1:$($side.port)/api/v1/info" -SkipCertificateCheck
    Assert ($info.side -eq $side.name) "Auf Port $($side.port) antwortet die Seite $($side.name)"
}
$code = Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw # nach dem Zurückspielen kann es ein neuer sein

Step 'Ein Startfehler steht in der Ereignisanzeige'
Stop-Service $service
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 9340)
$listener.Start()
$null = sc.exe start $service
foreach ($i in 1..30) {
    $failure = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; ProviderName = $service; Level = 2 } -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($failure) { break }
    Start-Sleep -Seconds 1
}
$listener.Stop()
Assert $failure 'Der Grund steht in der Ereignisanzeige'
Start-Service $service
Wait-Ready
$state = Get-Windfang

Step 'Aktualisieren'
$before = $state.ProcessId
$null = sc.exe config $service start= demand # eine Änderung von Hand, die bleiben soll
Invoke-Msi '/i', "`"$New`""
Wait-Ready
$state = Get-Windfang
Assert ($state.ProcessId -ne $before) 'Der Dienst wurde neu gestartet'
Assert ($state.StartMode -eq 'Manual') 'Änderungen am Dienst bleiben'
Assert (@(Get-Entry).Count -eq 1 -and (Get-Entry).DisplayVersion -ne '0.0.1') 'Es gibt nur die neue Fassung'
Assert ((Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw) -eq $code) 'Die Daten sind dieselben'
Assert (@(Get-Rules).Count -eq 2) 'Jede Firewallregel gibt es einmal'

Step 'Abgeschalteter Dienst'
$null = sc.exe config $service start= disabled
Stop-Service $service
Invoke-Msi '/i', "`"$New`""
Assert ((Get-Windfang).State -eq 'Stopped' -and (Get-Windfang).StartMode -eq 'Disabled') 'Ein abgeschalteter Dienst bleibt es und stört die Aktualisierung nicht'
$null = sc.exe config $service start= delayed-auto
Start-Service $service

Step 'Ältere Fassung wird abgelehnt'
Invoke-Msi '/i', "`"$Old`"" -Expected 1603
Wait-Ready

Step 'Entfernen'
Invoke-Msi '/x', "`"$New`""
Assert (-not (Get-Windfang)) 'Der Dienst ist weg'
Assert (-not (Test-Path $source)) 'Die Quelle in der Ereignisanzeige ist weg'
Assert (-not (Test-Path $program)) 'Der Programmordner ist weg'
Assert (-not (Test-Path $shortcut)) 'Der Eintrag im Startmenü ist weg'
Assert (-not (Get-Rules)) 'Die Firewallregeln sind weg'
Assert ((Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw) -eq $code) 'Die Daten bleiben'

Step 'Wieder einrichten, nur mit der Firewallregel der Anlage'
Invoke-Msi '/i', "`"$New`"", 'ADDLOCAL=Main,FirewallPlant'
Wait-Ready
Assert ((Get-Content (Join-Path $data 'einrichtungscode.txt') -Raw) -eq $code) 'Die vorhandenen Daten werden benutzt'
Assert ((Get-Rules).DisplayName -eq $rules['9342']) 'Abgewähltes wird nicht geöffnet'
Invoke-Msi '/x', "`"$New`""

Step 'Eigener Datenordner'
$own = Join-Path $env:SystemDrive 'Windfang-Daten'
Invoke-Msi '/i', "`"$New`"", "DATAFOLDER=`"$own`""
Wait-Ready
Assert (Test-Path (Join-Path $own 'einrichtungscode.txt')) 'Der eigene Datenordner wird benutzt'
Invoke-Msi '/x', "`"$New`""

Remove-Item $data, $own -Recurse -Force
Write-Host 'MSI bestanden.'
