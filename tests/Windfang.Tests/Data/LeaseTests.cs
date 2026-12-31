// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Tests.Data;

/// <summary>Alleinrechte, wenn die Datenbank nicht antwortet: Der Halter muss aufhören, bevor ein anderer Knoten übernehmen darf.</summary>
public sealed class LeaseTests
{
    private static readonly LeaseTimes Short = new() { Duration = TimeSpan.FromSeconds(6), Renewal = TimeSpan.FromSeconds(1.6) };

    [DbTheory]
    public async Task A_lease_is_lost_before_it_expires_when_the_renewal_hangs(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await RunAsync(server, async lease =>
        {
            // Eine fremde Transaktion hält die Zeile bzw. den einzigen Schreiber fest; die Verlängerung wartet und bekommt keine Antwort.
            var release = new TaskCompletionSource();
            var blocked = new TaskCompletionSource();
            var blocking = Task.Run(() => server.Db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE leases SET fence = fence WHERE name = @Name", new { lease.Name });
                blocked.SetResult();
                await release.Task;
            }));
            await blocked.Task;
            return async () =>
            {
                release.SetResult();
                await blocking;
            };
        });
    }

    [DbTheory]
    public async Task A_lease_is_lost_before_it_expires_when_the_renewal_fails(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await RunAsync(server, async _ =>
        {
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("ALTER TABLE leases RENAME TO leases_weg"));
            return () => server.Db.WriteAsync(tx => tx.ExecuteAsync("ALTER TABLE leases_weg RENAME TO leases"));
        });
    }

    [Fact]
    public async Task A_renewed_lease_stays()
    {
        await using var server = await WindfangFixture.StartAsync();
        // Viele Verlängerungen je Dauer: Auch wenn der Rechner einige Sekunden stockt, kommt eine rechtzeitig an
        var times = new LeaseTimes { Duration = TimeSpan.FromSeconds(12), Renewal = TimeSpan.FromSeconds(0.5) };
        var leases = Create(server, times);
        await leases.StartAsync(default);
        await using (var lease = (await leases.TryAcquireAsync("test.arbeit"))!)
        {
            await Task.Delay(times.Duration + TimeSpan.FromSeconds(1));
            Assert.False(lease.Lost.IsCancellationRequested);
            await server.Db.WriteAsync(lease.AssertHeldAsync);
        }
        await leases.StopAsync(default);
    }

    /// <summary>Stromausfall, und danach geht die Uhr nach: Der Halter ist weg, sein Alleinrecht liefe erst in einem Jahr ab.</summary>
    [DbTheory]
    public async Task A_lease_from_the_future_blocks_nobody(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var leases = Create(server);
        await SetAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await leases.TryAcquireAsync("test.arbeit")); // so kann ein gültiges aussehen
        await SetAsync(TimeSpan.FromDays(365));
        await using var lease = await leases.TryAcquireAsync("test.arbeit");
        Assert.Equal(8, lease!.Fence);
        await server.Db.WriteAsync(lease.AssertHeldAsync);

        Task SetAsync(TimeSpan left) => server.Db.WriteAsync(async tx => await tx.ExecuteAsync(
            "INSERT INTO leases (name, owner, fence, acquired_at, expires_at) VALUES ('test.arbeit', 'weg', 7, 0, @until) ON CONFLICT (name) DO UPDATE SET expires_at = excluded.expires_at",
            new { until = await tx.Dialect.NowAsync(tx, server.Get<Clock>()) + (long)left.TotalMilliseconds }));
    }

    private static async Task RunAsync(WindfangFixture server, Func<ILease, Task<Func<Task>>> disturb)
    {
        var leases = Create(server);
        await leases.StartAsync(default);
        var clock = Stopwatch.StartNew();
        var lease = (await leases.TryAcquireAsync("test.arbeit"))!;
        var lost = new TaskCompletionSource<TimeSpan>();
        lease.Lost.Register(() => lost.TrySetResult(clock.Elapsed));
        var repair = await disturb(lease);
        try
        {
            var after = await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.True(after < Short.Duration - TimeSpan.FromSeconds(0.5), $"Erst nach {after.TotalSeconds:0.0} s bemerkt, das Alleinrecht galt {Short.Duration.TotalSeconds:0.0} s.");
        }
        finally
        {
            await repair();
        }
        await Assert.ThrowsAsync<LeaseLostException>(() => server.Db.WriteAsync(lease.AssertHeldAsync));
        await leases.StopAsync(default);
    }

    private static Leases Create(WindfangFixture server, LeaseTimes? times = null) => new(server.Db, new NodeInfo(server.Time), server.Get<Clock>(), NullLogger<Leases>.Instance, times ?? Short);
}
