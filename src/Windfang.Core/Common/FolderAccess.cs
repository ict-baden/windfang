// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Windfang.Core.Data;

namespace Windfang.Core;

/// <summary>Was beim Öffnen eines vorhandenen Datenordners aufgefallen ist.</summary>
public sealed record FolderAccess
{
    /// <summary>Nichts aufgefallen.</summary>
    public static FolderAccess Fine { get; } = new();

    /// <summary>Diese Gruppen hatten Zugriff; er wurde entfernt.</summary>
    public IReadOnlyList<string> Removed { get; init; } = [];

    /// <summary>Diese Gruppen haben weiterhin Zugriff, weil sich die Rechte nicht ändern ließen.</summary>
    public IReadOnlyList<string> Open { get; init; } = [];

    /// <summary>Einzelne Konten mit eigenem Eintrag (nur Windows); sie bleiben, weil sie jemand mit Absicht eingetragen hat.</summary>
    public IReadOnlyList<string> Accounts { get; init; } = [];

    /// <summary>Der Ordner gehört einem anderen Konto (nur Linux; unter Windows startet der Server dann nicht).</summary>
    public bool ForeignOwner { get; init; }
}

/// <summary>
/// Prüft Besitzer und Rechte eines vorhandenen Datenordners. Ein Ordner, den ein anderer angelegt hat, wird nicht übernommen: Sein Besitzer
/// kann die Rechte jederzeit ändern und Datenbank oder Hauptschlüssel vorbereitet haben. Zugriff für allgemeine Gruppen wird entfernt.
/// </summary>
internal static class FolderGuard
{
    /// <summary>Dateien, an denen ein Datenordner zu erkennen ist und die besonders zu schützen sind.</summary>
    internal static readonly string[] OwnFiles =
    [
        "windfang.db", "windfang.db-wal", "windfang.db-shm", "schluessel", "windfang.json", "windfang.lock", "einrichtungscode.txt",
        DataFolder.CertificatesName + "/" + Security.ClientAuthority.AuthorityKeyFile, DataFolder.CertificatesName + "/" + Security.ClientAuthority.ServerFile,
    ];

    /// <summary>An einer der <see cref="OwnFiles"/> ist der Ordner als Datenordner zu erkennen.</summary>
    public static bool HasOwnEntries(string path) => OwnEntries(path).Any();

    /// <summary>Prüft einen vorhandenen Ordner und engt seine Rechte ein.</summary>
    public static FolderAccess Secure(string path) => OperatingSystem.IsWindows() ? SecureWindows(path) : SecureUnix(path);

    /// <summary>
    /// Beim Einrichten des Dienstes durch einen Administrator: Der Ordner gehört danach den Administratoren. Hat ihn ein anderer angelegt,
    /// geht das nur, solange er leer ist.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static void TakeOver(string path)
    {
        if (!Directory.Exists(path)) return;
        var directory = new DirectoryInfo(path);
        var entries = OwnEntries(path).ToList();
        var foreign = entries.Prepend<FileSystemInfo>(directory).FirstOrDefault(e => !IsTrusted(OwnerOf(e)));
        if (foreign is not null && directory.EnumerateFileSystemInfos().Any()) throw ForeignOwner(foreign.FullName, OwnerOf(foreign));
        foreach (var entry in entries.Prepend<FileSystemInfo>(directory)) SetOwner(entry, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
    }

    /// <summary>Gibt einem Konto Zugriff auf Ordner und Dateien, die ihre Rechte nicht vom Datenordner erben (Hauptschlüssel, Datenbank, Sicherungen).</summary>
    [SupportedOSPlatform("windows")]
    public static void GrantProtected(string path, IdentityReference account)
    {
        foreach (var directory in new DirectoryInfo(path).EnumerateDirectories("*", SearchOption.AllDirectories))
        {
            var security = directory.GetAccessControl();
            if (!security.AreAccessRulesProtected) continue;
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            directory.SetAccessControl(security);
        }
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories))
        {
            var security = file.GetAccessControl();
            if (!security.AreAccessRulesProtected) continue;
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, AccessControlType.Allow));
            file.SetAccessControl(security);
        }
    }

    /// <summary>Keine allgemeine Gruppe hat Zugriff auf den Ordner.</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsPrivate(string path) => Broad(new DirectoryInfo(path)).Count == 0;

    /// <summary>
    /// Allgemeine Gruppe, hinter der sich gewöhnliche Benutzer verbergen: Jeder, Benutzer, Authentifizierte Benutzer, Domänenbenutzer usw.
    /// Einzelne Konten sind nicht gemeint.
    /// </summary>
    internal static bool IsBroad(string sid) => sid switch
    {
        "S-1-1-0" or "S-1-2-0" or "S-1-2-1" or "S-1-5-1" or "S-1-5-2" or "S-1-5-4" or "S-1-5-7" or "S-1-5-11" or "S-1-5-13" or "S-1-5-14" or "S-1-5-15" => true,
        "S-1-5-32-545" or "S-1-5-32-546" or "S-1-5-32-547" or "S-1-5-32-555" => true,
        _ when sid.StartsWith("S-1-15-", StringComparison.Ordinal) => true, // App-Pakete
        _ => sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && sid[(sid.LastIndexOf('-') + 1)..] is "513" or "514" or "515", // Domänenbenutzer, -gäste, -computer
    };

    /// <summary>Kennung des Dienstkontos <c>NT SERVICE\name</c>; Windows bildet sie aus dem Namen, der Dienst muss dafür nicht eingerichtet sein.</summary>
    internal static string ServiceSid(string service)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(service.ToUpperInvariant()));
        return "S-1-5-80-" + string.Join('-', Enumerable.Range(0, 5).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i * 4, 4))));
    }

    [SupportedOSPlatform("windows")]
    private static FolderAccess SecureWindows(string path)
    {
        var directory = new DirectoryInfo(path);
        var own = OwnEntries(path).ToList();
        foreach (var entry in own.Prepend<FileSystemInfo>(directory))
        {
            if (!IsTrusted(OwnerOf(entry))) throw ForeignOwner(entry.FullName, OwnerOf(entry));
        }
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var open = new HashSet<string>(StringComparer.Ordinal);
        var accounts = new HashSet<string>(StringComparer.Ordinal);
        if (own.Count == 0 && Broad(directory).Count > 0 && directory.EnumerateFileSystemInfos().Any())
        {
            throw new ConfigurationException($"Der Datenordner {path} enthält fremde Dateien und ist für andere zugänglich ({string.Join(", ", Broad(directory).Select(Name))}). "
                + "Bitte einen eigenen, leeren Ordner angeben oder die Rechte vorher selbst einschränken.");
        }
        foreach (var entry in own.Prepend<FileSystemInfo>(directory))
        {
            var broad = Broad(entry);
            if (broad.Count > 0) (TryTighten(entry, broad) ? removed : open).UnionWith(broad.Select(Name));
            accounts.UnionWith(Allowed(entry).Where(s => !IsTrusted(s) && !IsBroad(s.Value)).Select(Name));
        }
        return new FolderAccess { Removed = [.. removed.Order(StringComparer.Ordinal)], Open = [.. open.Order(StringComparer.Ordinal)], Accounts = [.. accounts.Order(StringComparer.Ordinal)] };
    }

    private static IEnumerable<FileInfo> OwnEntries(string path) => OwnFiles.Select(f => new FileInfo(Path.Combine(path, f))).Where(f => f.Exists);

    [SupportedOSPlatform("windows")]
    private static bool TryTighten(FileSystemInfo entry, IReadOnlyList<SecurityIdentifier> broad)
    {
        try
        {
            var security = Read(entry, AccessControlSections.Access);
            // Geerbte Einträge lassen sich nicht einzeln entfernen: Vererbung abschalten und die übrigen als eigene wieder eintragen.
            var inherited = security.GetAccessRules(includeExplicit: false, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var rule in inherited)
            {
                security.AddAccessRule(new FileSystemAccessRule(rule.IdentityReference, rule.FileSystemRights, rule.InheritanceFlags, rule.PropagationFlags, rule.AccessControlType));
            }
            foreach (var sid in broad) security.PurgeAccessRules(sid);
            foreach (var sid in DataFolder.PrivateAccounts())
            {
                security.AddAccessRule(entry is DirectoryInfo
                    ? new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow)
                    : new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            }
            Write(entry, security);
            return Broad(entry).Count == 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or NotSupportedException or PrivilegeNotHeldException)
        {
            return false; // z. B. Netzlaufwerke und Datenträger ohne Rechteverwaltung
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<SecurityIdentifier> Broad(FileSystemInfo entry) => [.. Allowed(entry).Where(s => IsBroad(s.Value))];

    /// <summary>Konten mit Zugriff.</summary>
    [SupportedOSPlatform("windows")]
    private static IEnumerable<SecurityIdentifier> Allowed(FileSystemInfo entry) =>
        Read(entry, AccessControlSections.Access).GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow).Select(r => (SecurityIdentifier)r.IdentityReference).Distinct().ToList();

    [SupportedOSPlatform("windows")]
    private static SecurityIdentifier? OwnerOf(FileSystemInfo entry) => (SecurityIdentifier?)Read(entry, AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));

    [SupportedOSPlatform("windows")]
    private static void SetOwner(FileSystemInfo entry, SecurityIdentifier owner)
    {
        var security = Read(entry, AccessControlSections.Owner);
        security.SetOwner(owner);
        Write(entry, security);
    }

    [SupportedOSPlatform("windows")]
    private static FileSystemSecurity Read(FileSystemInfo entry, AccessControlSections sections) => entry is DirectoryInfo directory ? directory.GetAccessControl(sections) : ((FileInfo)entry).GetAccessControl(sections);

    [SupportedOSPlatform("windows")]
    private static void Write(FileSystemInfo entry, FileSystemSecurity security)
    {
        if (entry is DirectoryInfo directory) directory.SetAccessControl((DirectorySecurity)security);
        else ((FileInfo)entry).SetAccessControl((FileSecurity)security);
    }

    /// <summary>Eigenes Konto, System, Administratoren, Dienstkonto; dazu die Platzhalter für den jeweiligen Besitzer.</summary>
    [SupportedOSPlatform("windows")]
    private static bool IsTrusted(SecurityIdentifier? sid) => sid is not null
        && (DataFolder.PrivateAccounts().Contains(sid) || sid.Value == ServiceSid(ProductInfo.ServiceName) || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid) || sid.Value == "S-1-3-4");

    [SupportedOSPlatform("windows")]
    private static string Name(SecurityIdentifier sid)
    {
        try
        {
            return sid.Translate(typeof(NTAccount)).Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return sid.Value;
        }
    }

    [SupportedOSPlatform("windows")]
    private static ConfigurationException ForeignOwner(string path, SecurityIdentifier? owner) => new(
        $"{path} gehört einem anderen Konto ({(owner is null ? "unbekannt" : Name(owner))}). Es könnte die Daten lesen oder vorbereitet haben. "
        + "Ist der Inhalt in Ordnung, übernimmt ein Administrator den Ordner mit: "
        + $"icacls \"{(Directory.Exists(path) ? path : Path.GetDirectoryName(path))}\" /setowner *S-1-5-32-544 /T   Sonst einen anderen Ordner angeben (--data).");

    /// <summary>
    /// Unter Linux genügt der Ordner selbst: Ist er zu, kommt niemand an die Dateien darin. Wem er gehört, zeigt sich daran, ob sich seine
    /// Rechte setzen lassen; das darf nur der Besitzer (und root).
    /// </summary>
    [UnsupportedOSPlatform("windows")]
    private static FolderAccess SecureUnix(string path)
    {
        const UnixFileMode group = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute;
        const UnixFileMode other = UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        var mode = File.GetUnixFileMode(path);
        var wide = mode & (group | other);
        var names = new[] { (wide & group) != 0 ? "group" : null, (wide & other) != 0 ? "others" : null }.OfType<string>().ToList();
        if (wide != 0 && !OwnEntries(path).Any() && Directory.EnumerateFileSystemEntries(path).Any())
        {
            throw new ConfigurationException($"Der Datenordner {path} enthält fremde Dateien und ist für andere zugänglich. Bitte einen eigenen, leeren Ordner angeben oder die Rechte vorher selbst einschränken (chmod 700).");
        }
        try
        {
            File.SetUnixFileMode(path, mode & ~(group | other));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if ((wide & UnixFileMode.OtherWrite) != 0) throw new ConfigurationException($"Der Datenordner {path} gehört einem anderen Konto, und jeder darf hineinschreiben. Bitte Besitzer und Rechte berichtigen (chown, chmod 700).");
            return new FolderAccess { Open = names, ForeignOwner = true }; // z. B. ein Volume mit gemeinsamer Gruppe
        }
        return (File.GetUnixFileMode(path) & (group | other)) == 0 ? new FolderAccess { Removed = names } : new FolderAccess { Open = names }; // manche Netzlaufwerke nehmen Rechte an, ohne sie zu setzen
    }
}
