// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Data;

namespace Windfang.Core.Vault;

/// <summary>Zustand eines Inhalts.</summary>
public enum BlobState
{
    /// <summary>Kommt noch an.</summary>
    Uploading,

    /// <summary>Vollständig, Prüfsumme steht fest, unveränderlich.</summary>
    Sealed,

    /// <summary>Gelöscht: erst der Schlüssel, dann die Datei. Größe und Prüfsumme bleiben.</summary>
    Erased,
}

/// <summary>Inhalt im Tresor.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="State">Zustand.</param>
/// <param name="Size">Größe; beim Hochladen die angekündigte.</param>
/// <param name="Received">So viel ist angekommen und fest gespeichert; hier geht es weiter.</param>
/// <param name="Sha256">Prüfsumme des Klartexts (hexadezimal, klein), sobald er versiegelt ist.</param>
public sealed record VaultBlob(string Id, BlobState State, long Size, long Received, string? Sha256);

/// <summary>Lesbarer Inhalt; nach Gebrauch schließen.</summary>
public interface IVaultContent : IInspectionSource, IAsyncDisposable;

/// <summary>Platz im Tresor.</summary>
/// <param name="FreeBytes">Frei auf dem Datenträger.</param>
/// <param name="AnnouncedBytes">Davon für laufende Uploads angekündigt und noch nicht angekommen.</param>
/// <param name="StoredBytes">Belegt durch Inhalte.</param>
public sealed record VaultSpace(long FreeBytes, long AnnouncedBytes, long StoredBytes);

/// <summary>
/// Verschlüsselte Ablage. Sie kennt weder Dateinamen noch Rechte; beides prüft, wer sie ruft. Heraus kommt Klartext nur zum Prüfen (Modul <c>inspection</c>) und gegen einen
/// <see cref="ReleaseTicket"/>.
/// </summary>
public interface IVault
{
    /// <summary>
    /// Kündigt einen Inhalt an und reserviert seinen Platz, der für alle zählt. Wirft <see cref="VaultErrors.DiskFull"/>, wenn danach weniger als die Reserve frei bliebe.
    /// </summary>
    Task<VaultBlob> BeginAsync(DbTx tx, PrincipalRef owner, long size);

    /// <summary>Stand eines Inhalts; <c>null</c>, wenn es ihn nicht gibt.</summary>
    Task<VaultBlob?> GetAsync(DbSession session, string blobId);

    /// <summary>
    /// Hängt ein Stück an. <paramref name="offset"/> muss <see cref="VaultBlob.Received"/> sein, sonst <see cref="VaultErrors.OffsetMismatch"/> mit dem richtigen Wert;
    /// <paramref name="sha256"/> ist die Prüfsumme des Stücks. Eigene Transaktionen, nicht innerhalb einer aufrufen.
    /// </summary>
    Task<VaultBlob> AppendAsync(string blobId, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default);

    /// <summary>Schließt einen vollständig angekommenen Inhalt ab und liefert seine Prüfsumme. Wiederholt aufrufbar.</summary>
    Task<VaultBlob> SealAsync(string blobId, CancellationToken ct = default);

    /// <summary>Klartext zum Prüfen. Nur für das Modul <c>inspection</c>; ein Test achtet darauf.</summary>
    Task<IVaultContent> OpenForInspectionAsync(string blobId, CancellationToken ct = default);

    /// <summary>Klartext einer Datei zum Abholen. Ein abgelaufener Schein oder eine Datei, die nicht darauf steht, ergibt <see cref="ApprovalErrors.NotReleased"/>.</summary>
    Task<IVaultContent> OpenForPickupAsync(ReleaseTicket ticket, string fileId, CancellationToken ct = default);

    /// <summary>Vernichtet den Schlüssel in dieser Transaktion; die Datei verschwindet danach. Auch für Uploads, die niemand beendet.</summary>
    Task EraseAsync(DbTx tx, string blobId);

    /// <summary>Der richtige Ordner ist da. Sonst lässt sich nichts ablegen und nichts lesen, und das sagt nichts über die Inhalte.</summary>
    Task<bool> IsReadyAsync(DbSession session);

    /// <summary>Platz.</summary>
    Task<VaultSpace> SpaceAsync(CancellationToken ct = default);
}

/// <summary>Der Ordner des Tresors und was von seinen Inhalten da ist.</summary>
/// <param name="State">Ob es der richtige ist.</param>
/// <param name="Folder">Ort.</param>
/// <param name="Contents">So viele Inhalte müssten darin liegen.</param>
/// <param name="Missing">So viele davon sind dort gerade nicht zu finden.</param>
public sealed record VaultFolderInfo(VaultFolderState State, string Folder, long Contents, long Missing);

/// <summary>Räumt in einem Modul auf, wenn Inhalte des Tresors endgültig verloren sind; sie stehen dann schon auf <see cref="BlobState.Erased"/>.</summary>
public interface IVaultLoss
{
    /// <summary>Läuft in der Transaktion, in der die Inhalte aufgegeben werden.</summary>
    /// <param name="tx">Transaktion.</param>
    /// <param name="tell">Beteiligte benachrichtigen; nach dem Zurückspielen einer Sicherung nicht.</param>
    /// <param name="ct">Abbruch.</param>
    Task ContentLostAsync(DbTx tx, bool tell, CancellationToken ct);
}

/// <summary>Fehler des Moduls <c>vault</c> (3000–3999).</summary>
public static class VaultErrors
{
    /// <summary>Zu wenig Platz. Werte in MB: <c>needed</c>, <c>free</c>.</summary>
    public static readonly ErrorCode DiskFull = new(507, "WFG-3001", "vault.diskFull");

    /// <summary>Das Stück schließt nicht an. Wert: <c>expected</c>, die nächste Position.</summary>
    public static readonly ErrorCode OffsetMismatch = new(409, "WFG-3002", "vault.offsetMismatch");

    /// <summary>Die Prüfsumme des Stücks stimmt nicht; noch einmal schicken.</summary>
    public static readonly ErrorCode ChunkCorrupt = new(422, "WFG-3003", "vault.chunkCorrupt");

    /// <summary>Es fehlen noch Daten. Werte: <c>received</c>, <c>size</c>.</summary>
    public static readonly ErrorCode Incomplete = new(409, "WFG-3004", "vault.incomplete");

    /// <summary>Der gespeicherte Inhalt ist beschädigt oder verändert.</summary>
    public static readonly ErrorCode Corrupt = new(500, "WFG-3005", "vault.corrupt");

    /// <summary>Der Inhalt ist gelöscht.</summary>
    public static readonly ErrorCode Erased = new(410, "WFG-3006", "vault.erased");

    /// <summary>Der Ordner des Tresors ist nicht erreichbar, nicht beschreibbar oder nicht der, der zur Datenbank gehört.</summary>
    public static readonly ErrorCode FolderUnavailable = new(503, "WFG-3007", "vault.folderUnavailable");

    /// <summary>Es kommt mehr an als angekündigt. Wert: <c>size</c>.</summary>
    public static readonly ErrorCode TooMuch = new(413, "WFG-3008", "vault.tooMuch");

    /// <summary>Der Tresor ist da; es gibt nichts aufzugeben.</summary>
    public static readonly ErrorCode FolderReady = new(409, "WFG-3009", "vault.folderReady");
}
