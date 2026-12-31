// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Approval;

/// <summary>Eingaben zu einer Entscheidung.</summary>
/// <param name="Version">Fassung der Sendung, die der Handelnde vor sich hatte. Jede neue Prüfung erhöht sie: Niemand entscheidet über einen Befund, den er nicht gesehen hat.</param>
/// <param name="Reason">Begründung; Pflicht beim Ablehnen, bei der Ausnahme und bei der Notfreigabe.</param>
public sealed record DecisionInput(int Version, string? Reason = null);

/// <summary>Freigeben, Ablehnen, Ausnahme, Notfreigabe, Kenntnisnahme. Wer was darf, entscheidet allein <see cref="DecisionRules"/>.</summary>
internal sealed class ApprovalService(Db db, ApprovalPeers peers, IReauthentication reauthentication, ShipmentNotifier notifier, IAuditLog audit, IEventLog log, IEventHub events, IStamps stamps, Clock clock) : IApprovals
{
    private const int MaxReason = 1000;

    /// <inheritdoc/>
    public Task<IReadOnlyList<DecisionInfo>> DecisionsAsync(DbSession session, string shipmentId) => DecisionStore.OfAsync(session, shipmentId);

    /// <inheritdoc/>
    public async Task<DecisionOptions> OptionsAsync(DbSession session, IAccess access, string shipmentId)
    {
        var c = await RequireAsync(session, access, shipmentId);
        return Options(c, access);
    }

    /// <summary>Was der Handelnde mit einer schon geladenen Sendung darf.</summary>
    public static DecisionOptions Options(ApprovalCase c, IAccess access)
    {
        var approve = DecisionRules.Approve(c, access);
        // Den Grund nur nennen, wenn die Sendung wartet und das Recht da ist: Allen anderen sagt schon ihr Zustand, warum es hier keinen Knopf gibt.
        var decides = c.Shipment.State is ShipmentState.AwaitingApproval && access.HasOnRoute(c.Route.Id, RouteRight.Approve) ? approve
            : c.Shipment.State is ShipmentState.Held && access.HasOnRoute(c.Route.Id, RouteRight.Inspect) ? DecisionRules.Exception(c, access)
            : c is { LastEmergency: not null, IsAcknowledged: false } && access.HasOnRoute(c.Route.Id, RouteRight.Approve) ? DecisionRules.Acknowledge(c, access) : null;
        return new DecisionOptions(approve is null, DecisionRules.Decline(c, access) is null, DecisionRules.Exception(c, access) is null, DecisionRules.Recheck(c, access) is null, DecisionRules.Emergency(c, access) is null,
            DecisionRules.Acknowledge(c, access) is null, decides?.Key);
    }

    /// <inheritdoc/>
    public async Task InspectedAsync(DbTx tx, string shipmentId)
    {
        var c = await ApprovalCase.LoadAsync(tx, peers, shipmentId) ?? throw CommonErrors.NotFound.Error();
        if (c.Shipment.State == ShipmentState.Available)
        {
            // Die Freigabe eines Menschen trägt weiter. Die des Servers galt nur, solange nichts auffiel; ohne diesen Schritt läge die Sendung bereit, und niemand bekäme sie.
            if (c.ValidApproval is not null || !c.IsJudged) return;
            var again = await peers.Flow.MoveAsync(tx, shipmentId, ShipmentState.Available, ShipmentState.AwaitingApproval, Actor.System(), new ShipmentReason(ApprovalStates.Noticed));
            await notifier.WaitingAsync(tx, again, c.Route);
            return;
        }
        if (c.Shipment.State != ShipmentState.AwaitingApproval) throw ShipmentsErrors.State.With(("state", EnumText.Of(c.Shipment.State)));
        if (c.Route.Approval != Routes.RouteApproval.WhenNotice || !c.IsIntact || !c.IsUnremarkable)
        {
            await notifier.WaitingAsync(tx, c.Shipment, c.Route);
            return;
        }
        var server = Actor.System();
        await AddAsync(tx, c, server, DecisionKind.Approved, Side.Management, null, null, own: false);
        await AuditAsync(tx, c, server, "approval.automatic", new { route = c.Route.Name });
        await peers.Flow.MoveAsync(tx, shipmentId, ShipmentState.AwaitingApproval, ShipmentState.Available, server, new ShipmentReason(ApprovalStates.Automatic));
    }

    /// <inheritdoc/>
    public async Task<bool> IsExceptedAsync(DbSession session, string shipmentId) =>
        await ApprovalCase.LoadAsync(session, peers, shipmentId) is { } c && c.Files.All(f => f.Verdict != IctBaden.Inspection.Verdict.Unchecked || c.IsExcepted(f.Id));

    /// <summary>Gibt eine wartende Sendung frei.</summary>
    public async Task<ShipmentInfo> ApproveAsync(IAccess access, string shipmentId, DecisionInput input, CancellationToken ct = default)
    {
        var reason = Reason(input, required: false);
        return await db.WriteAsync(async tx => await ReleaseAsync(tx, await CheckAsync(tx, access, shipmentId, input, DecisionRules.Approve), access, DecisionKind.Approved, reason), ct);
    }

    /// <summary>Lehnt eine wartende oder angehaltene Sendung ab.</summary>
    public async Task<ShipmentInfo> DeclineAsync(IAccess access, string shipmentId, DecisionInput input, CancellationToken ct = default)
    {
        var reason = Reason(input, required: true);
        return await db.WriteAsync(async tx =>
        {
            var c = await CheckAsync(tx, access, shipmentId, input, DecisionRules.Decline);
            var represented = DecisionRules.OnBehalfOf(c, access);
            await AddAsync(tx, c, access.Actor, DecisionKind.Declined, access.Side!.Value, represented, reason, own: false);
            await AuditAsync(tx, c, access.Actor, "approval.declined", new { reason, onBehalfOf = represented?.Name });
            return await peers.Flow.MoveAsync(tx, shipmentId, c.Shipment.State, ShipmentState.Declined, access.Actor, StateReason("approval.state.declined", access, represented, reason));
        }, ct);
    }

    /// <summary>
    /// Gibt eine inhaltlich angehaltene Sendung weiter. Wer dabei auch freigeben darf, hat damit freigegeben; sonst wartet sie danach auf die Freigabe durch jemand anderen.
    /// </summary>
    public async Task<ShipmentInfo> ExceptAsync(IAccess access, string shipmentId, DecisionInput input, CancellationToken ct = default)
    {
        var reason = Reason(input, required: true);
        return await db.WriteAsync(async tx =>
        {
            var c = await CheckAsync(tx, access, shipmentId, input, DecisionRules.Exception);
            await AddAsync(tx, c, access.Actor, DecisionKind.Exception, access.Side!.Value, null, reason, DecisionRules.IsOwn(c, access, forOthers: false));
            await AuditAsync(tx, c, access.Actor, "approval.exception", new { reason });
            await peers.Flow.NoteAsync(tx, shipmentId, access.Actor, "exception", new Dictionary<string, object?> { ["comment"] = reason });
            await peers.Flow.MoveAsync(tx, shipmentId, ShipmentState.Held, ShipmentState.AwaitingApproval, access.Actor, StateReason("approval.state.exception", access, null, reason));
            var waiting = await UnchangedAsync(tx, c);
            if (DecisionRules.Approve(waiting, access) is null) return await ReleaseAsync(tx, waiting, access, DecisionKind.Approved, reason);
            await notifier.WaitingAsync(tx, waiting.Shipment, waiting.Route);
            return waiting.Shipment;
        }, ct);
    }

    /// <summary>Notfreigabe: Der Handelnde weist sich vorher noch einmal aus. Alle Freigeber erfahren es sofort, und einer muss sie nachträglich zur Kenntnis nehmen.</summary>
    public async Task<ShipmentInfo> EmergencyAsync(IAccess access, string shipmentId, DecisionInput input, ReauthenticationProof proof, CancellationToken ct = default)
    {
        var reason = Reason(input, required: true);
        // Erst alles andere: Eine Bestätigung gilt nur einmal und soll nicht an einem falschen Zustand verloren gehen.
        await db.ReadAsync(r => CheckAsync(r, access, shipmentId, input, DecisionRules.Emergency), ct);
        await reauthentication.ConfirmAsync(access, proof, ct);
        return await db.WriteAsync(async tx => await ReleaseAsync(tx, await CheckAsync(tx, access, shipmentId, input, DecisionRules.Emergency), access, DecisionKind.Emergency, reason), ct);
    }

    /// <summary>Nimmt eine Notfreigabe nachträglich zur Kenntnis; am Zustand der Sendung ändert das nichts.</summary>
    public async Task<ShipmentInfo> AcknowledgeAsync(IAccess access, string shipmentId, DecisionInput input, CancellationToken ct = default)
    {
        var reason = Reason(input, required: false);
        return await db.WriteAsync(async tx =>
        {
            // Die Fassung zählt hier nicht: Während jemand liest, wird die Sendung vielleicht gerade abgeholt.
            await stamps.BumpAsync(tx, "approval.acknowledge"); // zwei zugleich: Der zweite soll sehen, dass es schon geschehen ist
            var c = await RequireAsync(tx, access, shipmentId);
            if (DecisionRules.Acknowledge(c, access) is { } refused) throw refused;
            var represented = DecisionRules.OnBehalfOf(c, access);
            await AddAsync(tx, c, access.Actor, DecisionKind.Acknowledged, access.Side!.Value, represented, reason, own: false);
            await AuditAsync(tx, c, access.Actor, "approval.acknowledged", new { reason, onBehalfOf = represented?.Name });
            await peers.Flow.NoteAsync(tx, shipmentId, access.Actor, "acknowledged", new Dictionary<string, object?> { ["comment"] = reason });
            await log.AppendAsync(tx, Event("approval.acknowledged", EventSeverity.Info, c, access.Actor, reason) with { Resolved = true });
            events.PublishAfter(tx, ShipmentTopics.Shipments, new { id = shipmentId, state = c.Shipment.State }, new EventScope { RouteId = c.Route.Id });
            events.PublishAfter(tx, "notices", new { refresh = true });
            return c.Shipment;
        }, ct);
    }

    /// <summary>Der Schritt nach „bereit“ durch einen Menschen: Entscheidung, Verlauf, Zustand und Nachrichten in einer Transaktion.</summary>
    private async Task<ShipmentInfo> ReleaseAsync(DbTx tx, ApprovalCase c, IAccess access, DecisionKind kind, string? reason)
    {
        var emergency = kind == DecisionKind.Emergency;
        var represented = emergency ? null : DecisionRules.OnBehalfOf(c, access);
        var own = DecisionRules.IsOwn(c, access, forOthers: !emergency);
        await AddAsync(tx, c, access.Actor, kind, access.Side!.Value, represented, reason, own);
        await AuditAsync(tx, c, access.Actor, emergency ? "approval.emergency" : "approval.approved", new { reason, onBehalfOf = represented?.Name, own });
        if (emergency) await peers.Flow.NoteAsync(tx, c.Shipment.Id, access.Actor, "emergency", new Dictionary<string, object?> { ["comment"] = reason });
        var moved = await peers.Flow.MoveAsync(tx, c.Shipment.Id, ShipmentState.AwaitingApproval, ShipmentState.Available, access.Actor, StateReason(emergency ? ApprovalStates.Emergency : "approval.state.approved", access, represented, reason));
        await UnchangedAsync(tx, c);
        if (emergency)
        {
            await log.AppendAsync(tx, Event("approval.emergency", EventSeverity.Warning, c, access.Actor, reason));
            events.PublishAfter(tx, "notices", new { refresh = true });
        }
        return moved;
    }

    private async Task<ApprovalCase> RequireAsync(DbSession session, IAccess access, string shipmentId)
    {
        access.RequireSide(Side.Office, Side.Plant);
        await peers.Shipments.RequireAsync(session, access, shipmentId); // was er nicht sehen darf, gibt es für ihn nicht
        return await ApprovalCase.LoadAsync(session, peers, shipmentId) ?? throw CommonErrors.NotFound.Error();
    }

    private async Task<ApprovalCase> CheckAsync(DbSession session, IAccess access, string shipmentId, DecisionInput input, Func<ApprovalCase, IAccess, ApiException?> rule)
    {
        var c = await RequireAsync(session, access, shipmentId);
        if (rule(c, access) is { } refused) throw refused;
        return c.Shipment.Version == input.Version ? c : throw ApprovalErrors.Outdated.With(("version", c.Shipment.Version));
    }

    /// <summary>
    /// Nach dem Wechsel des Zustands ist die Sendung für andere gesperrt. Hat sich zwischen dem Lesen und diesem Wechsel am Befund etwas geändert, wird nichts daraus: Entschieden ist nur über das Gelesene.
    /// </summary>
    private async Task<ApprovalCase> UnchangedAsync(DbTx tx, ApprovalCase before)
    {
        var now = await ApprovalCase.LoadAsync(tx, peers, before.Shipment.Id) ?? throw CommonErrors.NotFound.Error();
        var same = now.Shipment.ManifestSha256 == before.Shipment.ManifestSha256 && now.IsIntact && now.Files.Select(f => (f.Id, f.Verdict, now.LastRun(f.Id)?.Id)).SequenceEqual(before.Files.Select(f => (f.Id, f.Verdict, before.LastRun(f.Id)?.Id)));
        return same ? now : throw ApprovalErrors.Outdated.Error();
    }

    private Task AddAsync(DbTx tx, ApprovalCase c, Actor person, DecisionKind kind, Side side, PrincipalRef? onBehalfOf, string? reason, bool own) => DecisionStore.AddAsync(tx, c.Shipment.Id, new DecisionInfo
    {
        Id = Ids.New(clock.Now), At = Next(c), Person = person.ToRef(), OnBehalfOf = onBehalfOf, Kind = kind, Reason = reason, ManifestSha256 = c.Shipment.ManifestSha256 ?? throw ApprovalErrors.Outdated.Error(), Side = side, Own = own,
        Covers = kind == DecisionKind.Exception ? [.. c.Files.Where(f => f.Verdict == IctBaden.Inspection.Verdict.Unchecked).Select(f => new CoveredFile(f.Id, c.JudgedRun(f.Id)!.Id))] : [],
    });

    /// <summary>
    /// Zeit einer neuen Entscheidung, nie vor der vorigen: Welche gilt, sagt die Reihenfolge. Ging die Uhr bei der vorigen vor, stünde diese sonst davor und zählte nicht. Die wirkliche Zeit
    /// steht im Systemverlauf.
    /// </summary>
    private DateTimeOffset Next(ApprovalCase c) => c.Decisions is [.., var last] && last.At > clock.Now ? last.At.AddMilliseconds(1) : clock.Now;

    private Task AuditAsync(DbTx tx, ApprovalCase c, Actor actor, string action, object details) =>
        audit.AppendAsync(tx, actor, new AuditEntry("approval", action) { Target = new AuditTarget("shipment", c.Shipment.Id, c.Shipment.Number), Details = details });

    private static OperationalEvent Event(string type, EventSeverity severity, ApprovalCase c, Actor actor, string? reason) => new("approval", type, severity)
    {
        Args = new Dictionary<string, object?> { ["number"] = c.Shipment.Number, ["person"] = actor.DisplayName, ["route"] = c.Route.Name }, Detail = reason, Actor = actor.ToRef(),
        Subject = new EventSubject("shipment", c.Shipment.Id, c.Shipment.Number), ConditionKey = $"approval.emergency:{c.Shipment.Id}",
    };

    private static ShipmentReason StateReason(string key, IAccess access, PrincipalRef? represented, string? comment) => new(represented is null ? key : key + "For")
    {
        Args = represented is null ? new Dictionary<string, object?> { ["person"] = access.Actor.DisplayName } : new Dictionary<string, object?> { ["person"] = access.Actor.DisplayName, ["onBehalfOf"] = represented.Name }, Comment = comment,
    };

    private static string? Reason(DecisionInput input, bool required)
    {
        var validation = new Validation();
        var reason = validation.Text("reason", input.Reason, MaxReason, multiline: true);
        if (required && reason is null) validation.Add("reason", "common.required");
        validation.ThrowIfInvalid();
        return reason;
    }
}
