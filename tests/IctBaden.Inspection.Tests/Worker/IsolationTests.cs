// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Sealing;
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
