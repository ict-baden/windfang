// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using Windfang.Core.Shipments;

namespace Windfang.Core.Inspection;

/// <summary>Antwort eines Scanners zu einer Datei, mit seinem Namen von jetzt.</summary>
internal sealed record Scan(string Id, string Name, bool Required, ScanResult Result);

/// <summary>
/// Urteil über eine Datei aus dem Befund der Prüf-Engine und den Antworten der Scanner. „Erlaubt“ entsteht nur, wenn jeder Pflicht-Scanner ausdrücklich „nichts gefunden“ sagt und die Prüfung
/// bis zum Ende kam. Alles Unklare ist technisch: Es wird wiederholt, und niemand kann es übergehen.
/// </summary>
/// <param name="Verdict">Das Schlechteste.</param>
/// <param name="Technical">Ohne verlässliches Ergebnis; der Lauf zählt als gescheitert.</param>
/// <param name="Threat">Ein Scanner hat etwas gefunden.</param>
/// <param name="Reason">Was den Ausschlag gab, für den Grund des Zustands; <c>null</c>, wenn nichts auffiel.</param>
internal sealed record Judgement(Verdict Verdict, bool Technical, bool Threat, ShipmentReason? Reason)
{
    /// <summary>Grund einer Sendung, in der ein Scanner etwas gefunden hat.</summary>
    public const string ThreatReason = "inspection.reason.threat";

    /// <summary>Befunde, die etwas über den Ablauf sagen und nichts über die Datei.</summary>
    private static readonly HashSet<string> Trouble = [FindingIds.InspectionTimeout, FindingIds.InspectionMemory, FindingIds.InspectionCrashed, FindingIds.InspectionFailed, FindingIds.InspectionReadFailed, FindingIds.InspectionSpace];

    /// <summary>Davon hängen diese beiden meist an der Datei selbst.</summary>
    private static readonly HashSet<string> Exhausting = [FindingIds.InspectionTimeout, FindingIds.InspectionMemory];

    /// <summary>Das sagt schon beim ersten Mal etwas über die Datei: Sie passt nie auf diesen Server, wie oft man es auch versucht.</summary>
    private static bool IsTooLarge(InspectionReport report) => report.Findings.Any(f => f.Id == FindingIds.InspectionTooLarge);

    /// <summary>Die Prüfung scheiterte an Zeit oder Speicher. Kommt das bei derselben Datei wieder vor, ist es eine Aussage über sie.</summary>
    public static bool IsExhausted(InspectionReport? report) => report?.Findings.Any(f => Exhausting.Contains(f.Id)) == true;

    /// <param name="file">Name der Datei.</param>
    /// <param name="report">Befund der Prüf-Engine.</param>
    /// <param name="scans">Antworten der Scanner.</param>
    /// <param name="final">Sie ist schon mehrmals an Zeit oder Speicher gescheitert: Das zählt jetzt als „nicht prüfbar“ und wird nicht mehr wiederholt.</param>
    public static Judgement Of(string file, InspectionReport report, IReadOnlyList<Scan> scans, bool final = false)
    {
        final &= IsExhausted(report);
        if (scans.FirstOrDefault(s => s.Result.Outcome == ScanOutcome.Infected) is { } found)
        {
            var threat = found.Result.Threat is { } name ? (object)name : new LocalizedText(ScannerTexts.Reason(found.Result.Reason) ?? "inspection.threatUnnamed");
            return new(Verdict.Blocked, false, true, Because(ThreatReason, ("file", file), ("scanner", found.Name), ("threat", threat)));
        }
        // Eine Lüge über das Urteil hilft nicht: Es zählt der schlechteste Befund
        var worst = report.Findings.Select(f => f.Verdict).Append(report.Verdict).Max();
        if (worst == Verdict.Blocked) return new(Verdict.Blocked, false, false, Because("inspection.reason.rule", ("file", file), ("reason", TextOf(report, Verdict.Blocked))));

        if (report.Findings.FirstOrDefault(f => Trouble.Contains(f.Id) && !(final && Exhausting.Contains(f.Id))) is { } trouble) return new(Verdict.Unchecked, true, false, Held(HoldKind.Technical, "inspection.reason.failed", ("file", file), ("reason", TextOf(trouble))));
        if (!report.Complete && !final && !IsTooLarge(report)) return new(Verdict.Unchecked, true, false, Held(HoldKind.Technical, "inspection.reason.failed", ("file", file), ("reason", new LocalizedText($"findings.{FindingIds.InspectionFailed}.text"))));
        var required = scans.Where(s => s.Required).ToList();
        if (required.Count == 0) return new(Verdict.Unchecked, true, false, Held(HoldKind.Technical, "inspection.reason.noScanner"));
        if (required.FirstOrDefault(s => s.Result.Outcome != ScanOutcome.Clean && s.Result.Transient) is { } absent)
        {
            return new(Verdict.Unchecked, true, false, Held(HoldKind.Technical, "inspection.reason.scanner", ("scanner", absent.Name), ("reason", ScannerText(absent))));
        }

        if (required.FirstOrDefault(s => s.Result.Outcome != ScanOutcome.Clean) is { } unable)
        {
            return new(Verdict.Unchecked, false, false, Held(HoldKind.Content, "inspection.reason.unableScanner", ("file", file), ("scanner", unable.Name), ("reason", ScannerText(unable))));
        }
        return worst == Verdict.Unchecked ? new(Verdict.Unchecked, false, false, Held(HoldKind.Content, "inspection.reason.unable", ("file", file), ("reason", TextOf(report, Verdict.Unchecked)))) : new(worst, false, false, null);
    }

    /// <summary>Klartext zu einem Befund. Manche Werte sind selbst Texte, z. B. der Name eines Dateityps.</summary>
    public static LocalizedText TextOf(Finding finding) => new($"findings.{finding.Id}.text", finding.Values.ToDictionary(v => v.Key, object? (v) => v.Value.StartsWith("findings.type.", StringComparison.Ordinal) ? new LocalizedText(v.Value) : NumberOf(v.Value)));

    private static LocalizedText TextOf(InspectionReport report, Verdict verdict) => report.Findings.FirstOrDefault(f => f.Verdict == verdict) is { } finding ? TextOf(finding) : new LocalizedText($"findings.{FindingIds.InspectionFailed}.text");

    /// <summary>Zahlen als Zahlen, damit der Text sie in der Schreibweise der Sprache setzt.</summary>
    private static object NumberOf(string value) => double.TryParse(value, System.Globalization.NumberStyles.AllowDecimalPoint, System.Globalization.CultureInfo.InvariantCulture, out var number) && value.Length < 16 && (value[0] != '0' || value.Length == 1 || value[1] == '.') ? number : value;

    private static LocalizedText ScannerText(Scan scan) => new(ScannerTexts.Reason(scan.Result.Reason ?? ScannerReasons.Failed)!);

    private static ShipmentReason Held(HoldKind kind, string key, params (string Name, object? Value)[] args) => Because(key, args) with { Hold = kind };

    private static ShipmentReason Because(string key, params (string Name, object? Value)[] args) => new(key) { Args = args.ToDictionary(a => a.Name, a => a.Value) };
}
