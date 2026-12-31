// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Richtet den Server als Windows-Dienst oder systemd-Einheit ein, mit einem eigenen Konto ohne besondere Rechte.</summary>
internal sealed class ServiceSetup
{
    /// <summary>Anzeigename des Windows-Dienstes.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Name des Windows-Dienstes.</summary>
    public required string Name { get; init; }

    /// <summary>Name der systemd-Einheit ohne Endung.</summary>
    public required string Unit { get; init; }

    /// <summary>Zeile, die das System anzeigt.</summary>
    public required string Description { get; init; }

    /// <summary>Datenordner unter <c>/var/lib</c>, den systemd selbst anlegt.</summary>
    public required string State { get; init; }

    /// <summary>Datenordner ohne eigene Angabe.</summary>
    public required string DefaultFolder { get; init; }

    /// <summary>Befehl vor den Optionen, falls das Programm ohne Befehl nicht als Dienst läuft.</summary>
    public string Command { get; init; } = "";

    /// <summary>Hinweis nach dem Einrichten; bekommt den Datenordner.</summary>
    public Func<string, string>? Hint { get; init; }

    private string UnitPath => $"/etc/systemd/system/{Unit}.service";
    private string WindowsAccount => $@"NT SERVICE\{Name}";
    private string Verb => Command.Length == 0 ? "" : $"{Command} ";

    /// <summary>Richtet den Dienst ein und startet ihn.</summary>
    public int Install(string dataFolder, string? user, Action checkArguments)
    {
        checkArguments();
        CheckUser(user);
        var program = Environment.ProcessPath ?? throw new ConfigurationException("Der Pfad des Programms ist nicht bekannt.");
        if (OperatingSystem.IsWindows())
        {
            InstallWindows(program, dataFolder);
        }
        else if (OperatingSystem.IsLinux())
        {
            InstallLinux(program, dataFolder, user);
        }
        else
        {
            throw new ConfigurationException("Einen Dienst gibt es nur unter Windows und Linux (systemd).");
        }
        return 0;
    }

    /// <summary>Prüft das mit <c>--user</c> genannte Konto, bevor sich etwas ändert.</summary>
    /// <exception cref="UsageException">Unter Windows gibt es die Angabe nicht.</exception>
    /// <exception cref="ConfigurationException">Das Konto gibt es nicht.</exception>
    private static void CheckUser(string? user)
    {
        if (user is null) return;
        if (OperatingSystem.IsWindows()) throw new UsageException("--user gibt es nur unter Linux; der Windows-Dienst bekommt ein eigenes Dienstkonto.");
        if (Environment.IsPrivilegedProcess && !UnixOwner.Exists(user)) throw new ConfigurationException($"Das Konto „{user}“ gibt es auf diesem Rechner nicht. Anlegen zum Beispiel mit: useradd --system {user}");
    }

    /// <summary>Den Dienst gibt es auf diesem Rechner schon.</summary>
    public bool IsInstalled => OperatingSystem.IsWindows() ? Run("sc.exe", ["query", Name], mayFail: true) == 0 : File.Exists(UnitPath);

    /// <summary>Hält den Dienst an und entfernt ihn.</summary>
    public int Uninstall(Action checkArguments)
    {
        checkArguments();
        if (OperatingSystem.IsWindows())
        {
            _ = Run("sc.exe", ["stop", Name], mayFail: true); // läuft vielleicht gar nicht
            Run("sc.exe", ["delete", Name]);
            _ = Run("reg.exe", ["delete", EventSource, "/f"], mayFail: true);
        }
        else if (OperatingSystem.IsLinux())
        {
            if (!File.Exists(UnitPath)) throw new ConfigurationException($"Es gibt keine Einheit {UnitPath}.");
            Run("systemctl", ["disable", "--now", $"{Unit}.service"]);
            File.Delete(UnitPath);
            Run("systemctl", ["daemon-reload"]);
        }
        Console.WriteLine("Dienst entfernt. Der Datenordner bleibt unverändert.");
        return 0;
    }

    /// <summary>Aufrufe von <c>sc.exe</c> zum Einrichten; getrennt, damit sich die Schreibweise prüfen lässt.</summary>
    internal IReadOnlyList<string[]> WindowsCommands(string program, string dataFolder) =>
    [
        ["create", Name, "binPath=", $"\"{program}\" {Verb}--data \"{dataFolder}\"", "start=", "delayed-auto", "obj=", WindowsAccount, "DisplayName=", DisplayName],
        ["description", Name, Description],
        ["failure", Name, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/60000"],
    ];

    /// <summary>Text der systemd-Einheit.</summary>
    internal string UnitText(string program, string dataFolder, string? user)
    {
        var isDefault = dataFolder == DefaultFolder;
        if (!isDefault && user is null) throw new ConfigurationException($"Für den eigenen Datenordner {dataFolder} bitte mit --user das Konto nennen, dem er gehört.");
        var account = user is null
            ? $"DynamicUser=yes\nStateDirectory={State}\nStateDirectoryMode=0700"
            : $"User={user}\nReadWritePaths={Quote(dataFolder)}";
        return $"""
            [Unit]
            Description={Description}
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=notify
            TimeoutStartSec=infinity
            ExecStart={Quote(program)} {Verb}--data {Quote(dataFolder)}
            {account}
            Environment=DOTNET_BUNDLE_EXTRACT_BASE_DIR=%C/{Unit}
            CacheDirectory={Unit}
            ExecPaths=%C/{Unit}
            Environment=HOME=%C/{Unit}
            Restart=on-failure
            RestartSec=5
            UMask=0077
            NoNewPrivileges=yes
            ProtectSystem=strict
            ProtectHome=yes
            PrivateTmp=yes
            PrivateDevices=yes
            ProtectKernelTunables=yes
            ProtectKernelModules=yes
            ProtectControlGroups=yes
            RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX AF_NETLINK
            RestrictSUIDSGID=yes
            LockPersonality=yes

            [Install]
            WantedBy=multi-user.target

            """.ReplaceLineEndings("\n");
    }

    /// <summary>Eintrag der Quelle, unter der sich der Dienst in der Ereignisanzeige meldet.</summary>
    private string EventSource => $@"HKLM\SYSTEM\CurrentControlSet\Services\EventLog\Application\{Name}";

    [SupportedOSPlatform("windows")]
    private void InstallWindows(string program, string dataFolder)
    {
        using (var identity = WindowsIdentity.GetCurrent())
        {
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new ConfigurationException("Den Dienst kann nur ein Administrator einrichten (Eingabeaufforderung „Als Administrator ausführen“).");
        }
        FolderGuard.TakeOver(dataFolder);
        var folder = new DataFolder(dataFolder);
        if (folder.Access.Removed.Count > 0) Console.WriteLine($"Zugriff auf den Datenordner entfernt für: {string.Join(", ", folder.Access.Removed)}");
        FolderGuard.TakeOver(folder.Root); // auch ein eben angelegter Ordner gehört den Administratoren, nicht dem Konto, das den Dienst einrichtet
        foreach (var command in WindowsCommands(program, folder.Root)) Run("sc.exe", command);
        // Das Dienstkonto gibt es erst mit dem Dienst; es braucht den Datenordner und muss das Programm lesen dürfen.
        var account = new NTAccount(WindowsAccount);
        Grant(folder.Root, account, FileSystemRights.FullControl);
        FolderGuard.GrantProtected(folder.Root, account);
        Grant(Path.GetDirectoryName(program)!, account, FileSystemRights.ReadAndExecute);
        // Quelle in der Ereignisanzeige: Anlegen darf sie nur ein Administrator. Ohne sie bliebe ein Dienst stumm, der nicht einmal sein eigenes Protokoll schreiben kann.
        Run("reg.exe", ["add", EventSource, "/v", "EventMessageFile", "/t", "REG_EXPAND_SZ", "/d", @"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll", "/f"]);
        Run("sc.exe", ["start", Name]);
        Console.WriteLine($"Dienst „{Name}“ eingerichtet und gestartet, Konto {WindowsAccount}, Datenordner {folder.Root}.");
        ShowHint(folder.Root);
    }

    [SupportedOSPlatform("windows")]
    private static void Grant(string path, NTAccount account, FileSystemRights rights)
    {
        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(account, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private void InstallLinux(string program, string dataFolder, string? user)
    {
        var unit = UnitText(program, dataFolder, user);
        if (!Environment.IsPrivilegedProcess)
        {
            Console.WriteLine(unit);
            throw new ConfigurationException($"Zum Einrichten sind root-Rechte nötig. Entweder mit sudo wiederholen oder den Text oben selbst nach {UnitPath} legen.");
        }
        if (user is not null) UnixOwner.Prepare(dataFolder, user);
        File.WriteAllText(UnitPath, unit);
        Run("systemctl", ["daemon-reload"]);
        Run("systemctl", ["enable", "--now", $"{Unit}.service"]);
        Console.WriteLine($"Einheit {UnitPath} eingerichtet und gestartet. Meldungen: journalctl -u {Unit}");
        ShowHint(dataFolder);
    }

    private void ShowHint(string dataFolder)
    {
        if (Hint is not null) Console.WriteLine(Hint(dataFolder));
    }

    private static string Quote(string text) => text.Any(c => char.IsWhiteSpace(c) || c is '"' or '\\') ? "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : text;

    private static int Run(string program, IReadOnlyList<string> arguments, bool mayFail = false)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new ConfigurationException($"{program} ließ sich nicht starten.");
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 && !mayFail) throw new ConfigurationException($"{program} {arguments[0]} ist gescheitert ({process.ExitCode}): {(output + error.Result).Trim()}");
        return process.ExitCode;
    }
}
