// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Sammelt, was bei den Scannern ankommt, und zerlegt die schlichten ZIP wieder in ihre Dateien.</summary>
internal sealed class Receiver : IUnpackedReceiver
{
    public bool Together { get; init; }

    /// <summary>Jedes Stück, wie es ankam.</summary>
    public List<byte[]> Pieces { get; } = [];

    /// <summary>Jede einzelne Datei.</summary>
    public List<byte[]> Files { get; } = [];

    public async Task ReceiveAsync(IInspectionSource content, CancellationToken ct)
    {
        var bytes = await ReadAsync(content, 7777, ct);
        Pieces.Add(bytes);
        if (!Together || !bytes.AsSpan().StartsWith("PK\x03\x04"u8))
        {
            Files.Add(bytes);
            return;
        }
        // So, wie die Grenzprobe gebaut ist: ungepackt, ohne lange Form, ohne Angaben hinter den Daten
        Assert.Equal((0, 0), (BitConverter.ToUInt16(bytes, 6), BitConverter.ToUInt16(bytes, 8)));
        Assert.True(BitConverter.ToUInt32(bytes, 18) == BitConverter.ToUInt32(bytes, 22) && BitConverter.ToUInt16(bytes, 28) == 0);
        Assert.Null(await ZipDirectory.ProblemAsync(new TestSource(bytes), long.MaxValue, ct));
        using var zip = new ZipArchive(new MemoryStream(bytes));
        foreach (var entry in zip.Entries)
        {
            var data = new MemoryStream();
            await using var stream = await entry.OpenAsync(ct);
            await stream.CopyToAsync(data, ct);
            Files.Add(data.ToArray());
        }
    }

    public static async Task<byte[]> ReadAsync(IInspectionSource content, int piece, CancellationToken ct)
    {
        var bytes = new byte[content.Length];
        for (var at = 0; at < bytes.Length;)
        {
            var read = await content.ReadAsync(at, bytes.AsMemory(at, Math.Min(piece, bytes.Length - at)), ct);
            Assert.True(read > 0);
            at += read;
        }
        Assert.Equal(0, await content.ReadAsync(bytes.Length, new byte[1], ct));
        return bytes;
    }
}

/// <summary>Was die Prüfung auspackt, kommt bei den Scannern an, gleich wie es verpackt war.</summary>
public sealed class UnpackedTests
{
    /// <summary>Makros, Beilagen und Programme erlaubt: So geht am meisten durch.</summary>
    internal static readonly InspectionPolicy Relaxed = new() { AllowActiveContent = true, AllowExecutables = true, MaxEntryBytes = ScannerSettings.DefaultMaxBytes };

    /// <summary>So lang wie die Testdatei, und ohne Bytes, die ein Filter für Programme umrechnen würde.</summary>
    private static readonly byte[] Content = Encoding.ASCII.GetBytes("nur ein harmloser Inhalt".PadRight(68, '#'));

    public static TheoryData<string> Names => [.. Packings.All.Select(p => p.Name)];

    [Theory]
    [MemberData(nameof(Names))]
    public async Task Kommt_an_oder_die_Pruefung_haelt_es_an(string name)
    {
        var packing = Packings.All.Single(p => p.Name == name);
        var data = packing.Build(Content);
        foreach (var together in new[] { false, true })
        {
            var receiver = new Receiver { Together = together };
            var report = await new FileInspector().InspectAsync(packing.File, new MemorySource(data, 10_000), Relaxed, receiver, default);
            Inspect.Check(report);
            Assert.True(packing.Held == report.Verdict >= Verdict.Unchecked, Inspect.Show(report));
            if (!packing.Held) Assert.True(receiver.Files.Any(f => f.AsSpan().SequenceEqual(Content)), $"{receiver.Files.Count} Dateien, die gesuchte nicht: {Inspect.Show(report)}");
        }
    }

    [Fact]
    public async Task Eine_schlichte_Datei_geht_nicht_doppelt_an_die_Scanner()
    {
        var receiver = new Receiver();
        foreach (var (name, data) in new[] { ("a.csv", "a;b\r\n1;2\r\n"u8.ToArray()), ("a.png", Samples.Png), ("a.exe", Samples.Program), ("a.xml", "<a><b>Rezept</b><c>4711</c></a>"u8.ToArray()) })
            await new FileInspector().InspectAsync(name, new MemorySource(data), Relaxed, receiver, default);
        Assert.Empty(receiver.Pieces);
        // Und aus einem Archiv jede Datei einmal, das innere Archiv selbst gar nicht
        await new FileInspector().InspectAsync("a.zip", new MemorySource(Zip.Of(("a.txt", [1 + 'a']), ("b.zip", Zip.Of(("c.txt", [2 + 'a']))))), Relaxed, receiver, default);
        Assert.Equal(["b", "c"], receiver.Files.Select(Encoding.ASCII.GetString).Order());
    }

    [Fact]
    public async Task Was_die_Pruefung_nicht_oeffnen_kann_kommt_als_Ganzes_an()
    {
        var inner = SevenZipForge.Of([("a.txt", Content)], false, SevenZipCoder.Branch(4, 0xF7, 0x11, 1));
        var receiver = new Receiver();
        var report = await new FileInspector().InspectAsync("a.zip", new MemorySource(Zip.Of(("b.7z", inner))), Relaxed, receiver, default);
        report.Has(FindingIds.ArchiveUnreadable, Verdict.Unchecked);
        Assert.Contains(receiver.Files, f => f.AsSpan().SequenceEqual(inner));
    }

    [Fact]
    public async Task Fuer_Programme_Kleines_gesammelt_Grosses_einzeln()
    {
        var large = new byte[UnpackedBundle.Alone];
        large.AsSpan().Fill((byte)'g');
        var files = Enumerable.Range(0, 2 * UnpackedBundle.MostFiles + 1).Select(i => ($"a{i}.txt", Encoding.ASCII.GetBytes($"Nummer {i}"))).ToList();
        files.Insert(5, ("gross.txt", large));
        var receiver = new Receiver { Together = true };
        (await new FileInspector().InspectAsync("a.zip", new MemorySource(Zip.Of([.. files])), Relaxed with { MaxRatio = 100_000 }, receiver, default)).IsClean("zip");
        // Das große, zwei volle ZIP, und das letzte allein ohne Verpackung
        Assert.Equal(4, receiver.Pieces.Count);
        Assert.Equal("Nummer 2000", Encoding.ASCII.GetString(receiver.Pieces[^1]));
        Assert.Equal(files.Select(f => f.Item2.Length).Order(), receiver.Files.Select(f => f.Length).Order());

        // Viele mittlere: nie mehr als die Grenze auf einmal
        var middle = new Receiver { Together = true };
        var tar = Packings.Tar(System.Formats.Tar.TarEntryFormat.Ustar, [.. Enumerable.Range(0, 12).Select(i => ($"a{i}.txt", large[..^1]))]);
        (await new FileInspector().InspectAsync("a.tar", new MemorySource(tar), Relaxed, middle, default)).IsClean("tar");
        Assert.Equal(12, middle.Files.Count);
        Assert.All(middle.Pieces, p => Assert.InRange(p.Length, 1, UnpackedBundle.Most + 1000));
    }

    [Fact]
    public void Gesammelt_wird_nur_fuer_Scanner_die_ein_Programm_starten()
    {
        var factory = new ScannerFactory(new() { WorkFolder = Path.GetTempPath(), Commands = new Dictionary<string, CommandProfile> { ["x"] = new() { Program = Environment.ProcessPath!, Arguments = ["{file}"], CleanExitCodes = [0], InfectedExitCodes = [1] } } });
        var clamd = factory.Create(ClamAvTests.Settings(3310));
        var program = factory.Create(new() { Id = "y", Kind = ScannerKind.Command, Address = "x" });
        Assert.False(new UnpackedScans([clamd, null]).Together);
        Assert.True(new UnpackedScans([clamd, program]).Together);
    }

    [Fact]
    public async Task Was_fuer_die_Scanner_zu_gross_ist_bekommen_sie_nicht()
    {
        var receiver = new Receiver();
        var report = await new FileInspector().InspectAsync("a.zip", new MemorySource(Zip.Of(("a.txt", new string('x', 101).Select(c => (byte)c).ToArray()), ("b.txt", "klein"u8.ToArray()))), Relaxed with { MaxEntryBytes = 100 }, receiver, default);
        report.Has(FindingIds.LimitEntrySize, Verdict.Unchecked, "a.txt");
        Assert.Equal("klein", Encoding.ASCII.GetString(Assert.Single(receiver.Files)));
    }

    [Fact]
    public async Task Auch_vor_einer_erreichten_Grenze_Ausgepacktes_kommt_an()
    {
        var receiver = new Receiver();
        var zip = Zip.Of(("a.txt", Content), ("b.zip", Zip.Of(("c.zip", Zip.Of(("d.txt", Content))))));
        var report = await new FileInspector().InspectAsync("a.zip", new MemorySource(zip), Relaxed with { MaxDepth = 2 }, receiver, default);
        report.Has(FindingIds.LimitDepth, Verdict.Blocked);
        Assert.Contains(receiver.Files, f => f.AsSpan().SequenceEqual(Content));
    }

    [Fact]
    public async Task Die_Zeit_der_Scanner_zaehlt_nicht()
    {
        var slow = new Slow(TimeSpan.FromSeconds(3));
        var report = await new FileInspector().InspectAsync("a.zip", new MemorySource(Zip.Of("a.txt", "Hallo")), Relaxed with { Timeout = TimeSpan.FromSeconds(2) }, slow, default);
        report.IsClean("zip");
        Assert.True(slow.Called);
    }

    private sealed class Slow(TimeSpan time) : IUnpackedReceiver
    {
        public bool Together => false;

        public bool Called { get; private set; }

        public async Task ReceiveAsync(IInspectionSource content, CancellationToken ct)
        {
            Called = true;
            await Task.Delay(time, ct);
        }
    }

    // ---------- Ergebnisse zusammenfassen ----------

    private sealed class Scripted(params ScanResult[] answers) : IScanner
    {
        public int Asked { get; private set; }
        public string Id => "x";
        public int Parallel => 1;
        public long? MaxBytes => null;
        public Task<ScannerStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct) => Task.FromResult(answers[Asked++]);
    }

    private static ScanResult Answer(ScanOutcome outcome, string? reason = null, string stamp = "1", int minutes = 1) =>
        new(outcome, outcome == ScanOutcome.Infected ? "Fund" : null, reason, reason is not null && ScannerReasons.IsTransient(reason), "x", "Nachbau", null, stamp, TimeSpan.FromMinutes(minutes));

    [Fact]
    public async Task Das_schlechteste_Ergebnis_gewinnt()
    {
        var clean = Answer(ScanOutcome.Clean);
        var infected = Answer(ScanOutcome.Infected);
        var encrypted = Answer(ScanOutcome.Unchecked, ScannerReasons.Encrypted);
        var away = Answer(ScanOutcome.Unchecked, ScannerReasons.Unreachable);

        Assert.Equal((ScanOutcome.Clean, 3), Short(await Run([clean, clean], clean)));
        Assert.Equal((ScanOutcome.Infected, 2), Short(await Run([infected, clean], clean)));
        Assert.Equal((ScanOutcome.Infected, 2), Short(await Run([clean], infected)));
        Assert.Equal((ScanOutcome.Infected, 3), Short(await Run([encrypted, infected], clean)));
        Assert.Equal(ScannerReasons.Encrypted, (await Run([clean, encrypted], clean)).Reason);
        // Ein Ausfall wird wiederholt und zählt deshalb vor „nicht prüfbar“; danach fragt niemand mehr
        Assert.Equal((ScannerReasons.Unreachable, true), ((await Run([encrypted, away, clean], encrypted)) is var r ? (r.Reason, r.Transient) : default));
        Assert.Equal(clean, new UnpackedScans([null, new Scripted()]).With(1, clean));

        // Neue Signaturen mittendrin: Es gilt der ältere Stand, dann wird noch einmal geprüft
        Assert.Equal("1", (await Run([clean, Answer(ScanOutcome.Clean, stamp: "2")], Answer(ScanOutcome.Clean, stamp: "2"))).SignatureStamp);
        // Zusammen zu lange
        var late = await Run([Answer(ScanOutcome.Clean, minutes: 20), Answer(ScanOutcome.Clean, minutes: 11), clean], clean);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Timeout, true), (late.Outcome, late.Reason, late.Transient));

        static (ScanOutcome, int) Short(ScanResult result) => (result.Outcome, (int)result.Duration.TotalMinutes);

        static async Task<ScanResult> Run(ScanResult[] parts, ScanResult whole)
        {
            var scanner = new Scripted(parts);
            var scans = new UnpackedScans([scanner]);
            for (var i = 0; i < parts.Length; i++) await scans.ReceiveAsync(new MemorySource([1]), default);
            return scans.With(0, whole);
        }
    }
}
