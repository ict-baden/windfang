// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Windfang.Core.Demo;

namespace Windfang.Tests.Demo;

/// <summary>Die Beispieldateien müssen vor der echten Prüf-Engine das ergeben, was die Geschichte von ihnen erzählt.</summary>
public sealed class DemoFilesTests
{
    private static readonly DateTimeOffset At = new(2026, 3, 4, 9, 30, 0, TimeSpan.Zero);
    private static readonly string[] Columns = ["Produkt", "Zutat", "Menge", "Temperatur"], Products = ["Limonade", "橙味汽水"], Ingredients = ["Wasser", "Zucker", "Säure"];

    [Fact]
    public async Task OrdinaryFilesShowNothing()
    {
        await Expect("rezepte.csv", DemoFiles.Recipe(Columns, Products, Ingredients, 1), Verdict.Allowed, "csv");
        await Expect("parameter.json", DemoFiles.Parameters(2), Verdict.Allowed, "json");
        await Expect("cip.xml", DemoFiles.Program(3), Verdict.Allowed, "xml");
        await Expect("messdaten.zip", DemoFiles.Zip(At, ("a.csv", DemoFiles.Measurements(["Zeit", "Druck", "Temperatur", "Takt"], At, 100, 4))), Verdict.Allowed, "zip");
        await Expect("plan.pdf", DemoFiles.Pdf("Plan (Halle 2) – „neu“", ["Für den Leitstand", "", "Größe: 3 \\ 4"]), Verdict.Allowed, "pdf");
        await Expect("steuerung.hex", DemoFiles.Firmware(24, 5), Verdict.Allowed, "intelhex");
        await Expect("text.txt", DemoFiles.Marked("Harmlos"), Verdict.Allowed, "text"); // die Marke meldet nur der Demo-Scanner
    }

    [Fact]
    public async Task SpecialFilesShowWhatTheStoryNeeds()
    {
        Assert.Contains(await Expect("muster.csv", DemoFiles.RecipeWithFormulas(Columns, Products, Ingredients, 1), Verdict.Notice, "csv"), f => f.Id == "csv.formula");
        var locked = await Expect("projekt.zip", DemoFiles.LockedZip(At, "m4/parameter.bin", 64_000, 6), Verdict.Unchecked, "zip");
        Assert.Equal("archive.encrypted", Assert.Single(locked).Id);
        Assert.Contains(await Expect("handbuch.pdf", DemoFiles.ProgramHeader(), Verdict.Blocked, "pe"), f => f.Id == "type.mismatch");
    }

    [Fact]
    public void ChineseDoesNotFitIntoTheBuiltInFont()
    {
        Assert.True(DemoFiles.FitsPdf("Größe – „neu“ l’été"));
        Assert.False(DemoFiles.FitsPdf("灌装机"));
        Assert.StartsWith("%PDF-1.4", Encoding.Latin1.GetString(DemoFiles.Pdf("灌装机", [])), StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<Finding>> Expect(string name, byte[] content, Verdict verdict, string type)
    {
        var report = await new FileInspector().InspectAsync(name, new Source(content), new InspectionPolicy(), CancellationToken.None);
        Assert.True(report.Verdict == verdict, $"{name}: {report.Verdict}, {string.Join(", ", report.Findings.Select(f => f.Id))}");
        Assert.Equal(type, report.TypeId);
        return report.Findings;
    }

    internal sealed class Source(byte[] bytes) : IInspectionSource
    {
        public long Length => bytes.Length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            var count = (int)Math.Min(buffer.Length, Math.Max(0, bytes.Length - offset));
            bytes.AsMemory((int)Math.Min(offset, bytes.Length), count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }
    }
}
