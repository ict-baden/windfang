// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Vault;

/// <summary>
/// Hält Datenbank und Ordner des Tresors zusammen: In beiden steht dieselbe zufällige Kennung. Fehlt sie im Ordner oder ist sie eine andere, ist wahrscheinlich ein Laufwerk nicht eingehängt. Dann
/// gilt nichts als verloren, nichts wird gelöscht, und Hochladen, Prüfen und Abholen warten. Erst ein Administrator gibt auf, was wirklich weg ist (<see cref="GiveUpAsync"/>).
/// </summary>
internal sealed class VaultFolder(Db db, VaultFiles files, IStamps stamps, IAuditLog audit, IEventHub events, IEnumerable<IVaultLoss> losses, Clock clock, ILogger<VaultFolder> log)
{
    /// <summary>Wert des Servers: Kennung des Tresors.</summary>
    public const string IdName = "vault.id";

    /// <summary>Wert des Servers: Ordner, mit dem er zuletzt gestartet ist.</summary>
    private const string PlaceName = "vault.folder";

    /// <summary>Wert des Servers: Eine Sicherung wurde zurückgespielt, während der Tresor fehlte. Was darin noch da ist, muss noch festgestellt werden.</summary>
    private const string UnsettledName = "vault.unsettled";

    /// <summary>So lange nach dem letzten Lebenszeichen gilt ein anderer Server an derselben Datenbank noch als laufend.</summary>
    private static readonly TimeSpan NodeSilence = TimeSpan.FromMinutes(1);

    /// <summary>Zustand und Ort. <paramref name="everywhere"/> sieht auch dort nach, wo der Server den Tresor zuletzt hatte.</summary>
    public async Task<(VaultFolderState State, string Folder)> StateAsync(DbSession session, bool everywhere = false)
    {
        var id = await ServerValues.GetAsync(session, IdName);
        var state = files.StateOf(id);
        if (state == VaultFolderState.Ready || !everywhere || await ServerValues.GetAsync(session, PlaceName) is not { } place || place == files.Folder) return (state, files.Folder);
        return (files.StateOf(id, place), place);
    }

    /// <summary>Der richtige Tresor ist da; sonst steht im Protokoll, was zu tun ist.</summary>
    public async Task<bool> CheckAsync(CancellationToken ct)
    {
        var (state, folder) = await db.ReadAsync(r => StateAsync(r), ct);
        if (state == VaultFolderState.Ready) return true;
        log.LogError("{Problem}: {Folder}. Es wird nichts gelöscht; bis der richtige Ordner wieder da ist, lässt sich nichts hochladen, prüfen oder abholen. Das Laufwerk einhängen oder vaultFolder richtigstellen. Ist der Tresor endgültig verloren, gibt ihn ein Administrator unter Verwaltung › Server auf.",
            state switch
            {
                VaultFolderState.Missing => "Der Ordner des Tresors fehlt oder ist nicht lesbar",
                VaultFolderState.Unmarked => $"Im Ordner des Tresors fehlt die Datei „{VaultFiles.MarkName}“, wahrscheinlich ist sein Laufwerk nicht eingehängt",
                _ => "Der Ordner des Tresors gehört zu einer anderen Datenbank oder zu einem anderen Stand",
            }, folder);
        return false;
    }

    /// <summary>
    /// Beim Start. Eine Kennung bekommt der Ordner von selbst nur, wenn dabei nichts verloren gehen kann: solange noch kein Inhalt darin liegen müsste, oder wenn er nachweislich Dateien dieser
    /// Datenbank enthält, die noch keine Kennung kennt.
    /// </summary>
    public async Task PrepareAsync(CancellationToken ct)
    {
        var fresh = VaultFiles.NewId();
        try
        {
            await db.WriteAsync(tx => MarkAsync(tx, fresh), ct);
        }
        catch
        {
            if (files.StateOf(fresh) == VaultFolderState.Ready) Undo(null); // die Datenbank kennt diese Kennung nicht
            throw;
        }
        if (await CheckAsync(ct)) await SettleLateAsync(ct);
    }

    private async Task MarkAsync(DbTx tx, string fresh)
    {
        await stamps.BumpAsync(tx, "vault.space"); // zwei Server zugleich gäben sonst zwei Kennungen aus
        if (await ServerValues.GetAsync(tx, PlaceName) != files.Folder) await ServerValues.SetAsync(tx, PlaceName, files.Folder, clock);
        var id = await ServerValues.GetAsync(tx, IdName);
        if (files.StateOf(id) is VaultFolderState.Ready || files.StateOf(fresh) is VaultFolderState.Foreign) return;
        var contents = await tx.QueryAsync<string>("SELECT b.id FROM vault_blobs b LEFT JOIN vault_uploads u ON u.blob_id = b.id WHERE b.state = 'sealed' OR u.received > 0");
        var free = contents.Count == 0 && (id is null || !await HasOtherServersAsync(tx));
        if (!free && !(id is null && contents.Any(c => File.Exists(files.PathOf(c))))) return;
        try
        {
            files.Create();
            files.WriteMark(fresh);
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            throw new ConfigurationException($"Der Ordner des Tresors lässt sich nicht anlegen oder nicht beschreiben (vaultFolder): {files.Folder}. {ex.Message}");
        }
        await ServerValues.SetAsync(tx, IdName, fresh, clock);
    }

    /// <summary>Nach dem Zurückspielen: Was im Tresor fehlt, gilt wieder als gelöscht. Ist er nicht da, wird das vorgemerkt.</summary>
    public async Task SettleRestoredAsync(DbTx tx)
    {
        if (await TrySettleAsync(tx) is null) await ServerValues.SetAsync(tx, UnsettledName, Times.Format(clock.Now), clock);
    }

    /// <summary>Holt nach, was beim Zurückspielen nicht ging, weil der Tresor fehlte.</summary>
    public async Task SettleLateAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => ServerValues.GetAsync(r, UnsettledName), ct) is null) return;
        var lost = await db.WriteAsync(async tx =>
        {
            if (await ServerValues.GetAsync(tx, UnsettledName) is null || await TrySettleAsync(tx) is not { } count) return 0;
            if (count > 0) await TellModulesAsync(tx, tell: false, ct);
            return count;
        }, ct);
        if (lost > 0) log.LogWarning("Der Tresor ist wieder da. {Count} Inhalte des zurückgespielten Standes fehlen darin; ihre Sendungen sind beendet.", lost);
    }

    /// <summary>Was müsste im Tresor liegen, und was davon ist zu finden?</summary>
    public async Task<VaultFolderInfo> InfoAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSystem);
        var (state, contents) = await db.ReadAsync(async r => ((await StateAsync(r)).State, await SealedAsync(r)), ct);
        if (state == VaultFolderState.Ready) return new VaultFolderInfo(state, files.Folder, contents.Count, 0);
        var present = Present();
        return new VaultFolderInfo(state, files.Folder, contents.Count, contents.Count(id => !present.Contains(id)));
    }

    /// <summary>
    /// Gibt den bisherigen Tresor auf und macht mit dem eingestellten Ordner weiter. Was darin nicht zu finden ist, ist danach endgültig verloren: Sein Schlüssel wird vernichtet, seine Sendung endet.
    /// Nur für Administratoren und nur, solange der richtige Tresor fehlt.
    /// </summary>
    public async Task<VaultFolderInfo> GiveUpAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSystem);
        if (!access.IsAdministrator) throw CommonErrors.Forbidden.Error();
        var fresh = VaultFiles.NewId();
        var before = files.StateOf(null) == VaultFolderState.Foreign ? files.ReadMark() : null;
        var written = false;
        try
        {
            var info = await db.WriteAsync(async tx =>
            {
                await stamps.BumpAsync(tx, "vault.space");
                var (state, _) = await StateAsync(tx);
                if (state == VaultFolderState.Ready) throw VaultErrors.FolderReady.Error();
                files.Create();
                var contents = (await SealedAsync(tx)).Count;
                var lost = await SettleAsync(tx, Present());
                if (lost > 0) await TellModulesAsync(tx, tell: true, ct);
                await ServerValues.SetAsync(tx, IdName, fresh, clock);
                await ServerValues.SetAsync(tx, PlaceName, files.Folder, clock);
                await ServerValues.SetAsync(tx, VaultCleanupTask.RestoredAt, Times.Format(clock.Now), clock); // Fremdes in diesem Ordner bleibt noch 30 Tage liegen
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("vault", "vault.givenUp") { Details = new { folder = files.Folder, contents, lost } });
                events.PublishAfter(tx, "notices", new { refresh = true });
                written = true;
                files.WriteMark(fresh);
                return new VaultFolderInfo(VaultFolderState.Ready, files.Folder, contents - lost, 0);
            }, ct);
            log.LogWarning("Ein Administrator hat den bisherigen Tresor aufgegeben. Weiter geht es mit {Folder}.", files.Folder);
            return info;
        }
        catch (Exception ex)
        {
            if (written) Undo(before);
            if (!VaultFiles.IsStorage(ex)) throw;
            log.LogError("Der Ordner des Tresors lässt sich nicht beschreiben: {Message}", ex.Message);
            throw files.Translate(ex, null);
        }
    }

    /// <summary>Die Datenbank blieb beim alten Stand, also auch der Ordner.</summary>
    private void Undo(string? mark)
    {
        try
        {
            files.WriteMark(mark);
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            log.LogWarning("Die Kennung im Ordner des Tresors ließ sich nicht zurücknehmen: {Message}", ex.Message);
        }
    }

    private async Task TellModulesAsync(DbTx tx, bool tell, CancellationToken ct)
    {
        foreach (var loss in losses) await loss.ContentLostAsync(tx, tell, ct);
    }

    /// <summary>Gleicht ab, wenn der richtige Tresor da ist; <c>null</c>, wenn nicht.</summary>
    private async Task<int?> TrySettleAsync(DbTx tx)
    {
        if ((await StateAsync(tx)).State != VaultFolderState.Ready) return null;
        HashSet<string> present;
        var contents = await SealedAsync(tx); // zuerst: Was danach noch dazukommt, zählt nicht als fehlend
        try
        {
            present = files.All().Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            log.LogError("Der Ordner des Tresors lässt sich nicht lesen: {Message}", ex.Message);
            return null;
        }
        // Verschwand das Laufwerk währenddessen, sagt die Liste nichts.
        return (await StateAsync(tx)).State == VaultFolderState.Ready ? await SettleAsync(tx, present, contents) : null;
    }

    /// <summary>Vernichtet die Schlüssel von allem, was fehlt. Angefangenes beginnt von vorn; ist seine Datei weiter als die Datenbank, setzt das nächste Stück an der richtigen Stelle auf.</summary>
    private async Task<int> SettleAsync(DbTx tx, HashSet<string> present, IReadOnlyList<string>? contents = null)
    {
        var now = clock.UnixMs;
        var lost = 0;
        foreach (var id in (contents ?? await SealedAsync(tx)).Where(id => !present.Contains(id)))
        {
            lost += await tx.ExecuteAsync("UPDATE vault_blobs SET wrapped_key = NULL, state = 'erased', erased_at = @now WHERE id = @id AND state = 'sealed'", new { now, id });
        }
        foreach (var id in (await tx.QueryAsync<string>("SELECT blob_id FROM vault_uploads WHERE received > 0")).Where(id => !present.Contains(id) && !File.Exists(files.PathOf(id))))
        {
            await tx.ExecuteAsync("UPDATE vault_uploads SET received = 0 WHERE blob_id = @id", new { id });
        }
        await tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = UnsettledName });
        return lost;
    }

    private static async Task<IReadOnlyList<string>> SealedAsync(DbSession session) => [.. await session.QueryAsync<string>("SELECT id FROM vault_blobs WHERE state = 'sealed'")];

    /// <summary>Kennungen der Dateien im eingestellten Ordner, auch wenn er nicht der richtige ist.</summary>
    private HashSet<string> Present() => Directory.Exists(files.Folder) ? files.All().Select(f => f.Id).ToHashSet(StringComparer.Ordinal) : [];

    private async Task<bool> HasOtherServersAsync(DbTx tx) =>
        db.Kind != DatabaseKind.Sqlite && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM nodes WHERE seen_at > @alive", new { alive = await tx.Dialect.NowAsync(tx, clock) - (long)NodeSilence.TotalMilliseconds }) > 0;
}
