// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Zustand einer wiederkehrenden Aufgabe.</summary>
public sealed record TaskState
{
    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel der Bezeichnung.</summary>
    public required string LabelKey { get; init; }

    /// <summary>Abstand in Sekunden.</summary>
    public required long IntervalSeconds { get; init; }

    /// <summary><c>idle</c> oder <c>running</c>.</summary>
    public required string State { get; init; }

    /// <summary>Beginn des letzten Laufs.</summary>
    public DateTimeOffset? LastStartedAt { get; init; }

    /// <summary>Ende des letzten Laufs.</summary>
    public DateTimeOffset? LastFinishedAt { get; init; }

    /// <summary>Dauer des letzten Laufs.</summary>
    public long? LastDurationMs { get; init; }

    /// <summary><c>success</c>, <c>failure</c> oder <c>null</c>.</summary>
    public string? LastResult { get; init; }

    /// <summary>Fehlermeldung des letzten Laufs.</summary>
    public string? LastError { get; init; }

    /// <summary>Nächster Lauf.</summary>
    public required DateTimeOffset NextRunAt { get; init; }

    /// <summary>Knoten, auf dem sie läuft.</summary>
    public string? Node { get; init; }
}

/// <summary>Fordert Aufgaben aus anderen Diensten an, ohne den Lauf selbst zu kennen.</summary>
internal static class ScheduledTasks
{
    /// <summary>Die Aufgabe läuft beim nächsten Nachsehen, also nach wenigen Sekunden. Läuft sie gerade, läuft sie danach noch einmal.</summary>
    public static Task RequestAsync(DbTx tx, string name, Clock clock) => tx.ExecuteAsync(
        "INSERT INTO scheduled_tasks (name, next_run_at, requested, running) VALUES (@name, @now, 1, 0) ON CONFLICT (name) DO UPDATE SET requested = 1", new { name, now = clock.UnixMs });
}

/// <summary>Takt der Aufgaben.</summary>
public sealed record TaskTimes
{
    /// <summary>So oft wird nach fälligen Aufgaben gesehen.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>So lange nach dem ersten Start läuft eine neue Aufgabe frühestens.</summary>
    public TimeSpan FirstRun { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Späteste Wiederholung nach einem Fehler.</summary>
    public TimeSpan Retry { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Früheste Wiederholung, wenn der Server bei einer Aufgabe mehrmals ausfiel.</summary>
    public TimeSpan AfterCrash { get; init; } = TimeSpan.FromHours(6);
}

/// <summary>Führt fällige Aufgaben aus, jede zu einer Zeit auf genau einem Knoten.</summary>
internal sealed class TaskRunner(
    Db db, ILeases leases, IAuditLog audit, IEventHub events, Clock clock, NodeInfo node, WorkAttempts attempts, ISettings settings, ITexts texts, IEnumerable<IScheduledTask> tasks, ILogger<TaskRunner> log, TaskTimes? times = null,
    IEventLog? eventLog = null, LeaseTimes? leaseTimes = null)
    : BackgroundService
{
    private readonly TaskTimes _times = times ?? new TaskTimes();
    private readonly TimeSpan _longestLease = (leaseTimes ?? new LeaseTimes()).Longest;
    private readonly IReadOnlyList<IScheduledTask> _tasks = [.. tasks.OrderBy(t => t.Name, StringComparer.Ordinal)];
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Angemeldete Aufgaben.</summary>
    public IReadOnlyList<IScheduledTask> Tasks => _tasks;

    public async Task<IReadOnlyList<TaskState>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsTasks);
        var rows = await db.ReadAsync(LoadAsync, ct);
        return [.. _tasks.Select(t => State(t, rows.GetValueOrDefault(t.Name)))];
    }

    /// <summary>Fordert einen sofortigen Lauf an; ihn übernimmt der erste freie Knoten.</summary>
    public async Task RequestAsync(IAccess access, string name, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsTasks);
        var task = _tasks.FirstOrDefault(t => t.Name == name) ?? throw CommonErrors.NotFound.Error();
        await db.WriteAsync(async tx =>
        {
            if ((await LoadAsync(tx)).GetValueOrDefault(name) is { IsRunning: true }) throw OperationsErrors.TaskRunning.Error();
            await ScheduledTasks.RequestAsync(tx, name, clock);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "task.started") { Target = new AuditTarget("task", task.Name, task.Name) });
        }, ct);
        Wake();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken); // bricht über stoppingToken auch laufende Aufgaben ab
        await Task.WhenAll(_running.Values).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await StartDueAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Fällige Aufgaben konnten nicht gelesen werden: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await ((Task)_wake.WaitAsync(_times.Poll, stoppingToken)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // ist schon geweckt
        }
    }

    private async Task StartDueAsync(CancellationToken stopping)
    {
        var rows = await db.ReadAsync(LoadAsync, stopping);
        var missing = _tasks.Where(t => !rows.ContainsKey(t.Name)).ToList();
        if (missing.Count > 0)
        {
            await db.WriteAsync(async tx =>
            {
                foreach (var task in missing)
                {
                    var first = clock.UnixMs + (long)Math.Min(task.Interval.TotalMilliseconds, _times.FirstRun.TotalMilliseconds);
                    await tx.ExecuteAsync("INSERT INTO scheduled_tasks (name, next_run_at, requested, running) VALUES (@Name, @first, 0, 0) ON CONFLICT (name) DO NOTHING", new { task.Name, first });
                }
            }, stopping);
            rows = await db.ReadAsync(LoadAsync, stopping);
        }
        foreach (var task in _tasks)
        {
            if (rows.TryGetValue(task.Name, out var row) && IsDue(task, row) && !_running.ContainsKey(task.Name)) await StartAsync(task, stopping);
        }
    }

    /// <summary>
    /// Fällig ist auch, was nach der jetzigen Uhr nicht stimmen kann: ein Beginn in der Zukunft oder ein nächster Lauf später, als ihn irgendein Lauf bis jetzt festgelegt
    /// hätte. Dann ging die Uhr einmal vor; ohne diese Prüfung ruhten alle Aufgaben still bis zu jenem Tag.
    /// </summary>
    private bool IsDue(IScheduledTask task, Row row) => row.Requested || row.NextRunAt <= clock.UnixMs || row.NextRunAt > Latest(task).ToUnixTimeMilliseconds() || row.LastStartedAt > clock.Ahead;

    /// <summary>Spätester nächster Lauf, den ein Lauf bis jetzt festlegen konnte.</summary>
    private DateTimeOffset Latest(IScheduledTask task)
    {
        var ahead = clock.Ahead;
        var (regular, crashed) = (task.NextRun(ahead), ahead + _times.AfterCrash);
        return regular > crashed ? regular : crashed;
    }

    private async Task StartAsync(IScheduledTask task, CancellationToken stopping)
    {
        var lease = await leases.TryAcquireAsync($"operations.task:{task.Name}", stopping);
        if (lease is null) return;
        var started = clock.Now;
        var due = false;
        try
        {
            // noch einmal nachsehen: Ein anderer Knoten kann sie gerade erledigt haben
            due = await db.WriteAsync(async tx => await tx.ExecuteAsync(
                """
                UPDATE scheduled_tasks SET running = 1, requested = 0, node = @node, last_started_at = @now
                WHERE name = @Name AND (requested = 1 OR next_run_at <= @now OR next_run_at > @latest OR last_started_at > @ahead)
                """, new { task.Name, node = node.Id, now = started, latest = Latest(task), ahead = clock.Ahead }) == 1, stopping);
        }
        finally
        {
            if (!due) await lease.DisposeAsync();
        }
        if (!due) return;
        events.Publish("tasks", new { name = task.Name, state = "running" });
        // Erst eintragen, dann loslaufen: Eine sehr kurze Aufgabe trüge sich sonst aus, bevor sie eingetragen ist, und liefe nie wieder.
        var run = new Task<Task>(() => RunAsync(task, lease, started, stopping), CancellationToken.None);
        _running[task.Name] = run.Unwrap();
        run.Start(TaskScheduler.Default);
    }

    private async Task RunAsync(IScheduledTask task, ILease lease, DateTimeOffset started, CancellationToken stopping)
    {
        string? error = null;
        var (interrupted, crashed) = (false, false);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping, lease.Lost);
            await attempts.RunAsync(WorkOf(task), () => task.RunAsync(linked.Token), linked.Token);
        }
        catch (ApiException ex) when (ex.Code == OperationsErrors.WorkCrashed.Code)
        {
            // Diesmal nicht; nach einer längeren Pause darf sie es wieder versuchen, denn dann sieht die Arbeit vielleicht anders aus.
            (error, crashed) = (texts.Get((await settings.GetAsync<GeneralSettings>(CancellationToken.None)).DefaultLanguage, ex.Key, ex.Args), true);
            await attempts.ForgetAsync(WorkOf(task), CancellationToken.None);
        }
        catch (Exception ex) when (stopping.IsCancellationRequested || lease.Lost.IsCancellationRequested)
        {
            interrupted = true;
            log.LogInformation("Aufgabe {Task} wurde unterbrochen und wird nachgeholt ({Message}).", task.Name, ex.Message);
        }
        catch (Exception ex)
        {
            error = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
            log.LogError(ex, "Aufgabe {Task} ist gescheitert.", task.Name);
        }
        try
        {
            await FinishAsync(task, lease, started, error, interrupted, crashed);
        }
        catch (Exception ex)
        {
            log.LogWarning("Ergebnis der Aufgabe {Task} konnte nicht gespeichert werden: {Message}", task.Name, ex.Message);
        }
        finally
        {
            await lease.DisposeAsync();
            _running.TryRemove(task.Name, out _);
            events.Publish("tasks", new { name = task.Name, state = "idle" });
        }
    }

    private static string WorkOf(IScheduledTask task) => $"operations.task:{task.Name}";

    private Task FinishAsync(IScheduledTask task, ILease lease, DateTimeOffset started, string? error, bool interrupted, bool crashed)
    {
        var now = clock.Now;
        var next = interrupted ? now : task.NextRun(started);
        if (crashed) next = next > now + _times.AfterCrash ? next : now + _times.AfterCrash;
        else if (error is not null && next > now + _times.Retry) next = now + _times.Retry;
        if (next < now) next = now;
        return db.WriteAsync(async tx =>
        {
            await lease.AssertHeldAsync(tx);
            if (!interrupted && eventLog is not null)
            {
                var failedBefore = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM scheduled_tasks WHERE name = @Name AND last_success = 0", new { task.Name }) > 0;
                if (error is null == failedBefore) // nur der Wechsel ist ein Ereignis, nicht jede Wiederholung
                {
                    await eventLog.AppendAsync(tx, new OperationalEvent("operations", error is null ? "task.recovered" : "task.failed", error is null ? EventSeverity.Info : EventSeverity.Error)
                    {
                        Args = new Dictionary<string, object?> { ["task"] = new { key = $"tasks.{task.Name}" } }, Detail = error, ConditionKey = $"task.failed:{task.Name}", Resolved = error is null,
                    });
                }
            }
            await tx.ExecuteAsync(
                interrupted
                    ? "UPDATE scheduled_tasks SET running = 0, node = NULL, next_run_at = @next WHERE name = @Name"
                    : "UPDATE scheduled_tasks SET running = 0, node = NULL, next_run_at = @next, last_finished_at = @now, last_success = @success, last_error = @error WHERE name = @Name",
                new { task.Name, next, now, success = error is null, error });
        }, CancellationToken.None);
    }

    /// <summary>Zeilen samt der Angabe, ob das Alleinrecht wirklich noch besteht (ein abgestürzter Knoten räumt nicht auf).</summary>
    private async Task<Dictionary<string, Row>> LoadAsync(DbSession session)
    {
        var now = await session.Dialect.NowAsync(session, clock);
        var rows = await session.QueryAsync<Row>(
            """
            SELECT t.*, CASE WHEN t.running = 1 AND EXISTS (SELECT 1 FROM leases l WHERE l.name = 'operations.task:' || t.name AND l.expires_at >= @now AND l.expires_at <= @latest) THEN 1 ELSE 0 END AS is_running
            FROM scheduled_tasks t
            """, new { now, latest = now + (long)_longestLease.TotalMilliseconds });
        return rows.ToDictionary(r => r.Name, StringComparer.Ordinal);
    }

    private TaskState State(IScheduledTask task, Row? row) => new()
    {
        Name = task.Name,
        LabelKey = $"tasks.{task.Name}",
        IntervalSeconds = (long)task.Interval.TotalSeconds,
        State = row?.IsRunning == true ? "running" : "idle",
        LastStartedAt = row?.LastStartedAt,
        LastFinishedAt = row?.LastFinishedAt,
        LastDurationMs = row is { LastStartedAt: { } start, LastFinishedAt: { } end } && end >= start ? (long)(end - start).TotalMilliseconds : null,
        LastResult = row?.LastSuccess switch { true => "success", false => "failure", null => null },
        LastError = row?.LastError,
        NextRunAt = row is null ? clock.Now + _times.FirstRun : DateTimeOffset.FromUnixTimeMilliseconds(row.NextRunAt),
        Node = row?.IsRunning == true ? row.Node : null,
    };

    private sealed class Row
    {
        public string Name { get; set; } = "";
        public long NextRunAt { get; set; }
        public bool Requested { get; set; }
        public bool IsRunning { get; set; }
        public string? Node { get; set; }
        public DateTimeOffset? LastStartedAt { get; set; }
        public DateTimeOffset? LastFinishedAt { get; set; }
        public bool? LastSuccess { get; set; }
        public string? LastError { get; set; }
    }
}
