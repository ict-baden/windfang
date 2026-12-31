// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>
/// Verhindert Absturzschleifen. Manche Fehler beenden den ganzen Prozess, etwa ein voller Stapel; dann läuft kein <c>catch</c> mehr, und nach dem
/// Neustart begänne dieselbe Arbeit von vorn. Deshalb steht vor der Arbeit in der Datenbank, dass sie beginnt, und danach, dass sie endete –
/// gleich wie. Blieb der Vermerk zweimal stehen, wird die Arbeit mit WFG-7022 abgelehnt, bis eine andere Fassung des Servers läuft.
/// </summary>
/// <remarks>
/// Wer schon einmal dabei war, als der Server ausfiel, arbeitet beim nächsten Mal allein: So wird Unbeteiligtes entlastet, und nur die Ursache
/// kommt auf zwei Ausfälle.
/// </remarks>
internal sealed class WorkAttempts(Db db, Clock clock, NodeInfo node, ILogger<WorkAttempts> log)
{
    /// <summary>Nach so vielen Ausfällen bei derselben Arbeit gilt sie als Ursache.</summary>
    public const int MaxCrashes = 2;

    private const int MaxPassed = 10_000;

    /// <summary>Ein Vermerk gilt nur für dieses Programm: Eine neue Fassung kann den Fehler behoben haben.</summary>
    private static readonly string Program = $"{ProductInfo.Version}+{ProductInfo.Commit}";

    private readonly SemaphoreSlim _alone = new(1, 1);
    private readonly AsyncLocal<bool> _isAlone = new();
    private readonly ConcurrentDictionary<string, byte> _passed = new(StringComparer.Ordinal);

    /// <summary>Name des Rechners samt Trennzeichen; dahinter steht je Prozess etwas anderes.</summary>
    private readonly string _machine = node.Id[..(node.Id.LastIndexOf('-') + 1)];

    /// <summary>Der Aufrufer arbeitet gerade allein; er darf auf nichts warten, was andere Verdächtige belegen.</summary>
    public bool IsAlone => _isAlone.Value;

    /// <summary>
    /// Führt Arbeit aus, die immer nur einer zugleich tut (unter einem Alleinrecht). Jeder stehengebliebene Vermerk eines anderen Prozesses ist
    /// deshalb ein Ausfall.
    /// </summary>
    public Task<T> RunAsync<T>(string name, Func<Task<T>> work, CancellationToken ct) => RunAsync(name, "", work, ct);

    /// <inheritdoc cref="RunAsync{T}(string, Func{Task{T}}, CancellationToken)"/>
    public Task RunAsync(string name, Func<Task> work, CancellationToken ct) => RunAsync(name, "", async () => { await work(); return true; }, ct);

    /// <summary>
    /// Führt Arbeit an einem Inhalt aus, die mehrere zugleich tun dürfen, auch auf mehreren Rechnern. Als Ausfall zählt hier nur, was ein früherer
    /// Prozess dieses Rechners stehen ließ. Was in diesem Prozess schon einmal gutging, wird nicht mehr vermerkt.
    /// </summary>
    public async Task<T> RunSharedAsync<T>(string name, Func<Task<T>> work, CancellationToken ct)
    {
        if (_passed.ContainsKey(name)) return await work();
        var result = await RunAsync(name, _machine, work, ct);
        if (_passed.Count >= MaxPassed) _passed.Clear();
        _passed[name] = 0;
        return result;
    }

    /// <summary>Lässt etwas, das schon einmal bei einem Ausfall dabei war, allein arbeiten.</summary>
    public async Task<T> AloneAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        if (_isAlone.Value) return await work(); // gehört zu etwas, das schon allein ist
        await _alone.WaitAsync(ct);
        try
        {
            _isAlone.Value = true; // gilt nur für diesen Aufruf und was er aufruft
            return await work();
        }
        finally
        {
            _alone.Release();
        }
    }

    /// <summary>Vergisst frühere Ausfälle: Die Arbeit darf es wieder versuchen.</summary>
    public Task ForgetAsync(string name, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM work_attempts WHERE name = @name", new { name }), ct);

    private async Task<T> RunAsync<T>(string name, string machine, Func<Task<T>> work, CancellationToken ct)
    {
        var crashes = (int)await db.ReadAsync(r => r.ScalarAsync<long>(
            "SELECT COUNT(DISTINCT node) FROM work_attempts WHERE name = @name AND program = @Program AND node <> @self AND substr(node, 1, @length) = @machine",
            new { name, Program, self = node.Id, length = machine.Length, machine }), ct);
        if (crashes >= MaxCrashes)
        {
            log.LogError("„{Work}“ wird nicht mehr versucht: Dabei ist der Server {Count}-mal ausgefallen.", name, crashes);
            throw OperationsErrors.WorkCrashed.With(("count", crashes));
        }
        return crashes == 0 ? await MarkedAsync(name, work, ct) : await AloneAsync(() => MarkedAsync(name, work, ct), ct);
    }

    private async Task<T> MarkedAsync<T>(string name, Func<Task<T>> work, CancellationToken ct)
    {
        var id = Ids.New();
        await db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO work_attempts (id, name, node, program, started_at) VALUES (@id, @name, @node, @Program, @now)", new { id, name, node = node.Id, Program, now = clock.UnixMs }), ct);
        try
        {
            return await work();
        }
        finally
        {
            // Auch wenn gerade angehalten wird: Ein Vermerk, der stehen bleibt, zählt nach dem Neustart als Ausfall.
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM work_attempts WHERE id = @id", new { id }), limit.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException || db.IsUnavailable(ex))
            {
                log.LogWarning("Das Ende von „{Work}“ ließ sich nicht vermerken: {Message}", name, ex.Message);
            }
        }
    }
}

/// <summary>Vergisst alte Vermerke über begonnene Arbeit.</summary>
internal sealed class WorkAttemptsCleanupTask(Db db, Clock clock) : IScheduledTask
{
    public string Name => "operations.attempts.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public Task RunAsync(CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM work_attempts WHERE started_at < @old", new { old = clock.Now.AddDays(-90) }), ct);
}
