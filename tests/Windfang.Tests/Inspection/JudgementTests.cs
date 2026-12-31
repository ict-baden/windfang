// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using Windfang.Core.Inspection;
using Windfang.Core.Shipments;

namespace Windfang.Tests.Inspection;

/// <summary>Das Urteil: „erlaubt“ nur mit ausdrücklichem „sauber“ jedes Pflicht-Scanners und vollständiger Prüfung.</summary>
public sealed class JudgementTests
{
    private static readonly Dictionary<string, string> NoValues = [];

    private static InspectionReport Report(Verdict verdict, bool complete = true, string? finding = null) =>
        new(verdict, "csv", finding is null ? [] : [new Finding(finding, verdict, "", NoValues)], complete, "1");

    private static Scan Scan(ScanOutcome outcome, string? reason = null, bool required = true, string? threat = null) =>
        new(reason + outcome, "Scanner", required, new ScanResult(outcome, threat, reason, reason is not null && ScannerReasons.IsTransient(reason), "s", "1", null, null, TimeSpan.Zero));

    [Fact]
    public void Clean_needs_every_required_scanner_and_a_complete_inspection()
    {
        var clean = Scan(ScanOutcome.Clean);
        Assert.Equal((Verdict.Allowed, false, null), Short(Judgement.Of("a", Report(Verdict.Allowed), [clean])));
        Assert.Equal((Verdict.Notice, false, null), Short(Judgement.Of("a", Report(Verdict.Notice, finding: "text.encoding"), [clean, clean])));
        // Ein freiwilliger Scanner darf fehlen, ersetzt aber keinen Pflicht-Scanner
        Assert.Equal((Verdict.Allowed, false, null), Short(Judgement.Of("a", Report(Verdict.Allowed), [clean, Scan(ScanOutcome.Unchecked, ScannerReasons.Unreachable, required: false)])));
        Assert.Equal((Verdict.Unchecked, true, HoldKind.Technical), Short(Judgement.Of("a", Report(Verdict.Allowed), [Scan(ScanOutcome.Clean, required: false)])));
        Assert.Equal((Verdict.Unchecked, true, HoldKind.Technical), Short(Judgement.Of("a", Report(Verdict.Allowed), [])));
        // Unvollständig ist nie erlaubt, auch wenn niemand sagt, warum
        Assert.Equal((Verdict.Unchecked, true, HoldKind.Technical), Short(Judgement.Of("a", Report(Verdict.Allowed, complete: false), [clean])));
    }

    [Fact]
    public void Every_reason_of_a_scanner_leads_to_the_right_kind_of_hold()
    {
        foreach (var reason in ScannerReasons.All.Append("scanner.brand-new"))
        {
            var judgement = Judgement.Of("a", Report(Verdict.Allowed), [Scan(ScanOutcome.Clean), Scan(ScanOutcome.Unchecked, reason)]);
            Assert.Equal((Verdict.Unchecked, ScannerReasons.IsTransient(reason), ScannerReasons.IsTransient(reason) ? HoldKind.Technical : HoldKind.Content), Short(judgement));
        }
        // Technisches wiegt schwerer: Solange ein Scanner fehlt, kann niemand über die Datei entscheiden
        Assert.Equal((Verdict.Unchecked, true, HoldKind.Technical), Short(Judgement.Of("a", Report(Verdict.Unchecked, finding: "archive.encrypted"), [Scan(ScanOutcome.Unchecked, ScannerReasons.Encrypted), Scan(ScanOutcome.Unchecked, ScannerReasons.Timeout)])));
        Assert.Equal((Verdict.Unchecked, false, HoldKind.Content), Short(Judgement.Of("a", Report(Verdict.Unchecked, finding: "archive.encrypted"), [Scan(ScanOutcome.Clean)])));
        foreach (var trouble in new[] { FindingIds.InspectionCrashed, FindingIds.InspectionTimeout, FindingIds.InspectionMemory, FindingIds.InspectionFailed, FindingIds.InspectionReadFailed })
        {
            Assert.Equal((Verdict.Unchecked, true, HoldKind.Technical), Short(Judgement.Of("a", Report(Verdict.Unchecked, false, trouble), [Scan(ScanOutcome.Clean)])));
        }
    }

    [Fact]
    public void A_finding_wins_over_everything_even_from_an_optional_scanner()
    {
        var judgement = Judgement.Of("a", Report(Verdict.Blocked, false, FindingIds.InspectionCrashed), [Scan(ScanOutcome.Unchecked, ScannerReasons.Timeout), Scan(ScanOutcome.Infected, required: false, threat: "Test.Fund")]);
        Assert.True(judgement is { Verdict: Verdict.Blocked, Threat: true, Technical: false });
        Assert.Equal("Test.Fund", judgement.Reason!.Args["threat"]);
        // Ein Fund ohne Namen nennt den Grund
        Assert.Equal("scanners.reason.content-changed", ((Windfang.Core.LocalizedText)Judgement.Of("a", Report(Verdict.Allowed), [Scan(ScanOutcome.Infected, ScannerReasons.ContentChanged)]).Reason!.Args["threat"]!).Key);
        // Das behauptete Urteil zählt nicht, wenn ein Befund schlechter ist
        Assert.Equal(Verdict.Blocked, Judgement.Of("a", Report(Verdict.Blocked, finding: "name.bidi") with { Verdict = Verdict.Allowed }, [Scan(ScanOutcome.Clean)]).Verdict);
    }

    private static (Verdict, bool, HoldKind?) Short(Judgement j) => (j.Verdict, j.Technical, j.Reason?.Hold);
}
