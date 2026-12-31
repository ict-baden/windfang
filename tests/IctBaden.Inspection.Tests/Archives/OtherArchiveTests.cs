// SPDX-License-Identifier: MIT
using System.Formats.Tar;
using System.IO.Compression;

namespace IctBaden.Inspection.Tests.Archives;

public sealed class OtherArchiveTests
{
    private static byte[] Tar(TarEntryFormat format, params TarEntry[] entries)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, format, true)) foreach (var entry in entries) writer.WriteEntry(entry);
        return stream.ToArray();
    }

    private static PaxTarEntry Pax(string name, byte[]? data = null, TarEntryType type = TarEntryType.RegularFile)
    {
        var entry = new PaxTarEntry(type, name);
        if (data is not null) entry.DataStream = new MemoryStream(data);
        return entry;
    }

    private static byte[] Gzip(byte[] data)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(data);
        return stream.ToArray();
    }

    [Fact]
    public async Task OrdinaryTar()
    {
        var name = string.Join('/', Enumerable.Repeat("ein-ziemlich-langer-ordner", 8)) + "/ä.txt";
        var tar = Tar(TarEntryFormat.Pax, Pax("ordner/", type: TarEntryType.Directory), Pax("ordner/a.csv", "a;b\n1;2\n"u8.ToArray()), Pax(name, "x"u8.ToArray()));
        (await Inspect.File("a.tar", tar)).IsClean("tar");
        (await Inspect.File("a.tar.gz", Gzip(tar))).IsClean("gzip");
        (await Inspect.File("a.tgz", Gzip(tar))).IsClean("gzip");
    }

    [Fact]
    public async Task HostileTar()
    {
        var link = Pax("a", type: TarEntryType.SymbolicLink);
        link.LinkName = "/etc/passwd";
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, link))).Has(FindingIds.ArchiveLink, Verdict.Blocked, "a");
        var hard = Pax("b", type: TarEntryType.HardLink);
        hard.LinkName = "../b";
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, hard))).Has(FindingIds.ArchiveLink, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, Pax("pipe", type: TarEntryType.Fifo)))).Has(FindingIds.ArchiveSpecial, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, Pax("../a.txt", "x"u8.ToArray())))).Has(FindingIds.ArchivePath, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, Pax("a.txt", "x"u8.ToArray()), Pax("A.txt", "y"u8.ToArray())))).Has(FindingIds.ArchiveDuplicate, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(TarEntryFormat.Pax, Pax("a.csv", Samples.Program)))).Has(FindingIds.ProgramExecutable, Verdict.Blocked, "a.csv");
        var good = Tar(TarEntryFormat.Ustar, new UstarTarEntry(TarEntryType.RegularFile, "a.txt") { DataStream = new MemoryStream("x"u8.ToArray()) });
        (await Inspect.File("a.tar", [.. good, .. good])).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
        (await Inspect.File("a.tar", good[..700])).Has(FindingIds.ArchiveDamaged, Verdict.Blocked);
        (await Inspect.File("a.tar", good[..1024])).Has(FindingIds.ArchiveNoEnd, Verdict.Notice);
    }

    [Fact]
    public async Task HostileGzip()
    {
        var good = Gzip("a;b\n1;2\n"u8.ToArray());
        (await Inspect.File("a.csv.gz", good)).IsClean("gzip");
        (await Inspect.File("a.csv.gz", [.. good, .. good])).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
        (await Inspect.File("a.csv.gz", [.. good, 0, 0, 0])).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
        var broken = good.ToArray();
        broken[^8] ^= 1;
        (await Inspect.File("a.csv.gz", broken)).Has(FindingIds.ArchiveCrc, Verdict.Blocked);
        broken = good.ToArray();
        broken[^1] ^= 1;
        (await Inspect.File("a.csv.gz", broken)).Has(FindingIds.ArchiveSize, Verdict.Blocked);
        (await Inspect.File("a.csv.gz", Gzip(Samples.Program))).Has(FindingIds.ProgramExecutable, Verdict.Blocked, "a.csv");
        // Der Name im Kopf sagt etwas anderes als der Dateiname
        byte[] named = [.. good[..3], 8, .. good[4..10], .. "../lauf.bat\0"u8, .. good[10..]];
        var report = await Inspect.File("a.csv.gz", named);
        report.Has(FindingIds.ArchivePath, Verdict.Blocked);
        report.Has(FindingIds.ProgramScript, Verdict.Blocked);
    }

    /// <summary>Mit 7-Zip erzeugt: zwei Textdateien in einem gemeinsamen Block, ein Ordner.</summary>
    [Fact]
    public async Task SevenZip()
    {
        (await Inspect.File("a.7z", Samples.SevenZip)).IsClean("7z");
        var empty = await Inspect.File("a.7z", Samples.SevenZipWithEmpty);
        empty.Has(FindingIds.TypeEmpty, Verdict.Notice, "leer.txt");
        Assert.Equal(Verdict.Notice, empty.Verdict);
        (await Inspect.File("a.7z", [.. Samples.SevenZip, 0])).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
        (await Inspect.File("a.7z", Samples.SevenZip[..^1])).Has(FindingIds.ArchiveDamaged, Verdict.Blocked);
        var broken = Samples.SevenZip.ToArray();
        broken[40] ^= 0x10;
        Assert.True((await Inspect.File("a.7z", broken)).Verdict >= Verdict.Unchecked);
        (await Inspect.File("a.7z", Samples.SevenZipEncrypted)).Has(FindingIds.ArchiveEncrypted, Verdict.Unchecked);
        (await Inspect.File("a.7z", Samples.SevenZipEncryptedNames)).Has(FindingIds.ArchiveEncrypted, Verdict.Unchecked);
        (await Inspect.File("a.7z", Samples.SevenZipLink)).Has(FindingIds.ArchiveLink, Verdict.Blocked);
        (await Inspect.File("a.7z", Samples.SevenZip, new InspectionPolicy { MaxEntries = 2 })).Has(FindingIds.LimitEntries, Verdict.Blocked);
        (await Inspect.File("a.7z", Samples.SevenZip, new InspectionPolicy { MaxExpandedBytes = 1000 })).Has(FindingIds.LimitSize, Verdict.Blocked);
    }

    [Fact]
    public async Task OnlyRecognised()
    {
        (await Inspect.File("a.rar", [.. "Rar!\x1A\x07\x01\0"u8, .. new byte[50]])).Has(FindingIds.TypeUnsupported, Verdict.Unchecked);
        (await Inspect.File("a.cab", [.. "MSCF\0\0\0\0"u8, .. new byte[50]])).Has(FindingIds.TypeUnsupported, Verdict.Unchecked);
        var iso = new byte[0x9000];
        "CD001"u8.CopyTo(iso.AsSpan(0x8001));
        (await Inspect.File("a.iso", iso)).Has(FindingIds.TypeUnsupported, Verdict.Unchecked);
    }
}
