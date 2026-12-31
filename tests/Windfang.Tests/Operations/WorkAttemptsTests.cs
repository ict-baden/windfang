// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Arbeit, die den ganzen Prozess beendet, darf nach dem Neustart nicht endlos von vorn beginnen.</summary>
public sealed class WorkAttemptsTests
{
    [DbTheory]
    public async Task Work_that_took_the_server_down_twice_is_refused(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var attempts = server.Get<WorkAttempts>();
        Assert.Equal(7, await attempts.RunAsync("probe", () => Task.FromResult(7), default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => attempts.RunAsync("probe", () => Task.FromException(new InvalidOperationException()), default));
        Assert.Equal(0, await MarksAsync(server, "probe")); // wer einen Fehler meldet, ist nicht abgestürzt

        await CrashAsync(server, "probe");
        Assert.Equal(1, await attempts.RunAsync("probe", () => Task.FromResult(1), default));
        await CrashAsync(server, "probe");
        var ran = false;
        var error = await attempts.RunAsync("probe", () => { ran = true; return Task.CompletedTask; }, default).Throws(OperationsErrors.WorkCrashed);
        Assert.Equal((2, false), ((int)error.Args["count"]!, ran));
        Assert.Equal(1, await attempts.RunAsync("andere", () => Task.FromResult(1), default));

        // Eine neue Fassung des Servers kann den Fehler behoben haben.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE work_attempts SET program = '0.0.1+alt'"));
        Assert.Equal(1, await attempts.RunAsync("probe", () => Task.FromResult(1), default));
    }

    [Fact]
    public async Task Suspects_work_one_after_another_and_may_nest()
    {
        await using var server = await WindfangFixture.StartAsync();
        var attempts = server.Get<WorkAttempts>();
        foreach (var name in new[] { "a", "b", "innen" }) await CrashAsync(server, name);
        int running = 0, most = 0;
        await Task.WhenAll(new[] { "a", "b" }.Select(name => attempts.RunAsync(name, async () =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            await attempts.RunSharedAsync("innen", async () => { await Task.Delay(50); return true; }, default);
            Interlocked.Decrement(ref running);
        }, default))).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(1, most);
        Assert.False(attempts.IsAlone);
    }

    [DbTheory]
    public async Task Work_on_another_computer_is_no_crash(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        for (var i = 0; i < 2; i++) await CrashAsync(server, "inhalt");
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE work_attempts SET node = 'anderer-rechner-' || id"));
        Assert.Equal(1, await server.Get<WorkAttempts>().RunSharedAsync("inhalt", () => Task.FromResult(1), default)); // dort kann gerade jemand dasselbe ansehen
        await server.Get<WorkAttempts>().RunAsync("inhalt", () => Task.FromResult(1), default).Throws(OperationsErrors.WorkCrashed); // unter einem Alleinrecht nicht
    }

    [DbTheory]
    public async Task A_task_that_took_the_server_down_pauses(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        for (var i = 0; i < 2; i++) await CrashAsync(server, "operations.task:test.absturz");
        var runs = 0;
        await server.RestartAsync(null, s => s.AddSingleton<IScheduledTask>(new Crashing(() => runs++)).AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(20), FirstRun = TimeSpan.Zero }));
        var tasks = server.Get<TaskRunner>();
        var state = await UntilAsync(async () => (await tasks.ListAsync(server.System)).Single(t => t.Name == "test.absturz"), t => t.LastResult is not null);
        Assert.Equal((0, "failure"), (runs, state.LastResult));
        Assert.Contains("2-mal", state.LastError, StringComparison.Ordinal);
        Assert.True(state.NextRunAt > server.Time.GetUtcNow().AddHours(5), "wartet länger als sonst");
        server.Time.Advance(TimeSpan.FromHours(7));
        await UntilAsync(async () => (await tasks.ListAsync(server.System)).Single(t => t.Name == "test.absturz"), t => t.LastResult == "success");
        Assert.Equal(1, runs);
    }

    /// <summary>Hinterlässt, was ein Server zurücklässt, der mitten in dieser Arbeit ausfiel: Die Arbeit beginnt in einem anderen Prozess und endet nie.</summary>
    internal static async Task CrashAsync(WindfangFixture server, string name)
    {
        var died = new WorkAttempts(server.Db, server.Get<Clock>(), new NodeInfo(server.Time), NullLogger<WorkAttempts>.Instance);
        var started = new TaskCompletionSource();
        _ = died.RunSharedAsync(name, () =>
        {
            started.SetResult();
            return new TaskCompletionSource<bool>().Task;
        }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static Task<long> MarksAsync(WindfangFixture server, string name) => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM work_attempts WHERE name = @name", new { name }));

    private static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done)
    {
        for (var i = 0; ; i++)
        {
            var value = await read();
            if (done(value)) return value;
            if (i > 600) Assert.Fail($"Zu lange gewartet: {value}");
            await Task.Delay(50);
        }
    }

    private sealed class Crashing(Action run) : IScheduledTask
    {
        public string Name => "test.absturz";

        public TimeSpan Interval => TimeSpan.FromMinutes(1);

        public Task RunAsync(CancellationToken ct)
        {
            run();
            return Task.CompletedTask;
        }
    }
}
