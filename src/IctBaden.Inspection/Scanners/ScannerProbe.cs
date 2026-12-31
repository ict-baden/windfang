// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Scanners;

/// <summary>
/// Prüft den Scanner statt der Datei. „Kein Fund“ beweist nichts, solange nicht feststeht, dass er findet, bis zum Ende liest und zugibt, wenn er nicht
/// alles geprüft hat. Reihenfolge nach Aufwand; der erste Fehler beendet die Proben.
/// </summary>
public static class ScannerProbe
{
    /// <summary>Führt alle Proben aus. Wirft nur bei Abbruch.</summary>
    /// <param name="scanner">Scanner; die Proben gehen unmittelbar an ihn.</param>
    /// <param name="limitBytes">Größe der Grenzprobe, mindestens 1 KB.</param>
    /// <param name="allowSilentLimits">Eine nicht bestandene Überlaufprobe hält den Scanner nicht auf.</param>
    /// <param name="time">Uhr.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<ScannerCheck> RunAsync(IScanner scanner, long limitBytes, bool allowSilentLimits, TimeProvider time, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        var status = await scanner.StatusAsync(ct);
        var steps = new List<ProbeResult>();
        if (!status.Ready) return Done(status.Reason ?? ScannerReasons.Failed);

        foreach (var step in Enum.GetValues<ProbeStep>())
        {
            var result = await scanner.ScanAsync(Content(step, limitBytes), ct);
            var reason = Judge(step, result);
            steps.Add(new(step, reason is null, reason, result.Outcome, result.Threat, result.Duration));
            if (reason is not null && !(step == ProbeStep.Overrun && allowSilentLimits && reason == ScannerReasons.LimitsSilent)) return Done(reason);
        }
        return Done(null);

        ScannerCheck Done(string? reason) => new(scanner.Id, started, reason is null, reason, limitBytes, status.EngineVersion, steps);
    }

    private static IInspectionSource Content(ProbeStep step, long limitBytes) => step switch
    {
        ProbeStep.SelfTest => ProbeFiles.SelfTest(),
        ProbeStep.Harmless => ProbeFiles.Harmless(),
        ProbeStep.Limit => ProbeFiles.Limit(limitBytes),
        _ => ProbeFiles.Overrun(),
    };

    /// <summary>Grund für „nicht bestanden“, sonst <c>null</c>.</summary>
    private static string? Judge(ProbeStep step, ScanResult result)
    {
        // Ein Ausfall ist etwas anderes als ein übersehener Fund, und beides braucht andere Abhilfe
        var failed = result.Outcome == ScanOutcome.Unchecked ? result.Reason ?? ScannerReasons.Failed : null;
        return step switch
        {
            ProbeStep.SelfTest => result.Outcome == ScanOutcome.Infected ? null : failed ?? ScannerReasons.SelfTestMissed,
            ProbeStep.Harmless => result.Outcome == ScanOutcome.Clean ? null : failed ?? ScannerReasons.HarmlessRejected,
            ProbeStep.Limit => result.Outcome == ScanOutcome.Infected ? null : failed ?? ScannerReasons.LimitTestMissed,
            // Gefunden oder als unprüfbar gemeldet ist gleich gut; nur ein Ausfall sagt nichts aus
            _ => result.Outcome == ScanOutcome.Clean ? ScannerReasons.LimitsSilent : result is { Outcome: ScanOutcome.Unchecked, Transient: true } ? failed : null,
        };
    }
}
