// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Windfang.Core.Data;

/// <summary>Bringt das Schema beim Start auf den Stand des Programms: jede Migration genau einmal, auch bei mehreren Knoten.</summary>
public sealed class Migrator(Db db, ModuleCatalog modules, Clock clock, ILogger<Migrator> log)
{
    private const string Table = """
        CREATE TABLE IF NOT EXISTS schema_migrations (
            module     TEXT    NOT NULL,
            number     INTEGER NOT NULL,
            name       TEXT    NOT NULL,
            checksum   TEXT    NOT NULL,
            applied_at BIGINT  NOT NULL,
            applied_by TEXT    NOT NULL,
            PRIMARY KEY (module, number)
        )
        """;

    /// <summary>
    /// Führt alle fehlenden Migrationen in einer Transaktion aus und liefert ihre Zahl. Ist die Datenbank neuer als das Programm oder wurde
    /// eine Migration nachträglich geändert, bricht der Start mit <see cref="ConfigurationException"/> ab.
    /// </summary>
    /// <param name="beforeUpgrade">Wird vor der ersten Änderung an einer vorhandenen Datenbank aufgerufen (Sicherung).</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<int> RunAsync(Func<Task>? beforeUpgrade = null, CancellationToken ct = default)
    {
        var (exists, pending) = await db.ReadAsync(async r => !await r.Dialect.TableExistsAsync(r, "schema_migrations")
            ? (false, modules.Migrations)
            : (true, await PendingAsync(r)), ct);
        if (pending.Count == 0) return 0;
        if (exists && beforeUpgrade is not null) await beforeUpgrade();

        // Alle zusammen in einer Transaktion: Scheitert eine, bleibt die Datenbank auf dem alten Stand, und das alte Programm läuft weiter.
        var applied = await db.WriteAsync(async tx =>
        {
            await tx.Dialect.LockSchemaAsync(tx); // ein anderer Knoten kann gerade dasselbe tun
            await tx.ExecuteAsync(Table);
            var open = await PendingAsync(tx);
            foreach (var next in open)
            {
                await tx.ExecuteAsync(next.Sql);
                await tx.ExecuteAsync(
                    "INSERT INTO schema_migrations (module, number, name, checksum, applied_at, applied_by) VALUES (@module, @number, @name, @checksum, @now, @version)",
                    new { module = next.Module, number = next.Number, name = next.Name, checksum = Checksum(next), now = clock.UnixMs, version = ProductInfo.Version });
            }
            return open;
        }, ct);
        foreach (var next in applied) log.LogInformation("Datenbank aktualisiert: {Module} {Number} ({Name})", next.Module, next.Number, next.Name);
        return applied.Count;
    }

    /// <summary>Höchste ausgeführte Nummer je Modul.</summary>
    public static async Task<IReadOnlyList<ModuleSchema>> StateAsync(DbSession session) =>
        await session.QueryAsync<ModuleSchema>("SELECT module, MAX(number) AS number FROM schema_migrations GROUP BY module ORDER BY module");

    private async Task<IReadOnlyList<IMigration>> PendingAsync(DbSession session)
    {
        var done = (await session.QueryAsync<Row>("SELECT module, number, checksum FROM schema_migrations")).ToDictionary(r => (r.Module, r.Number), r => r.Checksum);
        var known = modules.Migrations.ToDictionary(m => (m.Module, m.Number));
        var unknown = done.Keys.Where(k => !known.ContainsKey(k)).Order().ToList();
        if (unknown.Count > 0)
        {
            throw new ConfigurationException(
                $"Die Datenbank ist neuer als dieses Programm ({ProductInfo.Version}): {string.Join(", ", unknown.Select(u => $"{u.Module} {u.Number}"))}. "
                + "Bitte die neuere Fassung von Windfang starten oder eine passende Sicherung zurückspielen.");
        }
        foreach (var (key, checksum) in done)
        {
            if (Checksum(known[key]) != checksum) throw new ConfigurationException($"Migration {key.Module} {key.Number} wurde nachträglich geändert. Migrationen dürfen nur angefügt werden.");
        }
        return [.. modules.Migrations.Where(m => !done.ContainsKey((m.Module, m.Number)))];
    }

    private static string Checksum(IMigration migration) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(migration.Sql.ReplaceLineEndings("\n"))));

    private sealed class Row
    {
        public string Module { get; set; } = "";
        public int Number { get; set; }
        public string Checksum { get; set; } = "";
    }
}

/// <summary>Stand des Schemas eines Moduls.</summary>
public sealed class ModuleSchema
{
    /// <summary>Modul.</summary>
    public string Module { get; set; } = "";

    /// <summary>Höchste ausgeführte Migration.</summary>
    public int Number { get; set; }
}
