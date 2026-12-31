// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Scanners;

/// <summary>
/// Gibt das Ausgepackte einer Datei an alle Scanner und merkt sich je Scanner das schlechteste Ergebnis. Ein Objekt je Datei: erst der Prüfung mitgeben, dann mit <see cref="With"/> das Ergebnis über
/// die ganze Datei ergänzen.
/// </summary>
/// <param name="scanners">Scanner; ein fehlender bleibt leer und zählt nicht.</param>
public sealed class UnpackedScans(IReadOnlyList<IScanner?> scanners) : IUnpackedReceiver
{
    /// <summary>So lange darf ein Scanner an allem Ausgepackten einer Datei zusammen arbeiten, das Warten auf einen Platz nicht mitgerechnet.</summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(30);

    private readonly ScanResult?[] _results = new ScanResult?[scanners.Count];

    /// <inheritdoc/>
    public bool Together { get; init; } = scanners.Any(s => s?.StartsProgram == true);

    /// <inheritdoc/>
    public Task ReceiveAsync(IInspectionSource content, CancellationToken ct) => Task.WhenAll(scanners.Select((scanner, i) => ScanAsync(i, scanner, content, ct)));

    /// <summary>Ergebnis über alles: Ein Fund zählt vor allem anderen, dann ein Ausfall, dann „nicht prüfbar“. „Sauber“ heißt, dass jedes Stück sauber war.</summary>
    /// <param name="index">Platz des Scanners in der Liste.</param>
    /// <param name="whole">Sein Ergebnis über die ganze Datei.</param>
    public ScanResult With(int index, ScanResult whole)
    {
        ArgumentNullException.ThrowIfNull(whole);
        return _results[index] is { } parts ? Join(parts, whole) : whole;
    }

    private async Task ScanAsync(int index, IScanner? scanner, IInspectionSource content, CancellationToken ct)
    {
        var before = _results[index];
        // Nach einem Fund steht das Urteil fest, und wer gerade ausfällt, fällt auch beim nächsten Stück aus
        if (scanner is null || before is { Outcome: ScanOutcome.Infected } or { Outcome: ScanOutcome.Unchecked, Transient: true }) return;
        var result = await scanner.ScanAsync(content, ct).ConfigureAwait(false);
        if (before is not null) result = Join(before, result);
        if (result.Duration > Longest && result.Outcome != ScanOutcome.Infected) result = result with { Outcome = ScanOutcome.Unchecked, Threat = null, Reason = ScannerReasons.Timeout, Transient = true };
        _results[index] = result;
    }

    /// <summary>Der Stand der Signaturen ist der des ersten Stücks: Kamen unterwegs neue, wird die Datei damit noch einmal geprüft.</summary>
    private static ScanResult Join(ScanResult first, ScanResult next)
    {
        var worst = Weight(next) > Weight(first) ? next : first;
        var stand = first.SignatureStamp is null ? next : first;
        return worst with { Duration = first.Duration + next.Duration, EngineVersion = stand.EngineVersion, SignaturesAt = stand.SignaturesAt, SignatureStamp = stand.SignatureStamp };
    }

    private static int Weight(ScanResult result) => result switch { { Outcome: ScanOutcome.Clean } => 0, { Outcome: ScanOutcome.Infected } => 3, { Transient: true } => 2, _ => 1 };
}
