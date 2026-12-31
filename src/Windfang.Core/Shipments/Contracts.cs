// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Shipments;

/// <summary>Zustand einer Sendung.</summary>
public enum ShipmentState
{
    /// <summary>Entwurf; Dateien kommen noch an.</summary>
    Draft,

    /// <summary>Wird geprüft. Ab hier ist der Inhalt eingefroren.</summary>
    Checking,

    /// <summary>Angehalten, weil nicht vollständig geprüft (<see cref="HoldKind"/>).</summary>
    Held,

    /// <summary>Wartet auf Freigabe.</summary>
    AwaitingApproval,

    /// <summary>Liegt bereit.</summary>
    Available,

    /// <summary>Abgeholt.</summary>
    Collected,

    /// <summary>Fund oder Regelverstoß; das lässt niemand durch.</summary>
    Rejected,

    /// <summary>Von einem Menschen abgelehnt.</summary>
    Declined,

    /// <summary>Frist abgelaufen oder Inhalt nicht mehr vorhanden.</summary>
    Expired,

    /// <summary>Zurückgezogen.</summary>
    Recalled,
}

/// <summary>Warum eine Sendung angehalten ist.</summary>
public enum HoldKind
{
    /// <summary>Scanner fehlt, Signaturen veraltet, Zeitablauf: wird von selbst wiederholt und ist durch niemanden zu übergehen.</summary>
    Technical,

    /// <summary>Verschlüsselt, unbekannter Typ, zu groß für den Scanner: Darüber kann ein Mensch entscheiden, wenn die Strecke es erlaubt.</summary>
    Content,
}

/// <summary>Erlaubte Übergänge. <see cref="IShipmentFlow.MoveAsync"/> lässt nur diese zu.</summary>
public static class ShipmentTransitions
{
    private static readonly IReadOnlyDictionary<ShipmentState, IReadOnlySet<ShipmentState>> Next = new Dictionary<ShipmentState, IReadOnlySet<ShipmentState>>
    {
        [ShipmentState.Draft] = Set(ShipmentState.Checking),
        [ShipmentState.Checking] = Set(ShipmentState.AwaitingApproval, ShipmentState.Held, ShipmentState.Rejected),
        [ShipmentState.Held] = Set(ShipmentState.AwaitingApproval, ShipmentState.Checking, ShipmentState.Declined, ShipmentState.Recalled, ShipmentState.Expired),
        [ShipmentState.AwaitingApproval] = Set(ShipmentState.Available, ShipmentState.Checking, ShipmentState.Held, ShipmentState.Declined, ShipmentState.Recalled, ShipmentState.Expired),
        [ShipmentState.Available] = Set(ShipmentState.Collected, ShipmentState.AwaitingApproval, ShipmentState.Held, ShipmentState.Rejected, ShipmentState.Recalled, ShipmentState.Expired),
        [ShipmentState.Collected] = Set(ShipmentState.Rejected),
        [ShipmentState.Rejected] = Set(ShipmentState.Checking),
        [ShipmentState.Declined] = Set(),
        [ShipmentState.Expired] = Set(),
        [ShipmentState.Recalled] = Set(),
    };

    /// <summary>Der Übergang ist erlaubt.</summary>
    public static bool Allows(ShipmentState from, ShipmentState to) => Next[from].Contains(to);

    /// <summary>Alle Zustände, die unmittelbar folgen können.</summary>
    public static IReadOnlySet<ShipmentState> After(ShipmentState state) => Next[state];

    private static IReadOnlySet<ShipmentState> Set(params ShipmentState[] states) => states.ToHashSet();
}

/// <summary>Grund eines Zustands: Textschlüssel mit Werten, dazu die Begründung eines Menschen.</summary>
/// <param name="Key">Textschlüssel, z. B. <c>inspection.reason.noScanner</c>.</param>
public sealed record ShipmentReason(string Key)
{
    /// <summary>Werte für den Text.</summary>
    public IReadOnlyDictionary<string, object?> Args { get; init; } = new Dictionary<string, object?>();

    /// <summary>Was jemand dazu geschrieben hat.</summary>
    public string? Comment { get; init; }

    /// <summary>Nur bei <see cref="ShipmentState.Held"/>: Art des Haltens; ohne Angabe technisch, also von niemandem zu übergehen.</summary>
    public HoldKind? Hold { get; init; }
}

/// <summary>Sendung für andere Module.</summary>
public sealed record ShipmentInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Kurze, vorlesbare Nummer, z. B. <c>W-2041</c>.</summary>
    public required string Number { get; init; }

    /// <summary>Strecke.</summary>
    public required string RouteId { get; init; }

    /// <summary>Wer abgegeben hat: Person oder API-Zugang.</summary>
    public required PrincipalRef Sender { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

    /// <summary>Zweck: wozu die Dateien gebraucht werden.</summary>
    public required string Purpose { get; init; }

    /// <summary>Zustand.</summary>
    public required ShipmentState State { get; init; }

    /// <summary>Grund des Zustands.</summary>
    public ShipmentReason? StateReason { get; init; }

    /// <summary>Seit wann dieser Zustand gilt.</summary>
    public required DateTimeOffset StateSince { get; init; }

    /// <summary>Prüfsumme über alles, wofür Prüfung und Freigabe gelten (<see cref="ShipmentManifest"/>); <c>null</c> im Entwurf.</summary>
    public string? ManifestSha256 { get; init; }

    /// <summary>Abgeschickt.</summary>
    public DateTimeOffset? SubmittedAt { get; init; }

    /// <summary>Ende der Bereitstellung.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Ab dann wird der Inhalt gelöscht.</summary>
    public DateTimeOffset? EraseAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Datei einer Sendung.</summary>
public sealed record ShipmentFileInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Sendung.</summary>
    public required string ShipmentId { get; init; }

    /// <summary>Stelle, ab 1; so heißt sie in der API.</summary>
    public required int Position { get; init; }

    /// <summary>Inhalt im Tresor.</summary>
    public required string BlobId { get; init; }

    /// <summary>Name, wie ihn der Absender angab. Nur Text, nie ein Pfad.</summary>
    public required string Name { get; init; }

    /// <summary>Größe.</summary>
    public required long Size { get; init; }

    /// <summary>Prüfsumme, sobald der Inhalt vollständig ist.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Prüfsumme des Herstellers, vom Absender eingetragen.</summary>
    public string? VendorSha256 { get; init; }

    /// <summary>Erkannter Typ.</summary>
    public string? TypeId { get; init; }

    /// <summary>Urteil der letzten vollständigen Prüfung.</summary>
    public Verdict? Verdict { get; init; }
}

/// <summary>Neue Sendung als Entwurf.</summary>
public sealed record ShipmentDraft
{
    /// <summary>Strecke.</summary>
    public string? RouteId { get; init; }

    /// <summary>Betreff.</summary>
    public string? Subject { get; init; }

    /// <summary>Zweck.</summary>
    public string? Purpose { get; init; }
}

/// <summary>Neue Datei eines Entwurfs.</summary>
/// <param name="Name">Name.</param>
/// <param name="Size">Größe in Byte.</param>
/// <param name="VendorSha256">Prüfsumme des Herstellers.</param>
public sealed record ShipmentFileInput(string? Name, long? Size, string? VendorSha256 = null);

/// <summary>Eintrag der Zeitleiste. Text: <c>shipments.event.&lt;Kind&gt;</c>.</summary>
public sealed record ShipmentEvent(DateTimeOffset At, PrincipalRef Actor, string Kind, IReadOnlyDictionary<string, object?> Args);

/// <summary>Sendungen lesen und abschicken.</summary>
/// <remarks>
/// Wer eine Sendung sieht: ihr Absender auf der Seite, auf der er abgibt; wer an ihrer Strecke entscheiden darf oder <see cref="RouteRight.View"/> hat; wer abholen darf, sobald sie bereitliegt.
/// Entwürfe sieht nur ihr Absender; wer abgeholt hat, sieht eine Sendung auch danach noch. Für alle anderen gibt es sie nicht (404).
/// </remarks>
public interface IShipments
{
    /// <summary>Eine Sendung ohne Prüfung von Rechten, für Dienste; <c>null</c>, wenn es sie nicht gibt.</summary>
    Task<ShipmentInfo?> GetAsync(DbSession session, string shipmentId);

    /// <summary>Eine Sendung, die der Handelnde sehen darf, sonst 404.</summary>
    Task<ShipmentInfo> RequireAsync(DbSession session, IAccess access, string shipmentId);

    /// <summary>Dateien einer Sendung nach Stelle, ohne Prüfung von Rechten.</summary>
    Task<IReadOnlyList<ShipmentFileInfo>> FilesAsync(DbSession session, string shipmentId);

    /// <summary>Zeitleiste, ohne Prüfung von Rechten.</summary>
    Task<IReadOnlyList<ShipmentEvent>> EventsAsync(DbSession session, string shipmentId);

    /// <summary>Legt einen Entwurf an (Recht <see cref="RouteRight.Send"/>).</summary>
    Task<ShipmentInfo> CreateAsync(IAccess access, ShipmentDraft input, CancellationToken ct = default);

    /// <summary>Kündigt eine Datei an; ihr Inhalt kommt danach in Stücken.</summary>
    Task<ShipmentFileInfo> AddFileAsync(IAccess access, string shipmentId, ShipmentFileInput input, CancellationToken ct = default);

    /// <summary>Nimmt ein Stück einer Datei an und versiegelt sie mit dem letzten. Regeln wie bei <see cref="Vault.IVault.AppendAsync"/>.</summary>
    Task<Vault.VaultBlob> AppendAsync(IAccess access, string shipmentId, int position, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default);

    /// <summary>Friert den Inhalt ein und gibt ihn zur Prüfung.</summary>
    Task<ShipmentInfo> SubmitAsync(IAccess access, string shipmentId, CancellationToken ct = default);

    /// <summary>Zieht zurück: der Absender Eigenes, ein Freigeber Bereitliegendes.</summary>
    Task<ShipmentInfo> RecallAsync(IAccess access, string shipmentId, string? comment, CancellationToken ct = default);
}

/// <summary>Der einzige Weg, den Zustand einer Sendung zu ändern.</summary>
public interface IShipmentFlow
{
    /// <summary>
    /// Bewegt eine Sendung von einem erwarteten Zustand in den nächsten, mit Zeitleiste und Systemverlauf in derselben Transaktion. Ein anderer Ausgangszustand oder ein Übergang, den
    /// <see cref="ShipmentTransitions"/> nicht kennt, ergibt <see cref="ShipmentsErrors.State"/>. Der Aufrufer hat Rechte und Voraussetzungen geprüft; nach
    /// <see cref="ShipmentState.Available"/> bewegt nur das Modul <c>approval</c>.
    /// </summary>
    Task<ShipmentInfo> MoveAsync(DbTx tx, string shipmentId, ShipmentState from, ShipmentState to, Actor actor, ShipmentReason? reason = null);

    /// <summary>Hängt etwas an die Zeitleiste, das den Zustand nicht ändert.</summary>
    Task NoteAsync(DbTx tx, string shipmentId, Actor actor, string kind, IReadOnlyDictionary<string, object?>? args = null);

    /// <summary>Trägt das Ergebnis einer Prüfung an einer Datei ein und erhöht die Fassung der Sendung: Eine Entscheidung gilt nur für die Befunde, die der Handelnde gesehen hat.</summary>
    Task SetResultAsync(DbTx tx, string fileId, string? typeId, Verdict verdict);
}

/// <summary>Form einer Abholung.</summary>
public enum PickupForm
{
    /// <summary>Einzelne Dateien.</summary>
    Files,

    /// <summary>Signiertes Paket.</summary>
    Package,
}

/// <summary>Abschnitt beim Herausgeben.</summary>
public static class PickupSegment
{
    /// <summary>So viel geht höchstens hinaus, bevor wieder nachgesehen wird, ob die Sendung noch herausgegeben werden darf.</summary>
    public const long Bytes = 64L * 1024 * 1024;
}

/// <summary>Abholungen festhalten. Jede begonnene steht im Systemverlauf.</summary>
public interface IPickups
{
    /// <summary>Beginnt eine Abholung, bevor das erste Byte hinausgeht; liefert ihre Kennung.</summary>
    Task<string> BeginAsync(DbTx tx, ReleaseTicket ticket, PickupForm form);

    /// <summary>
    /// Wirft <see cref="ApprovalErrors.NotReleased"/>, wenn die Sendung inzwischen nicht mehr herausgegeben werden darf oder der Abholer hier nichts mehr abholen darf. Wer einen Inhalt sendet,
    /// fragt vor jedem Abschnitt (höchstens <see cref="PickupSegment.Bytes"/>) und bricht dann die Verbindung ab.
    /// </summary>
    Task RequireOngoingAsync(string pickupId, CancellationToken ct = default);

    /// <summary>Vermerkt, wie viel von einer Datei gesendet wurde. Sind alle vollständig, gilt die Sendung als abgeholt. „Vollständig gesendet“ heißt nicht „angekommen“.</summary>
    Task ServedAsync(string pickupId, string fileId, long bytes, bool complete, CancellationToken ct = default);

    /// <summary>Der Empfänger hat eine Datei mit dieser Prüfsumme bei sich gespeichert; stimmt sie nicht, <see cref="ShipmentsErrors.ConfirmMismatch"/>.</summary>
    Task ConfirmAsync(IAccess access, string pickupId, string fileId, string sha256, CancellationToken ct = default);
}

/// <summary>
/// Prüfsumme über alles, wofür Prüfung und Freigabe gelten: Strecke, Absender, Betreff, Zweck und je Datei Name, Größe und SHA-256. Eine Stelle für alle Module, damit zwei nie
/// verschieden rechnen.
/// </summary>
public static class ShipmentManifest
{
    /// <summary>Rechnet die Prüfsumme (hexadezimal, klein). Alle Dateien müssen vollständig sein.</summary>
    public static string Sha256(ShipmentInfo shipment, IReadOnlyList<ShipmentFileInfo> files) => Convert.ToHexStringLower(SHA256.HashData(Bytes(shipment, files)));

    /// <summary>Die Bytes, über die gerechnet wird: JSON ohne Leerraum in fester Reihenfolge.</summary>
    public static byte[] Bytes(ShipmentInfo shipment, IReadOnlyList<ShipmentFileInfo> files)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteNumber("format", 1);
            json.WriteString("route", shipment.RouteId);
            json.WriteString("sender", $"{EnumText.Of(shipment.Sender.Kind)}:{shipment.Sender.Id}");
            json.WriteString("subject", shipment.Subject);
            json.WriteString("purpose", shipment.Purpose);
            json.WriteStartArray("files");
            foreach (var file in files.OrderBy(f => f.Position))
            {
                json.WriteStartObject();
                json.WriteString("name", file.Name);
                json.WriteNumber("size", file.Size);
                json.WriteString("sha256", file.Sha256 ?? throw new InvalidOperationException("Eine unvollständige Datei hat keine Prüfsumme."));
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }
}

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class ShipmentTopics
{
    /// <summary>Eine Sendung hat sich geändert: <c>{ id, state }</c>, immer mit <c>EventScope.RouteId</c> melden.</summary>
    public const string Shipments = "shipments";
}

/// <summary>Fehler des Moduls <c>shipments</c> (4000–4999).</summary>
public static class ShipmentsErrors
{
    /// <summary>Abgeschickt; der Inhalt ist fest.</summary>
    public static readonly ErrorCode Frozen = new(409, "WFG-4001", "shipments.frozen");

    /// <summary>Der Vorgang passt nicht zum Zustand. Wert: <c>state</c>.</summary>
    public static readonly ErrorCode State = new(409, "WFG-4002", "shipments.state");

    /// <summary>Eine Sendung braucht mindestens eine Datei.</summary>
    public static readonly ErrorCode Empty = new(409, "WFG-4003", "shipments.empty");

    /// <summary>Dateien sind noch nicht vollständig hochgeladen. Wert: <c>count</c>.</summary>
    public static readonly ErrorCode UploadPending = new(409, "WFG-4004", "shipments.uploadPending");

    /// <summary>Zu viele Dateien. Wert: <c>max</c>.</summary>
    public static readonly ErrorCode TooManyFiles = new(422, "WFG-4005", "shipments.tooManyFiles");

    /// <summary>Größer, als die Strecke erlaubt. Wert in MB: <c>max</c>.</summary>
    public static readonly ErrorCode TooLarge = new(422, "WFG-4006", "shipments.tooLarge");

    /// <summary>Die eingetragene Prüfsumme des Herstellers passt nicht zur Datei. Wert: <c>name</c>.</summary>
    public static readonly ErrorCode VendorMismatch = new(422, "WFG-4007", "shipments.vendorMismatch");

    /// <summary>Die bestätigte Prüfsumme ist eine andere als die der Datei.</summary>
    public static readonly ErrorCode ConfirmMismatch = new(422, "WFG-4010", "shipments.confirmMismatch");
}
