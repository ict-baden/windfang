// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using IctBaden.Inspection.Scanners;
using Xunit.Abstractions;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>
/// Die Testdatei in jeder Verpackung gegen ein echtes ClamAV (<c>WINDFANG_TEST_CLAMD</c>, siehe <see cref="RealClamAvTests"/>). Was die Prüfung durchlässt, muss ClamAV finden, auch wo es zur Datei als
/// Ganzem „OK“ sagt. Welche das sind, steht danach als Tabelle in der Ausgabe.
/// </summary>
[Collection(RealClamAvTests.InTurn)]
public sealed class RealClamAvPackingTests(ITestOutputHelper output)
{
    [RealScannerFact("WINDFANG_TEST_CLAMD")]
    public async Task Keine_Verpackung_bringt_die_Testdatei_durch()
    {
        var settings = new ScannerSettings
        {
            Id = "clamav", Kind = ScannerKind.ClamAv, Address = Environment.GetEnvironmentVariable("WINDFANG_TEST_CLAMD")!, MaxAge = TimeSpan.FromDays(365), ConnectTimeout = TimeSpan.FromMinutes(1),
        };
        var scanner = new ScannerFactory(new()).Create(settings);
        Assert.True((await scanner.CheckAsync(default)).Ready);
        var raw = new ClamAvScanner(settings, ClamAvScanner.ParseAddress(settings.Address)!);
        var eicar = ProbeFiles.Eicar();
        var failures = new List<string>();
        var blind = 0;
        output.WriteLine("Verpackung | ClamAV zur ganzen Datei | nur die ganze Datei | mit dem Ausgepackten");
        var packings = Packings.All.Concat(await RealSevenZipsAsync(eicar)).ToList();
        foreach (var packing in packings)
        {
            var content = new TestSource(packing.Build(eicar));
            var scans = new UnpackedScans([scanner]);
            var together = new UnpackedScans([scanner]) { Together = true };
            var report = await new FileInspector().InspectAsync(packing.File, content, UnpackedTests.Relaxed, scans, default);
            await new FileInspector().InspectAsync(packing.File, content, UnpackedTests.Relaxed, together, default);
            var alone = await raw.ScanAsync(content, default);
            var whole = await scanner.ScanAsync(content, default);
            var all = scans.With(0, whole);
            var (before, after) = (Judge(report, whole), Judge(report, all));
            if (alone.Outcome == ScanOutcome.Clean) blind++;
            output.WriteLine($"{packing.Name} | {Answer(alone)} | {before} | {after}");
            if (after == "durch" || !packing.Held && (all.Outcome != ScanOutcome.Infected || together.With(0, whole).Outcome != ScanOutcome.Infected)) failures.Add($"{packing.Name}: {after}, {Answer(all)}, {Inspect.Show(report)}");
        }
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{packings.Count} Verpackungen, zu {blind} davon sagte ClamAV „OK“"));
        Assert.Empty(failures);
    }

    /// <summary>Archive vom Programm <c>7z</c>, wenn es da ist: Verfahren, für die es hier keinen Packer gibt, und die üblichen in echt.</summary>
    private async Task<IEnumerable<Packing>> RealSevenZipsAsync(byte[] content)
    {
        using var folder = new TestFolder();
        var result = new List<Packing>();
        foreach (var options in (string[][])[["-m0=PPMd"], ["-m0=LZMA2"], ["-m0=BCJ2", "-m1=LZMA2"], ["-m0=ARM64", "-m1=LZMA2"], ["-tzip", "-mm=Deflate64"], ["-tzip"]])
        {
            var kind = options[0] == "-tzip" ? "zip" : "7z";
            var path = Path.Combine(folder.Path, $"{result.Count}.{kind}");
            try
            {
                using var program = Process.Start(new ProcessStartInfo("7z", ["a", .. options, "-six.txt", path]) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                await program.StandardInput.BaseStream.WriteAsync(content);
                program.StandardInput.Close();
                await program.StandardOutput.ReadToEndAsync();
                await program.WaitForExitAsync();
            }
            catch (Win32Exception)
            {
                output.WriteLine("Ohne das Programm 7z entfallen dessen Archive.");
                break;
            }
            // Ältere Fassungen kennen nicht jeden Filter
            if (!File.Exists(path)) continue;
            var bytes = await File.ReadAllBytesAsync(path);
            result.Add(new($"Programm 7z {string.Join(' ', options)}", "a." + kind, _ => bytes));
        }
        return result;
    }

    private static string Judge(InspectionReport report, ScanResult scan) =>
        scan.Outcome == ScanOutcome.Infected ? "Fund" : report.Verdict == Verdict.Blocked ? "gesperrt" : report.Verdict == Verdict.Unchecked || scan.Outcome == ScanOutcome.Unchecked ? "angehalten" : "durch";

    private static string Answer(ScanResult result) => result.Outcome switch { ScanOutcome.Clean => "OK", ScanOutcome.Infected => "Fund", _ => result.Reason! };
}
