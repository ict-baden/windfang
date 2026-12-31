// SPDX-License-Identifier: MIT
using System.Diagnostics;

namespace IctBaden.Inspection.Scanners;

/// <summary>Lässt einen Scanner nur entscheiden, solange Proben und Signaturen stimmen.</summary>
internal sealed class CheckedScanner(ScannerEngine engine, ScannerSettings settings, TimeProvider time) : ICheckedScanner
{
    /// <summary>So lange gelten die täglichen Proben, mit einem Tag Spielraum.</summary>
    public static readonly TimeSpan CheckValidity = TimeSpan.FromDays(2);

    /// <summary>So lange gilt eine Zustandsabfrage. Ein älterer Signaturstand führt höchstens zu einer zusätzlichen Prüfung.</summary>
    private static readonly TimeSpan StatusValidity = TimeSpan.FromSeconds(15);

    /// <summary>Weiter in der Zukunft darf ein Signaturdatum nicht liegen: ein Tag für die fehlende Zeitzone, einer für ungenaue Uhren.</summary>
    private static readonly TimeSpan FutureTolerance = TimeSpan.FromDays(2);

    private readonly SemaphoreSlim _slots = new(engine.Parallel), _large = new(1), _checking = new(1), _asking = new(1);
    private volatile ScannerCheck? _check;
    private ScannerStatus? _status;
    private long _statusAt;
    private string? _stamp;
    private DateTimeOffset _stampSince;

    public string Id => engine.Id;

    public int Parallel => engine.Parallel;

    public long? MaxBytes => engine.MaxBytes;

    public bool StartsProgram => engine.StartsProgram;

    public ScannerCheck? LastCheck => _check;

    public async Task<ScannerStatus> StatusAsync(CancellationToken ct) => Gate(await AskAsync(ct));

    public async Task<ScannerHealth> HealthAsync(CancellationToken ct)
    {
        var status = await StatusAsync(ct);
        var warnings = new List<string>(engine.Warnings);
        var now = time.GetUtcNow();
        if (status.SignaturesAt is { } at)
        {
            if (now - at >= settings.WarnAge) warnings.Add(ScannerWarnings.SignaturesAging);
        }
        else if (!engine.ReportsSignatureAge)
        {
            warnings.Add(ScannerWarnings.SignatureAgeUnknown);
            if (_stamp is not null && now - _stampSince >= settings.MaxAge) warnings.Add(ScannerWarnings.SignaturesUnchanged);
        }
        var check = _check;
        if (check is { Ready: true } && check.Steps.Any(s => s is { Step: ProbeStep.Overrun, Passed: false })) warnings.Add(ScannerWarnings.SilentLimits);
        return new(status, warnings, check);
    }

    public async Task<ScannerCheck> CheckAsync(CancellationToken ct)
    {
        await _checking.WaitAsync(ct);
        try
        {
            var check = await ScannerProbe.RunAsync(new Slotted(this), settings.MaxBytes, settings.AllowSilentLimits, time, ct);
            _check = check;
            return check;
        }
        finally
        {
            _checking.Release();
        }
    }

    public Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct) => InTurnAsync(content, () => ExamineAsync(content, ct), ct);

    private async Task<ScanResult> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        // Vor der Prüfung abgefragt, aber erst, wenn sie an der Reihe ist: Wechseln die Signaturen währenddessen, gilt der ältere Stand
        var status = await StatusAsync(ct);
        if (!status.Ready) return Unchecked(status.Reason ?? ScannerReasons.Failed);
        try
        {
            if (content.Length > settings.MaxBytes) return Unchecked(ScannerReasons.TooLarge);
            if (await ZipDirectory.ProblemAsync(content, settings.MaxBytes, ct) is { } problem) return Unchecked(problem);
        }
        catch (Exception)
        {
            ct.ThrowIfCancellationRequested();
            return Unchecked(ScannerReasons.SourceFailed);
        }
        var result = await engine.ScanAsync(content, ct);
        return result with { EngineVersion = status.EngineVersion, SignaturesAt = status.SignaturesAt, SignatureStamp = status.SignatureStamp };

        ScanResult Unchecked(string reason) => ScannerEngine.Result(Id, ScanAnswer.Unchecked(reason), status, Stopwatch.GetElapsedTime(started));
    }

    private ScannerStatus Gate(ScannerStatus status)
    {
        if (!status.Ready) return status;
        var now = time.GetUtcNow();
        if (status.SignaturesAt is { } at)
        {
            if (at - now > FutureTolerance) return Not(ScannerReasons.SignaturesUnknown);
            if (now - at >= settings.MaxAge) return Not(ScannerReasons.SignaturesStale);
        }
        else if (engine.ReportsSignatureAge) return Not(ScannerReasons.SignaturesUnknown);

        return _check switch
        {
            null => Not(ScannerReasons.NotChecked),
            { Ready: false } failed => Not(failed.Reason ?? ScannerReasons.Failed),
            var check when now - check.At > CheckValidity || check.EngineVersion != status.EngineVersion => Not(ScannerReasons.CheckOverdue),
            _ => status,
        };

        ScannerStatus Not(string reason) => status with { Ready = false, Reason = reason };
    }

    private async Task<ScannerStatus> AskAsync(CancellationToken ct)
    {
        await _asking.WaitAsync(ct);
        try
        {
            // Nur einen guten Stand merken: Ein Ausfall soll so kurz wie möglich nachwirken
            if (_status is { Ready: true } known && time.GetElapsedTime(_statusAt) < StatusValidity) return known;
            var status = await engine.StatusAsync(ct);
            _status = status;
            _statusAt = time.GetTimestamp();
            if (status.SignatureStamp is { } stamp && stamp != _stamp)
            {
                _stamp = stamp;
                _stampSince = time.GetUtcNow();
            }
            return status;
        }
        finally
        {
            _asking.Release();
        }
    }

    private Task<ScanResult> ProbeAsync(IInspectionSource content, CancellationToken ct) => InTurnAsync(content, () => engine.ScanAsync(content, ct), ct);

    /// <summary>
    /// Wartet auf einen der gleichzeitigen Plätze. Von den großen Dateien hat höchstens eine einen: Die übrigen stellen sich vorher an und belegen so keinen Platz, den Kleines brauchen kann.
    /// </summary>
    private async Task<ScanResult> InTurnAsync(IInspectionSource content, Func<Task<ScanResult>> scan, CancellationToken ct)
    {
        var large = content.Length >= settings.LargeBytes;
        if (large) await _large.WaitAsync(ct);
        try
        {
            await _slots.WaitAsync(ct);
            try
            {
                return await scan();
            }
            finally
            {
                _slots.Release();
            }
        }
        finally
        {
            if (large) _large.Release();
        }
    }

    /// <summary>Zugang der Proben: ohne die Sperre, die sie erst öffnen, aber mit derselben Zahl gleichzeitiger Prüfungen und stets frischem Zustand.</summary>
    private sealed class Slotted(CheckedScanner owner) : IScanner
    {
        public string Id => owner.Id;

        public int Parallel => owner.Parallel;

        public long? MaxBytes => owner.MaxBytes;

        public async Task<ScannerStatus> StatusAsync(CancellationToken ct)
        {
            await owner._asking.WaitAsync(ct);
            owner._status = null;
            owner._asking.Release();
            return await owner.AskAsync(ct);
        }

        public Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct) => owner.ProbeAsync(content, ct);
    }
}
