// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Operations;

namespace Windfang.Tests.Operations;

/// <summary>Größe der Datenbank: Niemand wartet auf eine langsame Messung.</summary>
public sealed class DatabaseSizeTests
{
    [Fact]
    public async Task A_slow_measurement_runs_once_and_the_last_value_counts_meanwhile()
    {
        var time = new ShiftedTime();
        var (count, answer) = (0, new TaskCompletionSource<long>());
        await using var size = new DatabaseSize(ct => { var mine = answer.Task; Interlocked.Increment(ref count); return mine.WaitAsync(ct); }, new Clock(time), NullLogger<DatabaseSize>.Instance);
        Assert.Equal([null, null, null], await Task.WhenAll(size.GetAsync(), size.GetAsync(), size.GetAsync()));
        Assert.Equal(1, count);
        answer.SetResult(100);
        while (await size.GetAsync() is null) await Task.Delay(5);

        answer = new TaskCompletionSource<long>();
        time.Advance(DatabaseSize.Fresh / 2);
        Assert.Equal(100, await size.GetAsync());
        Assert.Equal(1, count);
        time.Advance(DatabaseSize.Fresh);
        Assert.Equal(100, await size.GetAsync()); // der alte Wert, während die nächste Messung läuft
        while (Volatile.Read(ref count) < 2) await Task.Delay(5);

        // Scheitert sie, bleibt der alte stehen und die nächste Frage versucht es wieder.
        answer.SetException(new InvalidOperationException("Verbindung weg"));
        answer = new TaskCompletionSource<long>();
        while (Volatile.Read(ref count) < 3) { Assert.Equal(100, await size.GetAsync()); await Task.Delay(5); }
        answer.SetResult(200);
        while (await size.GetAsync() != 200) await Task.Delay(5);
    }

    [Fact]
    public async Task Stopping_the_server_does_not_wait_for_the_measurement()
    {
        var size = new DatabaseSize(async ct => { await Task.Delay(Timeout.Infinite, ct); return 0; }, new Clock(TimeProvider.System), NullLogger<DatabaseSize>.Instance);
        Assert.Null(await size.GetAsync());
        await size.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    }
}
