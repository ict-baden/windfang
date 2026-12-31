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

/// <summary>
/// Legt beim Start den Ordner an. Gibt es ihn nicht mehr, obwohl schon Inhalte darin liegen müssten, ist wahrscheinlich ein Laufwerk nicht eingehängt: Dann entsteht kein leerer neuer, sondern
/// ein Hinweis, und Hochladen und Abholen warten.
/// </summary>
internal sealed class VaultFolderStep(Db db, VaultFiles files, ILogger<VaultFolderStep> log) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        if (files.IsAvailable) return;
        if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM vault_blobs b LEFT JOIN vault_uploads u ON u.blob_id = b.id WHERE b.state = 'sealed' OR u.received > 0"), ct) > 0)
        {
            log.LogError("Der Ordner des Tresors fehlt: {Folder}. Bis er wieder da ist, lässt sich nichts hochladen, prüfen oder abholen.", files.Folder);
            return;
        }
        try
        {
            files.Create();
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            throw new ConfigurationException($"Der Ordner des Tresors lässt sich nicht anlegen (vaultFolder): {files.Folder}. {ex.Message}");
        }
    }
}

/// <summary>
/// Entfernt Dateien, deren Schlüssel schon vernichtet ist, und lange Unbekanntes; schließt liegengebliebene Uploads. Danach vergisst auch die Datenbank die vernichteten Schlüssel.
/// </summary>
internal sealed class VaultCleanupTask(Db db, Dialect dialect, VaultService vault, VaultFiles files, VaultLimits limits, Clock clock, ILogger<VaultCleanupTask> log) : IScheduledTask
{
    private const int Batch = 500;

    /// <summary>Wert des Servers: wann zuletzt eine Sicherung zurückgespielt wurde.</summary>
    public const string RestoredAt = "vault.restoredAt";

    public string Name => "vault.cleanup";

    public TimeSpan Interval => TimeSpan.FromHours(1);

    public async Task RunAsync(CancellationToken ct)
    {
        vault.CloseIdle();
        if (!await dialect.ForgetAsync(ct)) log.LogInformation("Die WAL-Datei der Datenbank ließ sich gerade nicht leeren; der nächste Lauf holt es nach.");
        if (!files.IsAvailable) return;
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
/// wirklich fehlt: Lässt sich eine Datei nur nicht lesen, etwa weil der Hauptschlüssel noch der falsche ist, bleibt ihr Schlüssel.
/// </summary>
internal sealed class VaultRestoreCleanup(VaultFiles files, Clock clock, ILogger<VaultRestoreCleanup> log) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await ServerValues.SetAsync(tx, VaultCleanupTask.RestoredAt, Times.Format(clock.Now), clock);
        if (!files.IsAvailable)
        {
            var expected = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM vault_blobs WHERE state = 'sealed'");
            if (expected > 0) log.LogError("Der Ordner des Tresors fehlt: {Folder}. Welche Inhalte noch da sind, lässt sich deshalb nicht feststellen.", files.Folder);
            return;
        }
        var present = files.All().Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var now = clock.UnixMs;
        foreach (var id in (await tx.QueryAsync<string>("SELECT id FROM vault_blobs WHERE state = 'sealed'")).Where(id => !present.Contains(id)))
        {
            await tx.ExecuteAsync("UPDATE vault_blobs SET wrapped_key = NULL, state = 'erased', erased_at = @now WHERE id = @id", new { now, id });
        }
        // Angefangenes beginnt von vorn, wenn seine Datei fehlt. Ist sie weiter als die Datenbank, setzt das nächste Stück an der richtigen Stelle auf.
        foreach (var id in (await tx.QueryAsync<string>("SELECT blob_id FROM vault_uploads WHERE received > 0")).Where(id => !present.Contains(id)))
        {
            await tx.ExecuteAsync("UPDATE vault_uploads SET received = 0 WHERE blob_id = @id", new { id });
        }
    }
}

/// <summary>Hinweise für Verwalter: Ordner fehlt, Platz reicht nicht, Hauptschlüssel passt nicht.</summary>
internal sealed class VaultNotices(Db db, VaultService vault, VaultFiles files, ISecretProtector secrets) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.OperationsSystem)) return [];
        if (!files.IsAvailable) return [new Notice("vault.folder", NoticeSeverity.Critical, "vault.notice.folderMissing") { Args = new Dictionary<string, object?> { ["folder"] = files.Folder } }];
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
