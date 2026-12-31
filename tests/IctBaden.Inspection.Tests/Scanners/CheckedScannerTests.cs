// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Proben, Signaturalter und Ausfälle am fertigen Scanner aus der Fabrik: In keinem Fall darf „sauber“ herauskommen.</summary>
public sealed class CheckedScannerTests
{
    private static readonly byte[] Text = "harmloser Inhalt"u8.ToArray();

    private readonly ManualTime _time = new();

    private ICheckedScanner Create(int port, Func<ScannerSettings, ScannerSettings>? change = null) =>
        new ScannerFactory(new(), _time).Create((change ?? (s => s))(ClamAvTests.Settings(port)));

    private static async Task RefusesAsync(ICheckedScanner scanner, string reason, byte[]? content = null)
    {
        var result = await scanner.ScanAsync(new TestSource(content ?? Text), default);
        Assert.Equal((ScanOutcome.Unchecked, reason, ScannerReasons.IsTransient(reason)), (result.Outcome, result.Reason, result.Transient));
    }

    [Fact]
    public async Task Entscheidet_erst_nach_bestandenen_Proben()
    {
        await using var server = new FakeClamd();
        var scanner = Create(server.Port);
        await RefusesAsync(scanner, ScannerReasons.NotChecked);
        Assert.Empty(server.Received);

        var check = await scanner.CheckAsync(default);

        Assert.True(check is { Ready: true, SelfTestPassed: true, LimitTestPassed: true, LimitBytes: 1 << 20, EngineVersion: "ClamAV 1.4.7" });
        Assert.Equal(Enum.GetValues<ProbeStep>(), check.Steps.Select(s => s.Step));
        var result = await scanner.ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Clean, "clamav", "ClamAV 1.4.7", "28210/Mon Jun 15 06:26:32 2026"), (result.Outcome, result.Scanner, result.EngineVersion, result.SignatureStamp));
        Assert.Equal(new DateTimeOffset(2026, 6, 15, 6, 26, 32, TimeSpan.Zero), result.SignaturesAt);
        Assert.Empty((await scanner.HealthAsync(default)).Warnings);
        Assert.Empty(server.Violations);
    }

    [Theory]
    [InlineData("blind", ScannerReasons.SelfTestMissed, 1)]
    [InlineData("alles Fund", ScannerReasons.HarmlessRejected, 2)]
    [InlineData("nur der Anfang", ScannerReasons.LimitTestMissed, 3)]
    [InlineData("Grundeinstellung", ScannerReasons.LimitsSilent, 4)]
    public async Task Erkennt_unzuverlaessige_Scanner(string kind, string reason, int steps)
    {
        await using var server = new FakeClamd
        {
            Reply = kind switch
            {
                "blind" => _ => "stream: OK\0",
                "alles Fund" => _ => "stream: X FOUND\0",
                "nur der Anfang" => c => FakeClamd.Silent(c[..Math.Min(c.Length, 500_000)]),
                _ => FakeClamd.Silent,
            },
        };
        var scanner = Create(server.Port);
        var check = await scanner.CheckAsync(default);

        Assert.Equal((false, reason, steps), (check.Ready, check.Reason, check.Steps.Count));
        Assert.Equal((false, reason), ((await scanner.StatusAsync(default)) is var s ? (s.Ready, s.Reason) : default));
        await RefusesAsync(scanner, reason);
    }

    [Fact]
    public async Task Zu_kleine_Grenze_im_Scanner_faellt_bei_der_Grenzprobe_auf()
    {
        await using var server = new FakeClamd { StreamMaxLength = 500_000 };
        var check = await Create(server.Port).CheckAsync(default);
        Assert.Equal((false, ScannerReasons.TooLarge), (check.Ready, check.Reason));
    }

    [Fact]
    public async Task Verschwiegene_Grenzen_gehen_nur_ausdruecklich_und_mit_Warnung()
    {
        await using var server = new FakeClamd { Reply = FakeClamd.Silent };
        var scanner = Create(server.Port, s => s with { AllowSilentLimits = true });
        var check = await scanner.CheckAsync(default);
        Assert.True(check is { Ready: true, SelfTestPassed: true, LimitTestPassed: false });
        Assert.Equal([ScannerWarnings.SilentLimits], (await scanner.HealthAsync(default)).Warnings);
        Assert.Equal(ScanOutcome.Clean, (await scanner.ScanAsync(new TestSource(Text), default)).Outcome);
    }

    [Fact]
    public async Task Warnt_ab_drei_und_sperrt_ab_sieben_Tagen()
    {
        await using var server = new FakeClamd();
        var scanner = Create(server.Port);
        async Task<ScannerHealth> AfterAsync(TimeSpan time)
        {
            _time.Advance(time);
            await scanner.CheckAsync(default);
            return await scanner.HealthAsync(default);
        }

        Assert.Empty((await AfterAsync(TimeSpan.FromDays(2))).Warnings);
        var aging = await AfterAsync(TimeSpan.FromDays(1));
        Assert.True(aging.Status.Ready);
        Assert.Equal([ScannerWarnings.SignaturesAging], aging.Warnings);
        var stale = await AfterAsync(TimeSpan.FromDays(4));
        Assert.Equal((false, ScannerReasons.SignaturesStale), (stale.Status.Ready, stale.Status.Reason));
        await RefusesAsync(scanner, ScannerReasons.SignaturesStale);

        // Neue Signaturen: gleich wieder bereit
        server.Version = "ClamAV 1.4.7/28217/Mon Jun 22 06:00:00 2026\0";
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("28217/Mon Jun 22 06:00:00 2026", (await scanner.ScanAsync(new TestSource(Text), default)).SignatureStamp);
    }

    [Theory]
    [InlineData("ClamAV 1.4.7\0")]
    [InlineData("ClamAV 1.4.7/28210/Mon Jun 29 06:26:32 2026\0")] // zwei Wochen in der Zukunft
    public async Task Ohne_glaubhaftes_Datum_nicht_bereit(string version)
    {
        await using var server = new FakeClamd { Version = version };
        var scanner = Create(server.Port);
        Assert.True((await scanner.CheckAsync(default)).Ready);
        await RefusesAsync(scanner, ScannerReasons.SignaturesUnknown);
    }

    [Fact]
    public async Task Proben_laufen_ab_und_gelten_nur_fuer_denselben_Stand()
    {
        await using var server = new FakeClamd();
        var scanner = Create(server.Port);
        await scanner.CheckAsync(default);
        server.Version = "ClamAV 1.5.0/28210/Mon Jun 15 06:26:32 2026\0";
        _time.Advance(TimeSpan.FromMinutes(1));
        await RefusesAsync(scanner, ScannerReasons.CheckOverdue);

        Assert.True((await scanner.CheckAsync(default)).Ready);
        Assert.True((await scanner.StatusAsync(default)).Ready);
        _time.Advance(TimeSpan.FromHours(49));
        await RefusesAsync(scanner, ScannerReasons.CheckOverdue);
    }

    [Theory]
    [InlineData("haengt", ScannerReasons.Timeout)]
    [InlineData("getrennt", ScannerReasons.Disconnected)]
    [InlineData("Unsinn", ScannerReasons.UnexpectedReply)]
    public async Task Ausfall_nach_bestandenen_Proben_gibt_nichts_frei(string kind, string reason)
    {
        await using var server = new FakeClamd();
        var scanner = Create(server.Port, s => kind == "haengt" ? s with { Timeout = TimeSpan.FromSeconds(15) } : s);
        Assert.True((await scanner.CheckAsync(default)).Ready);

        if (kind == "haengt") server.HangOnScan = true;
        else if (kind == "getrennt") server.Early = (1000, null);
        else server.Reply = _ => "alles gut\0";
        await RefusesAsync(scanner, reason, new byte[1 << 20]);
        if (kind != "haengt") Assert.False((await scanner.CheckAsync(default)).Ready);
    }

    [Fact]
    public async Task Abgeschalteter_Scanner_gibt_nichts_frei()
    {
        ICheckedScanner scanner;
        await using (var server = new FakeClamd())
        {
            scanner = Create(server.Port);
            Assert.True((await scanner.CheckAsync(default)).Ready);
        }
        // Auch solange der gute Zustand noch gemerkt ist
        await RefusesAsync(scanner, ScannerReasons.Unreachable);
        _time.Advance(TimeSpan.FromMinutes(1));
        await RefusesAsync(scanner, ScannerReasons.Unreachable);
        Assert.Equal(ScannerReasons.Unreachable, (await scanner.CheckAsync(default)).Reason);
    }

    [Fact]
    public async Task Zu_grosse_und_stillschweigend_uebergangene_Inhalte_gehen_nicht_an_den_Scanner()
    {
        await using var server = new FakeClamd();
        var scanner = Create(server.Port);
        await scanner.CheckAsync(default);
        var before = server.Received.Count;
        await RefusesAsync(scanner, ScannerReasons.TooLarge, new byte[(1 << 20) + 1]);
        await RefusesAsync(scanner, ScannerReasons.EntryTooLarge, ZipDirectoryTests.Zip(("gross.bin", new byte[(1 << 20) + 1])));
        await RefusesAsync(scanner, ScannerReasons.ArchiveUnreadable, ZipDirectoryTests.Zip(("a.txt", Text))[..^10]);
        Assert.Equal(before, server.Received.Count);
    }

    [Fact]
    public async Task ICAP_warnt_weil_das_Alter_der_Signaturen_unbekannt_bleibt()
    {
        await using var server = new FakeIcap();
        var scanner = new ScannerFactory(new(), _time).Create(new() { Id = "icap", Kind = ScannerKind.Icap, Address = $"icap://127.0.0.1:{server.Port}/scan", MaxBytes = 1 << 20 });
        Assert.True((await scanner.CheckAsync(default)).Ready);
        Assert.Equal(ScanOutcome.Clean, (await scanner.ScanAsync(new TestSource(Text), default)).Outcome);
        Assert.Equal([ScannerWarnings.SignatureAgeUnknown], (await scanner.HealthAsync(default)).Warnings);

        _time.Advance(TimeSpan.FromDays(7));
        await scanner.CheckAsync(default);
        Assert.Equal([ScannerWarnings.SignatureAgeUnknown, ScannerWarnings.SignaturesUnchanged], (await scanner.HealthAsync(default)).Warnings);
        Assert.Empty(server.Violations);
    }

    /// <summary>Zwei große Archive zugleich nahmen ClamAV den Speicher. Kleines wartet trotzdem nicht auf sie.</summary>
    [Fact]
    public async Task Grosse_Dateien_kommen_nacheinander_dran_und_kleine_nebenher()
    {
        const int Large = 2000;
        using var release = new SemaphoreSlim(0);
        var (now, most, started) = (0, 0, 0);
        await using var server = new FakeClamd();
        server.Reply = content =>
        {
            if (content.Length != Large) return FakeClamd.Careful(content);
            most = Math.Max(most, Interlocked.Increment(ref now));
            Interlocked.Increment(ref started);
            release.Wait();
            Interlocked.Decrement(ref now);
            return "stream: OK\0";
        };
        var scanner = Create(server.Port, s => s with { Parallel = 4, LargeBytes = Large, Timeout = TimeSpan.FromMinutes(5) });
        await scanner.CheckAsync(default);

        var large = Enumerable.Range(0, 5).Select(_ => scanner.ScanAsync(new TestSource(new byte[Large]), default)).ToList();
        while (Volatile.Read(ref started) == 0) await Task.Delay(10);
        // Fünf große stehen an, einer läuft: Alles Kleine geht daran vorbei
        try
        {
            for (var i = 0; i < 10; i++) Assert.Equal(ScanOutcome.Clean, (await scanner.ScanAsync(new TestSource(Text), default).WaitAsync(TimeSpan.FromMinutes(1))).Outcome);
        }
        finally
        {
            release.Release(5); // sonst hinge der Nachbau beim Aufräumen
        }
        Assert.All(await Task.WhenAll(large), r => Assert.Equal(ScanOutcome.Clean, r.Outcome));
        Assert.Equal((5, 1), (started, most));
    }

    [Fact]
    public async Task Prueft_nie_mehr_Dateien_zugleich_als_eingestellt()
    {
        int running = 0, most = 0;
        await using var server = new FakeClamd();
        var scanner = Create(server.Port, s => s with { Parallel = 2 });
        await scanner.CheckAsync(default);
        server.Reply = c =>
        {
            InterlockedMax(ref most, Interlocked.Increment(ref running));
            Thread.Sleep(20);
            Interlocked.Decrement(ref running);
            return "stream: OK\0";
        };
        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => scanner.ScanAsync(new TestSource(Text), default)));
        Assert.All(results, r => Assert.Equal(ScanOutcome.Clean, r.Outcome));
        Assert.InRange(most, 1, 2);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        for (var seen = target; value > seen;) seen = Interlocked.CompareExchange(ref target, value, seen) is var now && now == seen ? value : now;
    }
}
