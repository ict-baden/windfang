# SPDX-License-Identifier: MIT
#Requires -Version 7
<#
.SYNOPSIS
  Startet oder beendet unter Windows eine eigene PostgreSQL-Instanz für die Tests.
.DESCRIPTION
  Hört nur auf 127.0.0.1, legt ihre Daten in den Temp-Ordner und berührt keine installierte Instanz. "start" gibt die Verbindung aus,
  die die Tests in WINDFANG_TEST_POSTGRES erwarten; "stop" beendet genau diese Instanz und löscht ihre Daten.
.EXAMPLE
  $env:WINDFANG_TEST_POSTGRES = tools/dev/postgres.ps1 start -Binaries C:\pgsql\bin
  dotnet test Windfang.slnx
  tools/dev/postgres.ps1 stop -Binaries C:\pgsql\bin
#>
param(
    [Parameter(Mandatory, Position = 0)][ValidateSet('start', 'stop')][string]$Action,
    # Ordner mit initdb.exe und pg_ctl.exe, z. B. aus dem ZIP von https://www.enterprisedb.com/download-postgresql-binaries
    [string]$Binaries = $env:WINDFANG_PG_BIN,
    [ValidateRange(1024, 65535)][int]$Port = 55432,
    [string]$Data = (Join-Path ([IO.Path]::GetTempPath()) 'windfang-postgres')
)
$ErrorActionPreference = 'Stop'

if (-not $Binaries) {
    $found = Get-Command pg_ctl -ErrorAction SilentlyContinue
    if (-not $found) { throw 'PostgreSQL nicht gefunden: -Binaries oder WINDFANG_PG_BIN angeben.' }
    $Binaries = Split-Path $found.Source
}
$cluster = Join-Path $Data 'data'
$log = Join-Path $Data 'postgres.log'

function Invoke-Tool([string]$Name, [string[]]$Arguments) {
    # Eigene Konsole: Der Server erbt sonst die Ausgabe des Aufrufers, und eine Pipe schlösse sich erst mit ihm.
    $quoted = $Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
    $process = Start-Process (Join-Path $Binaries "$Name.exe") -ArgumentList $quoted -WindowStyle Hidden -PassThru
    $null = $process.Handle # sonst fehlt der Rückgabewert
    $process.WaitForExit()
    return $process.ExitCode
}

if ($Action -eq 'stop') {
    if (Test-Path (Join-Path $cluster 'postmaster.pid')) {
        if ((Invoke-Tool 'pg_ctl' @('stop', '-D', $cluster, '-m', 'immediate', '-w')) -ne 0) { throw "PostgreSQL ließ sich nicht beenden, siehe $log" }
    }
    if (Test-Path $cluster) { Remove-Item $Data -Recurse -Force }
    return
}

if (Test-Path $Data) { throw "$Data gibt es schon; zuerst mit ""stop"" beenden." }
$null = New-Item -ItemType Directory $Data
$password = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16))
$passwordFile = Join-Path $Data 'password'
Set-Content $passwordFile $password -NoNewline
# Sortierung nach ICU wie auf üblichen Servern, damit Abweichungen von der Bytefolge in den Tests auffallen.
$arguments = @('-D', $cluster, '-U', 'windfang', '--auth=scram-sha-256', "--pwfile=$passwordFile", '--encoding=UTF8', '--locale=C', '--locale-provider=icu', '--icu-locale=und')
if ((Invoke-Tool 'initdb' $arguments) -ne 0) { throw 'initdb ist gescheitert.' }
Remove-Item $passwordFile
Add-Content (Join-Path $cluster 'postgresql.conf') @"

listen_addresses = '127.0.0.1'
port = $Port
max_connections = 400
fsync = off
synchronous_commit = off
full_page_writes = off
"@
if ((Invoke-Tool 'pg_ctl' @('start', '-D', $cluster, '-l', $log, '-w', '-t', '60')) -ne 0) { throw "PostgreSQL startet nicht, siehe $log" }
"Host=127.0.0.1;Port=$Port;Username=windfang;Password=$password;Database=postgres"
