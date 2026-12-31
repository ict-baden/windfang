// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Sealing;
using Microsoft.Extensions.Logging;
using Windfang.Core.Operations;

namespace Windfang.Core.Vault;

/// <summary>Grenzen des Tresors; Tests setzen eigene.</summary>
internal sealed record VaultLimits
{
    /// <summary>So viel bleibt auf dem Datenträger immer frei; reicht es nicht, beginnt kein Upload.</summary>
    public long Reserve { get; init; } = 1024L * 1024 * 1024;

    /// <summary>
    /// Anteil am freien Platz, den ein Absender mit seinen Ankündigungen höchstens belegt. Den Rest behalten die anderen: Wer ankündigt und nichts schickt, sperrt niemanden aus.
    /// </summary>
    public double OwnerShare { get; init; } = 0.75;

    /// <summary>So lange zählt eine Ankündigung, bei der nichts ankommt. Danach geht der Upload weiter, wenn noch Platz ist.</summary>
    public TimeSpan KeepAnnounced { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Ersetzt die Frage nach dem freien Platz.</summary>
    public Func<long?>? FreeBytes { get; init; }

    /// <summary>So lange bleibt die Datei eines Uploads zwischen zwei Stücken offen. Danach geht es weiter wie nach einem Neustart.</summary>
    public TimeSpan KeepOpen { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>So viele Uploads bleiben höchstens zugleich offen.</summary>
    public int MaxOpen { get; init; } = 64;

    /// <summary>
    /// Dateien, die die Datenbank nicht kennt, bleiben so lange liegen. Sie entstehen, wenn eine ältere Sicherung zurückgespielt wird; bis dahin lässt sich das noch rückgängig machen.
    /// </summary>
    public TimeSpan KeepUnknown { get; init; } = TimeSpan.FromDays(30);
}

/// <summary>
/// Platz, der einer laufenden Prüfung zugesagt, aber noch nicht beschrieben ist. Beim freien Platz sieht man ihn nicht; Uploads rechnen ihn deshalb mit, wenn der Tresor auf demselben Laufwerk
/// liegt (<see cref="InspectionVolume"/>), wie die Prüfung umgekehrt die angekündigten Uploads.
/// </summary>
internal sealed class PromisedSpace
{
    private long _bytes;

    public long Bytes => Interlocked.Read(ref _bytes);

    public void Add(long bytes) => Interlocked.Add(ref _bytes, bytes);
}

/// <summary>
/// Laufwerk, auf dem die Prüfung auspackt, und wer es mit ihr teilt. Gefragt wird jedes Mal neu, denn Laufwerke kommen und gehen. Lässt es sich nicht feststellen, gilt es als geteilt.
/// </summary>
internal sealed class InspectionVolume(DataFolder folder, WindfangOptions options)
{
    private readonly string _unpacked = folder.Path(options.InspectionFolder);
    private readonly string _vault = folder.Path(options.VaultFolder);

    /// <summary>Vergleicht zwei Ordner; Tests setzen etwas anderes ein.</summary>
    public Func<string, string, bool?> AreSame { get; init; } = Volumes.AreSame;

    /// <summary>Freier Platz an einem Ort; Tests setzen etwas anderes ein.</summary>
    public Func<string, long?> Free { get; init; } = FoundationNotices.FreeBytes;

    /// <summary>Der Tresor liegt auf demselben Laufwerk.</summary>
    public bool IsWithVault => AreSame(_unpacked, _vault) != false;

    /// <summary>Der Datenordner mit der Datenbank liegt auf demselben Laufwerk.</summary>
    public bool IsWithData => AreSame(_unpacked, folder.Root) != false;

    public long? FreeBytes() => Free(_unpacked);
}

/// <summary>Ob der Ordner des Tresors der ist, zu dem die Datenbank gehört.</summary>
public enum VaultFolderState
{
    /// <summary>Der richtige Ordner.</summary>
    Ready,

    /// <summary>Den Ordner gibt es nicht, oder er ist nicht lesbar.</summary>
    Missing,

    /// <summary>Ein Ordner ohne Kennung, etwa der leere Einhängepunkt eines Laufwerks, das fehlt.</summary>
    Unmarked,

    /// <summary>Der Ordner gehört zu einer anderen Datenbank oder zu einem anderen Stand.</summary>
    Foreign,
}

/// <summary>
/// Dateien des Tresors auf der Platte. Eine Datei heißt wie ihr Inhalt in der Datenbank: eine Zufallszahl, aus der weder Name noch Zeit noch Absender hervorgeht. Was darin steht, ist mit
/// einem eigenen Schlüssel verschlüsselt.
/// </summary>
internal sealed class VaultFiles(WindfangOptions options, DataFolder data, VaultLimits limits, ILogger<VaultFiles> log)
{
    private const string Extension = ".tresor";

    /// <summary>
    /// Datei mit der Kennung des Tresors; dieselbe steht in der Datenbank (<see cref="VaultFolder"/>). Ohne sie sähe ein nicht eingehängtes Laufwerk aus wie ein Tresor, in dem alles fehlt.
    /// </summary>
    public const string MarkName = "tresor-kennung";

    /// <summary>Ordner.</summary>
    public string Folder { get; } = data.Path(options.VaultFolder);

    /// <summary>Gehört der Ordner zu dieser Kennung? Gefragt wird jedes Mal neu, denn Laufwerke kommen und gehen.</summary>
    /// <param name="id">Kennung aus der Datenbank.</param>
    /// <param name="folder">Ein anderer Ordner als der eingestellte.</param>
    public VaultFolderState StateOf(string? id, string? folder = null)
    {
        folder ??= Folder;
        try
        {
            if (!Directory.Exists(folder)) return VaultFolderState.Missing;
            return ReadMark(folder) is not { } mark ? VaultFolderState.Unmarked : mark == id ? VaultFolderState.Ready : VaultFolderState.Foreign;
        }
        catch (Exception ex) when (IsStorage(ex))
        {
            return VaultFolderState.Missing;
        }
    }

    /// <summary>Kennung im Ordner; <c>null</c>, wenn keine oder keine lesbare darin steht.</summary>
    public string? ReadMark(string? folder = null)
    {
        var path = Path.Combine(folder ?? Folder, MarkName);
        if (!File.Exists(path)) return null;
        using var reader = new StreamReader(path);
        var text = new char[64];
        var id = new string(text, 0, reader.ReadBlock(text)).Split('\n')[0].Trim();
        return Ids.IsValid(id) ? id : null;
    }

    /// <summary>Schreibt die Kennung in den Ordner; <c>null</c> entfernt sie.</summary>
    public void WriteMark(string? id)
    {
        var path = Path.Combine(Folder, MarkName);
        if (id is null) File.Delete(path);
        else DataFolder.WritePrivateFile(path, System.Text.Encoding.UTF8.GetBytes($"{id}\nWindfang: Diese Datei gehört zum Tresor. Nicht löschen, beim Umzug mitnehmen.\nThis file belongs to the vault. Do not delete it, and take it along when you move the vault.\n"));
    }

    /// <summary>Neue Kennung: 128 Bit Zufall.</summary>
    public static string NewId() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    /// <summary>Ort einer Datei. Die Kennung kommt aus der Datenbank; geprüft wird sie trotzdem, weil daraus ein Pfad wird.</summary>
    public string PathOf(string blobId) => Ids.IsValid(blobId) ? Path.Combine(Folder, blobId + Extension) : throw new ArgumentException("Keine Kennung eines Inhalts.", nameof(blobId));

    /// <summary>Legt den Ordner mit engen Rechten an.</summary>
    public void Create() => data.CreateFolder(Folder);

    /// <summary>Freier Platz auf dem Datenträger; <c>null</c>, wenn das Betriebssystem ihn nicht nennt (Netzlaufwerke).</summary>
    public long? FreeBytes() => limits.FreeBytes is { } own ? own() : FoundationNotices.FreeBytes(Folder);

    /// <summary>Kennungen aller Dateien, die zum Tresor gehören können, mit ihrer letzten Änderung. Fremdes bleibt unbeachtet.</summary>
    public IEnumerable<(string Id, DateTimeOffset ChangedAt)> All() =>
        new DirectoryInfo(Folder).EnumerateFiles("*" + Extension).Select(f => (Id: Path.GetFileNameWithoutExtension(f.Name), ChangedAt: new DateTimeOffset(f.LastWriteTimeUtc))).Where(f => Ids.IsValid(f.Id));

    /// <summary>Löscht eine Datei. Gelingt es nicht, weil sie noch jemand liest, holt es <see cref="VaultCleanupTask"/> nach; ohne Schlüssel ist sie schon jetzt wertlos.</summary>
    public bool Delete(string blobId)
    {
        try
        {
            File.Delete(PathOf(blobId));
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Eine Datei des Tresors ließ sich noch nicht löschen: {Message}", ex.Message);
            return false;
        }
    }

    /// <summary>Macht aus Fehlern des Dateisystems die Fehler des Moduls. Eine Datei fehlt nur dann wirklich, wenn der Ordner der richtige ist.</summary>
    public ApiException Translate(Exception exception, string? vaultId)
    {
        if (IsFull(exception)) return CommonErrors.DiskFull.Error();
        return exception is SealBrokenException || exception is FileNotFoundException && StateOf(vaultId) == VaultFolderState.Ready ? VaultErrors.Corrupt.Error() : VaultErrors.FolderUnavailable.Error();
    }

    /// <summary>Fehler, die von der Platte kommen und nicht vom Programm.</summary>
    public static bool IsStorage(Exception exception) => exception is IOException or UnauthorizedAccessException;

    private static bool IsFull(Exception exception) => exception is IOException && (OperatingSystem.IsWindows()
        ? (exception.HResult & 0xFFFF) is 0x70 or 0x27 // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL
        : exception.HResult is 28 or 122); // ENOSPC, EDQUOT
}
