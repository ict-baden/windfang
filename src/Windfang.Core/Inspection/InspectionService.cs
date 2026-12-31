// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Inspection;

/// <summary>Zeile der Tabelle <c>inspections</c>.</summary>
internal record RunRow
{
    public string Id { get; set; } = "";
    public string ShipmentId { get; set; } = "";
    public string ShipmentFileId { get; set; } = "";
    public int Run { get; set; }
    public string Cause { get; set; } = "";
    public string State { get; set; } = "";
    public string? Verdict { get; set; }
    public string? Report { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Attempts { get; set; }
    public long NextAt { get; set; }

    public InspectionState StateValue => EnumText.Parse<InspectionState>(State);

    public Verdict? VerdictValue => Verdict is null ? null : EnumText.Parse<Verdict>(Verdict);

    /// <summary>Wartet oder läuft.</summary>
    public bool IsOpen => StateValue is InspectionState.Queued or InspectionState.Running;
}

/// <summary>Zeile der Tabelle <c>inspection_scans</c>.</summary>
internal sealed class ScanRow
{
    public string InspectionId { get; set; } = "";
    public string Scanner { get; set; } = "";
    public string ScannerName { get; set; } = "";
    public string Outcome { get; set; } = "";
    public string? Threat { get; set; }
    public string? Reason { get; set; }
    public string? Engine { get; set; }
    public DateTimeOffset? SignaturesAt { get; set; }
    public string? SignatureStamp { get; set; }
}

/// <summary>Prüfungen einreihen und nachschlagen, für andere Module.</summary>
internal sealed class InspectionService(Db db, IRoutes routes, Audit.IAuditLog audit, InspectionSignal signal, Clock clock, IServiceProvider services) : IInspections
{
    // Erst beim Aufruf geholt: Sendungen reihen ihrerseits hier ein
    private IShipments Shipments => services.GetRequiredService<IShipments>();

    /// <summary>Der neueste Lauf je Datei.</summary>
    private const string Latest = "i.run = (SELECT MAX(x.run) FROM inspections x WHERE x.shipment_file_id = i.shipment_file_id)";

    public Task EnqueueAsync(DbTx tx, string shipmentId, InspectionCause cause) => EnqueueAsync(tx, shipmentId, cause, urgent: true);

    /// <summary>Wie <see cref="EnqueueAsync(DbTx, string, InspectionCause)"/>. Was nur im Hintergrund erneuert wird, wartet hinter allem, worauf ein Mensch wartet.</summary>
    internal async Task EnqueueAsync(DbTx tx, string shipmentId, InspectionCause cause, bool urgent)
    {
        await LockAsync(tx, shipmentId);
        var latest = (await LatestAsync(tx, [shipmentId])).ToDictionary(r => r.ShipmentFileId, StringComparer.Ordinal);
        if (cause != InspectionCause.NewSignatures && latest.Values.Any(r => r.StateValue == InspectionState.Running)) throw InspectionErrors.Running.Error();
        foreach (var file in await Shipments.FilesAsync(tx, shipmentId))
        {
            var known = latest.GetValueOrDefault(file.Id);
            if (known?.IsOpen == true)
            {
                // Steht schon an: Der dringendere Anlass gilt
                await tx.ExecuteAsync("UPDATE inspections SET cause = @cause, next_at = @next WHERE id = @Id AND state = 'queued'",
                    new { known.Id, cause = cause == InspectionCause.NewSignatures ? known.Cause : EnumText.Of(cause), next = urgent ? 0 : known.NextAt });
                continue;
            }
            // Beim Wiederholen bleibt stehen, was schon ein Ergebnis hat
            if (cause == InspectionCause.Retry && known is { StateValue: InspectionState.Done, NextAt: 0 }) continue;
            await AddRunAsync(tx, file, known, cause, urgent);
        }
        tx.AfterCommit(signal.Wake);
    }

    private async Task AddRunAsync(DbTx tx, ShipmentFileInfo file, RunRow? known, InspectionCause cause, bool urgent)
    {
        // Was der neue Lauf klärt, braucht der alte nicht mehr zu wiederholen
        if (known is { NextAt: > 0 }) await tx.ExecuteAsync("UPDATE inspections SET next_at = 0 WHERE id = @Id", new { known.Id });
        var now = clock.UnixMs;
        await tx.ExecuteAsync(
            "INSERT INTO inspections (id, shipment_id, shipment_file_id, run, cause, state, created_at, attempts, next_at) VALUES (@id, @ShipmentId, @file, @run, @cause, 'queued', @now, 0, @next)",
            new { id = Ids.New(), file.ShipmentId, file = file.Id, run = (known?.Run ?? 0) + 1, cause = EnumText.Of(cause), now, next = urgent ? 0 : now });
    }

    public async Task RenewAsync(DbTx tx, string shipmentId)
    {
        await LockAsync(tx, shipmentId);
        if (await Shipments.GetAsync(tx, shipmentId) is not { State: ShipmentState.Available or ShipmentState.Collected }) return; // hat sich gerade geändert
        var latest = (await LatestAsync(tx, [shipmentId])).ToDictionary(r => r.ShipmentFileId, StringComparer.Ordinal);
        var scans = await ScansAsync(tx, latest.Values.Select(r => r.Id));
        var required = Required(await ScannerState.LoadAsync(tx, clock));
        foreach (var file in await Shipments.FilesAsync(tx, shipmentId))
        {
            var known = latest.GetValueOrDefault(file.Id);
            if (known?.IsOpen == true) await tx.ExecuteAsync("UPDATE inspections SET next_at = 0 WHERE id = @Id AND state = 'queued' AND next_at > 0", new { known.Id });
            else if (known is not { StateValue: InspectionState.Done, NextAt: 0 } || !IsCurrent(known, scans[known.Id], required)) await AddRunAsync(tx, file, known, InspectionCause.NewSignatures, urgent: true);
        }
        tx.AfterCommit(signal.Wake);
    }

    public async Task<bool> IsCurrentAsync(DbSession session, string shipmentId)
    {
        var runs = await LatestAsync(session, [shipmentId]);
        var files = await Shipments.FilesAsync(session, shipmentId);
        if (files.Count == 0 || runs.Count != files.Count || !files.All(f => runs.Any(r => r.ShipmentFileId == f.Id))) return false;
        if (runs.Any(r => r.StateValue != InspectionState.Done || r.VerdictValue is null or Verdict.Blocked)) return false;
        var required = Required(await ScannerState.LoadAsync(session, clock));
        if (required.Count == 0) return false;
        var scans = await ScansAsync(session, runs.Select(r => r.Id));
        return runs.All(r => IsCurrent(r, scans[r.Id], required));
    }

    public async Task<IReadOnlyList<InspectionInfo>> RunsAsync(DbSession session, string shipmentId)
    {
        var rows = await session.QueryAsync<RunRow>("SELECT * FROM inspections WHERE shipment_id = @shipmentId ORDER BY shipment_file_id, run DESC", new { shipmentId });
        var scans = await ScansAsync(session, rows.Select(r => r.Id));
        return
        [
            .. rows.Select(r => new InspectionInfo
            {
                Id = r.Id, FileId = r.ShipmentFileId, Run = r.Run, Cause = EnumText.Parse<InspectionCause>(r.Cause), State = r.StateValue, Verdict = r.VerdictValue, Report = WindfangJson.Read<InspectionReport>(r.Report),
                StartedAt = r.StartedAt, FinishedAt = r.FinishedAt,
                Scans = [.. scans[r.Id].Select(s => new ScanInfo(s.Scanner, s.ScannerName, EnumText.Parse<ScanOutcome>(s.Outcome), s.Threat, ScannerTexts.Reason(s.Reason), s.Engine, s.SignaturesAt))],
            }),
        ];
    }

    public async Task<IReadOnlyList<ScannerInfo>> ScannersAsync(DbSession session)
    {
        var now = clock.Now;
        return [.. (await ScannerState.LoadAsync(session, clock)).Select(s => s.ToInfo(now))];
    }

    public async Task<bool> IsReadyAsync(DbSession session)
    {
        var now = clock.Now;
        var required = Required(await ScannerState.LoadAsync(session, clock));
        return required.Count > 0 && required.TrueForAll(s => s.IsReady(now));
    }

    /// <summary>
    /// Lässt eine Sendung noch einmal prüfen, z. B. nach geänderten Regeln oder einer Ausnahme beim Scanner. Angehaltenes, Gesperrtes und Wartendes geht zurück in die Prüfung; Bereitliegendes
    /// und Abgeholtes wird geprüft, ohne seinen Zustand zu verlieren.
    /// </summary>
    public Task RecheckAsync(IAccess access, string shipmentId, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        return db.WriteAsync(async tx =>
        {
            // Entwürfe und Unbekanntes haben noch keinen Lauf; da gibt es nichts zu wiederholen
            var latest = await LatestAsync(tx, [shipmentId]);
            if (latest.Count == 0) throw CommonErrors.NotFound.Error();
            var shipment = await Shipments.RequireAsync(tx, access, shipmentId);
            await routes.RequireAsync(tx, access, shipment.RouteId, RouteRight.Inspect);
            switch (shipment.State)
            {
                case ShipmentState.Held or ShipmentState.Rejected or ShipmentState.AwaitingApproval:
                    if (latest.Any(r => r.StateValue == InspectionState.Running)) throw InspectionErrors.Running.Error();
                    await services.GetRequiredService<IShipmentFlow>().MoveAsync(tx, shipmentId, shipment.State, ShipmentState.Checking, access.Actor, new ShipmentReason("inspection.reason.recheck"));
                    await EnqueueAsync(tx, shipmentId, InspectionCause.Recheck);
                    break;
                case ShipmentState.Available or ShipmentState.Collected:
                    await EnqueueAsync(tx, shipmentId, InspectionCause.NewSignatures);
                    break;
                case ShipmentState.Checking:
                    throw InspectionErrors.Running.Error();
                default:
                    throw ShipmentsErrors.State.With(("state", EnumText.Of(shipment.State)));
            }
            await audit.AppendAsync(tx, access.Actor, new Audit.AuditEntry("inspection", "shipment.recheck") { Target = new Audit.AuditTarget("shipment", shipmentId, shipment.Number) });
        }, ct);
    }

    // ---------- Gemeinsames mit der Warteschlange ----------

    /// <summary>Reiht Änderungen an den Läufen einer Sendung hintereinander, auch zwischen Knoten: Sonst sähe von zwei zuletzt fertigen Dateien jede die andere noch laufen.</summary>
    internal static Task LockAsync(DbTx tx, string shipmentId) => tx.ExecuteAsync("UPDATE inspections SET attempts = attempts WHERE shipment_id = @shipmentId", new { shipmentId });

    /// <summary>Der neueste Lauf je Datei.</summary>
    internal static Task<IReadOnlyList<RunRow>> LatestAsync(DbSession session, IEnumerable<string> shipmentIds) =>
        session.QueryAsync<RunRow>($$"""SELECT i.* FROM inspections i WHERE i.shipment_id {IN ids} AND {{Latest}}""", new { ids = JsonList.Of(shipmentIds) });

    internal static async Task<ILookup<string, ScanRow>> ScansAsync(DbSession session, IEnumerable<string> inspectionIds) =>
        (await session.QueryAsync<ScanRow>("SELECT * FROM inspection_scans WHERE inspection_id {IN ids} ORDER BY scanner_name, scanner", new { ids = JsonList.Of(inspectionIds) })).ToLookup(s => s.InspectionId, StringComparer.Ordinal);

    internal static List<ScannerState> Required(IReadOnlyList<ScannerState> scanners) => [.. scanners.Where(s => s.Row is { Enabled: true, Required: true })];

    /// <summary>Jeder Pflicht-Scanner hat diese Datei mit seinem heutigen Stand angesehen.</summary>
    internal bool IsCurrent(RunRow run, IEnumerable<ScanRow> scans, IReadOnlyList<ScannerState> required)
    {
        var now = clock.Now;
        var given = scans.ToDictionary(s => s.Scanner, StringComparer.Ordinal);
        return required.All(s => given.TryGetValue(s.Row.Id, out var scan) && s.Matches(scan.SignatureStamp, run.FinishedAt, now));
    }
}
