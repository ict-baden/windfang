// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests.Archives;

/// <summary>Zwei Programme dürfen aus einem Archiv nicht Verschiedenes auspacken. Wo ein Name zweimal steht, müssen beide passen.</summary>
public sealed class ReadingsTests
{
    private static readonly Encoding Dos = CodePagesEncodingProvider.Instance.GetEncoding(437)!;

    /// <summary>Ein Eintrag mit altem Namen und Unicode-Namen daneben (Feld 0x7075).</summary>
    private static byte[] Named(byte[] old, string? central, string? local, uint? crc = null, string text = "Hallo")
    {
        byte[] Field(string? name)
        {
            if (name is null) return [];
            byte[] value = [1, .. BitConverter.GetBytes(crc ?? Zip.Crc(old)), .. Encoding.UTF8.GetBytes(name)];
            return [0x75, 0x70, .. BitConverter.GetBytes((ushort)value.Length), .. value];
        }
        var data = Encoding.UTF8.GetBytes(text);
        var (first, second) = (Field(local), Field(central));
        var head = new byte[30];
        BinaryPrimitives.WriteUInt32LittleEndian(head, 0x04034B50);
        head[4] = 20;
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(14), Zip.Crc(data));
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(18), data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(22), data.Length);
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(26), (short)old.Length);
        BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(28), (short)first.Length);
        var list = new byte[46];
        BinaryPrimitives.WriteUInt32LittleEndian(list, 0x02014B50);
        head.AsSpan(4, 24).CopyTo(list.AsSpan(6));
        BinaryPrimitives.WriteInt16LittleEndian(list.AsSpan(30), (short)second.Length);
        byte[] entry = [.. head, .. old, .. first, .. data];
        byte[] directory = [.. list, .. old, .. second];
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054B50);
        end[8] = end[10] = 1;
        BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(12), directory.Length);
        BinaryPrimitives.WriteInt32LittleEndian(end.AsSpan(16), entry.Length);
        return [.. entry, .. directory, .. end];
    }

    [Fact]
    public async Task TheUnicodeNameInAZipMustBeTheSameName()
    {
        var bat = Dos.GetBytes("prüfung.bat");
        (await Inspect.File("a.zip", Named(bat, null, null))).Has(FindingIds.ProgramScript, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(bat, "pruefung.txt", "pruefung.txt", 1))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(bat, "prüfung.txt", "prüfung.txt"))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(bat, "prüfung.bat", "prüfung.bat"))).Has(FindingIds.ProgramScript, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(Dos.GetBytes("prüfung.txt"), "prüfung.txt", "prüfung.bat"))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(Dos.GetBytes("prüfung.txt"), "bericht.txt", null))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        // So schreiben es Info-ZIP und WinRAR
        (await Inspect.File("a.zip", Named(Dos.GetBytes("prüfung.txt"), "prüfung.txt", "prüfung.txt"))).IsClean("zip");
        (await Inspect.File("a.zip", Named("5_-Kurs.txt"u8.ToArray(), "5€-Kurs.txt", null))).IsClean("zip");
    }

    [Theory]
    [InlineData(932, "ソフト.txt")]
    [InlineData(936, "镕基报告.txt")]
    [InlineData(949, "보고서.txt")]
    [InlineData(950, "功能說明.txt")]
    public async Task OldNamesFromEastAsia(int page, string name)
    {
        var old = CodePagesEncodingProvider.Instance.GetEncoding(page)!.GetBytes(name);
        (await Inspect.File("a.zip", Named(old, name, name))).IsClean("zip");
        // Ein anderer Name, eine andere Endung
        (await Inspect.File("a.zip", Named(old, "A" + name, null))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.zip", Named(old, name.Replace(".txt", ".bat", StringComparison.Ordinal), null))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
    }

    [Theory]
    [InlineData("wartung.bat.z", "wartung.bat")]
    [InlineData("wartung.bat-gz", "wartung.bat")]
    [InlineData("wartung.bat-z", "wartung.bat")]
    [InlineData("wartung.bat_z", "wartung.bat")]
    [InlineData("wartung.bat.xyz", "wartung.bat")]
    [InlineData("WARTUNG.BAT.GZ", "WARTUNG.BAT")]
    public async Task AGzipIsUnpackedWithoutItsEnding(string name, string inside)
    {
        var file = Gzip("", "rem Wartung\r\nstart calc.exe\r\n");
        file = [.. file[..3], 0, .. file[4..10], .. file[11..]];
        (await Inspect.File(name, file)).Has(FindingIds.ProgramScript, Verdict.Blocked, inside);
    }

    [Fact]
    public async Task OtherEndingsOfAPackedTar()
    {
        using var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(Tar(Entry('0', "wartung.bat", "rem")));
        var file = stream.ToArray();
        foreach (var name in new[] { "a.taz", "a.tgz" })
        {
            var report = await Inspect.File(name, file);
            report.Has(FindingIds.ProgramScript, Verdict.Blocked, "a.tar › wartung.bat");
            report.Lacks(FindingIds.TypeExtension);
        }
    }

    private static byte[] Gzip(string name, string text)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(Encoding.UTF8.GetBytes(text));
        var plain = stream.ToArray();
        return [.. plain[..3], 8, .. plain[4..10], .. Encoding.Latin1.GetBytes(name + "\0"), .. plain[10..]];
    }

    [Fact]
    public async Task BothNamesOfAGzipCount()
    {
        const string script = "rem Wartung\r\nstart calc.exe\r\n";
        (await Inspect.File("wartung.bat.gz", Gzip("notiz.txt", script))).Has(FindingIds.ProgramScript, Verdict.Blocked, "wartung.bat");
        (await Inspect.File("notiz.txt.gz", Gzip("wartung.bat", script))).Has(FindingIds.ProgramScript, Verdict.Blocked, "wartung.bat");
        (await Inspect.File("notiz.txt.gz", Gzip("notiz.txt", script))).IsClean("gzip");
        (await Inspect.File("notiz.txt.gz", Gzip("alt.txt", script))).IsClean("gzip");
    }

    // ---------- TAR ----------

    private static byte[] Head(char kind, string name, long size, string magic = "ustar\0")
    {
        var head = new byte[512];
        Encoding.UTF8.GetBytes(name).CopyTo(head, 0);
        "0000644\0"u8.CopyTo(head.AsSpan(100));
        Encoding.ASCII.GetBytes(Convert.ToString(size, 8).PadLeft(11, '0')).CopyTo(head, 124);
        "00000000000"u8.CopyTo(head.AsSpan(136));
        head[156] = (byte)kind;
        Encoding.ASCII.GetBytes(magic).CopyTo(head, 257);
        "00"u8.CopyTo(head.AsSpan(263));
        "        "u8.CopyTo(head.AsSpan(148));
        var sum = 0;
        foreach (var b in head) sum += b;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(head, 148);
        return head;
    }

    private static byte[] Entry(char kind, string name, string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        return [.. Head(kind, name, data.Length), .. data, .. new byte[(512 - data.Length % 512) % 512]];
    }

    private static string Attribute(string key, string value)
    {
        var length = key.Length + Encoding.UTF8.GetByteCount(value) + 3;
        while (length != key.Length + Encoding.UTF8.GetByteCount(value) + 3 + length.ToString(CultureInfo.InvariantCulture).Length) length++;
        return string.Create(CultureInfo.InvariantCulture, $"{length} {key}={value}\n");
    }

    private static byte[] Tar(params byte[][] entries) => [.. entries.SelectMany(e => e), .. new byte[1024]];

    [Theory]
    [InlineData('g', "path", "wartung.bat", FindingIds.ArchiveMismatch, Verdict.Blocked)]
    [InlineData('g', "size", "3", FindingIds.ArchiveMismatch, Verdict.Blocked)]
    [InlineData('g', "GNU.sparse.name", "wartung.bat", FindingIds.ArchiveMismatch, Verdict.Blocked)]
    [InlineData('x', "GNU.sparse.name", "wartung.bat", FindingIds.ArchiveSpecial, Verdict.Blocked)]
    [InlineData('x', "path", "wartung.bat", FindingIds.ArchiveMismatch, Verdict.Blocked)]
    [InlineData('x', "size", "3", FindingIds.ArchiveMismatch, Verdict.Blocked)]
    [InlineData('x', "VENDOR.neu", "1", FindingIds.ArchiveUnreadable, Verdict.Unchecked)]
    [InlineData('g', "comment", "52f0c1", null, Verdict.Allowed)]
    [InlineData('x', "mtime", "1700000000.5", null, Verdict.Allowed)]
    public async Task ExtraAttributesInATar(char kind, string key, string value, string? id, Verdict verdict)
    {
        var report = await Inspect.File("a.tar", Tar(Entry(kind, "angaben", Attribute(key, value)), Entry('0', "notiz.txt", "Hallo")));
        Assert.Equal(verdict, report.Verdict);
        if (id is not null) report.Has(id, verdict);
    }

    [Fact]
    public async Task ATarHasOneReading()
    {
        var note = Entry('0', "notiz.txt", "Hallo");
        (await Inspect.File("a.tar", Tar(note))).IsClean("tar");
        var path = Entry('x', "angaben", Attribute("path", "notiz.txt"));
        (await Inspect.File("a.tar", Tar(path, note))).IsClean("tar");
        // Zweimal Angaben zu einem Eintrag, Angaben ohne Eintrag, Name nach GNU und nach POSIX zugleich
        (await Inspect.File("a.tar", Tar(path, path, note))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(note, path))).Has(FindingIds.ArchiveDamaged, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(Entry('L', "././@LongLink", "wartung.bat\0"), path, note))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        // Ein langer Name; im Kopf steht als Notlösung ein Skript
        var name = "ordner/" + new string('n', 120) + ".txt";
        (await Inspect.File("a.tar", Tar(Entry('x', "angaben", Attribute("path", name)), Entry('0', "ordner/" + new string('n', 90), "Hallo")))).IsClean("tar");
        (await Inspect.File("a.tar", Tar(Entry('x', "angaben", Attribute("path", name)), Entry('0', "wartung.bat", "Hallo")))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        // GNU tar schrieb früher von genau 100 Zeichen nur 99 in den Kopf
        var hundred = "ordner/" + new string('n', 89) + ".txt";
        (await Inspect.File("a.tar", Tar(Entry('L', "././@LongLink", hundred + "\0"), Entry('0', hundred[..99], "Hallo")))).IsClean("tar");
        (await Inspect.File("a.tar", Tar(Entry('L', "././@LongLink", hundred[..^5] + ".batx\0"), Entry('0', hundred[..^5] + ".bat", "Hallo")))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.tar", Tar(Entry('L', "././@LongLink", hundred + "\0"), Entry('0', hundred[..98], "Hallo")))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        // Ein Ordner mit Länge: Mancher überspringt danach Daten, mancher nicht
        (await Inspect.File("a.tar", Tar(Head('5', "ordner/", 512), note, note))).Has(FindingIds.ArchiveMismatch, Verdict.Blocked);
        (await Inspect.File("a.tar", [.. note, .. new byte[512]])).Has(FindingIds.ArchiveNoEnd, Verdict.Notice);
        (await Inspect.File("a.tar", [.. note, .. new byte[512], .. note, .. new byte[1024]])).Has(FindingIds.ArchiveAppended, Verdict.Blocked);
    }

    // ---------- Lange Pfade ----------

    [Fact]
    public async Task EndlessPathsAreRefused()
    {
        (await Inspect.File("a.zip", Zip.Of(string.Concat(Enumerable.Repeat("a/", 65)) + "b.txt", "x"))).Has(FindingIds.ArchivePathLong, Verdict.Blocked);
        (await Inspect.File("a.zip", Zip.Of(string.Concat(Enumerable.Repeat(new string('a', 100) + "/", 11)) + "b.txt", "x"))).Has(FindingIds.ArchivePathLong, Verdict.Blocked);
        (await Inspect.File("a.zip", Zip.Of(string.Concat(Enumerable.Repeat("a/", 60)) + "b.txt", "x"))).IsClean("zip");
        // Eine Datei, die zugleich Ordner sein soll, fällt in jeder Reihenfolge und Tiefe auf
        foreach (var names in new[] { new[] { "a/b/c/d.txt", "a/b" }, ["a/b", "a/b/c/d.txt"], ["a/b/x.txt", "a/b/c/d.txt", "A"] })
            (await Inspect.File("a.zip", Zip.Of([.. names.Select(n => (n, "x"u8.ToArray()))]))).Has(FindingIds.ArchiveDuplicate, Verdict.Blocked);
    }

    /// <summary>So viele tiefe Pfade kosteten früher Minuten. Gezählt wird der belegte Speicher, denn der hängt nicht vom Tempo des Rechners ab.</summary>
    [Fact]
    public async Task ManyDeepPathsStayCheap()
    {
        var file = Zip.Raw([.. Enumerable.Range(0, 300).Select(i => new RawEntry(string.Concat(Enumerable.Repeat("abcdefgh/", 5000)) + i + ".txt", "x"))]);
        var before = GC.GetTotalAllocatedBytes(true);
        (await Inspect.File("a.zip", file)).Has(FindingIds.ArchivePathLong, Verdict.Blocked);
        Assert.InRange(GC.GetTotalAllocatedBytes(true) - before, 0, 2L << 30);
    }
}
