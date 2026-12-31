// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Windfang.Core.Data;

/// <summary>Abstände für Alleinrechte und Lebenszeichen.</summary>
public sealed record LeaseTimes
{
    /// <summary>So lange gilt ein Alleinrecht ohne Verlängerung.</summary>
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>So oft wird verlängert.</summary>
    public TimeSpan Renewal { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>
    /// So lange nach dem Beginn der letzten gelungenen Verlängerung verlässt sich der Halter auf sein Recht. Der Abstand zu
    /// <see cref="Duration"/> lässt der Arbeit Zeit, aufzuhören, bevor ein anderer Knoten übernehmen darf.
    /// </summary>
    internal TimeSpan Trusted => Duration - Renewal;

    /// <summary>
    /// Später als so weit von jetzt läuft kein gültiges Alleinrecht ab. Steht es doch so da, ging die Uhr beim Eintragen vor, und der Halter ist nicht mehr da: Er hätte es
    /// längst nach der jetzigen Uhr verlängert.
    /// </summary>
    internal TimeSpan Longest => 2 * Duration;
}

/// <summary>
/// Alleinrechte in der Tabelle <c>leases</c>. Ein Takt verlängert alle gehaltenen mit einer Anweisung und meldet den Knoten als lebend.
/// Unabhängig davon hat jedes Alleinrecht eine eigene Uhr: Gelingt die Verlängerung nicht rechtzeitig, weil die Datenbank fehlt oder
/// nicht antwortet, gilt es vor dem Ablauf als verloren.
/// </summary>
internal sealed class Leases(Db db, NodeInfo node, Clock clock, ILogger<Leases> log, LeaseTimes? times = null) : BackgroundService, ILeases
{
    private readonly LeaseTimes _times = times ?? new LeaseTimes();
    private readonly ConcurrentDictionary<string, Lease> _held = new(StringComparer.Ordinal);

    public async Task<ILease?> TryAcquireAsync(string name, CancellationToken ct = default)
    {
        if (_held.ContainsKey(name)) return null; // dieser Knoten hat es schon
        // Vorab lesen: Die meisten Versuche scheitern, und Lesen hält den Schreiber nicht auf.
        var free = await db.ReadAsync(async r =>
        {
            var now = await r.Dialect.NowAsync(r, clock);
            return await r.ScalarAsync<long>("SELECT COUNT(*) FROM leases WHERE name = @name AND expires_at >= @now AND expires_at <= @latest", new { name, now, latest = Latest(now) }) == 0;
        }, ct);
        if (!free) return null;
        var started = Stopwatch.GetTimestamp();
        var fence = await db.WriteAsync(async tx =>
        {
            var now = await tx.Dialect.NowAsync(tx, clock);
            return await tx.ScalarAsync<long?>(
                """
                INSERT INTO leases (name, owner, fence, acquired_at, expires_at) VALUES (@name, @owner, 1, @now, @until)
                ON CONFLICT (name) DO UPDATE SET owner = excluded.owner, fence = leases.fence + 1, acquired_at = excluded.acquired_at, expires_at = excluded.expires_at
                WHERE leases.expires_at < excluded.acquired_at OR leases.expires_at > @latest
                RETURNING fence
                """,
                new { name, owner = node.Id, now, until = now + (long)_times.Duration.TotalMilliseconds, latest = Latest(now) });
        }, ct);
        if (fence is null) return null;
        var lease = new Lease(this, name, fence.Value);
        var handle = lease.TryShare();
        if (!_held.TryAdd(name, lease))
        {
            // Zwei Abläufe dieses Knotens nach einem Verlust: Der ältere Eintrag ist schon verloren und wird ersetzt.
            if (_held.TryGetValue(name, out var old)) old.MarkLost();
            _held[name] = lease;
        }
        lease.Renewed(started);
        return handle;
    }

    public async Task<ILease?> TryShareAsync(string name, CancellationToken ct = default)
    {
        if (Shared(name) is { } shared) return shared;
        // Kommt ein anderer Ablauf dieses Knotens gerade zuvor, steht das Alleinrecht danach schon in der Liste.
        return await TryAcquireAsync(name, ct) ?? Shared(name);
    }

    private long Latest(long now) => now + (long)_times.Longest.TotalMilliseconds;

    private ILease? Shared(string name) => _held.TryGetValue(name, out var lease) && !lease.Lost.IsCancellationRequested ? lease.TryShare() : null;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE leases SET expires_at = 0 WHERE owner = @owner", new { owner = node.Id });
                await tx.ExecuteAsync("DELETE FROM nodes WHERE id = @id", new { id = node.Id });
            }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Alleinrechte konnten beim Beenden nicht zurückgegeben werden ({Message}); sie laufen von selbst ab.", ex.Message);
        }
        foreach (var lease in _held.Values) lease.MarkLost();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // Eine Datenbank, die nicht antwortet, darf den Takt nicht anhalten.
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(_times.Renewal);
                await RenewAsync(limit.Token);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning("Alleinrechte konnten nicht verlängert werden: {Message}", ex.Message);
            }
            try
            {
                await Task.Delay(_times.Renewal, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    internal async Task RenewAsync(CancellationToken ct)
    {
        var mine = _held.Values.ToList();
        var started = Stopwatch.GetTimestamp();
        var kept = await db.WriteAsync(async tx =>
        {
            var now = await tx.Dialect.NowAsync(tx, clock);
            await tx.ExecuteAsync(
                "INSERT INTO nodes (id, version, started_at, seen_at) VALUES (@id, @version, @startedAt, @now) ON CONFLICT (id) DO UPDATE SET seen_at = excluded.seen_at",
                new { id = node.Id, version = ProductInfo.Version, startedAt = node.StartedAt, now });
            await tx.ExecuteAsync("DELETE FROM nodes WHERE seen_at < @old OR seen_at > @latest", new { old = now - (long)TimeSpan.FromDays(1).TotalMilliseconds, latest = Latest(now) });
            return mine.Count == 0
                ? []
                : await tx.QueryAsync<Row>("UPDATE leases SET expires_at = @until WHERE owner = @owner AND name {IN names} AND expires_at > 0 RETURNING name, fence",
                    new { until = now + (long)_times.Duration.TotalMilliseconds, owner = node.Id, names = JsonList.Of(mine.Select(l => l.Name)) });
        }, ct);
        var fences = kept.ToDictionary(r => r.Name, r => r.Fence, StringComparer.Ordinal);
        foreach (var lease in mine)
        {
            if (fences.TryGetValue(lease.Name, out var fence) && fence == lease.Fence) lease.Renewed(started);
            else Lose(lease);
        }
    }

    private void Lose(Lease lease)
    {
        if (_held.TryRemove(new KeyValuePair<string, Lease>(lease.Name, lease))) log.LogWarning("Alleinrecht „{Name}“ ging verloren.", lease.Name);
        lease.MarkLost();
    }

    private async ValueTask ReleaseAsync(Lease lease)
    {
        lease.StopTimer();
        if (!_held.TryRemove(new KeyValuePair<string, Lease>(lease.Name, lease))) return;
        try
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE leases SET expires_at = 0 WHERE name = @Name AND owner = @owner AND fence = @Fence",
                new { lease.Name, owner = node.Id, lease.Fence }));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log.LogWarning("Alleinrecht „{Name}“ konnte nicht zurückgegeben werden ({Message}); es läuft von selbst ab.", lease.Name, ex.Message);
        }
    }

    private sealed class Row
    {
        public string Name { get; set; } = "";
        public long Fence { get; set; }
    }

    /// <summary>Anteil an einem Alleinrecht; der letzte gibt es zurück.</summary>
    private sealed class Share(Lease lease) : ILease
    {
        private int _released;

        public string Name => lease.Name;

        public long Fence => lease.Fence;

        public CancellationToken Lost => lease.Lost;

        public Task AssertHeldAsync(DbTx tx) => _released == 0 ? lease.AssertHeldAsync(tx) : throw new LeaseLostException(Name);

        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _released, 1) == 0 ? lease.ReleaseShareAsync() : ValueTask.CompletedTask;
    }

    private sealed class Lease
    {
        private readonly CancellationTokenSource _lost = new();
        private readonly Leases _owner;
        private readonly Lock _gate = new();
        private int _shares;
        private bool _released;

        public Lease(Leases owner, string name, long fence)
        {
            _owner = owner;
            Name = name;
            Fence = fence;
            // Als Erste angemeldet, läuft also als Letzte: erst aufhören, dann neu vergeben.
            _lost.Token.Register(() => owner.Lose(this));
        }

        public string Name { get; }

        public long Fence { get; }

        public CancellationToken Lost => _lost.Token;

        /// <summary>Stellt die Uhr neu; gerechnet wird ab dem Beginn der Verlängerung, nicht ab ihrer Antwort.</summary>
        public void Renewed(long started)
        {
            var left = _owner._times.Trusted - Stopwatch.GetElapsedTime(started);
            if (left > TimeSpan.Zero) _lost.CancelAfter(left);
            else MarkLost();
        }

        public void MarkLost()
        {
            if (!_lost.IsCancellationRequested) _lost.Cancel();
        }

        public void StopTimer() => _lost.CancelAfter(Timeout.InfiniteTimeSpan);

        public async Task AssertHeldAsync(DbTx tx)
        {
            if (_lost.IsCancellationRequested) throw new LeaseLostException(Name);
            var held = await tx.ExecuteAsync("UPDATE leases SET fence = fence WHERE name = @Name AND fence = @Fence AND expires_at > 0", new { Name, Fence });
            if (held != 1) throw new LeaseLostException(Name);
        }

        /// <summary>Ein weiterer Anteil; <c>null</c>, wenn der letzte schon zurückgegeben ist.</summary>
        public ILease? TryShare()
        {
            lock (_gate)
            {
                if (_released) return null;
                _shares++;
                return new Share(this);
            }
        }

        public ValueTask ReleaseShareAsync()
        {
            lock (_gate)
            {
                if (--_shares > 0) return ValueTask.CompletedTask;
                _released = true;
            }
            return _owner.ReleaseAsync(this);
        }
    }
}

/// <summary>Ein Alleinrecht ist an einen anderen Knoten gegangen; die Arbeit muss sofort enden.</summary>
public sealed class LeaseLostException(string name) : Exception($"Alleinrecht „{name}“ ist verloren.");
