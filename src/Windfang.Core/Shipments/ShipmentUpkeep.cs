// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Vault;

namespace Windfang.Core.Shipments;

/// <summary>Hält die Fristen ein: Abgelaufenes schließen, Inhalte löschen, verlassene Entwürfe entfernen.</summary>
internal sealed class ShipmentCleanupTask(Db db, ShipmentFlow flow, ShipmentService shipments, IVault vault, IAuditLog audit, ISettings settings, Clock clock, ILogger<ShipmentCleanupTask> log) : IScheduledTask
{
    public string Name => "shipments.cleanup";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task RunAsync(CancellationToken ct)
    {
        await ExpireAsync(ct);
        await EraseAsync(ct);
        await DiscardDraftsAsync(ct);
    }

    private async Task ExpireAsync(CancellationToken ct)
    {
        var due = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM shipments WHERE state IN ('held', 'awaitingApproval', 'available') AND expires_at <= @now ORDER BY expires_at, id", new { now = clock.UnixMs }), ct);
        foreach (var id in due)
        {
            await TryAsync(id, async tx =>
            {
                await ShipmentStore.LockAsync(tx, id);
                if (await ShipmentStore.FindAsync(tx, id) is not { } shipment || shipment.ExpiresAt > clock.Now || !ShipmentTransitions.Allows(shipment.State, ShipmentState.Expired)) return;
                await flow.MoveAsync(tx, id, shipment.State, ShipmentState.Expired, Actor.System(), new ShipmentReason(ShipmentReasons.Expired));
            }, ct);
        }
    }

    private async Task EraseAsync(CancellationToken ct)
    {
        var due = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM shipments WHERE erase_at <= @now ORDER BY erase_at, id", new { now = clock.UnixMs }), ct);
        foreach (var id in due)
        {
            await TryAsync(id, async tx =>
            {
                await ShipmentStore.LockAsync(tx, id);
                if (await ShipmentStore.FindAsync(tx, id) is not { } shipment || !(shipment.EraseAt <= clock.Now)) return;
                foreach (var file in await ShipmentStore.FilesAsync(tx, id)) await vault.EraseAsync(tx, file.BlobId);
                await tx.ExecuteAsync("UPDATE shipments SET erase_at = NULL WHERE id = @id", new { id });
                await flow.NoteAsync(tx, id, Actor.System(), "erased");
                await audit.AppendAsync(tx, Actor.System(), new AuditEntry("shipments", "shipment.erased") { Target = ShipmentFlow.TargetOf(shipment) });
            }, ct);
        }
    }

    private async Task DiscardDraftsAsync(CancellationToken ct)
    {
        const string Abandoned = "s.state = 'draft' AND s.created_at < @old AND NOT EXISTS (SELECT 1 FROM shipment_files f JOIN vault_uploads u ON u.blob_id = f.blob_id WHERE f.shipment_id = s.id AND u.touched_at >= @old)"
            + " AND NOT EXISTS (SELECT 1 FROM shipment_files f JOIN vault_blobs b ON b.id = f.blob_id WHERE f.shipment_id = s.id AND b.sealed_at >= @old)";
        var old = clock.UnixMs - (long)TimeSpan.FromDays((await settings.GetAsync<ShipmentRetentionSettings>(ct)).DraftDays).TotalMilliseconds;
        foreach (var id in await db.ReadAsync(r => r.QueryAsync<string>($"SELECT s.id FROM shipments s WHERE {Abandoned} ORDER BY s.id", new { old }), ct))
        {
            await TryAsync(id, async tx =>
            {
                await ShipmentStore.LockAsync(tx, id);
                if (await tx.ScalarAsync<string>($"SELECT s.id FROM shipments s WHERE s.id = @id AND {Abandoned}", new { id, old }) is null) return;
                await shipments.DiscardAsync(tx, Actor.System(), (await ShipmentStore.FindAsync(tx, id))!);
            }, ct);
        }
    }

    /// <summary>Eine Sendung, die gerade jemand anders bewegt, hält die übrigen nicht auf; der nächste Lauf sieht sie wieder.</summary>
    private async Task TryAsync(string id, Func<DbTx, Task> work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            await db.WriteAsync(work, ct);
        }
        catch (ApiException ex) when (ex.Status is 404 or 409)
        {
            log.LogInformation("Aufräumen der Sendung {Id} verschoben: {Message}", id, ex.Message);
        }
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung gilt keine Prüfung und keine Freigabe des alten Standes mehr: Offenes ist angehalten und wird neu geprüft (<see cref="RestoredShipmentsStep"/>);
/// fehlt sein Inhalt, ist es zu Ende. Läuft nach dem Aufräumen des Tresors, der vorher feststellt, was noch da ist. Mails gehen keine hinaus: Die Beteiligten haben längst andere bekommen.
/// </summary>
internal sealed class ShipmentRestoreCleanup(ShipmentFlow flow, IVault vault, IStamps stamps, Clock clock) : IRestoreCleanup, IVaultLoss
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var server = Actor.System();
        foreach (var id in await tx.QueryAsync<string>("SELECT id FROM shipments WHERE state IN ('checking', 'awaitingApproval', 'available', 'held') ORDER BY number"))
        {
            var shipment = (await ShipmentStore.FindAsync(tx, id))!;
            var missing = await MissingAsync(tx, id);
            var reason = new ShipmentReason(missing.Count > 0 ? ShipmentReasons.ContentMissing : ShipmentReasons.Restored) { Hold = HoldKind.Technical };
            if (shipment.State != ShipmentState.Held) await flow.MoveAsync(tx, id, shipment.State, ShipmentState.Held, server, reason, quiet: true);
            else await tx.ExecuteAsync("UPDATE shipments SET state_reason = @reason, version = version + 1 WHERE id = @id", new { reason = WindfangJson.Write(reason), id });
            if (missing.Count > 0) await flow.MoveAsync(tx, id, ShipmentState.Held, ShipmentState.Expired, server, reason with { Hold = null }, quiet: true);
        }
        await ClearDraftsAsync(tx);
        await SkipNumbersAsync(tx);
    }

    /// <summary>Der Tresor ist aufgegeben: Offene Sendungen, denen Inhalt fehlt, sind zu Ende. Die übrigen bleiben, wie sie sind.</summary>
    public async Task ContentLostAsync(DbTx tx, bool tell, CancellationToken ct)
    {
        var server = Actor.System();
        var reason = new ShipmentReason(ShipmentReasons.ContentMissing);
        foreach (var id in await tx.QueryAsync<string>("SELECT id FROM shipments WHERE state IN ('checking', 'awaitingApproval', 'available', 'held') ORDER BY number"))
        {
            if ((await MissingAsync(tx, id)).Count == 0) continue;
            await ShipmentStore.LockAsync(tx, id);
            if (await ShipmentStore.FindAsync(tx, id) is not { } shipment) continue;
            var state = shipment.State;
            if (state == ShipmentState.Checking) state = (await flow.MoveAsync(tx, id, state, ShipmentState.Held, server, reason with { Hold = HoldKind.Technical }, quiet: true)).State;
            if (ShipmentTransitions.Allows(state, ShipmentState.Expired)) await flow.MoveAsync(tx, id, state, ShipmentState.Expired, server, reason, quiet: !tell);
        }
        await ClearDraftsAsync(tx);
    }

    /// <summary>Aus Entwürfen verschwindet, was nicht mehr da ist; der Absender lädt es neu hoch.</summary>
    private async Task ClearDraftsAsync(DbTx tx)
    {
        foreach (var id in await tx.QueryAsync<string>("SELECT id FROM shipments WHERE state = 'draft'"))
        {
            foreach (var file in await MissingAsync(tx, id)) await tx.ExecuteAsync("DELETE FROM shipment_files WHERE id = @file", new { file });
        }
    }

    private async Task<IReadOnlyList<string>> MissingAsync(DbTx tx, string shipmentId)
    {
        var missing = new List<string>();
        foreach (var file in await ShipmentStore.FilesAsync(tx, shipmentId))
        {
            if (await vault.GetAsync(tx, file.BlobId) is null or { State: BlobState.Erased }) missing.Add(file.Id);
        }
        return missing;
    }

    /// <summary>
    /// Nummern, die nach der Sicherung vergeben wurden, stehen auf Begleitzetteln und in Mails. Damit keine zweimal vorkommt, geht es beim nächsten vollen Tausend weiter.
    /// </summary>
    private async Task SkipNumbersAsync(DbTx tx)
    {
        var used = await stamps.GetAsync(tx, "shipments.number");
        if (used == 0) return;
        _ = long.TryParse(await ServerValues.GetAsync(tx, ShipmentService.NumberOffset), System.Globalization.CultureInfo.InvariantCulture, out var offset);
        var last = used + offset;
        await ServerValues.SetAsync(tx, ShipmentService.NumberOffset, (offset + (last / 1000 + 1) * 1000 - last).ToString(System.Globalization.CultureInfo.InvariantCulture), clock);
    }
}

/// <summary>Gibt nach dem Zurückspielen alles Angehaltene neu zur Prüfung, sobald alle Module bereit sind. Bricht der Start dabei ab, macht der nächste weiter.</summary>
internal sealed class RestoredShipmentsStep(Db db, IServiceProvider services, ShipmentFlow flow, ILogger<RestoredShipmentsStep> log) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        var held = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM shipments WHERE state = 'held' AND state_reason LIKE @reason ORDER BY number", new { reason = $"%\"{ShipmentReasons.Restored}\"%" }), ct);
        if (held.Count == 0) return;
        var inspections = services.GetRequiredService<IInspections>();
        foreach (var id in held)
        {
            try
            {
                await db.WriteAsync(async tx =>
                {
                    if (await ShipmentStore.FindAsync(tx, id) is not { State: ShipmentState.Held }) return;
                    await flow.MoveAsync(tx, id, ShipmentState.Held, ShipmentState.Checking, Actor.System());
                    await inspections.EnqueueAsync(tx, id, InspectionCause.Restored);
                }, ct);
            }
            catch (ApiException ex)
            {
                log.LogWarning("Sendung {Id} bleibt nach dem Zurückspielen angehalten: {Message}", id, ex.Message);
            }
        }
        log.LogInformation("{Count} Sendungen des zurückgespielten Standes werden neu geprüft.", held.Count);
    }
}

/// <summary>Messwerte: Sendungen je Zustand.</summary>
internal sealed class ShipmentMetrics(Db db) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var counts = (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT state, COUNT(*) AS count FROM shipments GROUP BY state"), ct)).ToDictionary(r => r.State, r => r.Count, StringComparer.Ordinal);
        foreach (var state in Enum.GetValues<ShipmentState>()) writer.Gauge("windfang_shipments", "Shipments by state.", counts.GetValueOrDefault(EnumText.Of(state)), ("state", EnumText.Of(state)));
    }

    private sealed class Row
    {
        public string State { get; set; } = "";
        public long Count { get; set; }
    }
}
