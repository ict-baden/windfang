// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>
/// Größe der Datenbank, ohne darauf zu warten: PostgreSQL sieht sich dafür jede Datei an, was unter Last viele Sekunden dauert. Gemessen wird
/// im Hintergrund und höchstens einmal zugleich; bis dahin gilt der letzte Wert.
/// </summary>
internal sealed class DatabaseSize(Func<CancellationToken, Task<long>> measure, Clock clock, ILogger<DatabaseSize> log) : IAsyncDisposable
{
    /// <summary>So lange gilt ein Wert.</summary>
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

    /// <summary>So lange wartet, wer als Erster fragt.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(1);

    private readonly CancellationTokenSource _end = new();
    private readonly Lock _lock = new();
    private Task _running = Task.CompletedTask;
    private (long Bytes, DateTimeOffset At)? _last;

    /// <summary>Letzter bekannter Wert; <c>null</c>, solange die erste Messung läuft oder scheitert.</summary>
    public async Task<long?> GetAsync(CancellationToken ct = default)
    {
        Task running;
        lock (_lock)
        {
            if (_running.IsCompleted && !_end.IsCancellationRequested && (_last is not { } last || clock.Now - last.At >= Fresh)) _running = Task.Run(RunAsync, CancellationToken.None);
            if (_last is { } known) return known.Bytes;
            running = _running;
        }
        await Task.WhenAny(running, Task.Delay(Patience, ct));
        ct.ThrowIfCancellationRequested();
        lock (_lock) return _last?.Bytes;
    }

    private async Task RunAsync()
    {
        try
        {
            var bytes = await measure(_end.Token);
            lock (_lock) _last = (bytes, clock.Now);
        }
        catch (Exception ex)
        {
            if (!_end.IsCancellationRequested) log.LogWarning(ex, "Die Größe der Datenbank ließ sich nicht ermitteln.");
        }
    }

    /// <summary>Bricht eine laufende Messung ab.</summary>
    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        await _running;
        _end.Dispose();
    }
}
