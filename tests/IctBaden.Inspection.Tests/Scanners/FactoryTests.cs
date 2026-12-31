// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Einstellungen und Demo-Scanner.</summary>
public sealed class FactoryTests
{
    private static readonly string Program = Path.Combine(Path.GetTempPath(), "scanner");

    private static ScannerFactory Factory(CommandProfile? profile = null, bool demo = false, string? folder = "arbeit") => new(new()
    {
        Demo = demo,
        WorkFolder = folder is null ? null : Path.Combine(Path.GetTempPath(), folder),
        Commands = profile is null ? new Dictionary<string, CommandProfile>() : new() { ["test"] = profile },
    });

    private static CommandProfile Profile() => new() { Program = Program, Arguments = ["{file}"], CleanExitCodes = [0], InfectedExitCodes = [1] };

    private static ScannerSettings ClamAv() => new() { Id = "clamav", Kind = ScannerKind.ClamAv, Address = "tcp://127.0.0.1:3310" };

    private static ScannerSettings Command(string name = "test") => new() { Id = "programm", Kind = ScannerKind.Command, Address = name };

    [Fact]
    public void Nennt_jeden_Fehler_mit_Feld()
    {
        void Check(ScannerSettings settings, string? field, ScannerFactory? factory = null)
        {
            var problems = (factory ?? Factory()).Validate(settings);
            Assert.Equal(field is null ? [] : [field], problems.Select(p => p.Field));
            Assert.All(problems, p => Assert.Contains(p.Id, ScannerSettingProblems.All));
            if (field is not null) Assert.Throws<ArgumentException>(() => (factory ?? Factory()).Create(settings));
        }

        Check(ClamAv(), null);
        Check(ClamAv() with { Id = "Clam AV" }, "Id");
        Check(ClamAv() with { MaxBytes = 3L << 30 }, "MaxBytes");
        Check(ClamAv() with { MaxBytes = 0 }, "MaxBytes");
        Check(ClamAv() with { Parallel = 0 }, "Parallel");
        Check(ClamAv() with { Timeout = TimeSpan.Zero }, "Timeout");
        Check(ClamAv() with { MaxAge = TimeSpan.FromDays(1) }, "MaxAge");
        Check(ClamAv() with { Address = "clamav:3310" }, "Address");
        Check(new() { Id = "icap", Kind = ScannerKind.Icap, Address = "icap://127.0.0.1/avscan", MaxBytes = 10L << 30 }, null);
        Check(new() { Id = "demo", Kind = ScannerKind.Demo }, "Kind");

        // Ein Programm kommt nur aus der Konfigurationsdatei: Die Einstellungen nennen höchstens seinen Namen
        Check(Command(), null, Factory(Profile()));
        Check(Command("/bin/sh"), "Address", Factory(Profile()));
        Check(Command(), "WorkFolder", Factory(Profile(), folder: null));
        Check(Command(), "Program", Factory(Profile() with { Program = "clamscan" }));
        Check(Command(), "Program", Factory(Profile() with { Program = Program + ".CMD" }));
        Check(Command(), "Arguments", Factory(Profile() with { Arguments = ["--alles"] }));
        Check(Command(), "CleanExitCodes", Factory(Profile() with { CleanExitCodes = [0, 1] }));
        Check(Command(), "ThreatPattern", Factory(Profile() with { ThreatPattern = "(" }));
        Check(Command(), "ThreatPattern", Factory(Profile() with { ThreatPattern = @"(a)\1" }));
        if (!OperatingSystem.IsWindows()) Check(new() { Id = "defender", Kind = ScannerKind.Defender }, "Kind");
    }

    [Fact]
    public void Kennungen_sind_eindeutig_und_vollstaendig()
    {
        static string[] Constants(Type type) => [.. type.GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).Order()];
        Assert.Equal(Constants(typeof(ScannerReasons)), ScannerReasons.All.Order());
        Assert.Equal(Constants(typeof(ScannerWarnings)), ScannerWarnings.All.Order());
        Assert.Equal(Constants(typeof(ScannerSettingProblems)), ScannerSettingProblems.All.Order());
        Assert.Equal(ScannerReasons.All.Count + ScannerWarnings.All.Count, ScannerReasons.All.Concat(ScannerWarnings.All).Distinct().Count());
        Assert.True(ScannerReasons.IsTransient("etwas.unbekanntes"));
    }

    [Fact]
    public async Task Der_Demo_Scanner_besteht_dieselben_Proben()
    {
        var scanner = Factory(demo: true).Create(new() { Id = "demo", Kind = ScannerKind.Demo, MaxBytes = 80 << 20 });
        var check = await scanner.CheckAsync(default);
        Assert.True(check is { Ready: true, LimitTestPassed: true });
        var health = await scanner.HealthAsync(default);
        Assert.Equal(("Demo-Scanner", ScannerWarnings.Demo), (health.Status.EngineVersion, Assert.Single(health.Warnings)));

        async Task<ScanResult> ScanAsync(byte[] content) => await scanner.ScanAsync(new TestSource(content), default);
        var marker = "WINDFANG-DEMO-FUND"u8.ToArray();
        Assert.Equal(ScanOutcome.Clean, (await ScanAsync("Rezept"u8.ToArray())).Outcome);
        Assert.Equal(ScanOutcome.Clean, (await ScanAsync(ZipDirectoryTests.Zip(("a.txt", "Rezept"u8.ToArray())))).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync(ZipDirectoryTests.Zip(("a.zip", ZipDirectoryTests.Zip(("b.txt", marker))))) ).Outcome);
        // Genau über der Grenze des Lesepuffers
        Assert.Equal(ScanOutcome.Infected, (await ScanAsync([.. new byte[(1 << 20) - 5], .. marker, .. new byte[100]])).Outcome);
        Assert.Equal(ScannerReasons.LimitExceeded, (await ScanAsync(ZipDirectoryTests.Zip(("a", new byte[65 << 20])))).Reason);
    }
}
