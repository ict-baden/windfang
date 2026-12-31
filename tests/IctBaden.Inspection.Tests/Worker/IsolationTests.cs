// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Scanners;
using IctBaden.Inspection.Sealing;
using IctBaden.Inspection.Tests.Scanners;
using IctBaden.Inspection.Worker;

namespace IctBaden.Inspection.Tests.Worker;

public sealed class IsolationTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("windfang-worker-").FullName;

    /// <summary>Läuft der Testlauf selbst unter „dotnet“, ist das dieses Programm; sonst liegt es im Suchpfad.</summary>
    internal static string Dotnet => Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet";

    public void Dispose()
    {
        // Nach keiner Prüfung bleibt etwas liegen
        var left = Directory.EnumerateFileSystemEntries(_folder).ToList();
        Directory.Delete(_folder, true);
        Assert.Empty(left);
    }

    private IsolatedInspector Inspector(string mode, long memory = 512L << 20, TimeSpan? grace = null, Func<ITempSpace>? space = null) => new(new IsolatedInspectorOptions
    {
        Program = Dotnet,
        Arguments = [typeof(IsolationTests).Assembly.Location, mode], TempFolder = _folder, MemoryBytes = memory, Grace = grace ?? TimeSpan.FromSeconds(60), TempSpace = space,
    });

    private Task<InspectionReport> Run(string mode, string name, byte[] content, InspectionPolicy? policy = null) => Inspector(mode).InspectAsync(name, new MemorySource(content), policy ?? Inspect.Default, CancellationToken.None);

    [Fact]
    public async Task GivesTheSameAnswerAsInProcess()
    {
        var zip = Zip.Of(("a.csv", "a;b\n1;2\n"u8.ToArray()), ("b\u202Ecod.exe", Samples.Program), ("c.docx", Samples.Office(Samples.Word, ("word/document.xml", "<a/>"))));
        foreach (var name in new[] { "daten.zip", "con.csv" })
        {
            var policy = Inspect.Default with { MaxEntryBytes = 600 };
            var isolated = await Run("inspect-worker", name, zip, policy);
            var direct = await Inspect.File(name, zip, policy);
            Inspect.Check(isolated);
            isolated.Has(FindingIds.LimitEntrySize, Verdict.Unchecked);
            Assert.Equal(Inspect.Show(direct), Inspect.Show(isolated));
            Assert.Equal(direct.Complete, isolated.Complete);
        }
    }

    /// <summary>Platz mit fester Grenze, der mitschreibt.</summary>
    private sealed class Space(long limit, SpaceAnswer refusal = SpaceAnswer.Busy) : ITempSpace
    {
        public long Taken { get; private set; }
        public long Most { get; private set; }
        public bool Disposed { get; private set; }

        public ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct)
        {
            if (Taken + bytes > limit) return ValueTask.FromResult(refusal);
            Taken += bytes;
            Most = Math.Max(Most, Taken);
            return ValueTask.FromResult(SpaceAnswer.Granted);
        }

        public void Return(long bytes) => Taken -= bytes;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task UnpackedDataNeedRoomBeforeTheyAreWritten()
    {
        const long mega = 1L << 20;
        // Bis 64 MB bleibt es im Speicher, das hier geht auf den Datenträger
        var large = Zip.Of(("a.txt", Enumerable.Repeat((byte)'x', 80 << 20).ToArray()), ("b.txt", Enumerable.Repeat((byte)'y', 10).ToArray()));
        foreach (var isolated in new[] { false, true })
        {
            Task<InspectionReport> Run(byte[] file, Space space) => (isolated ? (IFileInspector)Inspector("inspect-worker", space: () => space) : new FileInspector(_folder, () => space)).InspectAsync("a.zip", new MemorySource(file), Inspect.Default, CancellationToken.None);
            var enough = new Space(1000 * mega);
            (await Run(large, enough)).IsClean("zip");
            Assert.Equal((0L, 128 * mega, true), (enough.Taken, enough.Most, enough.Disposed));

            var full = new Space(64 * mega);
            var report = await Run(large, full);
            report.Has(FindingIds.InspectionSpace, Verdict.Unchecked);
            Assert.Equal((false, true), (report.Complete, full.Disposed));
            var never = await Run(large, new Space(64 * mega, SpaceAnswer.TooLarge));
            never.Has(FindingIds.InspectionTooLarge, Verdict.Unchecked);
            never.Lacks(FindingIds.InspectionSpace);
            // Kleines braucht keinen Platz
            (await Run(Zip.Of("a.txt", "Hallo"), new Space(0))).IsClean("zip");
        }
    }

    // ---------- Ausgepacktes für die Scanner ----------

    [Fact]
    public async Task HandsOverWhatItUnpacks()
    {
        // Ungepacktes liest der Hilfsprozess erst beim Weitergeben aus der Datei: Dann stecken seine Rückfragen in denen des Servers
        var large = Enumerable.Range(0, (int)UnpackedBundle.Alone + 5).Select(i => (byte)('a' + i % 23)).ToArray();
        var zip = ZipForge.Of(new ForgedEntry("gross.txt", large), new ForgedEntry("a.txt", "Hallo"u8.ToArray()), new ForgedEntry("b.txt", "Welt"u8.ToArray()) { Method = 8, Packed = Zip.Deflate("Welt"u8.ToArray()) });
        foreach (var together in new[] { false, true })
        {
            var receiver = new Receiver { Together = together };
            (await Inspector("inspect-worker").InspectAsync("a.zip", new MemorySource(zip, 100_000), Inspect.Default, receiver, CancellationToken.None)).IsClean("zip");
            Assert.Equal(together ? 2 : 3, receiver.Pieces.Count);
            Assert.Equal(["Hallo", "Welt"], receiver.Files.Where(f => f.Length < 100).Select(System.Text.Encoding.ASCII.GetString));
            Assert.Contains(receiver.Files, f => f.AsSpan().SequenceEqual(large));
        }
    }

    /// <summary>Mehrere Scanner lesen verschieden schnell, und einer bricht mittendrin ab, weil er schon fündig ist.</summary>
    private sealed class Crowd(byte[] expected) : IUnpackedReceiver
    {
        public int Finished;

        public bool Together => false;

        public async Task ReceiveAsync(IInspectionSource content, CancellationToken ct)
        {
            async Task Read(int piece)
            {
                Assert.True((await Receiver.ReadAsync(content, piece, ct)).AsSpan().SequenceEqual(expected));
                Interlocked.Increment(ref Finished);
            }

            async Task Stop(int after)
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var reading = Receiver.ReadAsync(content, 1000, stop.Token);
                while (after-- > 0) await Task.Yield();
                await stop.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
            }

            await Task.WhenAll(Read(5000), Read(1 << 20), Read(70_001), Stop(0), Stop(50), Stop(500));
        }
    }

    [Fact]
    public async Task SeveralScannersReadAtOnce()
    {
        var data = Enumerable.Range(0, 3_000_000).Select(i => (byte)('a' + i % 23)).ToArray();
        var crowd = new Crowd(data);
        foreach (var file in new[] { Zip.Of(("a.txt", data)), Zip.Raw(new RawEntry("a.txt", data)) })
            (await Inspector("inspect-worker").InspectAsync("a.zip", new MemorySource(file), Inspect.Default, crowd, CancellationToken.None)).IsClean("zip");
        Assert.Equal(6, crowd.Finished);
    }

    /// <summary>Lässt sich nach dem ersten Durchgang nicht mehr lesen, also erst, wenn das Ausgepackte schon beim Scanner ist.</summary>
    private sealed class Failing(byte[] data) : IInspectionSource, IUnpackedReceiver
    {
        private volatile bool _broken;

        public ScanResult? Result { get; private set; }
        public bool Together => false;
        public long Length => data.Length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct) => _broken ? throw new IOException("weg") : new MemorySource(data).ReadAsync(offset, buffer, ct);

        public async Task ReceiveAsync(IInspectionSource content, CancellationToken ct)
        {
            _broken = true;
            await using var clamd = new FakeClamd();
            Result = await new ClamAvScanner(ClamAvTests.Settings(clamd.Port), new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, clamd.Port)).ScanAsync(content, ct);
        }
    }

    [Fact]
    public async Task ASourceThatFailsMeanwhileIsNotInspected()
    {
        var source = new Failing(Zip.Raw(new RawEntry("a.txt", new byte[900_000].Select(_ => (byte)'x').ToArray())));
        var report = await Inspector("inspect-worker").InspectAsync("a.zip", source, Inspect.Default, source, CancellationToken.None);
        report.Has(FindingIds.InspectionReadFailed, Verdict.Unchecked);
        Assert.False(report.Complete);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.SourceFailed), (source.Result!.Outcome, source.Result.Reason));
    }

    [Theory]
    [InlineData("unpacked-huge", true), InlineData("unpacked-empty", true), InlineData("unpacked-garbage", true), InlineData("unpacked-gone", true), InlineData("unpacked-one", false)]
    public async Task AMisbehavingWorkerCannotMisuseTheScanners(string mode, bool wanted)
    {
        var report = await Inspector(mode).InspectAsync("a.csv", new MemorySource([1]), Inspect.Default, wanted ? new UnpackedScans([new Reader()]) : null, CancellationToken.None);
        report.Has(FindingIds.InspectionCrashed, Verdict.Unchecked);
        Assert.False(report.Complete);
    }

    [Fact]
    public async Task AWorkerThatStopsAnsweringTheScannerIsEnded()
    {
        var report = await Inspector("unpacked-silent", grace: TimeSpan.FromSeconds(1)).InspectAsync("a.csv", new MemorySource([1]), new InspectionPolicy { Timeout = TimeSpan.FromSeconds(1) }, new UnpackedScans([new Reader()]), CancellationToken.None);
        report.Has(FindingIds.InspectionTimeout, Verdict.Unchecked);
        Assert.False(report.Complete);
    }

    /// <summary>Liest alles und findet nichts. Wie jeder Scanner wirft er nur bei Abbruch und wartet nicht ewig.</summary>
    private sealed class Reader : IScanner
    {
        public string Id => "x";
        public int Parallel => 1;
        public long? MaxBytes => null;

        public Task<ScannerStatus> StatusAsync(CancellationToken ct) => throw new NotSupportedException();

        public async Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(3));
            var outcome = ScanOutcome.Clean;
            try
            {
                await Receiver.ReadAsync(content, 1000, limit.Token);
            }
            catch (Exception)
            {
                ct.ThrowIfCancellationRequested();
                outcome = ScanOutcome.Unchecked;
            }
            return new(outcome, null, outcome == ScanOutcome.Clean ? null : ScannerReasons.SourceFailed, false, Id, null, null, null, TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task ReadsFromTheVault()
    {
        var path = Path.Combine(_folder, "blob");
        var key = SealedWriter.NewKey();
        using (var writer = SealedWriter.Create(path, key, "x"))
        {
            writer.Append(Zip.Of(("a.txt", new string('x', 3_000_000).Select(c => (byte)c).ToArray())));
            writer.Complete();
        }
        using (var reader = SealedReader.Open(path, key, "x"))
            (await Inspector("inspect-worker").InspectAsync("a.zip", reader, Inspect.Default, CancellationToken.None)).IsClean("zip");
        // Verändertes im Tresor ist „nicht lesbar“, nie „erlaubt“
        var bytes = File.ReadAllBytes(path);
        bytes[100] ^= 1;
        File.WriteAllBytes(path, bytes);
        using (var reader = SealedReader.Open(path, key, "x"))
        {
            var report = await Inspector("inspect-worker").InspectAsync("a.zip", reader, Inspect.Default, CancellationToken.None);
            report.Has(FindingIds.InspectionReadFailed, Verdict.Unchecked);
            Assert.False(report.Complete);
        }
        File.Delete(path);
    }

    [Theory]
    [InlineData("crash"), InlineData("exit"), InlineData("garbage"), InlineData("huge"), InlineData("outside"), InlineData("unbekannt")]
    public async Task AMisbehavingWorkerOnlyMeansNotInspected(string mode)
    {
        var report = await Run(mode, "a.csv", "a;b\n"u8.ToArray());
        report.Has(FindingIds.InspectionCrashed, Verdict.Unchecked);
        Assert.Equal((Verdict.Unchecked, false), (report.Verdict, report.Complete));
    }

    [Theory]
    [InlineData("lie", Verdict.Blocked), InlineData("worse", Verdict.Unchecked)]
    public async Task TheServerComputesTheVerdict(string mode, Verdict verdict) => Assert.Equal(verdict, (await Run(mode, "a.csv", [1])).Verdict);

    [Fact]
    public async Task AHangingWorkerIsEnded()
    {
        var report = await Inspector("hang", grace: TimeSpan.FromSeconds(1)).InspectAsync("a.csv", new MemorySource([1]), new InspectionPolicy { Timeout = TimeSpan.FromSeconds(1) }, CancellationToken.None);
        report.Has(FindingIds.InspectionTimeout, Verdict.Unchecked);
        Assert.False(report.Complete);
    }

    [Fact]
    public async Task CancellingEndsTheWorker()
    {
        using var stop = new CancellationTokenSource();
        var running = Inspector("hang").InspectAsync("a.csv", new MemorySource([1]), Inspect.Default, stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
    }

    [Fact]
    public async Task SeesNoSecrets()
    {
        Environment.SetEnvironmentVariable("WINDFANG_TEST_SECRET", "geheim");
        try
        {
            Assert.Equal("TMPDIR", (await Run("environment", "a.csv", [1])).TypeId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINDFANG_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task MemoryIsLimited()
    {
        // Ein einziges Attribut mit 150 MB muss der XML-Leser ganz im Speicher halten
        var xml = new byte[150_000_000];
        xml.AsSpan().Fill((byte)'x');
        "<a b=\""u8.CopyTo(xml);
        "\"/>"u8.CopyTo(xml.AsSpan(xml.Length - 3));
        var managed = await Inspector("inspect-worker", 100L << 20).InspectAsync("a.xml", new MemorySource(xml), Inspect.Default, CancellationToken.None);
        Assert.Contains(managed.Findings, f => f.Id is FindingIds.InspectionMemory or FindingIds.InspectionCrashed);
        Assert.Equal((Verdict.Unchecked, false), (managed.Verdict, managed.Complete));

        // Und Speicher, von dem die Laufzeit nichts weiß
        var native = await Inspector("native", 200L << 20).InspectAsync("a.xml", new MemorySource([1]), Inspect.Default, CancellationToken.None);
        Assert.Contains(native.Findings, f => f.Id is FindingIds.InspectionMemory or FindingIds.InspectionCrashed);
    }

    [Fact]
    public async Task AMissingProgramIsNotAnError()
    {
        var inspector = new IsolatedInspector(new IsolatedInspectorOptions { Program = Path.Combine(_folder, "fehlt"), TempFolder = _folder });
        (await inspector.InspectAsync("a.csv", new MemorySource([1]), Inspect.Default, CancellationToken.None)).Has(FindingIds.InspectionCrashed, Verdict.Unchecked);
    }

    [Fact]
    public async Task ManyAtOnce()
    {
        var good = "a;b\n1;2\n"u8.ToArray();
        var reports = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Run(i % 2 == 0 ? "inspect-worker" : "crash", "a.csv", good)));
        for (var i = 0; i < reports.Length; i++) Assert.Equal(i % 2 == 0 ? Verdict.Allowed : Verdict.Unchecked, reports[i].Verdict);
    }

    [Fact]
    public void LeftoversAreRemoved()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "windfang-inspect-alt"));
        Inspector("exit").RemoveLeftovers();
        Assert.Empty(Directory.EnumerateDirectories(_folder));
    }
}
