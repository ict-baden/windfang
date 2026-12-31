// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Vault;

/// <summary>Betriebsereignisse des Moduls. Texte: <c>event.&lt;Art&gt;</c> und <c>events.type.&lt;Art&gt;</c>.</summary>
internal static class VaultEvents
{
    /// <summary>Ein gespeicherter Inhalt ist beschädigt, verändert oder fehlt.</summary>
    public const string Corrupt = "vault.corrupt";
}

/// <summary>Stellt beim Start fest, ob der Tresor der richtige ist (<see cref="VaultFolder.PrepareAsync"/>).</summary>
internal sealed class VaultFolderStep(VaultFolder folder) : IStartupStep
{
    public Task RunAsync(CancellationToken ct) => folder.PrepareAsync(ct);
}

/// <summary>
/// Entfernt Dateien, deren Schlüssel schon vernichtet ist, und lange Unbekanntes; schließt liegengebliebene Uploads. Danach vergisst auch die Datenbank die vernichteten Schlüssel.
/// </summary>
internal sealed class VaultCleanupTask(Db db, Dialect dialect, VaultService vault, VaultFolder folder, VaultFiles files, VaultLimits limits, Clock clock, ILogger<VaultCleanupTask> log) : IScheduledTask
{
    private const int Batch = 500;

    /// <summary>Wert des Servers: wann zuletzt eine Sicherung zurückgespielt oder ein Tresor aufgegeben wurde.</summary>
    public const string RestoredAt = "vault.restoredAt";

    public string Name => "vault.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        vault.CloseIdle();
        if (!await dialect.ForgetAsync(ct)) log.LogInformation("Die WAL-Datei der Datenbank ließ sich gerade nicht leeren; der nächste Lauf holt es nach.");
        // Ohne den richtigen Tresor ist nichts hier unbekannt oder verloren.
        if (!await folder.CheckAsync(ct)) return;
        await folder.SettleLateAsync(ct);
        // Nach dem Zurückspielen kennt die Datenbank neuere Dateien nicht. Sie bleiben liegen, solange jemand den vorigen Stand noch zurückholen könnte.
        var keepUnknown = clock.Now - limits.KeepUnknown;
        if (Times.TryParse(await db.ReadAsync(r => ServerValues.GetAsync(r, RestoredAt), ct), out var restored) && restored > keepUnknown && restored <= clock.Ahead) keepUnknown = DateTimeOffset.MinValue;
        var (erased, unknown) = (0, 0);
        foreach (var part in files.All().Chunk(Batch))
        {
            ct.ThrowIfCancellationRequested();
            var known = (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT id, state FROM vault_blobs WHERE id {IN ids}", new { ids = JsonList.Of(part.Select(f => f.Id)) }), ct)).ToDictionary(r => r.Id, r => r.State, StringComparer.Ordinal);
            foreach (var (id, changedAt) in part)
            {
                if (known.TryGetValue(id, out var state) ? state != "erased" : changedAt > keepUnknown) continue;
                if (!files.Delete(id)) continue;
                if (state is null) unknown++;
                else erased++;
            }
        }
        if (erased > 0) log.LogInformation("{Count} Dateien im Tresor nachträglich entfernt; ihre Schlüssel waren schon vernichtet.", erased);
        if (unknown > 0) log.LogWarning("{Count} Dateien im Tresor entfernt, die zu keinem Inhalt der Datenbank gehören.", unknown);
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string State { get; set; } = "";
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung stehen Schlüssel von Inhalten wieder in der Datenbank, deren Dateien inzwischen gelöscht sind. Sie gelten wieder als gelöscht. Vernichtet wird nur, was
/// im richtigen Tresor wirklich fehlt. Ist er gerade nicht da, holt es der Server nach, sobald er zurück ist.
/// </summary>
internal sealed class VaultRestoreCleanup(VaultFolder folder, Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await ServerValues.SetAsync(tx, VaultCleanupTask.RestoredAt, Times.Format(clock.Now), clock);
        await folder.SettleRestoredAsync(tx);
    }
}

/// <summary>Hinweise für Verwalter: Ordner fehlt oder ist der falsche, Platz reicht nicht, Hauptschlüssel passt nicht.</summary>
internal sealed class VaultNotices(Db db, VaultService vault, VaultFolder folder, VaultFiles files, ISecretProtector secrets) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.OperationsSystem)) return [];
        // Die Konsole kennt Einstellungen nicht, die nur der Dienst bekommt; sie sieht deshalb auch dort nach, wo der Server den Tresor zuletzt hatte.
        var state = await db.ReadAsync(r => folder.StateAsync(r, everywhere: context.Access.Actor.Id is null), ct);
        if (state.State != VaultFolderState.Ready)
        {
            return [new Notice("vault.folder", NoticeSeverity.Critical, "vault.notice.folder" + state.State) { Args = new Dictionary<string, object?> { ["folder"] = state.Folder }, Link = "#/verwaltung/system" }];
        }
        var notices = new List<Notice>();
        if (await vault.IsFullAsync(ct)) notices.Add(new Notice("vault.full", NoticeSeverity.Critical, "vault.notice.full") { Args = new Dictionary<string, object?> { ["megabytes"] = (files.FreeBytes() ?? 0) >> 20 } });
        // Der älteste und der neueste Schlüssel genügen; alle zu lesen, wäre bei jedem Laden der Hinweise zu viel.
        var keys = await db.ReadAsync(async r => new[]
        {
            await r.ScalarAsync<string>("SELECT wrapped_key FROM vault_blobs WHERE state <> 'erased' ORDER BY created_at, id LIMIT 1"),
            await r.ScalarAsync<string>("SELECT wrapped_key FROM vault_blobs WHERE state <> 'erased' ORDER BY created_at DESC, id DESC LIMIT 1"),
        }, ct);
        if (keys.Any(k => k is not null && !secrets.IsCurrent(k))) notices.Add(new Notice("vault.key", NoticeSeverity.Critical, "vault.notice.otherKey"));
        return notices;
    }
}

/// <summary>Messwerte zum Platz.</summary>
internal sealed class VaultMetrics(VaultService vault) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var space = await vault.SpaceAsync(ct);
        writer.Gauge("windfang_vault_free_bytes", "Free space on the volume of the vault.", space.FreeBytes);
        writer.Gauge("windfang_vault_announced_bytes", "Announced by running uploads and not arrived yet.", space.AnnouncedBytes);
        writer.Gauge("windfang_vault_stored_bytes", "Contents in the vault.", space.StoredBytes);
    }
}
