// SPDX-License-Identifier: MIT
using System.IO.Compression;
using IctBaden.Inspection.Scanners;
using Xunit.Abstractions;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>
/// Gegen ein echtes ClamAV auf diesem Rechner. Läuft nur mit <c>WINDFANG_TEST_CLAMD</c> (clamd mit unserer Vorgabe) und
/// <c>WINDFANG_TEST_CLAMD_STOCK</c> (Grundeinstellung), der Befehlszeilenweg mit <c>WINDFANG_TEST_CLAMSCAN</c> (Pfad von <c>clamscan</c>) und
/// <c>WINDFANG_TEST_WORK</c> (Arbeitsordner), siehe docs/scanners.md.
/// </summary>
[Collection(InTurn)]
public sealed class RealClamAvTests(ITestOutputHelper output)
{
    /// <summary>Klassen, die dasselbe <c>clamd</c> benutzen, laufen nacheinander: Jede beginnt mit einer Grenzprobe von 2 GB, und zwei zugleich brauchen mehr Speicher, als es hat.</summary>
    internal const string InTurn = "echtes ClamAV";

    private static ICheckedScanner Create(string variable, long maxBytes = ScannerSettings.DefaultMaxBytes) => new ScannerFactory(new()).Create(new()
    {
        Id = "clamav", Kind = ScannerKind.ClamAv, Address = Environment.GetEnvironmentVariable(variable)!, MaxBytes = maxBytes, MaxAge = TimeSpan.FromDays(365), ConnectTimeout = TimeSpan.FromMinutes(1),
    });

    private void Show(ScannerCheck check)
    {
        output.WriteLine($"{check.EngineVersion} bereit={check.Ready} {check.Reason}");
        foreach (var step in check.Steps) output.WriteLine($"  {step.Step}: {step.Passed} {step.Outcome} {step.Threat} {step.Reason} {step.Duration.TotalSeconds:0.0} s");
    }

    [RealScannerFact("WINDFANG_TEST_CLAMD")]
    public async Task Mit_unserer_Vorgabe_bereit_und_nichts_Boeses_sauber()
    {
        var scanner = Create("WINDFANG_TEST_CLAMD");
        var check = await scanner.CheckAsync(default);
        Show(check);
        Assert.True(check is { Ready: true, LimitTestPassed: true });

        async Task<ScanResult> ScanAsync(IInspectionSource content)
        {
            var result = await scanner.ScanAsync(content, default);
            output.WriteLine($"{content.Length,12} {result.Outcome} {result.Threat} {result.Reason} {result.SignatureStamp} {result.Duration.TotalSeconds:0.0} s");
            return result;
        }

        var eicar = ProbeFiles.Eicar();
        Assert.Equal(ScanOutcome.Clean, (await ScanAsync(new TestSource("Rezept 1"u8.ToArray()))).Outcome);
        Assert.Equal(ScanOutcome.Clean, (await ScanAsync(new TestSource([]))).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync(new TestSource(eicar))).Outcome);
        var zip = ZipDirectoryTests.Zip(("a.txt", new byte[100_000]), ("eicar.com", eicar));
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync(new TestSource(zip))).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync(new TestSource(ZipDirectoryTests.Zip(("a.zip", zip))))).Outcome);

        // BZip2 packt die Dateiprüfung aus, also muss auch ClamAV hineinsehen
        using var packed = new MemoryStream();
        using (var bzip2 = new SharpCompress.Compressors.BZip2.BZip2Stream(packed, SharpCompress.Compressors.CompressionMode.Compress, false)) bzip2.Write(eicar);
        var entry = new RawEntry("eicar.com", packed.ToArray()) { Method = 12, Length = (uint)eicar.Length, Crc = Zip.Crc(eicar) };
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync(new TestSource(Zip.Of(("innen.zip", Zip.Raw(entry)))))).Outcome);

        // Hinter der Größengrenze
        Assert.Equal(ScannerReasons.TooLarge, (await ScanAsync(ProbeFiles.Limit(ScannerSettings.DefaultMaxBytes + 1))).Reason);
        // Ein Eintrag über MaxFileSize: clamd selbst antwortete hier „OK“
        Assert.Equal(ScannerReasons.EntryTooLarge, (await ScanAsync(new TestSource(BigEntry()))).Reason);
    }

    /// <summary>Mit der Speichergrenze aus der Anleitung: Ohne die Reihenfolge am Scanner beendete das Betriebssystem hier <c>clamd</c>.</summary>
    [RealScannerFact("WINDFANG_TEST_CLAMD")]
    public async Task Mehrere_grosse_Archive_zugleich_beenden_clamd_nicht()
    {
        var scanner = Create("WINDFANG_TEST_CLAMD");
        Assert.True((await scanner.CheckAsync(default)).Ready);
        var large = Enumerable.Range(0, 3).Select(_ => scanner.ScanAsync(ProbeFiles.Limit(1800L << 20), default)).ToList();
        while (!large.TrueForAll(t => t.IsCompleted))
        {
            var small = await scanner.ScanAsync(new TestSource("Rezept 1"u8.ToArray()), default);
            Assert.Equal((ScanOutcome.Clean, null), (small.Outcome, small.Reason));
            await Task.WhenAny(Task.WhenAll(large), Task.Delay(1000));
        }
        foreach (var result in await Task.WhenAll(large))
        {
            output.WriteLine($"{result.Outcome} {result.Threat} {result.Reason} {result.Duration.TotalSeconds:0.0} s");
            Assert.Equal(ScanOutcome.Infected, result.Outcome);
        }
    }

    [RealScannerFact("WINDFANG_TEST_CLAMD_STOCK")]
    public async Task Die_Grundeinstellung_faellt_durch()
    {
        // 100 MB ist dort die Grenze, die Grenzprobe besteht sie also
        var check = await Create("WINDFANG_TEST_CLAMD_STOCK", 100L << 20).CheckAsync(default);
        Show(check);
        Assert.True(check.Steps.Single(s => s.Step == ProbeStep.Limit).Passed);
        Assert.Equal((false, ScannerReasons.LimitsSilent), (check.Ready, check.Reason));

        var large = await Create("WINDFANG_TEST_CLAMD_STOCK").CheckAsync(default);
        Show(large);
        Assert.Equal((false, ScannerReasons.TooLarge), (large.Ready, large.Reason));
    }

    [RealScannerFact("WINDFANG_TEST_CLAMSCAN")]
    public async Task Das_Programm_clamscan_mit_dem_Profil_aus_der_Anleitung()
    {
        var program = Environment.GetEnvironmentVariable("WINDFANG_TEST_CLAMSCAN")!;
        var environment = new ScannerEnvironment
        {
            WorkFolder = Environment.GetEnvironmentVariable("WINDFANG_TEST_WORK"),
            Commands = new Dictionary<string, CommandProfile>
            {
                ["silent"] = Profile(),
                ["clamscan"] = Profile("--alert-exceeds-max=yes", "--alert-encrypted=yes"),
            },
        };
        CommandProfile Profile(params string[] more) => new()
        {
            Program = program, Arguments = ["--no-summary", "--stdout", .. more, "--max-filesize=50M", "--max-scansize=300M", "{file}"],
            CleanExitCodes = [0], InfectedExitCodes = [1], ThreatPattern = "^.*: (.+) FOUND$", VersionArguments = ["--version"],
        };
        ICheckedScanner Scanner(string name) => new ScannerFactory(environment).Create(new()
        {
            Id = name, Kind = ScannerKind.Command, Address = name, MaxBytes = 50L << 20, MaxAge = TimeSpan.FromDays(365), ConnectTimeout = TimeSpan.FromMinutes(1),
        });

        var silent = await Scanner("silent").CheckAsync(default);
        Show(silent);
        Assert.Equal((false, ScannerReasons.LimitsSilent), (silent.Ready, silent.Reason));
        var check = await Scanner("clamscan").CheckAsync(default);
        Show(check);
        Assert.True(check is { Ready: true, LimitTestPassed: true });
    }

    /// <summary>2,1 GB Nullen in rund 2 MB.</summary>
    private static byte[] BigEntry()
    {
        using var packed = new MemoryStream();
        using (var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry("gross.bin", CompressionLevel.Fastest).Open();
            var block = new byte[1 << 20];
            for (var i = 0; i < 2100; i++) stream.Write(block);
        }
        return packed.ToArray();
    }
}

/// <summary>Nur wenn die Umgebungsvariable einen echten Scanner nennt.</summary>
internal sealed class RealScannerFactAttribute : FactAttribute
{
    public RealScannerFactAttribute(string variable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable))) Skip = variable + " ist nicht gesetzt";
    }
}
