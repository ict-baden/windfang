// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;

namespace Windfang.Core.Security;

/// <summary>
/// Begrenzt Fehlversuche je Schlüssel (Adresse, Konto) in einem gleitenden Fenster. Ein Versuch wird vor der Prüfung gebucht und bei
/// Erfolg zurückgegeben; so zählen auch gleichzeitig laufende Versuche.
/// </summary>
internal sealed class Throttle(Clock clock, TimeSpan window)
{
    private const int MaxKeys = 50_000;
    private readonly ConcurrentDictionary<string, Queue<long>> _attempts = new(StringComparer.Ordinal);

    /// <summary>Bucht einen Versuch; bei Überschreitung 429 mit Wartezeit.</summary>
    public Attempt Enter(string key, int limit) => Book(key, limit, out var attempt) is not { } wait ? attempt : throw CommonErrors.TooManyRequests.With(("retryAfter", wait));

    /// <summary>Bucht einen Versuch, wenn die Grenze noch nicht erreicht ist.</summary>
    public bool TryEnter(string key, int limit) => Book(key, limit, out _) is null;

    /// <summary>Bucht oder liefert die Sekunden, die noch zu warten sind.</summary>
    private int? Book(string key, int limit, out Attempt attempt)
    {
        attempt = new Attempt(this, null, 0);
        if (limit <= 0) return null;
        if (_attempts.Count > MaxKeys) Prune();
        var now = clock.UnixMs;
        while (true)
        {
            var queue = _attempts.GetOrAdd(key, _ => new Queue<long>());
            lock (queue)
            {
                if (!_attempts.TryGetValue(key, out var current) || !ReferenceEquals(current, queue)) continue; // gerade ausgeräumt
                Drop(queue, now);
                if (queue.Count >= limit) return Math.Max(1, (int)Math.Ceiling((queue.Peek() + window.TotalMilliseconds - now) / 1000));
                queue.Enqueue(now);
                attempt = new Attempt(this, key, now);
                return null;
            }
        }
    }

    private void Return(string key, long time)
    {
        if (!_attempts.TryGetValue(key, out var queue)) return;
        lock (queue)
        {
            var rest = queue.ToList();
            if (!rest.Remove(time)) return;
            queue.Clear();
            foreach (var item in rest) queue.Enqueue(item);
        }
    }

    private void Drop(Queue<long> queue, long now)
    {
        while (queue.TryPeek(out var oldest) && now - oldest >= window.TotalMilliseconds) queue.Dequeue();
    }

    private void Prune()
    {
        var now = clock.UnixMs;
        foreach (var (key, queue) in _attempts)
        {
            lock (queue)
            {
                Drop(queue, now);
                if (queue.Count == 0) _attempts.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Gebuchter Versuch.</summary>
    internal readonly struct Attempt(Throttle owner, string? key, long time)
    {
        /// <summary>War erfolgreich und zählt nicht.</summary>
        public void Succeeded()
        {
            if (key is not null) owner.Return(key, time);
        }
    }
}
