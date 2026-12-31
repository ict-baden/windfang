// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Runtime.InteropServices;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Angaben zum laufenden Server.</summary>
public sealed record SystemInfo
{
    /// <summary>Version.</summary>
    public required string Version { get; init; }

    /// <summary>Commit.</summary>
    public string? Commit { get; init; }

    /// <summary>Laufzeit.</summary>
    public required string Runtime { get; init; }

    /// <summary>Betriebssystem.</summary>
    public required string Os { get; init; }

    /// <summary>Prozessorart.</summary>
    public required string Architecture { get; init; }

    /// <summary>Startzeit dieses Knotens.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Dieser Knoten.</summary>
    public required string Node { get; init; }

    /// <summary>Alle Knoten.</summary>
    public required IReadOnlyList<SystemNode> Nodes { get; init; }

    /// <summary>Datenbank.</summary>
    public required SystemDatabase Database { get; init; }

    /// <summary>Inhaltsspeicher.</summary>
    public required ContentUsage Content { get; init; }

    /// <summary>Uhrzeit des Servers.</summary>
    public required DateTimeOffset Now { get; init; }

    /// <summary>Letzte Sicherung mit <c>windfang backup</c>; Sicherungen der Datenbank durch andere Programme kennt der Server nicht.</summary>
    public DateTimeOffset? LastBackupAt { get; init; }

    /// <summary>Freier Platz am Datenordner.</summary>
    public long? DataFolderFreeBytes { get; init; }
}

/// <summary>Knoten mit letztem Lebenszeichen.</summary>
public sealed record SystemNode(string Id, DateTimeOffset StartedAt, DateTimeOffset SeenAt, string Version);

/// <summary>Angaben zur Datenbank; <see cref="SizeBytes"/> ist leer, solange die erste Messung läuft, und sonst höchstens einige Minuten alt.</summary>
public sealed record SystemDatabase(string Kind, string Version, long? SizeBytes, IReadOnlyList<ModuleSchema> Schema);

/// <summary>Sammelt die Angaben für die Systemseite.</summary>
internal sealed class SystemInfoService(Db db, DatabaseSize databaseSize, IContentStore content, DataFolder folder, NodeInfo node, Clock clock)
{
    public async Task<SystemInfo> GetAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSystem);
        var usage = await content.UsageAsync(ct);
        var size = await databaseSize.GetAsync(ct);
        return await db.ReadAsync(async r => new SystemInfo
        {
            Version = ProductInfo.Version,
            Commit = ProductInfo.Commit,
            Runtime = RuntimeInformation.FrameworkDescription,
            Os = RuntimeInformation.OSDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            StartedAt = node.StartedAt,
            Node = node.Id,
            Nodes = [.. (await r.QueryAsync<NodeRow>("SELECT id, started_at, seen_at, version FROM nodes ORDER BY started_at, id")).Select(n => new SystemNode(n.Id, n.StartedAt, n.SeenAt, n.Version))],
            Database = new SystemDatabase(r.Dialect.Kind == DatabaseKind.Sqlite ? "sqlite" : "postgresql", await r.Dialect.VersionAsync(r), size, await Migrator.StateAsync(r)),
            Content = usage,
            Now = clock.Now,
            LastBackupAt = At(await r.ScalarAsync<long?>("SELECT MAX(at) FROM audit_log WHERE area = 'operations' AND action = 'backup.created' AND success = 1 AND at <= @ahead", new { ahead = clock.Ahead })),
            DataFolderFreeBytes = FoundationNotices.FreeBytes(folder.Root),
        }, ct);
    }

    private static DateTimeOffset? At(long? ms) => ms is { } value ? DateTimeOffset.FromUnixTimeMilliseconds(value) : null;

    private sealed class NodeRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset SeenAt { get; set; }
        public string Version { get; set; } = "";
    }
}

/// <summary>Messwerte des Fundaments.</summary>
internal sealed class FoundationMetrics(Db db, DatabaseSize databaseSize, NodeInfo node, Clock clock, DataFolder folder) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        writer.Gauge("windfang_info", "Version information.", 1, ("version", ProductInfo.Version), ("node", node.Id));
        writer.Gauge("windfang_uptime_seconds", "Seconds since this node started.", (clock.Now - node.StartedAt).TotalSeconds);
        writer.Gauge("windfang_process_memory_bytes", "Working set of the server process.", process.WorkingSet64);
        writer.Counter("windfang_process_cpu_seconds_total", "Processor time used by the server process.", process.TotalProcessorTime.TotalSeconds);
        writer.Counter("windfang_db_writes_total", "Committed write transactions.", db.Writes);
        writer.Counter("windfang_db_write_retries_total", "Write transactions repeated after a conflict.", db.Retries);
        writer.Counter("windfang_db_write_seconds_total", "Time spent in write transactions.", db.WriteTime.TotalSeconds);
        if (FoundationNotices.FreeBytes(folder.Root) is { } free) writer.Gauge("windfang_data_folder_free_bytes", "Free space where the data folder is stored.", free);
        if (await databaseSize.GetAsync(ct) is { } size) writer.Gauge("windfang_db_size_bytes", "Size of the database, measured every few minutes.", size);
        var (nodes, failed) = await db.ReadAsync(async r => (
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM nodes WHERE seen_at > @alive", new { alive = clock.Now.AddMinutes(-1) }),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM scheduled_tasks WHERE last_success = 0")), ct);
        writer.Gauge("windfang_nodes", "Nodes seen within the last minute.", nodes);
        writer.Gauge("windfang_tasks_failed", "Scheduled tasks whose last run failed.", failed);
    }
}
