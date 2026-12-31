// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using Windfang.Core.Operations;

namespace Windfang.Core.Data;

/// <summary>Stände in der Tabelle <c>stamps</c>.</summary>
internal sealed class Stamps : IStamps
{
    public async Task<long> BumpAsync(DbTx tx, string name) =>
        await tx.ScalarAsync<long>("INSERT INTO stamps (name, value) VALUES (@name, 1) ON CONFLICT (name) DO UPDATE SET value = stamps.value + 1 RETURNING value", new { name });

    public async Task<long> GetAsync(DbSession session, string name) =>
        await session.ScalarAsync<long>("SELECT value FROM stamps WHERE name = @name", new { name });
}

/// <summary>Einzelne Werte des Servers, die keine Einstellung sind (Tabelle <c>server_values</c>).</summary>
public static class ServerValues
{
    /// <summary>Liest einen Wert.</summary>
    public static Task<string?> GetAsync(DbSession session, string name) =>
        session.ScalarAsync<string>("SELECT value FROM server_values WHERE name = @name", new { name });

    /// <summary>Setzt einen Wert.</summary>
    public static Task SetAsync(DbTx tx, string name, string value, Clock clock) => tx.ExecuteAsync(
        "INSERT INTO server_values (name, value, updated_at) VALUES (@name, @value, @now) ON CONFLICT (name) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at",
        new { name, value, now = clock.UnixMs });
}

/// <summary>Inhaltsspeicher in der Datenbank, gepackt, wenn es sich lohnt.</summary>
internal sealed class ContentStore(Db db, Clock clock, IEnumerable<ContentReference> references) : IContentStore
{
    private const string Raw = "raw";
    private const string Brotli = "br";
    private readonly IReadOnlyList<ContentReference> _references = [.. references.Distinct()];

    public PreparedContent Prepare(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (bytes.Length >= 512)
        {
            var most = bytes.Length - bytes.Length / 10; // unter 10 % Ersparnis lohnt das Entpacken nicht
            // Große Inhalte schrumpfen meist stark: erst mit einem kleinen Puffer versuchen statt mit 80 MB.
            foreach (var size in bytes.Length > 4 * 1024 * 1024 ? [bytes.Length / 8, most] : new[] { most })
            {
                var buffer = new byte[size];
                if (BrotliEncoder.TryCompress(bytes, buffer, out var written, quality: 4, window: 22)) return new PreparedContent(sha, bytes.Length, Brotli, buffer[..written]);
            }
        }
        return new PreparedContent(sha, bytes.Length, Raw, bytes);
    }

    public async Task<string> PutAsync(DbTx tx, PreparedContent content)
    {
        // Vorhandenes nur „anfassen“: So löscht das Aufräumen nichts, worauf gerade ein neuer Verweis entsteht.
        var touched = await tx.ExecuteAsync("UPDATE content SET touched_at = @now WHERE sha256 = @sha", new { now = clock.UnixMs, sha = content.Sha256 });
        if (touched == 0)
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO content (sha256, size, encoding, bytes, touched_at) VALUES (@sha, @size, @encoding, @bytes, @now)
                ON CONFLICT (sha256) DO UPDATE SET touched_at = excluded.touched_at
                """,
                new { sha = content.Sha256, size = content.Size, encoding = content.Encoding, bytes = content.Stored, now = clock.UnixMs });
        }
        return content.Sha256;
    }

    public Task<string> PutAsync(DbTx tx, byte[] bytes) => PutAsync(tx, Prepare(bytes));

    public Task<byte[]?> GetAsync(string sha256, CancellationToken ct = default) => db.ReadAsync(r => GetAsync(r, sha256), ct);

    public async Task<byte[]?> GetAsync(DbSession session, string sha256)
    {
        var row = await session.FirstAsync<Row>("SELECT sha256, size, encoding, bytes FROM content WHERE sha256 = @sha256", new { sha256 });
        return row is null ? null : Open(row);
    }

    public async Task<IReadOnlyDictionary<string, byte[]>> GetManyAsync(DbSession session, IReadOnlyCollection<string> sha256)
    {
        var found = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        if (sha256.Count == 0) return found;
        foreach (var row in await session.QueryAsync<Row>("SELECT sha256, size, encoding, bytes FROM content WHERE sha256 {IN list}", new { list = JsonList.Of(sha256) })) found[row.Sha256] = Open(row);
        return found;
    }

    public async Task<ContentUsage> UsageAsync(CancellationToken ct = default)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<UsageRow>("SELECT COUNT(*) AS objects, CAST(COALESCE(SUM(LENGTH(bytes)), 0) AS BIGINT) AS bytes FROM content"), ct);
        return new ContentUsage(row!.Objects, row.Bytes);
    }

    public async Task<int> CleanupAsync(TimeSpan grace, CancellationToken ct = default)
    {
        var unused = string.Concat(_references.Select(r => $" AND NOT EXISTS (SELECT 1 FROM {Name(r.Table)} r WHERE r.{Name(r.Column)} = content.sha256)"));
        var cutoff = clock.UnixMs - (long)grace.TotalMilliseconds;
        var total = 0;
        while (true)
        {
            // in kleinen Portionen, damit der Schreiber nicht lange belegt ist
            var candidates = await db.ReadAsync(r => r.QueryAsync<string>($"SELECT sha256 FROM content WHERE touched_at < @cutoff{unused} LIMIT 200", new { cutoff }), ct);
            if (candidates.Count == 0) return total;
            var deleted = await db.WriteAsync(tx => tx.ExecuteAsync($"DELETE FROM content WHERE sha256 {{IN ids}} AND touched_at < @cutoff{unused}",
                new { ids = JsonList.Of(candidates), cutoff }), ct);
            if (deleted == 0) return total; // inzwischen alle wieder in Benutzung
            total += deleted;
        }
    }

    private static byte[] Open(Row row)
    {
        var bytes = row.Encoding switch
        {
            Raw => row.Bytes,
            Brotli => Unpack(row.Bytes, row.Size),
            _ => throw new InvalidDataException($"Inhalt {row.Sha256} ist mit „{row.Encoding}“ gepackt; diese Fassung kennt das nicht."),
        };
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.Sha256) throw new InvalidDataException($"Inhalt {row.Sha256} ist beschädigt (Prüfsumme stimmt nicht).");
        return bytes;
    }

    private static byte[] Unpack(byte[] packed, long size)
    {
        var bytes = new byte[size];
        if (!BrotliDecoder.TryDecompress(packed, bytes, out var written) || written != size) throw new InvalidDataException("Gepackter Inhalt ist beschädigt.");
        return bytes;
    }

    private static string Name(string identifier) =>
        identifier.Length > 0 && identifier.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
            ? identifier
            : throw new InvalidOperationException($"Ungültiger Tabellen- oder Spaltenname „{identifier}“.");

    private sealed class Row
    {
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public string Encoding { get; set; } = "";
        public byte[] Bytes { get; set; } = [];
    }

    private sealed class UsageRow
    {
        public long Objects { get; set; }
        public long Bytes { get; set; }
    }
}

/// <summary>Räumt täglich Inhalte weg, auf die nichts mehr verweist.</summary>
internal sealed class ContentCleanupTask(IContentStore content) : IScheduledTask
{
    public string Name => "data.content.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct) => await content.CleanupAsync(TimeSpan.FromDays(1), ct);
}

/// <summary>Hält die Statistik von SQLite frisch und die WAL-Datei klein.</summary>
internal sealed class OptimizeTask(Dialect dialect) : IScheduledTask
{
    public string Name => "data.optimize";

    public TimeSpan Interval => TimeSpan.FromHours(6);

    public async Task RunAsync(CancellationToken ct)
    {
        if (dialect is SqliteDialect sqlite) await sqlite.OptimizeAsync(ct);
    }
}
