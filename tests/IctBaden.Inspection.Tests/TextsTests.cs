// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using IctBaden.Inspection.Scanners;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Tests;

/// <summary>Zu jeder Kennung gehört in jeder Sprache ein Satz und ein Rat, zu jedem Dateityp ein Name.</summary>
public sealed partial class TextsTests
{
    [Theory]
    [InlineData("de"), InlineData("en"), InlineData("es"), InlineData("fr"), InlineData("zh-Hans")]
    public void EveryFindingIsExplained(string language)
    {
        var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Root(), "src", "Windfang", "wwwroot", "i18n", $"findings.{language}.json")))!;
        var expected = FindingIds.All.Keys.SelectMany(id => new[] { $"findings.{id}.text", $"findings.{id}.advice" }).Concat(FileTypes.All.Select(t => "findings.type." + t.Id)).Append("findings.type.unknown");
        Assert.Equal(expected.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
        foreach (var (id, values) in FindingIds.All)
        {
            var text = texts[$"findings.{id}.text"];
            Assert.Equal(values.Order(), Placeholder().Matches(text).Select(m => m.Groups[1].Value).Distinct().Order());
            Assert.Empty(Placeholder().Matches(texts[$"findings.{id}.advice"]));
            // Ein ganzer Satz; endet er mit einem Wert, steht davor ein Doppelpunkt
            Assert.Matches(@"([.。]|[:：]\s?\{\w+\})$", text);
            Assert.Matches("[.。]$", texts[$"findings.{id}.advice"]);
        }
    }

    [Theory]
    [InlineData("de"), InlineData("en"), InlineData("es"), InlineData("fr"), InlineData("zh-Hans")]
    public void EveryScannerReasonIsExplained(string language)
    {
        var texts = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Root(), "src", "Windfang", "wwwroot", "i18n", $"scanner-reasons.{language}.json")))!;
        var expected = ScannerReasons.All.Concat(ScannerWarnings.All).SelectMany(id => new[] { $"scanner-reasons.{id}.text", $"scanner-reasons.{id}.advice" }).Concat(ScannerSettingProblems.All.Select(id => $"scanner-reasons.{id}.text"));
        Assert.Equal(expected.Order(StringComparer.Ordinal), texts.Keys.Order(StringComparer.Ordinal));
        Assert.All(texts.Values, t => Assert.Matches("[.。]$", t));
        Assert.All(texts.Values, t => Assert.DoesNotContain('{', t));
    }

    [Fact]
    public void TheListOfIdsIsComplete()
    {
        var constants = typeof(FindingIds).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        Assert.Equal(constants.Order(StringComparer.Ordinal), FindingIds.All.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ManySimilarFindingsAreSummarised()
    {
        var report = await Inspect.File("a.zip", Zip.Of([.. Enumerable.Range(0, 50).Select(i => ($"{i}.bat", "x"u8.ToArray()))]));
        Assert.Equal(20, report.Findings.Count(f => f.Id == FindingIds.ProgramScript));
        var more = report.Findings.Single(f => f.Id == FindingIds.InspectionMore);
        Assert.Equal(("30", FindingIds.ProgramScript, Verdict.Blocked), (more.Values["count"], more.Values["kind"], more.Verdict));
    }

    private static string Root()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Windfang.slnx"))) folder = Path.GetDirectoryName(folder) ?? throw new InvalidOperationException("Repo nicht gefunden");
        return folder;
    }

    /// <summary>Platzhalter, aber nicht die Wortformen hinter <c>one</c> und <c>other</c>.</summary>
    [GeneratedRegex(@"(?<!\b(?:one|other) )\{(\w+)[,}]")]
    private static partial Regex Placeholder();
}
