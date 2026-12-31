// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Scanner als Programm: Befehlszeile mit echten Prozessen, Defender mit nachgestellten.</summary>
public sealed class ProgramTests : IDisposable
{
    private static readonly byte[] Text = "harmloser Inhalt"u8.ToArray();
    private static readonly byte[] Marked = System.Text.Encoding.ASCII.GetBytes(Detection.Marker);

    private readonly TestFolder _folder = new();
    private readonly string _work;

    public ProgramTests() => _work = Directory.CreateDirectory(Path.Combine(_folder.Path, "arbeit")).FullName;

    public void Dispose()
    {
        Assert.Empty(Directory.EnumerateFileSystemEntries(_work)); // nie bleibt Klartext liegen
        _folder.Dispose();
    }

    private CommandProfile Profile(string? script = null) => new()
    {
        Program = script is null ? _folder.File("scanner.exe") : "/bin/sh",
        Arguments = script is null ? ["--pruefe", "{file}"] : [_folder.File("scanner.sh", script), "{file}"],
        CleanExitCodes = [0],
        InfectedExitCodes = [1],
        ThreatPattern = @"^.*: (.+) FOUND$",
    };

    private static ScannerSettings Settings(ScannerKind kind = ScannerKind.Command) => new() { Id = "programm", Kind = kind, Address = "test", MaxBytes = 1 << 20, Timeout = TimeSpan.FromMinutes(2), ConnectTimeout = TimeSpan.FromMinutes(1) };

    private CommandScanner Scanner(CommandProfile profile, IProgramRunner? programs = null, TimeSpan? timeout = null) =>
        new(Settings() with { Timeout = timeout ?? TimeSpan.FromMinutes(2) }, profile, _work, programs ?? new ProgramRunner(), TimeProvider.System);

    [UnixFact]
    public async Task Echtes_Programm_bekommt_die_Datei_und_nur_eine_bereinigte_Umgebung()
    {
        Environment.SetEnvironmentVariable("WINDFANG_TEST_GEHEIM", "geheim");
        var log = Path.Combine(_folder.Path, "log");
        var profile = Profile($"env > '{log}'; stat -c %a \"$1\" >> '{log}'; pwd >> '{log}'; if grep -q {Detection.Marker} \"$1\"; then echo \"$1: Test.Fund FOUND\"; exit 1; fi; exit 0");

        var found = await Scanner(profile).ScanAsync(new TestSource(Marked), default);
        Assert.Equal((ScanOutcome.Infected, "Test.Fund"), (found.Outcome, found.Threat));
        var clean = await Scanner(profile).ScanAsync(new TestSource(Text), default);
        Assert.Equal(ScanOutcome.Clean, clean.Outcome);

        var seen = await File.ReadAllTextAsync(log);
        Assert.DoesNotContain("WINDFANG", seen);
        Assert.Contains("\n600\n" + _work + "\n", seen);
    }

    /// <summary>Dasselbe auf jedem System: Das Testprogramm selbst spielt den Scanner.</summary>
    [Theory]
    [InlineData("utf8"), InlineData("utf16")]
    public async Task Echtes_Programm_mit_Windows_Zeilen(string encoding)
    {
        Environment.SetEnvironmentVariable("WINDFANG_TEST_GEHEIM", "geheim");
        var profile = Profile() with { Program = Worker.IsolationTests.Dotnet, Arguments = [typeof(ProgramTests).Assembly.Location, "scan", "{file}", encoding] };
        var found = await Scanner(profile).ScanAsync(new TestSource(Marked), default);
        Assert.Equal((ScanOutcome.Infected, "Test.Fund"), (found.Outcome, found.Threat));
        Assert.Equal(ScanOutcome.Clean, (await Scanner(profile).ScanAsync(new TestSource(Text), default)).Outcome);
    }

    [UnixFact]
    public async Task Viel_Ausgabe_haelt_nicht_auf()
    {
        var result = await Scanner(Profile("head -c 5000000 /dev/zero; head -c 5000000 /dev/zero >&2; exit 0")).ScanAsync(new TestSource(Text), default);
        Assert.Equal(ScanOutcome.Clean, result.Outcome);
    }

    [UnixFact]
    public async Task Zeitablauf_beendet_auch_Kindprozesse()
    {
        var pid = Path.Combine(_folder.Path, "pid");
        var result = await Scanner(Profile($"sleep 600 & echo $! > '{pid}'; wait"), timeout: TimeSpan.FromSeconds(2)).ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Timeout, true), (result.Outcome, result.Reason, result.Transient));
        if (!File.Exists(pid) || !int.TryParse(await File.ReadAllTextAsync(pid), out var child)) return; // langsamer Rechner: gar nicht erst so weit gekommen
        for (var i = 0; i < 600 && Alive(child); i++) await Task.Delay(100);
        Assert.False(Alive(child));
    }

    private static bool Alive(int id)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(0, "", ScanOutcome.Clean, null, null)]
    [InlineData(1, "a: Test.Fund FOUND", ScanOutcome.Infected, "Test.Fund", null)]
    [InlineData(1, "ohne Namen", ScanOutcome.Infected, null, null)]
    [InlineData(1, "a: Heuristics.Limits.Exceeded.MaxFileSize FOUND", ScanOutcome.Unchecked, "Heuristics.Limits.Exceeded.MaxFileSize", ScannerReasons.LimitExceeded)]
    [InlineData(2, "", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    [InlineData(-1, "", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    [InlineData(137, "", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    public async Task Nur_zugeordnete_Rueckgabewerte_zaehlen(int code, string output, ScanOutcome outcome, string? threat, string? reason)
    {
        var programs = new FakePrograms((_, _) => new(code, output));
        var result = await Scanner(Profile(), programs).ScanAsync(new TestSource(Text), default);
        Assert.Equal((outcome, threat, reason), (result.Outcome, result.Threat, result.Reason));
        Assert.Equal("--pruefe", programs.Calls.Single()[1]);
    }

    [Fact]
    public async Task Eine_veraenderte_oder_verschwundene_Datei_ist_ein_Fund()
    {
        var gone = await Scanner(Profile(), new FakePrograms((_, a) => { File.Delete(a[1]); return new(0, ""); })).ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Infected, ScannerReasons.FileRemoved), (gone.Outcome, gone.Reason));
        var changed = await Scanner(Profile(), new FakePrograms((_, a) => { File.WriteAllText(a[1], "harmloser Inhal!"); return new(0, ""); })).ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Infected, ScannerReasons.ContentChanged), (changed.Outcome, changed.Reason));
    }

    [Fact]
    public async Task Kennt_Stand_und_Alter_der_Signaturen()
    {
        var version = new FakePrograms((_, _) => new(0, "ClamAV 1.4.7/28210/Mon Jun 15 06:26:32 2026\n"));
        var status = await Scanner(Profile() with { VersionArguments = ["--version"] }, version).StatusAsync(default);
        Assert.Equal((true, "ClamAV 1.4.7", new DateTimeOffset(2026, 6, 15, 6, 26, 32, TimeSpan.Zero)), (status.Ready, status.EngineVersion, status.SignaturesAt));

        var signatures = _folder.File("signaturen/stand.dat");
        File.SetLastWriteTimeUtc(signatures, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        var other = new FakePrograms((_, _) => new(0, "Fremder Scanner 7\n"));
        var profile = Profile() with { VersionArguments = ["-v"], SignaturePath = Path.GetDirectoryName(signatures) };
        status = await Scanner(profile, other).StatusAsync(default);
        Assert.Equal((true, "Fremder Scanner 7", new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero)), (status.Ready, status.EngineVersion, status.SignaturesAt));

        Assert.Equal(ScannerReasons.SignaturesUnknown, (await Scanner(profile with { SignaturePath = Path.Combine(_folder.Path, "fehlt") }, other).StatusAsync(default)).Reason);
        Assert.Equal(ScannerReasons.Unreachable, (await Scanner(Profile() with { Program = Path.Combine(_folder.Path, "fehlt") }).StatusAsync(default)).Reason);
    }

    [Fact]
    public async Task Raeumt_Reste_eines_Absturzes_weg()
    {
        var old = Path.Combine(_work, "scan-0123.tmp");
        await File.WriteAllTextAsync(old, "Klartext");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-1));
        await Scanner(Profile()).StatusAsync(default);
        Assert.False(File.Exists(old));
    }

    // --- Defender ---

    private const string Active = """{"service":true,"antivirus":true,"engine":"1.1.26050.1","product":"4.18.26050.3","signatures":"1.451.20.0","updated":"2026-06-15T04:00:00Z"}""";

    private DefenderPlaces Places()
    {
        _folder.File("Platform/4.18.25010.11-0/MpCmdRun.exe");
        _folder.File("Platform/4.18.26050.3-0/MpCmdRun.exe");
        _folder.File("Platform/4.18.9999.1-0/anderes.txt");
        return new(Path.Combine(_folder.Path, "Platform"), Path.Combine(_folder.Path, "fehlt.exe"), "powershell.exe");
    }

    private DefenderScanner Defender(IProgramRunner programs) => new(Settings(ScannerKind.Defender), _work, programs, Places(), new ManualTime());

    [Theory]
    [InlineData(0, "Scanning ... found no threats.", ScanOutcome.Clean, null, null)]
    [InlineData(2, "Threat  : Virus:DOS/Test_File", ScanOutcome.Infected, "Virus:DOS/Test_File", null)]
    [InlineData(2, "CmdTool: Failed with hr = 0x80508023.", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    [InlineData(1, "", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    public async Task Defender_deutet_Rueckgabewert_und_Ausgabe(int code, string output, ScanOutcome outcome, string? threat, string? reason)
    {
        var programs = new FakePrograms((_, _) => new(code, output));
        var result = await Defender(programs).ScanAsync(new TestSource(Text), default);
        Assert.Equal((outcome, threat, reason), (result.Outcome, result.Threat, result.Reason));
        var call = programs.Calls.Single();
        Assert.EndsWith(Path.Combine("4.18.26050.3-0", "MpCmdRun.exe"), call[0]);
        Assert.Contains("-DisableRemediation", call);
    }

    [Fact]
    public async Task Defender_wertet_eine_entfernte_Datei_als_Fund()
    {
        var result = await Defender(new FakePrograms((_, a) => { File.Delete(a[4]); return new(0, ""); })).ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Infected, ScannerReasons.FileRemoved), (result.Outcome, result.Reason));
    }

    [Fact]
    public async Task Defender_nur_wenn_er_eingeschaltet_ist()
    {
        var status = await Defender(new FakePrograms((_, _) => new(0, Active))).StatusAsync(default);
        Assert.Equal((true, "1.451.20.0", new DateTimeOffset(2026, 6, 15, 4, 0, 0, TimeSpan.Zero)), (status.Ready, status.SignatureStamp, status.SignaturesAt));
        Assert.True((await Defender(new FakePrograms((_, _) => new(0, "#< CLIXML\n<Objs Version=\"1.1.0.1\"/>\n" + Active + "\n"))).StatusAsync(default)).Ready);
        Assert.Equal(ScannerReasons.Inactive, (await Defender(new FakePrograms((_, _) => new(0, Active.Replace("\"antivirus\":true", "\"antivirus\":false")))).StatusAsync(default)).Reason);
        Assert.Equal(ScannerReasons.Inactive, (await Defender(new FakePrograms((_, _) => new(1, "Klasse fehlt"))).StatusAsync(default)).Reason);
        Assert.Equal(ScannerReasons.UnexpectedReply, (await Defender(new FakePrograms((_, _) => new(0, "{}"))).StatusAsync(default)).Reason);
    }
}
