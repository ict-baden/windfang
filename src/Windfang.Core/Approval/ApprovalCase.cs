// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Approval;

/// <summary>
/// Dienste der anderen Module, erst beim Gebrauch geholt: Prüfung und Sendungen rufen ihrerseits die Freigabe, im Konstruktor wäre das ein Kreis.
/// </summary>
internal sealed class ApprovalPeers(IServiceProvider services)
{
    public IShipments Shipments => services.GetRequiredService<IShipments>();

    public IShipmentFlow Flow => services.GetRequiredService<IShipmentFlow>();

    public IRoutes Routes => services.GetRequiredService<IRoutes>();

    public IInspections Inspections => services.GetRequiredService<IInspections>();
}

/// <summary>Alles, worauf eine Entscheidung und die Freigabestelle schauen, aus einer Sitzung gelesen.</summary>
internal sealed record ApprovalCase(ShipmentInfo Shipment, RouteInfo Route, IReadOnlyList<ShipmentFileInfo> Files, IReadOnlyList<InspectionInfo> Runs, IReadOnlyList<DecisionInfo> Decisions)
{
    /// <summary>Lädt eine Sendung ohne Prüfung von Rechten; <c>null</c>, wenn es sie oder ihre Strecke nicht gibt.</summary>
    public static async Task<ApprovalCase?> LoadAsync(DbSession session, ApprovalPeers peers, string shipmentId)
    {
        if (await peers.Shipments.GetAsync(session, shipmentId) is not { } shipment || await peers.Routes.GetAsync(session, shipment.RouteId) is not { } route) return null;
        return new ApprovalCase(shipment, route, await peers.Shipments.FilesAsync(session, shipmentId), await peers.Inspections.RunsAsync(session, shipmentId), await DecisionStore.OfAsync(session, shipmentId));
    }

    /// <summary>Der Inhalt ist vollständig und noch der, für den Prüfung und Freigabe gelten: Die Prüfsumme wird nachgerechnet, nicht geglaubt.</summary>
    public bool IsIntact => Shipment.ManifestSha256 is { } manifest && Files.Count > 0 && Files.All(f => f.Sha256 is not null) && ShipmentManifest.Sha256(Shipment, Files) == manifest;

    /// <summary>Jede Datei hat ein Urteil, keine ist gesperrt, und was sich nicht prüfen ließ, hat jemand ausdrücklich weitergegeben.</summary>
    public bool IsJudged => Files.Count > 0 && Files.All(f => f.Verdict switch
    {
        Verdict.Allowed or Verdict.Notice => true,
        Verdict.Unchecked => IsExcepted(f.Id),
        _ => false,
    });

    /// <summary>Alle Dateien ohne jede Auffälligkeit, nach dem Eintrag an der Datei und nach ihrem letzten Lauf.</summary>
    public bool IsUnremarkable => Files.Count > 0 && Files.All(f => f.Verdict == Verdict.Allowed && LastRun(f.Id) is { State: InspectionState.Done, Verdict: Verdict.Allowed });

    /// <summary>
    /// Für genau diesen Inhalt hat jemand diese Datei weitergegeben. Die Ausnahme gehört zu dem Lauf, dessen Befund dabei galt. Ein späterer Lauf, der nichts Neues über die Datei sagt, ändert
    /// daran nichts, sonst hielte jede neue Signatur wieder an, worüber längst entschieden ist; alles andere braucht eine neue Entscheidung.
    /// </summary>
    public bool IsExcepted(string fileId) => JudgedRun(fileId) is { } now && Decisions.Any(d => d.Kind == DecisionKind.Exception && d.ManifestSha256 == Shipment.ManifestSha256 && IsByAnother(d)
        && d.Covers.Any(c => c.FileId == fileId && Runs.FirstOrDefault(r => r.Id == c.RunId && r.FileId == fileId) is { } then && (then.Id == now.Id || SaysNothingNew(then, now))));

    /// <summary>Letzter Lauf der Prüfung an einer Datei.</summary>
    public InspectionInfo? LastRun(string fileId) => Runs.Where(r => r.FileId == fileId).MaxBy(r => r.Run);

    /// <summary>Der Lauf, aus dem das Urteil an der Datei stammt: der letzte mit einem Ergebnis. Offene und technisch gescheiterte ändern es nicht.</summary>
    public InspectionInfo? JudgedRun(string fileId) => Runs.Where(r => r.FileId == fileId && r.State == InspectionState.Done).MaxBy(r => r.Run);

    /// <summary>Derselbe Befund der Prüfung, und kein Scanner beanstandet etwas, das er nicht schon damals beanstandet hat. Wann und mit welchem Stand der Signaturen, ist gleich.</summary>
    private static bool SaysNothingNew(InspectionInfo then, InspectionInfo now) => Finding(then) == Finding(now) && !Objections(now).Except(Objections(then)).Any();

    private static string Finding(InspectionInfo run) => WindfangJson.Write(new { run.Verdict, run.Report?.TypeId, run.Report?.Complete, run.Report?.Findings });

    /// <summary>
    /// Was Scanner an der Datei beanstanden. Fällt einer nur gerade aus, sagt das nichts über sie: Bei einem vorgeschriebenen hätte der Lauf kein Ergebnis, und auf einen anderen kommt es für das
    /// Urteil nicht an. Dass er ausfällt oder zurückkommt, hält deshalb nichts an.
    /// </summary>
    private static IEnumerable<(string Scanner, ScanOutcome Outcome, string? Threat, string? Reason)> Objections(InspectionInfo run) =>
        run.Scans.Where(s => s.Outcome != ScanOutcome.Clean && !(s.Outcome == ScanOutcome.Unchecked && ScannerTexts.IsTransient(s.Reason))).Select(s => (s.ScannerId, s.Outcome, s.Threat, s.Reason));

    /// <summary>
    /// Die Freigabe, die gerade gilt: die letzte Entscheidung über genau diesen Inhalt. Vom Server selbst zählt sie nur, solange alles unauffällig ist; von einem Menschen nur, wenn er nicht
    /// der Absender ist oder die Strecke es damals erlaubte.
    /// </summary>
    public DecisionInfo? ValidApproval =>
        Decisions.LastOrDefault(d => d.Kind is DecisionKind.Approved or DecisionKind.Declined or DecisionKind.Emergency) is { Kind: DecisionKind.Approved or DecisionKind.Emergency } last && last.ManifestSha256 == Shipment.ManifestSha256
        && (last.Person.Kind == ActorKind.System ? last.Kind == DecisionKind.Approved && Files.All(f => f.Verdict == Verdict.Allowed) : IsByAnother(last)) ? last : null;

    /// <summary>Der Inhalt darf hinaus: unverändert, jede Datei beurteilt und freigegeben. Neue und laufende Abrufe hängen an derselben Regel; Zustand, Frist und Signaturen prüft der Aufrufer.</summary>
    public bool IsReleased => IsIntact && IsJudged && ValidApproval is not null;

    /// <summary>Letzte Notfreigabe.</summary>
    public DecisionInfo? LastEmergency => Decisions.LastOrDefault(d => d.Kind == DecisionKind.Emergency);

    /// <summary>Die letzte Notfreigabe hat schon jemand zur Kenntnis genommen.</summary>
    public bool IsAcknowledged => Decisions.SkipWhile(d => !ReferenceEquals(d, LastEmergency)).Any(d => d.Kind == DecisionKind.Acknowledged);

    private bool IsByAnother(DecisionInfo decision) => decision.Person is { Kind: ActorKind.User, Id: { } person } && (decision.Own || (person != Shipment.Sender.Id && decision.OnBehalfOf?.Id != Shipment.Sender.Id));
}

/// <summary>
/// Die Regeln aller Entscheidungen, ohne Datenbank: Oberfläche (<see cref="IApprovals.OptionsAsync"/>) und Vorgang fragen dieselbe Stelle. <c>null</c> heißt erlaubt, sonst der Fehler, den der
/// Handelnde bekommt. Dass es die Sendung für ihn gibt, prüft vorher <see cref="IShipments.RequireAsync"/>.
/// </summary>
internal static class DecisionRules
{
    /// <summary>Freigeben.</summary>
    public static ApiException? Approve(ApprovalCase c, IAccess access) =>
        Right(c, access, RouteRight.Approve) ?? State(c, ShipmentState.AwaitingApproval) ?? Content(c) ?? FourEyes(c, access, forOthers: true);

    /// <summary>Ablehnen: Wartendes, wer freigibt; Angehaltenes auch, wer prüft. Das hält nur auf, deshalb darf es auch der Absender.</summary>
    public static ApiException? Decline(ApprovalCase c, IAccess access) =>
        (c.Shipment.State == ShipmentState.Held && Right(c, access, RouteRight.Inspect) is null ? null : Right(c, access, RouteRight.Approve)) ?? State(c, ShipmentState.AwaitingApproval, ShipmentState.Held);

    /// <summary>Eine inhaltlich angehaltene Sendung weitergeben. Technisch Angehaltenes übergeht niemand; im Zweifel gilt es als technisch.</summary>
    public static ApiException? Exception(ApprovalCase c, IAccess access) =>
        Right(c, access, RouteRight.Inspect) ?? State(c, ShipmentState.Held)
        ?? (c.Shipment.StateReason?.Hold != HoldKind.Content || c.Files.Any(f => f.Verdict is null || c.LastRun(f.Id) is not { State: InspectionState.Done }) ? ApprovalErrors.TechnicalHold.Error() : null)
        ?? (c.Route.AllowUnchecked ? null : ApprovalErrors.ExceptionNotAllowed.Error())
        ?? (c.IsIntact && c.Files.All(f => f.Verdict != Verdict.Blocked) ? null : ApprovalErrors.Outdated.Error())
        ?? FourEyes(c, access, forOthers: false);

    /// <summary>Notfreigabe: ersetzt nur die Freigabe. Zustand und Urteile müssen dieselben sein wie bei einer gewöhnlichen.</summary>
    public static ApiException? Emergency(ApprovalCase c, IAccess access) =>
        Right(c, access, RouteRight.Emergency) ?? (c.Route.EmergencyAllowed ? null : ApprovalErrors.EmergencyNotAllowed.Error()) ?? State(c, ShipmentState.AwaitingApproval) ?? Content(c) ?? FourEyes(c, access, forOthers: false);

    /// <summary>Notfreigabe zur Kenntnis nehmen: ein Freigeber, der sie weder erteilt noch die Sendung abgegeben hat, auch nicht als Vertretung.</summary>
    public static ApiException? Acknowledge(ApprovalCase c, IAccess access)
    {
        if (Right(c, access, RouteRight.Approve) is { } missing) return missing;
        if (c.LastEmergency is not { } emergency) return State(c);
        if (c.IsAcknowledged) return ApprovalErrors.AlreadyAcknowledged.Error();
        return ActsOnlyFor(c, access, emergency.Person.Id, forOthers: true) ? ApprovalErrors.OwnEmergency.Error() : FourEyes(c, access, forOthers: true);
    }

    /// <summary>Erneut prüfen lassen; die Prüfung selbst stößt das Modul <c>inspection</c> an.</summary>
    public static ApiException? Recheck(ApprovalCase c, IAccess access) =>
        Right(c, access, RouteRight.Inspect) ?? State(c, ShipmentState.Held, ShipmentState.AwaitingApproval, ShipmentState.Rejected);

    /// <summary>Er entscheidet über eine eigene Sendung, selbst oder als Vertretung des Absenders.</summary>
    public static bool IsOwn(ApprovalCase c, IAccess access, bool forOthers) => ActsOnlyFor(c, access, c.Shipment.Sender.Id, forOthers);

    /// <summary>In wessen Vertretung; bevorzugt jemand anders als der Absender.</summary>
    public static PrincipalRef? OnBehalfOf(ApprovalCase c, IAccess access)
    {
        var represented = access.DeputyFor(c.Route.Id);
        return represented.FirstOrDefault(p => p.Id != c.Shipment.Sender.Id) ?? represented.FirstOrDefault();
    }

    private static ApiException? FourEyes(ApprovalCase c, IAccess access, bool forOthers) => !c.Route.OwnAllowed && IsOwn(c, access, forOthers) ? ApprovalErrors.OwnShipment.Error() : null;

    /// <summary>Der Handelnde ist diese Person oder hat sein Recht nur durch ihre Vertretung.</summary>
    private static bool ActsOnlyFor(ApprovalCase c, IAccess access, string? personId, bool forOthers) =>
        personId is not null && (access.Actor.Id == personId || (forOthers && access.DeputyFor(c.Route.Id) is { Count: > 0 } represented && represented.All(p => p.Id == personId)));

    /// <summary>Nur angemeldete Menschen entscheiden, nur auf Büro- oder Anlagenseite. API-Zugänge und der Server selbst nie.</summary>
    private static ApiException? Right(ApprovalCase c, IAccess access, RouteRight right) =>
        access is { Actor: { Kind: ActorKind.User, UserId: not null }, Side: Side.Office or Side.Plant } && access.HasOnRoute(c.Route.Id, right) ? null : CommonErrors.Forbidden.With(("permission", "route." + EnumText.Of(right)));

    private static ApiException? State(ApprovalCase c, params ReadOnlySpan<ShipmentState> allowed) => allowed.Contains(c.Shipment.State) ? null : ShipmentsErrors.State.With(("state", EnumText.Of(c.Shipment.State)));

    private static ApiException? Content(ApprovalCase c) => c.IsIntact && c.IsJudged ? null : ApprovalErrors.Outdated.Error();
}
