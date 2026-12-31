// SPDX-License-Identifier: MIT
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Archives;

/// <summary>
/// ClamAV sagt „OK“ zu ZIP-Einträgen, die es nicht öffnen kann, zu abgeschnittenen ZIPs und zu übergroßen Einträgen. Die Dateiprüfung muss sie deshalb in jeder
/// Ebene anhalten, auch wo eine Strecke Programme und aktive Inhalte erlaubt.
/// </summary>
public sealed class LayerTests
{
    private static readonly InspectionPolicy Relaxed = new() { AllowActiveContent = true, AllowExecutables = true, CustomTypes = [new("custom.projekt", "Projekt", ["proj"], "", null, null, null)] };

    /// <summary>Jeder Behälter, in den ein ZIP geraten kann.</summary>
    private static readonly Dictionary<string, Func<string, byte[], (string Name, byte[] Data)>> Layers = new()
    {
        ["allein"] = (name, data) => (name, data),
        ["ZIP"] = (name, data) => ("a.zip", Zip.Of((name, data))),
        ["ZIP, ungepackt"] = (name, data) => ("a.zip", Zip.Raw(new RawEntry("unter/" + name, data))),
        ["ZIP im ZIP im ZIP"] = (name, data) => ("a.zip", Zip.Of(("b.zip", Zip.Of(("c.zip", Zip.Of((name, data))))))),
        ["TAR"] = (name, data) => ("a.tar", Tar(name, data)),
        ["GZ"] = (name, data) => (name + ".gz", Gzip(data)),
        ["TAR im GZ im ZIP"] = (name, data) => ("a.zip", Zip.Of(("b.tar.gz", Gzip(Tar(name, data))))),
        ["7z"] = (name, data) => ("a.7z", SevenZip.Of(name, data)),
        ["Word, eingebettet"] = (name, data) => ("a.docx", Word("word/embeddings/" + name, data)),
        ["Word, als Objekt"] = (name, data) => ("a.docx", Word("word/embeddings/oleObject1.bin", Ole.Of(default, ("\u0001Ole10Native", Ole.Native(name, data))))),
        ["Word, als Steuerelement getarnt"] = (name, data) => ("a.docx", Word("word/activeX/activeX1.bin", Ole.Of(default, ("\u0001Ole10Native", Ole.Native(name, data))))),
        ["Word, neben Makros"] = (name, data) => ("a.docm", Samples.Office(Samples.WordMacro, "", [("word/document.xml", "<a/>"u8.ToArray()), ("word/vbaProject.bin", Ole.Of(default, ("VBA", null), ("\u0001Ole10Native", Ole.Native(name, data))))])),
        ["altes Word"] = (name, data) => ("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(false, "")), ("\u0001Ole10Native", Ole.Native(name, data)))),
        ["PDF"] = (_, data) => ("a.pdf", [.. "%PDF-1.7\n1 0 obj\n<</Type/Catalog>>\nendobj\n"u8, .. Encoding.ASCII.GetBytes($"3 0 obj\n<</Type/EmbeddedFile/Length {data.Length}>>\nstream\n"), .. data, .. "\nendstream\nendobj\ntrailer\n<</Root 1 0 R>>\n%%EOF"u8]),
    };

    private static readonly byte[] Good = Zip.Of("a.txt", "Hallo");

    private static readonly Dictionary<string, byte[]> Bad = new()
    {
        ["Verfahren 1"] = Packed(1),
        ["LZMA"] = Packed(14),
        ["Zstandard"] = Packed(93),
        ["XZ"] = Packed(95),
        ["PPMd"] = Packed(98),
        ["AES"] = Packed(99),
        ["verschlüsselt"] = Zip.Raw(new RawEntry("a.txt", "Hallo") { Flags = 1 }),
        ["Daten in einem Ordner"] = Zip.Raw(new RawEntry("a.txt", "Hallo"), new RawEntry("b/", [1, 2, 3, 4]) { Method = 14, Length = 0, Crc = 0 }),
        ["ein Byte zu kurz"] = Good[..^1],
        ["ohne Ende"] = Good[..^22],
        ["mitten im Verzeichnis"] = Good[..^40],
        ["mitten in den Daten"] = Good[..38],
        ["nur die Kennung"] = Good[..4],
    };

    public static TheoryData<string> LayerNames => [.. Layers.Keys];

    private static byte[] Packed(ushort method) => Zip.Raw(new RawEntry("a.txt", "Hallo"), new RawEntry("b.txt", [1, 2, 3, 4]) { Method = method, Length = 1000 });

    private static byte[] Tar(string name, byte[] data)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, true)) writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(data) });
        return stream.ToArray();
    }

    private static byte[] Gzip(byte[] data)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(data);
        return stream.ToArray();
    }

    private static byte[] Word(string name, byte[] data) => Samples.Office(Samples.Word, "", [("word/document.xml", "<a/>"u8.ToArray()), (name, data)]);

    [Theory]
    [MemberData(nameof(LayerNames))]
    public async Task NothingAScannerSkipsGetsThrough(string layer)
    {
        async Task<InspectionReport> Run(string name, byte[] data)
        {
            var (file, content) = Layers[layer](name, data);
            return await Inspect.File(file, content, Relaxed);
        }

        // Ein ordentliches ZIP an derselben Stelle ist kein Grund zum Anhalten
        var good = await Run("innen.zip", Good);
        Assert.True(good.Complete && good.Verdict <= Verdict.Notice, Inspect.Show(good));
        foreach (var (kind, data) in Bad)
        {
            // Auch unter der Endung eines eigenen Typs, dessen Inhalt sonst niemand beurteilt
            foreach (var name in new[] { "innen.zip", "innen.proj" })
            {
                var report = await Run(name, data);
                Assert.True(report.Verdict >= Verdict.Unchecked, $"{kind}, {name}: {Inspect.Show(report)}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(LayerNames))]
    public async Task EntriesLargerThanTheScannersReadAreNotInspectable(string layer)
    {
        var small = Encoding.ASCII.GetBytes(new string('a', 1000));
        var policy = Relaxed with { MaxEntryBytes = 100_000 };
        async Task<InspectionReport> Run(byte[] data, bool programs = true)
        {
            var (file, content) = Layers[layer]("a.txt", data);
            return await Inspect.File(file, content, policy with { AllowExecutables = programs });
        }

        (await Run(small)).Lacks(FindingIds.LimitEntrySize);
        var report = await Run(Encoding.ASCII.GetBytes(new string('a', 100_001)));
        if (layer == "allein")
        {
            // Die Datei selbst misst der Scanner
            report.Lacks(FindingIds.LimitEntrySize);
            return;
        }
        report.Has(FindingIds.LimitEntrySize, Verdict.Unchecked);
        Assert.Equal((Verdict.Unchecked, true), (report.Verdict, report.Complete));
        // Untersucht wird er trotzdem
        (await Run([.. Samples.Program, .. new byte[100_000]], false)).Has(FindingIds.ProgramExecutable, Verdict.Blocked);
    }

    [Fact]
    public async Task AProgramWithAnArchiveInsideIsNotInspected()
    {
        using var signer = new Signer();
        byte[] sfx = [.. Samples.Program, .. Good];
        foreach (var file in new[] { sfx, signer.Sign(sfx), [.. Samples.Program, .. Good[..^10]], signer.Sign([.. Samples.Program, .. "x"u8, .. Good]) })
        {
            var report = await Inspect.File("setup.exe", file, Relaxed);
            Assert.Single(report.Findings, f => f.Id == FindingIds.ProgramArchive);
            Assert.Equal(Verdict.Unchecked, report.Verdict);
        }
        (await Inspect.File("setup.exe", [.. Samples.Program, .. new byte[500]], Relaxed)).Lacks(FindingIds.ProgramArchive);
        (await Inspect.File("lauf.elf", [0x7F, .. "ELF"u8, .. new byte[100], .. Good], Relaxed)).Has(FindingIds.ProgramArchive, Verdict.Unchecked);
    }

    [Fact]
    public async Task ObjectsNobodyLooksIntoAreNotInspected()
    {
        (await Inspect.File("a.rtf", @"{\rtf1{\object\objemb{\*\objdata 0105}}}", Relaxed)).Has(FindingIds.OfficeOle, Verdict.Unchecked);
        var mail = await Inspect.File("a.eml", "From: a@example.org\r\nContent-Transfer-Encoding: base64\r\n\r\nUEsDBA==\r\n", Relaxed);
        mail.Has(FindingIds.TypeUnsupported, Verdict.Unchecked);
        Assert.Equal("mail", mail.TypeId);
        (await Inspect.File("a.docx", Word("word/media/bild.png", [.. Samples.Png, .. Good]), Relaxed)).Has(FindingIds.ArchivePrefix, Verdict.Blocked);
    }

    [Fact]
    public async Task BZip2IsUnpacked()
    {
        (await Inspect.File("a.zip", Samples.ZipWithBZip2)).IsClean("zip");
        var bzip2 = Samples.ZipWithBZip2.AsSpan(35, 51).ToArray();
        var entry = new RawEntry("a.csv", bzip2) { Method = 12, Crc = 0x36A239B4, Length = 204 };
        (await Inspect.File("a.zip", Zip.Raw(entry))).IsClean("zip");
        (await Inspect.File("a.zip", Zip.Raw(entry with { Crc = 1 }))).Has(FindingIds.ArchiveCrc, Verdict.Blocked);
        (await Inspect.File("a.zip", Zip.Raw(entry with { Length = 203 }))).Has(FindingIds.ArchiveSize, Verdict.Blocked);
        Assert.Equal(Verdict.Blocked, (await Inspect.File("a.zip", Zip.Raw(entry with { Data = [.. bzip2, .. "versteckt"u8] }))).Verdict);
        Assert.Equal(Verdict.Blocked, (await Inspect.File("a.zip", Zip.Raw(entry with { Data = bzip2[..^5] }))).Verdict);
        Assert.Equal(Verdict.Blocked, (await Inspect.File("a.zip", Zip.Raw(entry with { Data = [1, 2, 3] }))).Verdict);
    }

    [Fact]
    public void TheSmallestRequiredScannerSetsTheLimit()
    {
        var policy = new InspectionPolicy();
        static IScanner Demo(long max) => new ScannerFactory(new() { Demo = true }).Create(new() { Id = "demo", Kind = ScannerKind.Demo, MaxBytes = max });
        var applied = ScannerLimits.Apply(policy, [Demo(8L << 30), Demo(2L << 30)]);
        // Ganze Archive dürfen weiterhin mehr enthalten
        Assert.Equal((2L << 30, policy.MaxExpandedBytes), (applied.MaxEntryBytes, applied.MaxExpandedBytes));
        Assert.Same(applied, ScannerLimits.Apply(applied, [Demo(8L << 30)]));
        Assert.Equal(1L << 30, ScannerLimits.Apply(applied, [Demo(1L << 30)]).MaxEntryBytes);
        Assert.Same(policy, ScannerLimits.Apply(policy, []));
    }
}
