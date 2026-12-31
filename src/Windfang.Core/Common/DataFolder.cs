// SPDX-License-Identifier: MIT
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Windfang.Core;

/// <summary>Datenordner des Servers mit engen Rechten: nur Dienstkonto, Administratoren und System dürfen hinein.</summary>
public sealed class DataFolder
{
    /// <summary>
    /// Öffnet den Ordner. Einen neuen legt er mit engen Rechten an; bei einem vorhandenen prüft er Besitzer und Rechte, entfernt den Zugriff
    /// allgemeiner Gruppen und lehnt fremde Ordner mit <see cref="Data.ConfigurationException"/> ab.
    /// </summary>
    public DataFolder(string path)
    {
        Root = System.IO.Path.GetFullPath(path);
        if (Directory.Exists(Root)) Access = FolderGuard.Secure(Root);
        else CreatePrivateFolder(Root);
        CreateFolder(Logs);
        CreateFolder(Temp);
    }

    /// <summary>Wurzel.</summary>
    public string Root { get; }

    /// <summary>Was an den Rechten des vorhandenen Ordners aufgefallen ist.</summary>
    public FolderAccess Access { get; } = FolderAccess.Fine;

    /// <summary>Protokolldateien.</summary>
    public string Logs => Path("logs");

    /// <summary>Eigene Zertifizierungsstelle und das Zertifikat für Büro und Anlage.</summary>
    public string Certificates => Path(CertificatesName);

    /// <summary>Name des Ordners <see cref="Certificates"/>.</summary>
    public const string CertificatesName = "zertifikate";

    /// <summary>Sicherungen.</summary>
    public string Backups => Path("backup");

    /// <summary>Kurzlebige Arbeitsdateien; was dort länger liegt, verschwindet beim Start.</summary>
    public string Temp => Path("tmp");

    /// <summary>Datei oder Ordner unter der Wurzel; absolute Pfade bleiben, wie sie sind.</summary>
    public string Path(string relative) => System.IO.Path.GetFullPath(relative, Root);

    /// <summary>Vorgabe je Betriebssystem.</summary>
    public static string DefaultPath() => OperatingSystem.IsWindows()
        ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ICT-Baden", "Windfang")
        : "/var/lib/ictbaden/windfang";

    /// <summary>
    /// Legt einen Ordner mit engen Rechten an. Im Datenordner gelten unter Windows dessen Rechte: Legt ein Administrator „logs“ oder „backup“ an (service install, windfang backup),
    /// käme das Dienstkonto sonst nicht hinein, und der Dienst bräche beim Start ab, ohne es vermerken zu können. Außerhalb legt der Ordner seine Rechte selbst fest.
    /// </summary>
    public void CreateFolder(string path)
    {
        var relative = System.IO.Path.GetRelativePath(Root, System.IO.Path.GetFullPath(path));
        var inside = !System.IO.Path.IsPathRooted(relative) && relative.Split(System.IO.Path.DirectorySeparatorChar)[0] != "..";
        if (OperatingSystem.IsWindows() && inside && FolderGuard.IsPrivate(Root)) Directory.CreateDirectory(path);
        else CreatePrivateFolder(path);
    }

    /// <summary>Legt einen Ordner an, den nur das eigene Konto, Administratoren und das System lesen dürfen. Vorhandene bleiben unverändert.</summary>
    public static void CreatePrivateFolder(string path)
    {
        if (Directory.Exists(path)) return;
        if (OperatingSystem.IsWindows()) CreateWindowsFolder(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Legt eine leere Datei im Ordner an, die nur das eigene Konto, Administratoren und das System lesen dürfen; eine vorhandene bleibt.</summary>
    public void CreatePrivateIfMissing(string relative)
    {
        var path = Path(relative);
        if (File.Exists(path)) return;
        try
        {
            CreatePrivateFile(path).Dispose();
        }
        catch (IOException) when (File.Exists(path))
        {
            // ein anderer Prozess war schneller
        }
    }

    /// <summary>Schreibt eine Datei, die nur das eigene Konto, Administratoren und das System lesen dürfen (unteilbar ersetzt).</summary>
    public static void WritePrivateFile(string path, byte[] content)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = CreatePrivateFile(temp))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        if (OperatingSystem.IsWindows()) return CreateWindowsFile(path);
        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }

    [SupportedOSPlatform("windows")]
    private static void CreateWindowsFolder(string path)
    {
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateAccounts())
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        security.CreateDirectory(path);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsFile(string path)
    {
        // In einem geschützten Ordner gelten dessen Rechte: Sonst käme das Dienstkonto nicht an Dateien, die ein Administrator auf der Konsole anlegt.
        if (FolderGuard.IsPrivate(System.IO.Path.GetDirectoryName(path)!)) return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in PrivateAccounts()) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Delete, FileShare.None, 4096, FileOptions.None, security);
    }

    [SupportedOSPlatform("windows")]
    internal static IEnumerable<SecurityIdentifier> PrivateAccounts()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new[]
        {
            identity.User,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        }.OfType<SecurityIdentifier>().Distinct().ToList();
    }
}
