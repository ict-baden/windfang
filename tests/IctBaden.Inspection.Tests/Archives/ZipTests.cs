// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace IctBaden.Inspection.Tests.Archives;

public sealed class ZipTests
{
    private static readonly byte[] Good = Zip.Of(("rezept.csv", "a;b\n1;2\n"u8.ToArray()), ("unter/ordner/lies.txt", "Hallo"u8.ToArray()));

    private static async Task Blocked(byte[] zip, string id, InspectionPolicy? policy = null)
    {
        var report = await Inspect.File("daten.zip", zip, policy);
        report.Has(id, Verdict.Blocked);
        Assert.Equal(Verdict.Blocked, report.Verdict);
    }

    [Fact]
    public async Task OrdinaryArchivesAreFine()
    {
        (await Inspect.File("daten.zip", Good)).IsClean("zip");
        (await Inspect.File("leer.zip", Zip.Of())).IsClean("zip");
        (await Inspect.File("roh.zip", Zip.Raw(new RawEntry("a.txt", "Hallo"), new RawEntry("b/", ""), new RawEntry("b/c.txt", "Welt")))).IsClean("zip");
        (await Inspect.File("kommentar.zip", Zip.Raw([new RawEntry("a.txt", "Hallo")], "Mit Kommentar"u8.ToArray()))).IsClean("zip");
    }

    /// <summary>In einen Strom ohne Rücksprung geschrieben: Längen und Prüfsumme stehen erst hinter den Daten.</summary>
    [Fact]
    public async Task TrailingLengthsAreFine()
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(new ForwardOnly(memory), ZipArchiveMode.Create))
        {
            for (var i = 0; i < 3; i++)
            {
                using var entry = archive.CreateEntry($"datei{i}.txt").Open();
                entry.Write(Encoding.UTF8.GetBytes(new string((char)('a' + i), 5000)));
            }
        }
        var zip = memory.ToArray();
        Assert.True((zip[6] & 8) != 0);
        (await Inspect.File("strom.zip", zip)).IsClean("zip");
        // Die nachgestellte Prüfsumme gelogen
        var at = zip.AsSpan().IndexOf("PK\x07\x08"u8);
        zip[at + 4] ^= 1;
        await Blocked(zip, FindingIds.ArchiveMismatch);
    }

    [Fact]
    public async Task ConcatenatedArchives()
    {
        await Blocked([.. Zip.Of("harmlos.txt", "A"), .. Zip.Of("boese.txt", "B")], FindingIds.ArchivePrefix);
        await Blocked([.. Good, .. new byte[100]], FindingIds.ArchiveAppended);
        await Blocked([.. Good, .. new byte[200_000]], FindingIds.ArchiveAppended);
        await Blocked([.. "MZ egal was"u8, .. Good], FindingIds.ArchivePrefix);
        await Blocked([.. "\x01\x02\x03"u8, .. Good], FindingIds.ArchivePrefix);
        await Blocked(Zip.Raw([new RawEntry("a.txt", "Hallo")], [.. "x"u8, .. "PK\x05\x06"u8, .. new byte[10]]), FindingIds.ArchiveAppended);
    }

    [Fact]
    public async Task AnArchiveBehindAnotherFormat()
    {
        var report = await Inspect.File("bild.gif", [.. Samples.Gif, .. Good]);
        report.Has(FindingIds.ArchivePrefix, Verdict.Blocked);
        Assert.Equal("gif", report.TypeId);
    }

    [Fact]
    public async Task LiesAboutLengthAndChecksum()
    {
        var data = Zip.Deflate(new byte[100_000]);
        var entry = new RawEntry("a.txt", data) { Method = 8, Crc = Zip.Crc(new byte[100_000]), Length = 100_000 };
        (await Inspect.File("a.zip", Zip.Raw(entry))).Lacks(FindingIds.ArchiveSize);
        await Blocked(Zip.Raw(entry with { Length = 10 }), FindingIds.ArchiveSize);
        await Blocked(Zip.Raw(entry with { Length = 100_001 }), FindingIds.ArchiveSize);
        await Blocked(Zip.Raw(entry with { CentralLength = 10 }), FindingIds.ArchiveMismatch);
        await Blocked(Zip.Raw(entry with { Crc = 1 }), FindingIds.ArchiveCrc);
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo") { Crc = 1 }), FindingIds.ArchiveCrc);
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo") { Length = 4 }), FindingIds.ArchiveSize);
        await Blocked(Zip.Raw(entry with { Data = [.. data, .. "versteckt"u8] }), FindingIds.ArchiveGap);
        await Blocked(Zip.Raw(entry with { Data = RandomNumberGenerator.GetBytes(500) }), FindingIds.ArchiveDamaged);
    }

    [Fact]
    public async Task HiddenAndOverlappingData()
    {
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo") { GapAfter = [1, 2, 3] }, new RawEntry("b.txt", "Welt")), FindingIds.ArchiveGap);
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo") { GapAfter = [1, 2, 3] }), FindingIds.ArchiveGap);
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo"), new RawEntry("a.txt", "Hallo") { Offset = 0 }), FindingIds.ArchiveOverlap);
        await Blocked(Zip.Raw(new RawEntry("a.txt", "Hallo") { LocalName = "b.exe" }), FindingIds.ArchiveMismatch);
    }

    [Theory]
    [InlineData("../a.txt"), InlineData("a/../../b.txt"), InlineData("/etc/a.txt"), InlineData("C:/a.txt"), InlineData("a\\b.txt"), InlineData("..\\a.txt"), InlineData("a//b.txt"), InlineData("./../a.txt")]
    public Task PathsThatLeaveTheFolder(string name) => Blocked(Zip.Raw(new RawEntry(name, "x")), FindingIds.ArchivePath);

    [Theory]
    [InlineData("a.txt", "A.TXT"), InlineData("a", "a/b.txt"), InlineData("ü.txt", "u\u0308.txt")]
    public Task TwoNamesForTheSameFile(string first, string second) => Blocked(Zip.Raw(new RawEntry(first, "x"), new RawEntry(second, "y")), FindingIds.ArchiveDuplicate);

    [Fact]
    public Task Links() => Blocked(Zip.Raw(new RawEntry("a", "/etc/passwd") { Mode = 0xA1FF }), FindingIds.ArchiveLink);

    [Fact]
    public async Task EncryptedAndUnknownMethodsAreNotInspectable()
    {
        var report = await Inspect.File("a.zip", Zip.Raw(new RawEntry("geheim.txt", "Hallo") { Flags = 1 }));
        report.Has(FindingIds.ArchiveEncrypted, Verdict.Unchecked, "geheim.txt");
        Assert.Equal(Verdict.Unchecked, report.Verdict);
        (await Inspect.File("a.zip", Zip.Raw(new RawEntry("a.txt", "Hallo") { Method = 14 }))).Has(FindingIds.ArchiveMethod, Verdict.Unchecked);
    }

    [Fact]
    public async Task ContentsAreInspectedInEveryLayer()
    {
        var inner = Zip.Of(("tabelle.csv", Samples.Program), ("lauf.bat", "@echo off"u8.ToArray()));
        var report = await Inspect.File("a.zip", Zip.Of(("innen.zip", inner)));
        report.Has(FindingIds.ProgramExecutable, Verdict.Blocked, "innen.zip › tabelle.csv");
        report.Has(FindingIds.TypeMismatch, Verdict.Blocked, "innen.zip › tabelle.csv");
        report.Has(FindingIds.ProgramScript, Verdict.Blocked, "innen.zip › lauf.bat");
    }

    [Fact]
    public async Task LimitsBlock()
    {
        var nested = Zip.Of("tief.txt", "x");
        for (var i = 0; i < 4; i++) nested = Zip.Of(("n.zip", nested));
        (await Inspect.File("a.zip", nested)).IsClean("zip");
        await Blocked(Zip.Of(("n.zip", nested)), FindingIds.LimitDepth);

        var many = Zip.Of([.. Enumerable.Range(0, 101).Select(i => ($"{i}.txt", "x"u8.ToArray()))]);
        await Blocked(many, FindingIds.LimitEntries, new InspectionPolicy { MaxEntries = 100 });
        await Blocked(Zip.Of(("a.txt", new byte[3_000_000])), FindingIds.LimitSize, new InspectionPolicy { MaxExpandedBytes = 2_000_000 });

        // 150 MB Leerzeichen passen in rund 150 KB
        var report = await Inspect.File("bombe.zip", Zip.Of(("a.txt", Enumerable.Repeat((byte)' ', 150_000_000).ToArray())));
        report.Has(FindingIds.LimitRatio, Verdict.Blocked);
        Assert.False(report.Complete);
    }

    /// <summary>Mehr als 64 MB entpackt: Der Inhalt geht über eine Zwischendatei, und die ist danach weg.</summary>
    [Fact]
    public async Task LargeContentsGoThroughAFile()
    {
        var folder = Directory.CreateTempSubdirectory("windfang-spill-").FullName;
        try
        {
            var random = new Random(3);
            var data = new byte[70 << 20];
            random.NextBytes(data);
            for (var i = 0; i < data.Length; i++) data[i] = (byte)('a' + (data[i] & 15));
            var report = await new FileInspector(folder).InspectAsync("a.zip", new MemorySource(Zip.Of(("a.txt", data), ("b.txt", "x"u8.ToArray()))), Inspect.Default, CancellationToken.None);
            report.IsClean("zip");
            Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Zip64IsRead()
    {
        // Zip.Raw kennt kein Zip64: hier von Hand ein Verzeichnis mit großen Feldern angehängt
        var small = Zip.Raw(new RawEntry("a.txt", "Hallo"));
        var end = small.Length - 22;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(small.AsSpan(end + 12));
        var start = BinaryPrimitives.ReadUInt32LittleEndian(small.AsSpan(end + 16));
        var large = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(large, 0x06064B50);
        BinaryPrimitives.WriteInt64LittleEndian(large.AsSpan(4), 44);
        BinaryPrimitives.WriteInt64LittleEndian(large.AsSpan(24), 1);
        BinaryPrimitives.WriteInt64LittleEndian(large.AsSpan(32), 1);
        BinaryPrimitives.WriteInt64LittleEndian(large.AsSpan(40), size);
        BinaryPrimitives.WriteInt64LittleEndian(large.AsSpan(48), start);
        var locator = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x07064B50);
        BinaryPrimitives.WriteInt64LittleEndian(locator.AsSpan(8), end);
        BinaryPrimitives.WriteInt32LittleEndian(locator.AsSpan(16), 1);
        var tail = small[end..];
        tail.AsSpan(8, 12).Fill(0xFF);
        (await Inspect.File("a.zip", [.. small[..end], .. large, .. locator, .. tail])).IsClean("zip");
        large[24] = 2;
        await Blocked([.. small[..end], .. large, .. locator, .. tail], FindingIds.ArchiveMismatch);
    }

    private sealed class ForwardOnly(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }
}
