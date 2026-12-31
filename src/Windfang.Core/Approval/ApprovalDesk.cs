// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Data;
using Windfang.Core.Reports;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Approval;

/// <summary>Was mit einer Sendung auf der Seite „Freigeben“ zu tun ist.</summary>
public enum DeskTask
{
    /// <summary>Freigeben oder ablehnen.</summary>
    Approve,

    /// <summary>Über eine inhaltlich angehaltene Sendung entscheiden.</summary>
    Inspect,

    /// <summary>Eine Notfreigabe zur Kenntnis nehmen.</summary>
    Acknowledge,

    /// <summary>Nichts zu tun: Jemand anders ist gefragt, oder der Server versucht es von selbst wieder.</summary>
    Watch,
}

/// <summary>Wartendes auf der Seite „Freigeben“.</summary>
public sealed record DeskItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Nummer.</summary>
    public required string Number { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

    /// <summary>Strecke.</summary>
    public required NamedRef Route { get; init; }

    /// <summary>Von.</summary>
    public required Side From { get; init; }

    /// <summary>Wer abgegeben hat.</summary>
    public required PrincipalRef Sender { get; init; }

    /// <summary>Zustand.</summary>
    public required ShipmentState State { get; init; }

    /// <summary>Art des Haltens.</summary>
    public HoldKind? Hold { get; init; }

    /// <summary>Seit wann sie so wartet.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Zahl der Dateien.</summary>
    public required int Files { get; init; }

    /// <summary>Größe.</summary>
    public required long Bytes { get; init; }

    /// <summary>Schlechtestes Urteil.</summary>
    public Verdict? Verdict { get; init; }

    /// <summary>Was der Handelnde hier tun kann.</summary>
    public required DeskTask Task { get; init; }
}

/// <summary>Alles für eine Entscheidung.</summary>
/// <param name="Evidence">Sendung, Dateien, Prüfungen, Entscheidungen.</param>
/// <param name="Route">Strecke mit ihren Regeln.</param>
/// <param name="Options">Was der Handelnde tun darf.</param>
/// <param name="Current">Die Prüfung ist auf dem Stand der heutigen Signaturen.</param>
/// <param name="DeputyFor">Wen der Handelnde hier vertritt.</param>
/// <param name="ReleasesToo">Mit einer Ausnahme ist zugleich freigegeben, weil er auch das Recht dazu hat.</param>
public sealed record DeskCase(ShipmentEvidence Evidence, RouteInfo Route, DecisionOptions Options, bool Current, IReadOnlyList<PrincipalRef> DeputyFor, bool ReleasesToo);

/// <summary>Die Seite „Freigeben“: Wartendes und alles für die Entscheidung.</summary>
public sealed class ApprovalDesk
{
    /// <summary>Mehr zeigt die Liste nicht; wer so viel vor sich hat, braucht das Älteste zuerst.</summary>
    public const int MaxItems = 200;

    private readonly Db _db;
    private readonly ApprovalPeers _peers;
    private readonly IEvidence _evidence;

    internal ApprovalDesk(Db db, ApprovalPeers peers, IEvidence evidence) => (_db, _peers, _evidence) = (db, peers, evidence);

    /// <summary>Wartendes an allen Strecken, an denen der Handelnde auf dieser Seite entscheidet, zuerst was er tun kann, darin das Älteste.</summary>
    public async Task<IReadOnlyList<DeskItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        var routes = RouteRights.Deciding.SelectMany(access.RoutesWith).Distinct(StringComparer.Ordinal).ToList();
        if (routes.Count == 0) return [];
        return await _db.ReadAsync(async r =>
        {
            var ids = await r.QueryAsync<string>(
                """
                SELECT s.id FROM shipments s WHERE s.route_id {IN routes} AND (s.state IN ('awaitingApproval', 'held') OR EXISTS (
                    SELECT 1 FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind = 'emergency' AND NOT EXISTS (
                        SELECT 1 FROM approval_decisions a WHERE a.shipment_id = s.id AND a.kind = 'acknowledged' AND a.decided_at >= d.decided_at)))
                ORDER BY s.state_since, s.id LIMIT @limit
                """, new { routes = JsonList.Of(routes), limit = MaxItems });
            var items = new List<DeskItem>();
            foreach (var id in ids)
            {
                if (await ApprovalCase.LoadAsync(r, _peers, id) is { } c) items.Add(Item(c, access));
            }
            return (IReadOnlyList<DeskItem>)[.. items.OrderBy(i => i.Task == DeskTask.Watch).ThenBy(i => i.Since)];
        }, ct);
    }

    /// <summary>Eine Sendung mit allem, was zur Entscheidung gehört; 404, wenn der Handelnde an ihrer Strecke nichts entscheidet.</summary>
    public async Task<DeskCase> GetAsync(IAccess access, string shipmentId, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        var evidence = await _evidence.ShipmentAsync(access, shipmentId, ct);
        if (!RouteRights.Deciding.Any(right => access.HasOnRoute(evidence.Shipment.RouteId, right))) throw CommonErrors.NotFound.Error();
        return await _db.ReadAsync(async r =>
        {
            var c = await ApprovalCase.LoadAsync(r, _peers, shipmentId) ?? throw CommonErrors.NotFound.Error();
            var options = ApprovalService.Options(c, access);
            return new DeskCase(evidence, c.Route, options, await _peers.Inspections.IsCurrentAsync(r, shipmentId), access.DeputyFor(c.Route.Id), options.Exception && access.HasOnRoute(c.Route.Id, RouteRight.Approve));
        }, ct);
    }

    private static DeskItem Item(ApprovalCase c, IAccess access)
    {
        var options = ApprovalService.Options(c, access);
        return new DeskItem
        {
            Id = c.Shipment.Id, Number = c.Shipment.Number, Subject = c.Shipment.Subject, Route = new NamedRef(c.Route.Id, c.Route.Name), From = c.Route.From, Sender = c.Shipment.Sender, State = c.Shipment.State,
            Hold = c.Shipment.State == ShipmentState.Held ? c.Shipment.StateReason?.Hold ?? HoldKind.Technical : null, Since = c.Shipment.StateSince, Files = c.Files.Count, Bytes = c.Files.Sum(f => f.Size),
            Verdict = c.Files.Any(f => f.Verdict is null) ? null : c.Files.Max(f => f.Verdict),
            Task = options switch { { Approve: true } or { Emergency: true } => DeskTask.Approve, { Exception: true } => DeskTask.Inspect, { Acknowledge: true } => DeskTask.Acknowledge, _ => DeskTask.Watch },
        };
    }
}
