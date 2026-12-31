// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Inspection;

/// <summary>Weckt die Warteschlange: neue Arbeit, ein wieder bereiter Scanner, neue Signaturen.</summary>
internal sealed class InspectionSignal
{
    private readonly SemaphoreSlim _wake = new(0, 1);

    public void Wake()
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

    public Task WaitAsync(TimeSpan longest, CancellationToken ct) => ((Task)_wake.WaitAsync(longest, ct)).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}

/// <summary>
/// Die eingerichteten Scanner dieses Servers: je Scanner ein Objekt für die ganze Laufzeit. Probt sie beim Start, nach jeder Änderung und täglich, fragt ihren Zustand ab und schreibt mit, was sich
/// ändert. Wer eine Datei prüft, bekommt die Scanner nur von hier.
/// </summary>
internal sealed class ScannerPool(Db db, IScannerFactory factory, IEventHub events, IEventLog eventLog, Clock clock, InspectionSignal signal, ILogger<ScannerPool> log, InspectionTimes? times = null) : BackgroundService
{
    /// <summary>Die Einstellungen passen nicht mehr zu diesem Server, z. B. fehlt das Programm in <c>windfang.json</c>.</summary>
    public const string Misconfigured = "scanner.settings";

    /// <summary>So oft schreibt eine unveränderte Abfrage ihre Zeit mit.</summary>
    private static readonly TimeSpan Noted = TimeSpan.FromMinutes(5);

    /// <summary>Ausfälle, die sich von selbst geben können; danach wird bald wieder geprobt.</summary>
    private static readonly HashSet<string> Passing = [ScannerReasons.Unreachable, ScannerReasons.Disconnected, ScannerReasons.Inactive, ScannerReasons.SourceFailed, ScannerReasons.Failed, ScannerReasons.SignaturesUnknown];

    private readonly InspectionTimes _times = times ?? new InspectionTimes();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sync = new(1), _wake = new(0, 1);
    private readonly DateTimeOffset _started = clock.Now;

    // ---------- Für die Prüfung ----------

    /// <summary>Scanner zu diesen Zeilen, genau mit diesen Einstellungen. <c>null</c>: Er lässt sich nicht bauen, die Datei gilt also als nicht geprüft.</summary>
    public async Task<IReadOnlyList<IScanner?>> GetAsync(IReadOnlyList<ScannerRow> rows, CancellationToken ct)
    {
        var known = rows.Select(Find).ToList();
        if (known.Contains(null))
        {
            await SyncAsync(ct);
            known = [.. rows.Select(Find)];
        }
        return [.. known.Select(e => e?.Scanner)];

        Entry? Find(ScannerRow row)
        {
            lock (_entries) return _entries.TryGetValue(row.Id, out var entry) && entry.Fits(row) ? entry : null;
        }
    }

    /// <summary>
    /// Wartet kurz nach dem Start, bis die ersten Proben vorbei sind. Sonst stünde jede Sendung, die währenddessen ankommt, erst einmal als „technisch angehalten“ da.
    /// </summary>
    public async Task FirstProbesAsync(CancellationToken ct)
    {
        await SyncAsync(ct);
        List<Task> first;
        lock (_entries) first = [.. _entries.Values.Where(e => e.Row is { Enabled: true, Required: true } && e.Scanner is not null).Select(e => e.First.Task)];
        var left = _started + _times.FirstProbes - clock.Now;
        if (left > _times.FirstProbes) left = _times.FirstProbes;
        if (first.TrueForAll(t => t.IsCompleted) || left <= TimeSpan.Zero) return;
        Wake();
        await Task.WhenAll(first).WaitAsync(left, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Bringt alle Scanner auf den Stand der jetzigen Uhr, ohne auf den Takt zu warten: für Beispieldaten, deren Uhr springt, und für die Befehlszeile.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        await SyncAsync(ct);
        foreach (var entry in Enabled())
        {
            if (NeedsProbes(entry, _times.Probes * 1.5)) await ProbeAsync(entry, ct);
            else await PollAsync(entry, ct);
        }
    }

    /// <summary>Läuft gerade ein Test an diesem Scanner?</summary>
    public bool IsTesting(string id)
    {
        lock (_entries) return _entries.TryGetValue(id, out var entry) && entry.Probing;
    }

    /// <summary>Alle Proben an einem Scanner, auch an einem abgeschalteten. Wirft <see cref="InspectionErrors.TestRunning"/>, wenn schon welche laufen.</summary>
    public async Task TestAsync(string id, CancellationToken ct)
    {
        await SyncAsync(ct);
        Entry entry;
        lock (_entries) entry = _entries.GetValueOrDefault(id) ?? throw CommonErrors.NotFound.Error();
        if (!await ProbeAsync(entry, ct)) throw InspectionErrors.TestRunning.Error();
    }

    /// <summary>Beginnt die Proben und kehrt gleich zurück; das Ergebnis meldet das Thema <c>scanners</c>.</summary>
    public async Task StartTestAsync(string id, CancellationToken ct)
    {
        await SyncAsync(ct);
        Entry entry;
        lock (_entries) entry = _entries.GetValueOrDefault(id) ?? throw CommonErrors.NotFound.Error();
        if (!Begin(entry)) throw InspectionErrors.TestRunning.Error();
        Track(entry, ProbeBegunAsync(entry, _stopping));
    }

    /// <summary>Nach einer Änderung an den Scannern: gleich nachsehen.</summary>
    public void Wake()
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

    // ---------- Takt ----------

    private CancellationToken _stopping;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        await Task.Yield();
        using var changes = events.Listen(InspectionTopics.Scanners, _ => Wake()); // auch von anderen Knoten
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(stoppingToken);
                foreach (var entry in Enabled())
                {
                    if (NeedsProbes(entry, _times.Probes))
                    {
                        if (Begin(entry)) Track(entry, ProbeBegunAsync(entry, stoppingToken));
                    }
                    else if (Due(entry.PolledAt, entry.Failures > 0 ? _times.Again : _times.Status) && entry.Work.IsCompleted) Track(entry, PollAsync(entry, stoppingToken));
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Die Scanner konnten nicht überwacht werden: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            await ((Task)_wake.WaitAsync(_times.Poll, stoppingToken)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        await Task.WhenAll(All().Select(e => e.Work)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private List<Entry> All()
    {
        lock (_entries) return [.. _entries.Values];
    }

    private List<Entry> Enabled() => [.. All().Where(e => e.Row.Enabled)];

    /// <summary>Seit dieser Zeit ist mehr als der Abstand vergangen, oder die Uhr wurde zurückgestellt.</summary>
    private bool Due(DateTimeOffset? since, TimeSpan distance) => since is not { } at || clock.Now - at >= distance || at > clock.Ahead;

    private bool NeedsProbes(Entry entry, TimeSpan age)
    {
        if (entry.Scanner is null) return Due(entry.PolledAt, _times.Status); // schreibt nur auf, dass er sich nicht bauen lässt
        if (entry.Overdue || entry.Scanner.LastCheck is not { } last) return true;
        if (last.Ready) return Due(last.At, age);
        return Due(entry.ProbedAt, last.Reason is { } reason && Passing.Contains(reason) ? _times.Again : _times.Failed);
    }

    private static void Track(Entry entry, Task work) => entry.Work = Task.WhenAll(entry.Work, work).ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    /// <summary>Gleicht die Objekte mit der Datenbank ab. Name und Pflicht ändern nichts am Scanner selbst; dann gelten die Proben weiter.</summary>
    private async Task SyncAsync(CancellationToken ct)
    {
        await _sync.WaitAsync(ct);
        try
        {
            var rows = await db.ReadAsync(r => r.QueryAsync<ScannerRow>("SELECT * FROM scanners"), ct);
            lock (_entries)
            {
                foreach (var gone in _entries.Keys.Except(rows.Select(r => r.Id)).ToList()) _entries.Remove(gone);
                foreach (var row in rows)
                {
                    if (_entries.TryGetValue(row.Id, out var entry) && entry.Fits(row)) entry.Row = row;
                    else _entries[row.Id] = new Entry(row, Build(row));
                }
            }
        }
        finally
        {
            _sync.Release();
        }
    }

    private ICheckedScanner? Build(ScannerRow row)
    {
        try
        {
            return factory.Create(row.Config.ToSettings(row.Id, row.KindValue));
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException)
        {
            log.LogWarning("Der Scanner „{Name}“ lässt sich mit seinen Einstellungen nicht benutzen: {Message}", row.Name, ex.Message);
            return null;
        }
    }

    // ---------- Abfragen und Proben ----------

    private static bool Begin(Entry entry)
    {
        lock (entry)
        {
            if (entry.Probing) return false;
            return entry.Probing = true;
        }
    }

    private async Task<bool> ProbeAsync(Entry entry, CancellationToken ct)
    {
        if (!Begin(entry)) return false;
        await ProbeBegunAsync(entry, ct);
        return true;
    }

    private async Task ProbeBegunAsync(Entry entry, CancellationToken ct)
    {
        try
        {
            events.Publish(InspectionTopics.Scanners, new { id = entry.Row.Id, testing = true });
            var check = entry.Scanner is { } scanner ? await scanner.CheckAsync(ct) : null;
            entry.ProbedAt = clock.Now;
            entry.Overdue = false;
            var status = entry.Scanner is null ? new ScannerStatus(false, Misconfigured, null, null, null) : await entry.Scanner.StatusAsync(ct);
            entry.First.TrySetResult();
            await RecordAsync(entry, status, check, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Die Proben an „{Name}“ konnten nicht vermerkt werden: {Message}", entry.Row.Name, ex.Message);
        }
        finally
        {
            entry.Probing = false;
            entry.First.TrySetResult();
            events.Publish(InspectionTopics.Scanners, new { id = entry.Row.Id, testing = false });
            signal.Wake();
        }
    }

    private async Task PollAsync(Entry entry, CancellationToken ct)
    {
        if (entry.Scanner is null)
        {
            await ProbeAsync(entry, ct);
            return;
        }
        try
        {
            var status = await entry.Scanner.StatusAsync(ct);
            if (status.Reason == ScannerReasons.CheckOverdue)
            {
                entry.Overdue = true; // anderer Stand des Programms: gleich neu proben statt einen Ausfall zu melden
                Wake();
                return;
            }
            entry.PolledAt = clock.Now;
            await RecordAsync(entry, status, null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Der Zustand von „{Name}“ konnte nicht vermerkt werden: {Message}", entry.Row.Name, ex.Message);
        }
    }

    private async Task RecordAsync(Entry entry, ScannerStatus status, ScannerCheck? check, CancellationToken ct)
    {
        entry.PolledAt = clock.Now;
        entry.Failures = status.Ready ? 0 : entry.Failures + 1;
        var (id, changed) = (entry.Row.Id, false);
        await db.WriteAsync(async tx =>
        {
            changed = false;
            // Hält gleichzeitige Vermerke auseinander; ist der Scanner inzwischen gelöscht oder umgestellt, gehört das Ergebnis niemandem mehr
            if (await tx.ExecuteAsync("UPDATE scanners SET version = version WHERE id = @id AND settings = @Settings", new { id, entry.Row.Settings }) == 0) return;
            var last = await tx.FirstAsync<CheckRow>("SELECT * FROM scanner_checks WHERE scanner_id = @id ORDER BY at DESC, id DESC LIMIT 1", new { id });
            var now = clock.Now;
            var same = last is not null && last.Ready == status.Ready && last.Reason == status.Reason && last.Engine == status.EngineVersion && last.SignatureStamp == status.SignatureStamp
                && last.SignaturesAt?.ToUnixTimeMilliseconds() == status.SignaturesAt?.ToUnixTimeMilliseconds();
            if (check is null && same)
            {
                if (now - last!.At < Noted && last.At <= now) return;
                if (last.SelfTest is null)
                {
                    await tx.ExecuteAsync("UPDATE scanner_checks SET at = @now WHERE id = @Id", new { now, last.Id });
                    return;
                }
            }
            var steps = check is null ? null : WindfangJson.Write(check.Steps.Select(s => new ScannerProbeInfo(s.Step, s.Passed, s.Reason, (long)s.Duration.TotalMilliseconds)));
            if (check is { Ready: false } && same && last!.SelfTest is not null)
            {
                // Solange ein Scanner fehlt, wird alle paar Sekunden neu geprobt; das ist ein Ausfall und keine Reihe von Tests
                await tx.ExecuteAsync("UPDATE scanner_checks SET at = @now, steps = @steps WHERE id = @Id", new { now, steps, last.Id });
                events.PublishAfter(tx, InspectionTopics.Scanners, new { id, ready = false });
                return;
            }
            await tx.ExecuteAsync(
                """
                INSERT INTO scanner_checks (id, scanner_id, at, ready, reason, engine, signatures_at, signature_stamp, self_test, limit_test, steps)
                VALUES (@row, @id, @now, @Ready, @Reason, @EngineVersion, @SignaturesAt, @SignatureStamp, @selfTest, @limitTest, @steps)
                """,
                new
                {
                    row = Ids.New(now), id, now, status.Ready, status.Reason, status.EngineVersion, status.SignaturesAt, status.SignatureStamp, selfTest = check is null ? null : (int?)(check.SelfTestPassed ? 1 : 0),
                    limitTest = check is null ? null : (int?)(check.LimitTestPassed ? 1 : 0), steps,
                });
            var keep = Math.Max(14, entry.Row.Config.MaxDays + 1);
            await tx.ExecuteAsync("DELETE FROM scanner_checks WHERE scanner_id = @id AND ((self_test IS NULL AND at < @polls) OR at < @tests)", new { id, polls = now.AddDays(-keep), tests = now.AddDays(-400) });
            changed = !same;
            if (entry.Row.Enabled) await ReportAsync(tx, entry, status, check is not null);
            // Wieder da: Was auf ihn wartete, kommt gleich an die Reihe
            if (status.Ready && last is not { Ready: true }) await tx.ExecuteAsync("UPDATE inspections SET next_at = @now WHERE state = 'failed' AND next_at > @now", new { now });
            events.PublishAfter(tx, InspectionTopics.Scanners, new { id, ready = status.Ready });
            if (changed) events.PublishAfter(tx, "notices", new { refresh = true });
        }, ct);
        if (changed) signal.Wake();
    }

    /// <summary>Betriebsereignis bei Ausfall und Rückkehr. Eine einzelne missglückte Abfrage ist noch kein Ausfall.</summary>
    private async Task ReportAsync(DbTx tx, Entry entry, ScannerStatus status, bool probed)
    {
        var key = "scanner:" + entry.Row.Id;
        var open = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM operational_events WHERE condition_key = @key AND status = 'open'", new { key }) > 0;
        if (status.Ready ? !open : open || (!probed && entry.Failures < 2)) return;
        await eventLog.AppendAsync(tx, new OperationalEvent("inspection", status.Ready ? "scanner.recovered" : "scanner.failed", status.Ready ? EventSeverity.Info : entry.Row.Required ? EventSeverity.Error : EventSeverity.Warning)
        {
            Args = new Dictionary<string, object?> { ["scanner"] = entry.Row.Name, ["reason"] = status.Ready ? null : new LocalizedText(ScannerTexts.Reason(status.Reason ?? ScannerReasons.Failed)!) },
            Subject = new EventSubject("scanner", entry.Row.Id, entry.Row.Name), ConditionKey = key, Resolved = status.Ready,
        });
    }

    private sealed class Entry(ScannerRow row, ICheckedScanner? scanner)
    {
        public ScannerRow Row { get; set; } = row;

        /// <summary><c>null</c>, wenn die Einstellungen auf diesem Server unbrauchbar sind.</summary>
        public ICheckedScanner? Scanner { get; } = scanner;

        /// <summary>Endet mit den ersten Proben.</summary>
        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset? PolledAt { get; set; }

        public DateTimeOffset? ProbedAt { get; set; }

        public int Failures { get; set; }

        /// <summary>Das Programm ist ein anderes als bei den letzten Proben.</summary>
        public bool Overdue { get; set; }

        public volatile bool Probing;

        public Task Work { get; set; } = Task.CompletedTask;

        public bool Fits(ScannerRow row) => Row.Kind == row.Kind && Row.Settings == row.Settings;
    }
}
