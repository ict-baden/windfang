// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Sockets;

namespace IctBaden.Inspection.Scanners;

/// <summary>Antwort auf eine Datei, noch ohne Angaben zum Scanner.</summary>
internal readonly record struct ScanAnswer(ScanOutcome Outcome, string? Threat, string? Reason)
{
    public static readonly ScanAnswer Clean = new(ScanOutcome.Clean, null, null);

    public static ScanAnswer Unchecked(string reason) => new(ScanOutcome.Unchecked, null, reason);

    /// <summary>
    /// Fund mit Namen. ClamAV meldet auch „Grenze erreicht“ und „verschlüsselt“ als Fund; das ist keiner, sondern „nicht geprüft“ –
    /// gleich, ob clamd selbst, clamscan oder ein ICAP-Server mit ClamAV dahinter antwortet.
    /// </summary>
    public static ScanAnswer Found(string? threat, string? reason = null)
    {
        var name = ScannerText.Tidy(threat);
        if (name is not null && name.StartsWith("Heuristics.Limits.", StringComparison.OrdinalIgnoreCase)) return Unchecked(ScannerReasons.LimitExceeded) with { Threat = name };
        if (name is not null && name.StartsWith("Heuristics.Encrypted.", StringComparison.OrdinalIgnoreCase)) return Unchecked(ScannerReasons.Encrypted) with { Threat = name };
        return new(ScanOutcome.Infected, name, reason);
    }
}

/// <summary>Fehler, dessen Grund schon feststeht.</summary>
internal sealed class ScannerException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>Gemeinsames der Wege zum Scanner: Zeitgrenze, Dauer, und jeder Fehler wird zu „nicht geprüft“.</summary>
internal abstract class ScannerEngine(ScannerSettings settings) : IScanner
{
    protected ScannerSettings Settings { get; } = settings;

    public string Id => Settings.Id;

    public virtual int Parallel => Settings.Parallel;

    public long? MaxBytes => Settings.MaxBytes;

    public virtual bool StartsProgram => false;

    /// <summary>Der Weg müsste das Alter der Signaturen kennen; fehlt es, ist der Scanner nicht bereit.</summary>
    public virtual bool ReportsSignatureAge => true;

    /// <summary>Feste Warnungen dieses Wegs.</summary>
    public virtual IReadOnlyList<string> Warnings => [];

    public async Task<ScannerStatus> StatusAsync(CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Settings.ConnectTimeout);
        try
        {
            return await QueryAsync(limit.Token);
        }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            return new(false, Explain(e, limit.IsCancellationRequested), null, null, null);
        }
    }

    public async Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Settings.Timeout);
        ScanAnswer answer;
        try
        {
            answer = await ExamineAsync(content, limit.Token);
        }
        catch (Exception e)
        {
            ct.ThrowIfCancellationRequested();
            answer = ScanAnswer.Unchecked(Explain(e, limit.IsCancellationRequested));
        }
        return Result(Id, answer, null, Stopwatch.GetElapsedTime(started));
    }

    public static ScanResult Result(string scanner, ScanAnswer answer, ScannerStatus? status, TimeSpan duration) => new(
        answer.Outcome, answer.Threat, answer.Reason, answer.Outcome == ScanOutcome.Unchecked && ScannerReasons.IsTransient(answer.Reason!),
        scanner, status?.EngineVersion, status?.SignaturesAt, status?.SignatureStamp, duration);

    /// <summary>Fragt Stand und Bereitschaft ab; Fehler als Ausnahme.</summary>
    protected abstract Task<ScannerStatus> QueryAsync(CancellationToken ct);

    /// <summary>Prüft den Inhalt; Fehler als Ausnahme.</summary>
    protected abstract Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct);

    internal static string Explain(Exception error, bool expired) => error switch
    {
        ScannerException e => e.Reason,
        _ when expired => ScannerReasons.Timeout,
        TimeoutException => ScannerReasons.Timeout,
        IOException or SocketException or ObjectDisposedException => ScannerReasons.Disconnected,
        _ => ScannerReasons.Failed,
    };
}

/// <summary>Texte von Scannern sind fremd: kurz, einzeilig, ohne Steuerzeichen.</summary>
internal static class ScannerText
{
    public static string? Tidy(string? text, int max = 200)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var chars = text.Trim().Take(max).Select(c => c is >= ' ' and <= '~' || (c > 0xA0 && char.IsLetterOrDigit(c)) ? c : '?').ToArray();
        return new(chars);
    }
}
