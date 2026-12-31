// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using IctBaden.Inspection.Sealing;
using Microsoft.Extensions.Logging;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Vault;

/// <summary>
/// Umsetzung von <see cref="IVault"/>. Beim Hochladen gilt immer der Stand der Datenbank: Er rückt erst vor, wenn das Stück fest auf der Platte liegt. Was nach einem Absturz dahinter noch
/// in der Datei steht, verwirft das nächste Stück.
/// </summary>
internal sealed class VaultService(Db db, VaultFiles files, VaultLimits limits, ISecretProtector secrets, IStamps stamps, PromisedSpace promised, InspectionVolume inspection, IEventLog events, Clock clock, ILogger<VaultService> log) : IVault, IDisposable
{
    private const string Uploading = "uploading";
    private const string Sealed = "sealed";
    private const string ErasedState = "erased";
    private const string Select = "SELECT b.id, b.wrapped_key, b.size, b.sha256, b.state, COALESCE(u.received, 0) AS received, COALESCE(u.touched_at, 0) AS touched_at, (SELECT value FROM server_values WHERE name = '" + VaultFolder.IdName + "') AS vault_id FROM vault_blobs b LEFT JOIN vault_uploads u ON u.blob_id = b.id WHERE b.id = @blobId";

    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

    public async Task<VaultBlob> BeginAsync(DbTx tx, PrincipalRef owner, long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        // Zwei Ankündigungen zugleich sähen sonst jede für sich genug Platz.
        await stamps.BumpAsync(tx, "vault.space");
        if (!await IsReadyAsync(tx)) throw VaultErrors.FolderUnavailable.Error();
        await RequireSpaceAsync(tx, owner.ToColumn(), size);
        var id = VaultFiles.NewId();
        var now = clock.UnixMs;
        await tx.ExecuteAsync("INSERT INTO vault_blobs (id, wrapped_key, size, state, created_at) VALUES (@id, @key, @size, @state, @now)", new { id, key = Wrap(id), size, state = Uploading, now });
        await tx.ExecuteAsync("INSERT INTO vault_uploads (blob_id, owner, announced, received, touched_at) VALUES (@id, @owner, @size, 0, @now)", new { id, owner = owner.ToColumn(), size, now });
        return new VaultBlob(id, BlobState.Uploading, size, 0, null);
    }

    /// <summary>
    /// Ist für diese Bytes noch Platz, und bleibt den anderen Absendern etwas? Gerechnet wird gegen das, was ohne die eigenen Ankündigungen frei wäre.
    /// </summary>
    private async Task RequireSpaceAsync(DbTx tx, string owner, long size)
    {
        if (files.FreeBytes() is not { } free) return;
        var own = await AnnouncedAsync(tx, owner);
        var usable = free - (inspection.IsWithVault ? promised.Bytes : 0) - (await AnnouncedAsync(tx) - own) - limits.Reserve;
        var left = Math.Min(usable, (long)(usable * limits.OwnerShare)) - own;
        if (OnDisk(size) > left) throw VaultErrors.DiskFull.With(("needed", ToMegabytes(OnDisk(size))), ("free", Math.Max(0, left) >> 20), ("reserve", limits.Reserve >> 20));
    }

    /// <summary>Eine Ankündigung, die zu lange stillstand, zählte nicht mehr mit. Bevor der Upload weitergeht, muss der Platz wieder da sein.</summary>
    private Task ReviveAsync(string blobId, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await stamps.BumpAsync(tx, "vault.space");
        if (await tx.FirstAsync<Announcement>("SELECT owner, announced - received AS open, touched_at FROM vault_uploads WHERE blob_id = @blobId", new { blobId }) is not { } upload || upload.TouchedAt > Forgotten) return;
        await RequireSpaceAsync(tx, upload.Owner, upload.Open);
        await tx.ExecuteAsync("UPDATE vault_uploads SET touched_at = @now WHERE blob_id = @blobId", new { now = clock.UnixMs, blobId });
    }, ct);

    /// <summary>Was seit diesem Zeitpunkt nicht weiterging, zählt nicht mehr.</summary>
    private long Forgotten => (clock.Now - limits.KeepAnnounced).ToUnixTimeMilliseconds();

    public async Task<VaultBlob?> GetAsync(DbSession session, string blobId) => (await session.FirstAsync<Row>(Select, new { blobId }))?.ToBlob();

    public async Task<VaultBlob> AppendAsync(string blobId, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default)
    {
        // Rechnen, bevor andere warten müssen
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(chunk.Span)), sha256, StringComparison.OrdinalIgnoreCase)) throw VaultErrors.ChunkCorrupt.Error();
        return await WithUploadAsync(blobId, async upload =>
        {
            var row = await RequireAsync(blobId, ct);
            var blob = row.ToBlob();
            if (blob.State == BlobState.Erased) throw VaultErrors.Erased.Error();
            if (blob.State != BlobState.Uploading || offset != blob.Received) throw VaultErrors.OffsetMismatch.With(("expected", blob.Received));
            if (chunk.Length > blob.Size - offset) throw VaultErrors.TooMuch.With(("size", blob.Size));
            if (chunk.Length == 0) return blob;
            if (row.TouchedAt <= Forgotten) await ReviveAsync(blobId, ct);
            try
            {
                var writer = Writer(upload, row);
                writer.Append(chunk.Span);
                writer.Flush();
            }
            catch (SealBrokenException ex)
            {
                upload.Close();
                await RestartAsync(upload, row, LastIntact(row), ex);
            }
            catch (Exception ex) when (VaultFiles.IsStorage(ex))
            {
                upload.Close();
                log.LogError("Der Tresor kann nicht schreiben: {Message}", ex.Message);
                throw files.Translate(ex, row.VaultId);
            }
            // Ab hier liegt das Stück auf der Platte. Der Vermerk gehört dazu, auch wenn der Absender gerade aufgelegt hat.
            var received = offset + chunk.Length;
            try
            {
                await db.WriteAsync(tx => tx.ExecuteOneAsync("UPDATE vault_uploads SET received = @received, touched_at = @now WHERE blob_id = @blobId AND received = @offset", new { received, now = clock.UnixMs, blobId, offset }), CancellationToken.None);
            }
            catch
            {
                upload.Close(); // die Datei ist weiter als die Datenbank
                throw;
            }
            return blob with { Received = received };
        }, ct);
    }

    public Task<VaultBlob> SealAsync(string blobId, CancellationToken ct = default) => WithUploadAsync(blobId, async upload =>
    {
        var row = await RequireAsync(blobId, ct);
        var blob = row.ToBlob();
        if (blob.State == BlobState.Sealed) return blob;
        if (blob.State == BlobState.Erased) throw VaultErrors.Erased.Error();
        if (blob.Received < blob.Size) throw VaultErrors.Incomplete.With(("received", blob.Received), ("size", blob.Size));
        string sha256;
        try
        {
            // Nach einem Neustart liest das alles noch einmal, bei vielen Gigabyte über Sekunden. Es läuft deshalb auch zu Ende, wenn der Absender die Geduld verliert; sein nächster Versuch
            // wartet darauf und findet es fertig.
            sha256 = Convert.ToHexStringLower(await Task.Run(() => Writer(upload, row).Complete(CancellationToken.None).Sha256, CancellationToken.None));
        }
        catch (SealBrokenException ex)
        {
            await RestartAsync(upload, row, 0, ex); // irgendwo in der Mitte beschädigt: Davon ist nichts mehr zu trauen
            throw;
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            log.LogError("Der Tresor kann nicht schreiben: {Message}", ex.Message);
            throw files.Translate(ex, row.VaultId);
        }
        finally
        {
            upload.Close();
        }
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteOneAsync("UPDATE vault_blobs SET state = @state, sha256 = @sha256, sealed_at = @now WHERE id = @blobId AND state = @from", new { state = Sealed, sha256, now = clock.UnixMs, blobId, from = Uploading });
            await tx.ExecuteAsync("DELETE FROM vault_uploads WHERE blob_id = @blobId", new { blobId });
        }, CancellationToken.None);
        return blob with { State = BlobState.Sealed, Sha256 = sha256 };
    }, ct);

    public async Task<IVaultContent> OpenForInspectionAsync(string blobId, CancellationToken ct = default) => await OpenAsync(await RequireAsync(blobId, ct), ct);

    public async Task<IVaultContent> OpenForPickupAsync(ReleaseTicket ticket, string fileId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!ticket.IsValid(clock.Now) || ticket.Files.FirstOrDefault(f => f.FileId == fileId) is not { } file) throw ApprovalErrors.NotReleased.With(("reason", "ticket"));
        var row = await RequireAsync(file.BlobId, ct);
        // Freigegeben ist genau dieser Inhalt; steht im Tresor ein anderer, geht nichts hinaus.
        if (row.State == Sealed && (row.Sha256 != file.Sha256 || row.Size != file.Size)) throw await BrokenAsync(row, new SealBrokenException("Der Schein gehört zu einem anderen Inhalt."));
        return await OpenAsync(row, ct);
    }

    public async Task EraseAsync(DbTx tx, string blobId)
    {
        // Erst der Schlüssel: Danach ist die Datei wertlos, auch wenn der Server genau jetzt ausfällt. Die Datei selbst verschwindet nach dem Commit, sonst später im Aufräumdienst.
        if (await tx.ExecuteAsync("UPDATE vault_blobs SET wrapped_key = NULL, state = @state, erased_at = @now WHERE id = @blobId AND state <> @state", new { state = ErasedState, now = clock.UnixMs, blobId }) == 0) return;
        await tx.ExecuteAsync("DELETE FROM vault_uploads WHERE blob_id = @blobId", new { blobId });
        tx.AfterCommit(() => Discard(blobId));
    }

    public async Task<bool> IsReadyAsync(DbSession session) => files.StateOf(await ServerValues.GetAsync(session, VaultFolder.IdName)) == VaultFolderState.Ready;

    public async Task<VaultSpace> SpaceAsync(CancellationToken ct = default)
    {
        var (announced, stored) = await db.ReadAsync(async r => (await AnnouncedAsync(r), await r.ScalarAsync<long>(
            "SELECT CAST(COALESCE(SUM(CASE WHEN b.state = 'sealed' THEN b.size ELSE u.received END), 0) AS BIGINT) FROM vault_blobs b LEFT JOIN vault_uploads u ON u.blob_id = b.id WHERE b.state <> 'erased'")), ct);
        return new VaultSpace(files.FreeBytes() ?? 0, announced, stored);
    }

    /// <summary>Es ist zu wenig Platz, um auch nur einen kleinen Upload zu beginnen.</summary>
    public async Task<bool> IsFullAsync(CancellationToken ct) => files.FreeBytes() is { } free && free - await db.ReadAsync(AnnouncedAsync, ct) < limits.Reserve;

    /// <summary>Schließt Dateien von Uploads, bei denen gerade nichts ankommt.</summary>
    public void CloseIdle()
    {
        List<Upload> idle;
        lock (_uploads)
        {
            var old = Environment.TickCount64 - (long)limits.KeepOpen.TotalMilliseconds;
            idle = [.. _uploads.Values.Where(u => u.Users == 0 && u.UsedAt <= old)];
            // Die ältesten weichen, wenn es zu viele werden.
            idle.AddRange(_uploads.Values.Where(u => u.Users == 0).Except(idle).OrderBy(u => u.UsedAt).Take(Math.Max(0, _uploads.Count - idle.Count - limits.MaxOpen)));
            foreach (var upload in idle) _uploads.Remove(upload.BlobId);
        }
        foreach (var upload in idle) upload.Close();
    }

    public void Dispose()
    {
        lock (_uploads)
        {
            foreach (var upload in _uploads.Values) upload.Close();
            _uploads.Clear();
        }
    }

    /// <summary>Verschlüsselt belegt ein Inhalt etwas mehr: 28 Byte je 64 KB.</summary>
    private static long OnDisk(long size) => size + size / 2048 + 4096;

    private static long ToMegabytes(long bytes) => (bytes + (1 << 20) - 1) >> 20;

    private Task<long> AnnouncedAsync(DbSession session) => session.ScalarAsync<long>("SELECT CAST(COALESCE(SUM(announced - received), 0) AS BIGINT) FROM vault_uploads WHERE touched_at > @Forgotten", new { Forgotten });

    private Task<long> AnnouncedAsync(DbSession session, string owner) =>
        session.ScalarAsync<long>("SELECT CAST(COALESCE(SUM(announced - received), 0) AS BIGINT) FROM vault_uploads WHERE touched_at > @Forgotten AND owner = @owner", new { Forgotten, owner });

    private static string Purpose(string blobId) => "vault.blob:" + blobId;

    private string Wrap(string blobId)
    {
        var key = SealedWriter.NewKey();
        try
        {
            return secrets.Protect(Purpose(blobId), Convert.ToBase64String(key));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private T WithKey<T>(Row row, Func<byte[], T> use)
    {
        var key = Convert.FromBase64String(secrets.Unprotect(Purpose(row.Id), row.WrappedKey ?? throw VaultErrors.Erased.Error()));
        try
        {
            return use(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private async Task<Row> RequireAsync(string blobId, CancellationToken ct) => await db.ReadAsync(r => r.FirstAsync<Row>(Select, new { blobId }), ct) ?? throw CommonErrors.NotFound.Error();

    /// <summary>Schreiber an der Stelle, die in der Datenbank steht: der noch offene oder ein neuer.</summary>
    private SealedWriter Writer(Upload upload, Row row)
    {
        if (upload.Writer?.Length == row.Received) return upload.Writer;
        upload.Close();
        // Auf einem leeren Einhängepunkt entstünde sonst eine Datei, die mit dem Laufwerk wieder verschwindet.
        if (files.StateOf(row.VaultId) != VaultFolderState.Ready) throw new DirectoryNotFoundException("Der Ordner des Tresors fehlt.");
        var path = files.PathOf(row.Id);
        if (row.Received > 0 && !File.Exists(path)) throw new SealBrokenException("Die Datei fehlt.");
        return upload.Writer = WithKey(row, key => File.Exists(path) ? SealedWriter.Resume(path, key, row.Id, row.Received) : SealedWriter.Create(path, key, row.Id));
    }

    /// <summary>
    /// Bis hierher ist die Datei heil. Endet ein Stück mitten in einem Block, schreibt das nächste diesen Block neu; fällt der Server genau dabei aus, fehlt er, und es geht an der Blockgrenze
    /// davor weiter.
    /// </summary>
    private long LastIntact(Row row)
    {
        try
        {
            return WithKey(row, key =>
            {
                using var writer = SealedWriter.Resume(files.PathOf(row.Id), key, row.Id);
                return Math.Min(writer.Length, row.Received);
            });
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            return 0;
        }
    }

    /// <summary>Was vermerkt war, ist nicht mehr ganz da. Der Upload geht weiter vorn weiter; der Absender erfährt es wie jede andere falsche Stelle.</summary>
    private async Task RestartAsync(Upload upload, Row row, long received, SealBrokenException cause)
    {
        if (files.StateOf(row.VaultId) != VaultFolderState.Ready)
        {
            upload.Close();
            throw VaultErrors.FolderUnavailable.Error(); // das Laufwerk ging gerade eben verloren, nicht der Upload
        }
        log.LogWarning("Ein angefangener Upload ist auf der Platte beschädigt und geht bei {Position} statt bei {Received} weiter: {Message}", received, row.Received, cause.Message);
        upload.Close();
        if (received == 0) files.Delete(row.Id);
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE vault_uploads SET received = @received, touched_at = @now WHERE blob_id = @Id", new { received, now = clock.UnixMs, row.Id }), CancellationToken.None);
        throw VaultErrors.OffsetMismatch.With(("expected", received));
    }

    private async Task<IVaultContent> OpenAsync(Row row, CancellationToken ct)
    {
        if (row.State == ErasedState) throw VaultErrors.Erased.Error();
        if (row.State != Sealed) throw VaultErrors.Incomplete.With(("received", row.Received), ("size", row.Size));
        try
        {
            var reader = WithKey(row, key => SealedReader.Open(files.PathOf(row.Id), key, row.Id));
            if (reader.Length == row.Size) return new Content(this, row, reader);
            reader.Dispose();
            throw new SealBrokenException("Die Länge stimmt nicht.");
        }
        catch (Exception ex) when (VaultFiles.IsStorage(ex))
        {
            // Zwischen Nachsehen und Öffnen gelöscht: Das ist kein Schaden.
            if ((await RequireAsync(row.Id, ct)).State == ErasedState) throw VaultErrors.Erased.Error();
            throw await BrokenAsync(row, ex);
        }
    }

    /// <summary>Meldet einen Schaden einmal je Inhalt und Start; mehr hilft niemandem.</summary>
    private async Task<ApiException> BrokenAsync(Row row, Exception cause)
    {
        var blobId = row.Id;
        var error = files.Translate(cause, row.VaultId);
        log.LogError("Ein Inhalt des Tresors ist nicht lesbar: {Message}", cause.Message);
        bool first;
        lock (_reported) first = _reported.Add(blobId);
        if (first && error.Code == VaultErrors.Corrupt.Code)
        {
            await events.WriteAsync(new OperationalEvent("vault", VaultEvents.Corrupt, EventSeverity.Critical) { Error = error.ToInfo(), Subject = await SubjectAsync(blobId), Detail = $"{blobId}: {cause.Message}" });
        }
        return error;
    }

    /// <summary>Der Tresor kennt keine Sendungen; für die Meldung sieht er nach, wem der Inhalt gehört.</summary>
    private Task<EventSubject?> SubjectAsync(string blobId) => db.ReadAsync(async r =>
        await r.FirstAsync<OwnerRow>("SELECT s.id, s.number FROM shipments s JOIN shipment_files f ON f.shipment_id = s.id WHERE f.blob_id = @blobId", new { blobId }) is { } owner ? new EventSubject("shipment", owner.Id, $"W-{owner.Number}") : null);

    private void Discard(string blobId)
    {
        lock (_uploads)
        {
            if (_uploads.TryGetValue(blobId, out var upload))
            {
                upload.Abandoned = true;
                if (upload.Users > 0) return; // der Letzte räumt auf
                _uploads.Remove(blobId);
                upload.Close();
            }
        }
        files.Delete(blobId);
    }

    /// <summary>An einem Upload arbeitet immer nur einer; verschiedene laufen nebeneinander.</summary>
    private async Task<T> WithUploadAsync<T>(string blobId, Func<Upload, Task<T>> work, CancellationToken ct)
    {
        Upload? upload;
        lock (_uploads)
        {
            if (!_uploads.TryGetValue(blobId, out upload)) _uploads[blobId] = upload = new Upload(blobId);
            upload.Users++;
        }
        try
        {
            await upload.Gate.WaitAsync(ct);
            try
            {
                return await work(upload);
            }
            finally
            {
                upload.Gate.Release();
            }
        }
        finally
        {
            var discard = false;
            lock (_uploads)
            {
                upload.UsedAt = Environment.TickCount64;
                if (--upload.Users == 0 && (upload.Writer is null || upload.Abandoned))
                {
                    discard = upload.Abandoned;
                    upload.Close();
                    _uploads.Remove(blobId);
                }
            }
            if (discard) files.Delete(blobId);
            CloseIdle();
        }
    }

    /// <summary>Laufender Upload in diesem Prozess. <see cref="Users"/>, <see cref="UsedAt"/> und <see cref="Abandoned"/> schützt die Sperre der Liste.</summary>
    private sealed class Upload(string blobId)
    {
        public string BlobId { get; } = blobId;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public SealedWriter? Writer { get; set; }
        public int Users { get; set; }
        public long UsedAt { get; set; }
        public bool Abandoned { get; set; }

        public void Close()
        {
            Writer?.Dispose();
            Writer = null;
        }
    }

    /// <summary>Lesbarer Inhalt. Ein Schaden mitten im Lesen wird zum Fehler des Moduls, nie zu falschen Bytes.</summary>
    private sealed class Content(VaultService vault, Row row, SealedReader reader) : IVaultContent
    {
        public long Length => reader.Length;

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            try
            {
                return await reader.ReadAsync(offset, buffer, ct);
            }
            catch (Exception ex) when (VaultFiles.IsStorage(ex))
            {
                throw await vault.BrokenAsync(row, ex);
            }
        }

        public ValueTask DisposeAsync()
        {
            reader.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Announcement
    {
        public string Owner { get; set; } = "";
        public long Open { get; set; }
        public long TouchedAt { get; set; }
    }

    private sealed class OwnerRow
    {
        public string Id { get; set; } = "";
        public long Number { get; set; }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string? WrappedKey { get; set; }
        public long Size { get; set; }
        public string? Sha256 { get; set; }
        public string State { get; set; } = "";
        public long Received { get; set; }
        public long TouchedAt { get; set; }

        /// <summary>Kennung des Tresors, die im Ordner stehen muss.</summary>
        public string? VaultId { get; set; }

        public VaultBlob ToBlob()
        {
            var state = EnumText.Parse<BlobState>(State);
            return new VaultBlob(Id, state, Size, state == BlobState.Uploading ? Received : Size, Sha256);
        }
    }
}
