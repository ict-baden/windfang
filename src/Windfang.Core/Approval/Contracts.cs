// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>Art einer Entscheidung.</summary>
public enum DecisionKind
{
    /// <summary>Freigegeben.</summary>
    Approved,

    /// <summary>Abgelehnt.</summary>
    Declined,

    /// <summary>Inhaltlich angehaltene Sendung weitergegeben.</summary>
    Exception,

    /// <summary>Notfreigabe.</summary>
    Emergency,

    /// <summary>Notfreigabe nachträglich zur Kenntnis genommen.</summary>
    Acknowledged,
}

/// <summary>Gründe, die dieses Modul am Zustand einer Sendung hinterlässt. Texte: <c>approval.state.*</c>.</summary>
internal static class ApprovalStates
{
    /// <summary>So beginnen alle; steht eine Person dabei, hat sie entschieden.</summary>
    public const string Prefix = "approval.state.";

    /// <summary>Unauffällig, und die Strecke verlangt dann keine Freigabe.</summary>
    public const string Automatic = "approval.state.automatic";

    /// <summary>Notfreigabe.</summary>
    public const string Emergency = "approval.state.emergency";

    /// <summary>Lag ohne menschliche Freigabe bereit, bis eine erneute Prüfung etwas bemerkte.</summary>
    public const string Noticed = "approval.state.noticed";
}

/// <summary>
/// Wie eine bereitliegende oder abgeholte Sendung durchgekommen ist. Was der Empfänger liest (Mail, Abholkarte, Einzelansicht, Begleitzettel, <c>verify</c>), folgt allein daraus: „Geprüft und
/// freigegeben“ steht nur dort, wo beides stimmt. Sätze: <c>approval.release.&lt;Art&gt;</c>, für wenig Platz <c>approval.release.&lt;Art&gt;.short</c>.
/// </summary>
public enum ReleaseForm
{
    /// <summary>Vollständig geprüft, und ein Mensch hat freigegeben.</summary>
    Approved,

    /// <summary>Vollständig geprüft, nichts fiel auf, und die Strecke verlangt dann keine Freigabe.</summary>
    Automatic,

    /// <summary>Vollständig geprüft, aber ohne auf die Freigabe zu warten.</summary>
    Emergency,

    /// <summary>Nicht alles ließ sich prüfen; ein Mensch hat es mit einer Ausnahme weitergegeben, und ein Mensch hat freigegeben.</summary>
    Exception,

    /// <summary>Nicht alles ließ sich prüfen, und auf die Freigabe wurde nicht gewartet.</summary>
    EmergencyException,

    /// <summary>Eine spätere Prüfung kam zu einem anderen Ergebnis, das die damalige Freigabe nicht deckt. Das gibt es nur bei Abgeholtem; herausgegeben wird es nicht mehr.</summary>
    Outdated,
}

/// <summary>Die eine Stelle, die über <see cref="ReleaseForm"/> entscheidet, für Datenbank und Paket gleich.</summary>
internal static class ReleaseForms
{
    /// <summary>Aus der Datenbank und aus einem Paket.</summary>
    /// <param name="decisions">Alle Entscheidungen nach Zeit.</param>
    /// <param name="verdicts">Urteile aller Dateien.</param>
    /// <param name="covered">Die Ausnahmen decken den heutigen Befund (<see cref="IApprovals.IsExceptedAsync"/>). Beim Herausgeben und beim Bereitlegen ist das schon geprüft.</param>
    public static ReleaseForm Of(IEnumerable<(DecisionKind Kind, ActorKind Person)> decisions, IEnumerable<Verdict?> verdicts, bool covered = true)
    {
        var all = decisions.ToList();
        var last = all.LastOrDefault(d => d.Kind is DecisionKind.Approved or DecisionKind.Declined or DecisionKind.Emergency, (Kind: DecisionKind.Declined, Person: ActorKind.System));
        return Of(last.Kind, last.Person == ActorKind.System, covered && all.Any(d => d.Kind == DecisionKind.Exception), verdicts.Max(v => v ?? Verdict.Blocked));
    }

    /// <param name="last">Letzte Freigabe, Ablehnung oder Notfreigabe.</param>
    /// <param name="byServer">Sie kam vom Server, nicht von einem Menschen.</param>
    /// <param name="excepted">Zu jeder nicht prüfbaren Datei gibt es eine Ausnahme, die für ihren heutigen Befund gilt. Irgendeine genügt nicht.</param>
    /// <param name="worst">Schlechtestes Urteil über die Dateien.</param>
    public static ReleaseForm Of(DecisionKind last, bool byServer, bool excepted, Verdict worst) => (last, worst) switch
    {
        (not (DecisionKind.Approved or DecisionKind.Emergency), _) or (_, Verdict.Blocked) => ReleaseForm.Outdated,
        (_, Verdict.Unchecked) => byServer || !excepted ? ReleaseForm.Outdated : last == DecisionKind.Emergency ? ReleaseForm.EmergencyException : ReleaseForm.Exception,
        (DecisionKind.Emergency, _) => ReleaseForm.Emergency,
        _ when byServer => worst == Verdict.Allowed ? ReleaseForm.Automatic : ReleaseForm.Outdated,
        _ => ReleaseForm.Approved,
    };

    /// <summary>Textschlüssel des ganzen Satzes.</summary>
    public static string TextOf(ReleaseForm form) => "approval.release." + EnumText.Of(form);
}

/// <summary>Entscheidung eines Menschen; wird nur angefügt.</summary>
public sealed record DecisionInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Wer entschieden hat.</summary>
    public required PrincipalRef Person { get; init; }

    /// <summary>In Vertretung für.</summary>
    public PrincipalRef? OnBehalfOf { get; init; }

    /// <summary>Art.</summary>
    public required DecisionKind Kind { get; init; }

    /// <summary>Begründung.</summary>
    public string? Reason { get; init; }

    /// <summary>Wofür sie gilt (<see cref="Shipments.ShipmentManifest"/>).</summary>
    public required string ManifestSha256 { get; init; }

    /// <summary>Seite, auf der entschieden wurde.</summary>
    public required Side Side { get; init; }

    /// <summary>Der Absender hat selbst freigegeben; Oberfläche und Nachweis nennen das dauerhaft.</summary>
    public required bool Own { get; init; }

    /// <summary>Nur bei <see cref="DecisionKind.Exception"/>: die nicht prüfbaren Dateien, über die entschieden wurde, je mit dem Lauf, dessen Befund dabei galt.</summary>
    public IReadOnlyList<CoveredFile> Covers { get; init; } = [];
}

/// <summary>Datei und Lauf, für die eine Ausnahme gilt.</summary>
/// <param name="FileId">Datei.</param>
/// <param name="RunId">Lauf der Prüfung.</param>
public sealed record CoveredFile(string FileId, string RunId);

/// <summary>Was der Handelnde mit einer Sendung gerade tun darf, für die Oberfläche. Die Vorgänge prüfen selbst noch einmal.</summary>
/// <param name="Approve">Freigeben.</param>
/// <param name="Decline">Ablehnen.</param>
/// <param name="Exception">Eine inhaltlich angehaltene Sendung weitergeben.</param>
/// <param name="Recheck">Erneut prüfen lassen.</param>
/// <param name="Emergency">Notfreigabe.</param>
/// <param name="Acknowledge">Notfreigabe zur Kenntnis nehmen.</param>
/// <param name="Reason">Warum Freigeben nicht geht, als Textschlüssel, z. B. <c>approval.ownShipment</c>.</param>
public sealed record DecisionOptions(bool Approve, bool Decline, bool Exception, bool Recheck, bool Emergency, bool Acknowledge, string? Reason);

/// <summary>Freigabe von Sendungen.</summary>
public interface IApprovals
{
    /// <summary>
    /// Ruft das Modul <c>inspection</c> in seiner Transaktion auf, wenn eine Sendung vollständig geprüft nach <c>awaitingApproval</c> gekommen ist. Verlangt die Strecke die Freigabe nur bei
    /// Auffälligkeiten und ist jede Datei „erlaubt“, liegt die Sendung danach bereit; sonst erfahren es die Freigeber. Ruft es auch, wenn Bereitliegendes erneut geprüft ist: Lag es ohne
    /// menschliche Freigabe bereit und ist jetzt etwas aufgefallen, wartet es wieder auf eine.
    /// </summary>
    Task InspectedAsync(DbTx tx, string shipmentId);

    /// <summary>
    /// Zu jeder nicht prüfbaren Datei gibt es eine Ausnahme, die für ihren heutigen Befund gilt. Danach entscheidet das Modul <c>inspection</c>, ob eine Sendung nach einer erneuten Prüfung
    /// weiter warten oder bereitliegen darf oder angehalten wird.
    /// </summary>
    Task<bool> IsExceptedAsync(DbSession session, string shipmentId);

    /// <summary>Entscheidungen zu einer Sendung nach Zeit, ohne Prüfung von Rechten.</summary>
    Task<IReadOnlyList<DecisionInfo>> DecisionsAsync(DbSession session, string shipmentId);

    /// <summary>Was der Handelnde mit einer Sendung gerade tun darf.</summary>
    Task<DecisionOptions> OptionsAsync(DbSession session, IAccess access, string shipmentId);
}

/// <summary>Warum eine Sendung nicht herausgegeben wird.</summary>
public enum ReleaseRefusal
{
    /// <summary>Es gibt sie nicht, oder der Handelnde darf sie auf dieser Seite nicht abholen. Nach außen 404.</summary>
    NotFound,

    /// <summary>Sie liegt nicht bereit.</summary>
    NotAvailable,

    /// <summary>Die Bereitstellung ist abgelaufen.</summary>
    Expired,

    /// <summary>Für genau diesen Inhalt gibt es keine gültige Freigabe.</summary>
    NotApproved,

    /// <summary>Die Prüfung ist nicht auf dem Stand der heutigen Signaturen; sie läuft neu.</summary>
    Outdated,
}

/// <summary>Antwort der Freigabestelle: ein Schein oder ein Grund, nie beides und nie keins.</summary>
public sealed record ReleaseResult
{
    private ReleaseResult(ReleaseTicket? ticket, ReleaseRefusal? refusal) => (Ticket, Refusal) = (ticket, refusal);

    /// <summary>Schein; <c>null</c> bei einer Absage.</summary>
    public ReleaseTicket? Ticket { get; }

    /// <summary>Grund der Absage.</summary>
    public ReleaseRefusal? Refusal { get; }

    /// <summary>Herausgabe erlaubt.</summary>
    public static ReleaseResult Released(ReleaseTicket ticket) => new(ticket, null);

    /// <summary>Absage.</summary>
    public static ReleaseResult Refused(ReleaseRefusal refusal) => new(null, refusal);

    /// <summary>Der Schein, oder die Absage als Fehler für den Aufrufer.</summary>
    public ReleaseTicket Require() => Ticket ?? throw (Refusal switch
    {
        ReleaseRefusal.NotFound or null => CommonErrors.NotFound.Error(),
        ReleaseRefusal.Expired => ApprovalErrors.Expired.Error(),
        ReleaseRefusal.Outdated => ApprovalErrors.Reinspecting.Error(),
        { } other => ApprovalErrors.NotReleased.With(("reason", EnumText.Of(other))),
    });
}

/// <summary>Datei auf einem Schein.</summary>
public sealed record ReleasedFile(string FileId, int Position, string BlobId, string Name, long Size, string Sha256);

/// <summary>
/// Schein für die Herausgabe einer Sendung. Ohne ihn gibt der Tresor zum Abholen nichts heraus, und ausstellen kann ihn nur die <see cref="IReleaseGate"/>: Der Konstruktor ist intern,
/// und ein Test achtet darauf, dass ihn im Programm niemand sonst benutzt.
/// </summary>
public sealed class ReleaseTicket
{
    /// <summary>So lange lässt sich mit einem Schein etwas öffnen. Ein begonnener Abruf darf länger dauern.</summary>
    public static readonly TimeSpan Validity = TimeSpan.FromMinutes(1);

    internal ReleaseTicket(string shipmentId, string number, string manifestSha256, Actor actor, Side side, IReadOnlyList<ReleasedFile> files, DateTimeOffset issuedAt)
    {
        ShipmentId = shipmentId;
        Number = number;
        ManifestSha256 = manifestSha256;
        Actor = actor;
        Side = side;
        Files = files;
        IssuedAt = issuedAt;
    }

    /// <summary>Sendung.</summary>
    public string ShipmentId { get; }

    /// <summary>Nummer der Sendung.</summary>
    public string Number { get; }

    /// <summary>Inhalt, für den Prüfung und Freigabe gelten.</summary>
    public string ManifestSha256 { get; }

    /// <summary>Wer abholt.</summary>
    public Actor Actor { get; }

    /// <summary>Seite, auf der abgeholt wird.</summary>
    public Side Side { get; }

    /// <summary>Dateien.</summary>
    public IReadOnlyList<ReleasedFile> Files { get; }

    /// <summary>Ausgestellt.</summary>
    public DateTimeOffset IssuedAt { get; }

    /// <summary>Lässt sich noch benutzen.</summary>
    public bool IsValid(DateTimeOffset now) => now >= IssuedAt.AddSeconds(-1) && now < IssuedAt + Validity;
}

/// <summary>Die eine Stelle, die über die Herausgabe entscheidet.</summary>
public interface IReleaseGate
{
    /// <summary>
    /// Prüft Seite und Recht (<see cref="RouteRight.Collect"/>), Zustand, Ablauf, gültige Freigabe für genau dieses Manifest und ob die Prüfung auf dem Stand der Signaturen ist. Es gibt
    /// keinen zweiten Weg, auch nicht für Administratoren.
    /// </summary>
    Task<ReleaseResult> CheckAsync(DbSession session, IAccess access, string shipmentId);

    /// <summary>
    /// Inhalt, Urteile und Freigabe stimmen noch, nach derselben Regel wie bei <see cref="CheckAsync"/>. Für einen Abruf, der schon läuft: Frist und Stand der Signaturen zählen hier nicht, Zustand
    /// und Recht prüft der Aufrufer. Zum Herausgeben genügt das nie, dafür braucht es den Schein.
    /// </summary>
    Task<bool> IsReleasedAsync(DbSession session, string shipmentId);
}

/// <summary>Fehler des Moduls <c>approval</c> (5500–5999).</summary>
public static class ApprovalErrors
{
    /// <summary>Wer abgibt, gibt nicht frei.</summary>
    public static readonly ErrorCode OwnShipment = new(403, "WFG-5501", "approval.ownShipment");

    /// <summary>Seit dem Öffnen hat sich Inhalt oder Prüfung geändert.</summary>
    public static readonly ErrorCode Outdated = new(409, "WFG-5502", "approval.outdated");

    /// <summary>Die Strecke erlaubt keine Ausnahmen.</summary>
    public static readonly ErrorCode ExceptionNotAllowed = new(409, "WFG-5503", "approval.exceptionNotAllowed");

    /// <summary>Technisch angehalten: Das übergeht niemand.</summary>
    public static readonly ErrorCode TechnicalHold = new(409, "WFG-5504", "approval.technicalHold");

    /// <summary>Die Strecke erlaubt keine Notfreigabe.</summary>
    public static readonly ErrorCode EmergencyNotAllowed = new(409, "WFG-5505", "approval.emergencyNotAllowed");

    /// <summary>Die Sendung ist nicht zum Abholen frei. Wert: <c>reason</c>.</summary>
    public static readonly ErrorCode NotReleased = new(409, "WFG-5506", "approval.notReleased");

    /// <summary>Es gibt neue Signaturen; die Sendung wird gerade noch einmal geprüft.</summary>
    public static readonly ErrorCode Reinspecting = new(409, "WFG-5507", "approval.reinspecting");

    /// <summary>Die Bereitstellung ist abgelaufen.</summary>
    public static readonly ErrorCode Expired = new(410, "WFG-5508", "approval.expired");

    /// <summary>Diese Notfreigabe hat schon jemand zur Kenntnis genommen.</summary>
    public static readonly ErrorCode AlreadyAcknowledged = new(409, "WFG-5509", "approval.alreadyAcknowledged");

    /// <summary>Wer die Notfreigabe erteilt hat, nimmt sie nicht selbst zur Kenntnis.</summary>
    public static readonly ErrorCode OwnEmergency = new(403, "WFG-5510", "approval.ownEmergency");
}
