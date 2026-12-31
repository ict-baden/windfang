// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>Merker in der Datenbank: Dieser Stand wurde zurückgespielt, die Module haben noch nicht aufgeräumt.</summary>
/// <param name="Id">Zufällige Kennung dieser Wiederherstellung.</param>
/// <param name="At">Wann zurückgespielt.</param>
/// <param name="File">Dateiname der Sicherung, soweit bekannt.</param>
/// <param name="CreatedAt">Stand der Sicherung, soweit bekannt.</param>
/// <param name="Version">Version, die gesichert hat, soweit bekannt.</param>
internal sealed record RestoreMarker(string Id, DateTimeOffset At, string? File = null, DateTimeOffset? CreatedAt = null, string? Version = null)
{
    public const string Name = "restore.pending";
}

/// <summary>
/// Lässt nach dem Zurückspielen eines alten Standes jedes Modul aufräumen. Der Merker reist in der Datenbank mit: Bricht der Befehl
/// vorher ab, holt es der nächste Start nach, bevor irgendein Dienst arbeitet.
/// </summary>
internal sealed class RestoreCleanupService(Db db, IEnumerable<IRestoreCleanup> cleanups, IAuditLog audit, Clock clock, ILogger<RestoreCleanupService> log)
{
    /// <summary>So lange nach dem letzten Lebenszeichen gilt ein Knoten noch als laufend.</summary>
    private static readonly TimeSpan NodeSilence = TimeSpan.FromMinutes(1);

    /// <summary>Räumt auf, wenn ein Merker da ist; mit mehreren Knoten genau einmal.</summary>
    public async Task<bool> RunPendingAsync(Actor actor, CancellationToken ct = default)
    {
        if (await db.ReadAsync(r => ServerValues.GetAsync(r, RestoreMarker.Name), ct) is null) return false;
        var done = await db.WriteAsync(async tx =>
        {
            // Das Löschen sperrt den Merker: Ein zweiter Knoten wartet hier und findet ihn danach nicht mehr.
            var text = await tx.FirstAsync<string>("DELETE FROM server_values WHERE name = @name RETURNING value", new { name = RestoreMarker.Name });
            if (text is null) return false;
            await CleanAsync(tx, actor, WindfangJson.Read<RestoreMarker>(text), ct);
            return true;
        }, ct);
        if (done) log.LogWarning("Die Datenbank wurde zurückgespielt: Sitzungen beendet, Alleinrechte gelöst, offene Arbeiten des alten Standes angehalten.");
        return done;
    }

    /// <summary>Räumt nach <c>pg_restore</c> auf; hier gibt es keinen Merker, der Verwalter ruft den Befehl selbst auf.</summary>
    public async Task RunAfterForeignRestoreAsync(Actor actor, CancellationToken ct = default)
    {
        await db.WriteAsync(async tx =>
        {
            var alive = (await tx.Dialect.NowAsync(tx, clock)) - (long)NodeSilence.TotalMilliseconds;
            var nodes = await tx.QueryAsync<string>("SELECT id FROM nodes WHERE seen_at > @alive ORDER BY id", new { alive });
            if (nodes.Count > 0)
            {
                throw new ConfigurationException($"An dieser Datenbank arbeitet noch ein Server ({string.Join(", ", nodes)}). Alle Server beenden, eine Minute warten und den Befehl wiederholen.");
            }
            await tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = RestoreMarker.Name });
            await CleanAsync(tx, actor, null, ct);
        }, ct);
    }

    private async Task CleanAsync(DbTx tx, Actor actor, RestoreMarker? marker, CancellationToken ct)
    {
        foreach (var cleanup in cleanups) await cleanup.RunAsync(tx, ct);
        await audit.AppendAsync(tx, actor, new AuditEntry("operations", "backup.restored") { Details = new { file = marker?.File, marker?.CreatedAt, marker?.Version } });
    }
}

/// <summary>Knoten, Alleinrechte und laufende Aufgaben des alten Standes gibt es nicht mehr.</summary>
internal sealed class FoundationRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("DELETE FROM leases");
        await tx.ExecuteAsync("DELETE FROM nodes");
        await tx.ExecuteAsync("UPDATE scheduled_tasks SET running = 0, node = NULL");
        await tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = BackupSchedule.Requested }); // die Anforderung steckt in der Sicherung, die sie auslöste
    }
}
