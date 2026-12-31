// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Reports;

/// <summary>Strecke, nach der sich ein Nachweis einschränken lässt.</summary>
public sealed record EvidenceRoute(string Id, string Name, Side From, Side To);

/// <summary>Umsetzung von <see cref="IEvidence"/>. Sie liest nur.</summary>
public sealed class EvidenceService(Db db, IShipments shipments, IRoutes routes, IInspections inspections, IApprovals approvals) : IEvidence
{
    /// <summary>Längster Zeitraum: ein Jahr mit Schalttag.</summary>
    public const int MaxDays = 366;

    private const int Batch = 50;

    private const string InPeriod = "s.submitted_at >= @From AND s.submitted_at < @Until AND (@RouteId = '' OR s.route_id = @RouteId)";

    /// <inheritdoc/>
    public Task<ShipmentEvidence> ShipmentAsync(IAccess access, string shipmentId, CancellationToken ct = default) =>
        db.SnapshotAsync(async r => await OfAsync(r, await shipments.RequireAsync(r, access, shipmentId)), ct);

    /// <inheritdoc/>
    public async Task<EvidenceSummary> SummaryAsync(IAccess access, EvidencePeriod period, CancellationToken ct = default)
    {
        Check(access, period);
        var args = Args(period);
        return await db.SnapshotAsync(async r =>
        {
            var states = (await r.QueryAsync<StateRow>($"SELECT s.state, COUNT(*) AS count FROM shipments s WHERE {InPeriod} GROUP BY s.state", args)).ToDictionary(s => EnumText.Parse<ShipmentState>(s.State), s => s.Count);
            var files = await r.FirstAsync<FilesRow>($"SELECT COUNT(*) AS count, CAST(COALESCE(SUM(f.size), 0) AS BIGINT) AS bytes FROM shipment_files f JOIN shipments s ON s.id = f.shipment_id WHERE {InPeriod}", args) ?? new FilesRow();
            Task<int> CountAsync(string condition) => r.ScalarAsync<int>($"SELECT COUNT(*) FROM shipments s WHERE {InPeriod} AND EXISTS ({condition})", args);
            return new EvidenceSummary
            {
                Shipments = states.Values.Sum(), Files = files.Count, Bytes = files.Bytes, States = states,
                Threats = await CountAsync("SELECT 1 FROM inspections i JOIN inspection_scans c ON c.inspection_id = i.id WHERE i.shipment_id = s.id AND c.outcome = 'infected'"),
                Exceptions = await CountAsync("SELECT 1 FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind = 'exception'"),
                Emergencies = await CountAsync("SELECT 1 FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind = 'emergency'"),
                Unacknowledged = await CountAsync("""
                    SELECT 1 FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind = 'emergency' AND NOT EXISTS (
                        SELECT 1 FROM approval_decisions a WHERE a.shipment_id = s.id AND a.kind = 'acknowledged' AND a.decided_at >= d.decided_at)
                    """),
            };
        }, ct);
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<ShipmentEvidence> PeriodAsync(IAccess access, EvidencePeriod period, CancellationToken ct = default)
    {
        Check(access, period); // hier und nicht erst beim ersten Eintrag: Bis dahin wäre die Antwort schon begonnen
        return ReadAsync(period, null, ct);
    }

    /// <summary>Ein Stück des Zeitraums für die Anzeige, älteste zuerst. <paramref name="after"/> ist die Kennung der letzten Sendung des vorigen Stücks.</summary>
    public async Task<Page<ShipmentEvidence>> PageAsync(IAccess access, EvidencePeriod period, string? after, int limit, CancellationToken ct = default)
    {
        Check(access, period);
        var items = new List<ShipmentEvidence>();
        await foreach (var item in ReadAsync(period, after, ct))
        {
            if (items.Count == limit) return new Page<ShipmentEvidence>(items, items[^1].Shipment.Id, null);
            items.Add(item);
        }
        return new Page<ShipmentEvidence>(items, null, null);
    }

    /// <summary>Strecken, auf denen es Sendungen geben kann, auch stillgelegte: Der Nachweis reicht in die Vergangenheit.</summary>
    public async Task<IReadOnlyList<EvidenceRoute>> RoutesAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.ReportsView);
        var rows = await db.ReadAsync(r => r.QueryAsync<RouteRow>("SELECT id, name, from_side, to_side FROM routes WHERE state <> 'draft' ORDER BY name_key, id"), ct);
        return [.. rows.Select(r => new EvidenceRoute(r.Id, r.Name, EnumText.Parse<Side>(r.FromSide), EnumText.Parse<Side>(r.ToSide)))];
    }

    private async IAsyncEnumerable<ShipmentEvidence> ReadAsync(EvidencePeriod period, string? after, [EnumeratorCancellation] CancellationToken ct)
    {
        var args = Args(period);
        var last = after is null ? new Position { At = period.From.AddMilliseconds(-1), Id = "" }
            : await db.ReadAsync(r => r.FirstAsync<Position>("SELECT submitted_at AS at, id FROM shipments WHERE id = @after AND submitted_at IS NOT NULL", new { after }), ct) ?? throw CommonErrors.BadRequest.With(("name", "cursor"));
        while (true)
        {
            // Je Stück eine Sitzung: Ein Nachweis über ein Jahr hält so nicht die ganze Zeit eine Verbindung fest.
            var batch = await db.SnapshotAsync(async r =>
            {
                var found = await r.QueryAsync<Position>($"SELECT s.submitted_at AS at, s.id FROM shipments s WHERE {InPeriod} AND (s.submitted_at > @At OR (s.submitted_at = @At AND s.id > @Id)) ORDER BY s.submitted_at, s.id LIMIT {Batch}",
                    new { args.From, args.Until, args.RouteId, last.At, last.Id });
                var items = new List<ShipmentEvidence>();
                foreach (var one in found)
                {
                    if (await shipments.GetAsync(r, one.Id) is { } shipment) items.Add(await OfAsync(r, shipment));
                }
                return (Found: found, Items: items);
            }, ct);
            foreach (var item in batch.Items) yield return item;
            if (batch.Found.Count < Batch) yield break;
            last = batch.Found[^1];
        }
    }

    private async Task<ShipmentEvidence> OfAsync(DbSession session, ShipmentInfo shipment)
    {
        var route = await routes.GetAsync(session, shipment.RouteId) ?? throw CommonErrors.NotFound.Error();
        var pickups = await session.QueryAsync<PickupRow>(
            """
            SELECT p.id, p.started_at, p.actor, p.address, p.form, COUNT(f.file_id) AS files, CAST(COALESCE(SUM(f.complete), 0) AS BIGINT) AS complete, CAST(COALESCE(SUM(f.confirmed), 0) AS BIGINT) AS confirmed
            FROM pickups p LEFT JOIN pickup_files f ON f.pickup_id = p.id WHERE p.shipment_id = @Id GROUP BY p.id, p.started_at, p.actor, p.address, p.form ORDER BY p.started_at, p.id
            """, new { shipment.Id });
        var files = await shipments.FilesAsync(session, shipment.Id);
        return new ShipmentEvidence
        {
            Shipment = shipment, RouteName = route.Name, From = route.From, To = route.To, Files = files, Inspections = await inspections.RunsAsync(session, shipment.Id),
            Decisions = await approvals.DecisionsAsync(session, shipment.Id), Excepted = files.All(f => f.Verdict != Verdict.Unchecked) || await approvals.IsExceptedAsync(session, shipment.Id), Events = await shipments.EventsAsync(session, shipment.Id),
            Pickups = [.. pickups.Select(p => new EvidencePickup(p.StartedAt, PrincipalRef.FromColumn(p.Actor)!, p.Address, EnumText.Parse<PickupForm>(p.Form), p.Files, p.Complete, p.Confirmed))],
        };
    }

    private static void Check(IAccess access, EvidencePeriod period)
    {
        access.Require(Permissions.ReportsView);
        if (period.Until <= period.From || period.Until - period.From > TimeSpan.FromDays(MaxDays)) throw ReportsErrors.PeriodInvalid.With(("max", MaxDays));
    }

    private static PeriodArgs Args(EvidencePeriod period) => new(period.From, period.Until, period.RouteId ?? "");

    private sealed record PeriodArgs(DateTimeOffset From, DateTimeOffset Until, string RouteId);

    private sealed class Position
    {
        public DateTimeOffset At { get; set; }
        public string Id { get; set; } = "";
    }

    private sealed class StateRow
    {
        public string State { get; set; } = "";
        public int Count { get; set; }
    }

    private sealed class FilesRow
    {
        public int Count { get; set; }
        public long Bytes { get; set; }
    }

    private sealed class RouteRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string FromSide { get; set; } = "";
        public string ToSide { get; set; } = "";
    }

    private sealed class PickupRow
    {
        public DateTimeOffset StartedAt { get; set; }
        public string Actor { get; set; } = "";
        public string? Address { get; set; }
        public string Form { get; set; } = "";
        public int Files { get; set; }
        public int Complete { get; set; }
        public int Confirmed { get; set; }
    }
}
