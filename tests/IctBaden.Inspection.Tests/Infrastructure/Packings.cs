// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using SharpCompress.Compressors.BZip2;

namespace IctBaden.Inspection.Tests;

/// <summary>Eine Verpackung um einen Inhalt.</summary>
/// <param name="Name">Für Menschen, ASCII.</param>
/// <param name="File">Dateiname.</param>
/// <param name="Build">Packt.</param>
/// <param name="Held">Die Prüfung selbst hält sie an; sonst muss der Inhalt bei den Scannern ankommen.</param>
internal sealed record Packing(string Name, string File, Func<byte[], byte[]> Build, bool Held = false);

/// <summary>
/// Alle Verpackungen, in denen die Prüfung einen Inhalt durchlässt, und einige, die sie anhält. Bei jeder davon könnte ein Scanner „nichts gefunden“ sagen, ohne hineingesehen zu haben; ClamAV 1.4.7 tut das
/// bei fast der Hälfte.
/// </summary>
internal static class Packings
{
    private const string Inner = "x.txt";
    private static readonly byte[] Hello = "Hallo\n"u8.ToArray();

    public static IReadOnlyList<Packing> All { get; } = [.. Zips(), .. Tars(), .. Gzips(), .. SevenZips(), .. Documents(), .. Texts(), .. Layers()];

    // ---------- ZIP ----------

    private static IEnumerable<Packing> Zips()
    {
        yield return Plain("ungepackt", e => e);
        yield return Plain("Deflate", Deflated);
        yield return Plain("Deflate, ungepackte Bloecke", e => e with { Method = 8, Packed = StoredBlock(e.Data) });
        yield return Plain("Deflate64", e => Deflated(e) with { Method = 9 });
        yield return Plain("BZip2", BZipped);
        yield return Plain("LZMA", e => e with { Method = 14, Packed = Lzma(e.Data) }, true);
        yield return Plain("Zstandard", e => e with { Method = 93, Packed = Zstandard(e.Data) }, true);
        yield return Plain("XZ", e => e with { Method = 95, Packed = Xz(e.Data) }, true);
        yield return Plain("PPMd", e => e with { Method = 98, Packed = [5, 1, .. e.Data] }, true);

        foreach (var (method, pack) in new (string, Func<ForgedEntry, ForgedEntry>)[] { ("ungepackt", e => e), ("Deflate", Deflated), ("BZip2", BZipped) })
        {
            foreach (var local in new[] { Zip64.None, Zip64.Local, Zip64.LocalSpare })
            {
                foreach (var central in new[] { Zip64.None, Zip64.Central, Zip64.Offset, Zip64.Central | Zip64.Offset })
                {
                    foreach (var end in new[] { Zip64.None, Zip64.End, Zip64.EndSpare })
                    {
                        if ((local | central | end) != 0) yield return new($"ZIP64 {method}: {local | central | end}", "a.zip", data => ZipForge.Of([pack(new(Inner, data) { Version = 45, Large = local | central })], end));
                    }
                }
            }
            foreach (var trailer in new[] { Trailer.Signed, Trailer.Unsigned, Trailer.SignedWide, Trailer.UnsignedWide })
            {
                foreach (var large in new[] { Zip64.None, Zip64.Local, Zip64.LocalSpare })
                {
                    yield return Plain($"{method}, Angaben hinten: {trailer} {large}", e => pack(e) with { Trailer = trailer, Large = large });
                    yield return Plain($"{method}, Angaben hinten und vorn: {trailer} {large}", e => pack(e) with { Trailer = trailer, Large = large, Announced = true });
                }
            }
        }

        yield return new("ZIP64 nur beim ersten von zweien", "a.zip", data => ZipForge.Of(new ForgedEntry("a.txt", Hello) { Large = Zip64.Local }, new(Inner, data)));
        yield return new("ZIP64 nur beim zweiten", "a.zip", data => ZipForge.Of(new ForgedEntry("a.txt", Hello), new(Inner, data) { Large = Zip64.Local }));
        yield return new("ZIP64-Ende, viele Eintraege", "a.zip", data => ZipForge.Of([.. Many(200), new(Inner, data)], Zip64.End));
        yield return new("ZIP, Kommentar", "a.zip", data => ZipForge.Of([Deflated(new(Inner, data))], Zip64.None, Enumerable.Repeat((byte)'K', 60_000).ToArray()));
        yield return Plain("Kommentar am Eintrag", e => e with { Comment = Enumerable.Repeat((byte)'K', 60_000).ToArray() });
        yield return new("ZIP, Vorspann", "a.zip", data => [.. "Vorspann"u8, .. ZipForge.Of(new ForgedEntry(Inner, data))], true);
        yield return new("ZIP, Verzeichnis in anderer Reihenfolge", "a.zip", data => ZipForge.Of([new("a.txt", Hello), new(Inner, data)], Zip64.None, reversed: true));
        yield return new("ZIP, 9999 Eintraege davor", "a.zip", data => ZipForge.Of([.. Many(9999), new(Inner, data)]));
        yield return new("ZIP, 30 MB davor", "a.zip", data => ZipForge.Of(new ForgedEntry("a.txt", Lines(30 << 20)), new(Inner, data)));
        yield return new("ZIP, 30 MB davor, Deflate", "a.zip", data => ZipForge.Of(Deflated(new ForgedEntry("a.txt", Lines(30 << 20))), Deflated(new(Inner, data))));
        yield return new("ZIP, leere Dateien davor", "a.zip", data => ZipForge.Of(new ForgedEntry("a.txt", []), Deflated(new("b.txt", [])), new("o/", []), new("o/" + Inner, data)));

        yield return Plain("Name UTF-8", e => e with { Name = "Übung 测试.txt"u8.ToArray(), Flags = 0x800 });
        yield return Plain("Name UTF-8 ohne Kennzeichen", e => e with { Name = "Übung.txt"u8.ToArray() });
        yield return Plain("Name CP437", e => e with { Name = [0x9A, .. "bung.txt"u8] });
        yield return Plain("Name Shift-JIS", e => e with { Name = [0x8E, 0xA6, .. ".txt"u8] });
        yield return Plain("Name mit Unicode-Zusatz", e => e with { Name = "_bung.txt"u8.ToArray(), LocalExtra = ZipForge.UnicodeName("_bung.txt"u8.ToArray(), "Übung.txt"), CentralExtra = ZipForge.UnicodeName("_bung.txt"u8.ToArray(), "Übung.txt") });
        yield return Plain("Name lang", e => e with { Name = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(new string('o', 60) + "/", 14)) + Inner) });
        yield return Plain("Zusatzfelder", e => e with { LocalExtra = ZipForge.Extra(0xCAFE, new byte[60_000]), CentralExtra = ZipForge.Extra(0x5455, 1, 0, 0, 0, 0) });
        yield return Plain("AES-Feld ohne AES", e => e with { LocalExtra = ZipForge.Extra(0x9901, 2, 0, 65, 69, 3, 0, 0), CentralExtra = ZipForge.Extra(0x9901, 2, 0, 65, 69, 3, 0, 0) });
        foreach (var version in new byte[] { 0, 45, 63, 255 }) yield return Plain($"Fassung {version}", e => e with { Version = version });
        foreach (var flags in new ushort[] { 2, 4, 6, 0x10, 0x20, 0x1000, 0x8000 }) yield return Plain($"Schalter {flags:X}", e => Deflated(e) with { Flags = flags });

        static Packing Plain(string name, Func<ForgedEntry, ForgedEntry> change, bool held = false) => new("ZIP " + name, "a.zip", data => ZipForge.Of(change(new(Inner, data))), held);
    }

    private static ForgedEntry Deflated(ForgedEntry entry) => entry with { Method = 8, Packed = Zip.Deflate(entry.Data) };

    private static ForgedEntry BZipped(ForgedEntry entry) => entry with { Method = 12, Packed = BZip2(entry.Data) };

    private static IEnumerable<ForgedEntry> Many(int count) => Enumerable.Range(0, count).Select(i => new ForgedEntry($"a{i}.txt", Hello));

    // ---------- TAR ----------

    private static IEnumerable<Packing> Tars()
    {
        foreach (var format in new[] { TarEntryFormat.V7, TarEntryFormat.Ustar, TarEntryFormat.Pax, TarEntryFormat.Gnu })
        {
            yield return new($"TAR {format}", "a.tar", data => Tar(format, (Inner, data)));
            yield return new($"TAR {format}, 500 davor", "a.tar", data => Tar(format, [.. Enumerable.Range(0, 500).Select(i => ($"a{i}.txt", Hello)), (Inner, data)]));
            if (format is TarEntryFormat.V7) continue;
            yield return new($"TAR {format}, langer Name", "a.tar", data => Tar(format, (new string('o', 80) + "/" + new string('n', 80) + ".txt", data)));
            if (format is TarEntryFormat.Ustar) continue;
            yield return new($"TAR {format}, sehr langer Name", "a.tar", data => Tar(format, (new string('o', 120) + "/" + new string('n', 150) + ".txt", data)));
            yield return new($"TAR {format}, Umlaute", "a.tar", data => Tar(format, ("Übung 测试.txt", data)));
        }
        yield return Head("Laenge binaer", h =>
        {
            var length = Convert.ToInt64(Encoding.ASCII.GetString(h, 124, 11), 8);
            h.AsSpan(124, 12).Clear();
            h[124] = 0x80;
            BinaryPrimitives.WriteInt64BigEndian(h.AsSpan(128), length);
        });
        yield return Head("Laenge ohne Nullen vorn", h => Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(h, 124, 11).TrimStart('0').PadLeft(11) + " ").CopyTo(h, 124));
        yield return Head("Laenge kurz", h => Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(h, 124, 11).TrimStart('0').PadRight(12, '\0')).CopyTo(h, 124));
        yield return Head("Laenge ohne Ende", h => Encoding.ASCII.GetBytes("0" + Encoding.ASCII.GetString(h, 124, 11)).CopyTo(h, 124));
        yield return Head("Art 0", h => h[156] = 0);
        yield return Head("Art 7", h => h[156] = (byte)'7');
        yield return new("TAR ohne Endmarke", "a.tar", data => Tar(TarEntryFormat.Ustar, (Inner, data))[..1024]);
        yield return new("TAR PAX, harmlose Angaben", "a.tar", data => Pax(data, new() { ["comment"] = "x", ["mtime"] = "1.5", ["SCHILY.xattr.user.a"] = "b" }));
        yield return new("TAR PAX, Laenge nur in den Angaben", "a.tar", data =>
        {
            var tar = Pax(data, new() { ["comment"] = "size-platzhalter" });
            // Aus der Angabe wird eine Länge, und im Kopf steht null
            var record = $"size={data.Length}\n";
            var bytes = $"{record.Length + 3} {record}";
            tar.AsSpan(512, 512).Clear();
            Encoding.ASCII.GetBytes(bytes).CopyTo(tar, 512);
            Encoding.ASCII.GetBytes(Convert.ToString(bytes.Length, 8).PadLeft(11, '0')).CopyTo(tar, 124);
            "00000000000"u8.CopyTo(tar.AsSpan(1024 + 124));
            return Sealed(Sealed(tar, 0), 1024);
        });
        yield return new("TAR PAX, gemeinsame Angaben", "a.tar", data =>
        {
            var stream = new MemoryStream();
            using (var writer = new TarWriter(stream, TarEntryFormat.Pax, true))
            {
                writer.WriteEntry(new PaxGlobalExtendedAttributesTarEntry(new Dictionary<string, string> { ["comment"] = "Fassung 1" }));
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Inner) { DataStream = new MemoryStream(data) });
            }
            return stream.ToArray();
        });

        static Packing Head(string name, Action<byte[]> change) => new("TAR " + name, "a.tar", data =>
        {
            var tar = Tar(TarEntryFormat.Ustar, (Inner, data));
            change(tar);
            return Sealed(tar, 0);
        });
    }

    /// <summary>Rechnet die Prüfsumme eines Kopfes neu.</summary>
    private static byte[] Sealed(byte[] tar, int at)
    {
        tar.AsSpan(at + 148, 8).Fill((byte)' ');
        var sum = 0;
        foreach (var b in tar.AsSpan(at, 512)) sum += b;
        Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, at + 148);
        return tar;
    }

    private static byte[] Pax(byte[] data, Dictionary<string, string> attributes)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, TarEntryFormat.Pax, true)) writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, Inner, attributes) { DataStream = new MemoryStream(data) });
        return stream.ToArray();
    }

    public static byte[] Tar(TarEntryFormat format, params (string Name, byte[] Data)[] files)
    {
        var stream = new MemoryStream();
        using (var writer = new TarWriter(stream, format, true))
        {
            foreach (var (name, data) in files)
            {
                TarEntry entry = format switch
                {
                    TarEntryFormat.V7 => new V7TarEntry(TarEntryType.V7RegularFile, name), TarEntryFormat.Ustar => new UstarTarEntry(TarEntryType.RegularFile, name),
                    TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, name), _ => new PaxTarEntry(TarEntryType.RegularFile, name),
                };
                entry.DataStream = new MemoryStream(data);
                writer.WriteEntry(entry);
            }
        }
        return stream.ToArray();
    }

    // ---------- GZ ----------

    private static IEnumerable<Packing> Gzips()
    {
        yield return new("GZ", "x.txt.gz", data => Gzip(data));
        yield return new("GZ ungepackte Bloecke", "x.txt.gz", data => Gzip(data, packed: StoredBlock(data)));
        yield return new("GZ mit Name", "x.txt.gz", data => Gzip(data, 8, "x.txt\0"u8.ToArray()));
        yield return new("GZ mit Zusatzfeld", "x.txt.gz", data => Gzip(data, 4, [6, 0, .. "ab"u8, 2, 0, 1, 2]));
        yield return new("GZ mit Kommentar", "x.txt.gz", data => Gzip(data, 16, "Kommentar\0"u8.ToArray()));
        yield return new("GZ mit Pruefsumme des Kopfes", "x.txt.gz", data => Gzip(data, 2));
        yield return new("GZ mit falscher Pruefsumme des Kopfes", "x.txt.gz", data => Gzip(data, 2, wrongSum: true));
        yield return new("GZ mit allem", "x.txt.gz", data => Gzip(data, 31, [6, 0, .. "ab"u8, 2, 0, 1, 2, .. "x.txt\0"u8, .. "Kommentar\0"u8]));
        yield return new("GZ aus zwei Teilen", "x.txt.gz", data => [.. Gzip(Hello), .. Gzip(data)], true);
        yield return new("GZ im GZ im GZ", "x.txt.gz.gz.gz", data => Gzip(Gzip(Gzip(data))));
        yield return new("TGZ", "a.tgz", data => Gzip(Tar(TarEntryFormat.Pax, (Inner, data))));
    }

    private static byte[] Gzip(byte[] data, byte flags = 0, byte[]? more = null, byte[]? packed = null, bool wrongSum = false)
    {
        byte[] head = [0x1F, 0x8B, 8, flags, 0, 0, 0, 0, 0, 0xFF, .. more ?? []];
        if ((flags & 2) != 0) head = [.. head, .. BitConverter.GetBytes((ushort)(Zip.Crc(head) ^ (wrongSum ? 1u : 0)))];
        return [.. head, .. packed ?? Zip.Deflate(data), .. BitConverter.GetBytes(Zip.Crc(data)), .. BitConverter.GetBytes(data.Length)];
    }

    /// <summary>Deflate ohne zu packen: ein letzter Block, Länge und ihr Gegenstück.</summary>
    private static byte[] StoredBlock(byte[] data) => [1, .. BitConverter.GetBytes((ushort)data.Length), .. BitConverter.GetBytes((ushort)~data.Length), .. data];

    // ---------- 7z ----------

    // PPMd fehlt: Dafür gibt es hier keinen Packer. Der Test mit dem echten ClamAV nimmt das Programm 7z dazu
    private static IEnumerable<Packing> SevenZips()
    {
        (string Name, SevenZipCoder Coder)[] methods = [("Copy", SevenZipCoder.Copy), ("LZMA", SevenZipCoder.Lzma), ("LZMA2", SevenZipCoder.Lzma2), ("BZip2", SevenZipCoder.BZip2), ("Deflate", SevenZipCoder.Deflate)];
        (string Name, SevenZipCoder Coder)[] filters =
        [
            ("BCJ", SevenZipCoder.Branch(3, 3, 1, 3)), ("PPC", SevenZipCoder.Branch(3, 3, 2, 5)), ("IA64", SevenZipCoder.Branch(3, 3, 4, 1)), ("ARM", SevenZipCoder.Branch(3, 3, 5, 1)), ("ARMT", SevenZipCoder.Branch(3, 3, 7, 1)),
            ("SPARC", SevenZipCoder.Branch(3, 3, 8, 5)), ("ARM64", SevenZipCoder.Branch(0xA)), ("RISCV", SevenZipCoder.Branch(0xB)), ("Delta 1", SevenZipCoder.Delta(1)), ("Delta 4", SevenZipCoder.Delta(4)),
        ];
        foreach (var (name, coder) in methods)
        {
            yield return new("7z " + name, "a.7z", data => SevenZipForge.Of([(Inner, data)], false, coder));
            yield return new($"7z {name}, Verzeichnis gepackt", "a.7z", data => SevenZipForge.Of([(Inner, data)], true, coder));
            yield return new($"7z {name}, gemeinsam mit 300 anderen", "a.7z", data => SevenZipForge.Of([.. Enumerable.Range(0, 300).Select(i => ($"a{i}.txt", Hello)), (Inner, data)], true, coder));
        }
        foreach (var (name, coder) in filters) foreach (var (method, packer) in methods[..3]) yield return new($"7z {name} und {method}", "a.7z", data => SevenZipForge.Of([(Inner, data)], true, coder, packer));
        yield return new("7z BCJ und LZMA, Filter zuerst genannt", "a.7z", data => SevenZipForge.Of([(Inner, data)], true, true, SevenZipCoder.Branch(3, 3, 1, 3), SevenZipCoder.Lzma));
        yield return new("7z BCJ2", "a.7z", data => SevenZipForge.Split([(Inner, data)]));
        yield return new("7z unbekanntes Verfahren", "a.7z", data => SevenZipForge.Of([(Inner, data)], false, SevenZipCoder.Branch(4, 0xF7, 0x11, 1)), true);
    }

    // ---------- Dokumente ----------

    private static IEnumerable<Packing> Documents()
    {
        foreach (var part in new[] { "word/embeddings/x.txt", "word/media/x.txt" })
        {
            yield return new($"Word {part}", "a.docx", data => Office(Zip64.None, Zip64.None, (part, data)));
            yield return new($"Word als ZIP64 {part}", "a.docx", data => Office(Zip64.Local, Zip64.None, (part, data)));
            yield return new($"Word mit ZIP64-Ende {part}", "a.docx", data => Office(Zip64.None, Zip64.End, (part, data)));
        }
        yield return new("Word, Objekt", "a.docx", data => Office(Zip64.None, Zip64.None, ("word/embeddings/oleObject1.bin", Ole.Of(default, ("\u0001Ole10Native", Ole.Native(Inner, data))))));
        yield return new("Word, ZIP64 im Objekt", "a.docx", data => Office(Zip64.None, Zip64.None, ("word/embeddings/oleObject1.bin", Ole.Of(default, ("\u0001Ole10Native", Ole.Native("b.zip", Large(data)))))));
        yield return new("altes Word, Objekt", "a.doc", data => Ole.Of(default, ("WordDocument", Ole.WordStream(false, "")), ("\u0001Ole10Native", Ole.Native(Inner, data))));
        yield return new("altes Word, grosses Objekt", "a.doc", data => Ole.Of(default, ("WordDocument", Ole.WordStream(false, "")), ("\u0001Ole10Native", Ole.Native("b.zip", ZipForge.Of(new ForgedEntry("a.txt", Lines(20_000)), new(Inner, data))))));
        yield return new("Word als XML", "a.xml", data => Encoding.UTF8.GetBytes($"""<?xml version="1.0"?><w:wordDocument xmlns:w="http://schemas.microsoft.com/office/word/2003/wordml"><w:binData w:name="x.txt">{Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks)}</w:binData></w:wordDocument>"""));
        yield return new("RTF, Objekt", "a.rtf", data => Encoding.ASCII.GetBytes(@"{\rtf1{\object\objemb{\*\objdata 0105000002000000080000005061636b61676500" + Convert.ToHexString(data) + "}}}"), true);

        foreach (var (name, filter, encode, held) in new (string, string, Func<byte[], byte[]>, bool)[]
        {
            ("ohne Filter", "", d => d, false), ("Flate", "/Filter/FlateDecode", PdfFile.Flate, false), ("Flate kurz geschrieben", "/Filter/Fl", PdfFile.Flate, false), ("Flate mit umschriebenem Namen", "/Filter/Flate#44ecode", PdfFile.Flate, false),
            ("Hex", "/Filter/ASCIIHexDecode", Hex, false), ("ASCII85", "/Filter/ASCII85Decode", Ascii85, false), ("ASCII85 und Flate", "/Filter[/ASCII85Decode/FlateDecode]", d => Ascii85(PdfFile.Flate(d)), false),
            ("Hex, Hex und Flate", "/Filter[/AHx/AHx/Fl]", d => Hex(Hex(PdfFile.Flate(d))), false), ("Flate viermal", "/Filter[/Fl/Fl/Fl/Fl]", d => PdfFile.Flate(PdfFile.Flate(PdfFile.Flate(PdfFile.Flate(d)))), false),
            ("Flate mit Vorhersage", "/Filter/FlateDecode/DecodeParms<</Predictor 12/Columns 4>>", d => PdfFile.Flate(Above(d, 4)), false), ("RunLength", "/Filter/RunLengthDecode", d => [(byte)(d.Length - 1), .. d, 128], true),
            ("LZW", "/Filter/LZWDecode", d => d, true),
        })
        {
            yield return new("PDF-Anhang " + name, "a.pdf", data => PdfFile.Of(PdfFile.Stream(3, "/Type/EmbeddedFile" + filter, encode(data))), held);
        }
        yield return new("PDF-Anhang ZIP64", "a.pdf", data => PdfFile.Of(PdfFile.Stream(3, "/Type/EmbeddedFile", Large(data))));

        yield return new("hinter einem Bild", "a.png", data => [.. Samples.Png, .. data]);
        yield return new("hinter einem Programm", "a.exe", data => [.. Samples.Program, .. data]);
    }

    private static byte[] Large(byte[] data) => ZipForge.Of(new ForgedEntry(Inner, data) { Large = Zip64.Local });

    /// <summary>Kleines Word-Dokument, dessen Teile auch im ZIP64-Format stehen können.</summary>
    private static byte[] Office(Zip64 large, Zip64 end, params (string Name, byte[] Data)[] parts)
    {
        using var plain = new ZipArchive(new MemoryStream(Samples.Office(Samples.Word, "", [("word/document.xml", "<a/>"u8.ToArray()), .. parts])));
        return ZipForge.Of([.. plain.Entries.Select(e =>
        {
            var data = new MemoryStream();
            using var stream = e.Open();
            stream.CopyTo(data);
            return Deflated(new(e.FullName, data.ToArray())) with { Large = large };
        })], end);
    }

    private static byte[] Hex(byte[] data) => [.. Encoding.ASCII.GetBytes(Convert.ToHexString(data)), (byte)'>'];

    private static byte[] Ascii85(byte[] data)
    {
        var text = new StringBuilder();
        for (var at = 0; at < data.Length; at += 4)
        {
            var part = data.AsSpan(at, Math.Min(4, data.Length - at));
            var four = new byte[4];
            part.CopyTo(four);
            var word = BinaryPrimitives.ReadUInt32BigEndian(four);
            var digits = new char[5];
            for (var i = 4; i >= 0; i--, word /= 85) digits[i] = (char)('!' + word % 85);
            text.Append(digits, 0, part.Length + 1);
        }
        return Encoding.ASCII.GetBytes(text + "~>");
    }

    /// <summary>PNG-Vorhersage „oben“.</summary>
    private static byte[] Above(byte[] data, int columns)
    {
        var output = new MemoryStream();
        for (var i = 0; i < data.Length; i++)
        {
            if (i % columns == 0) output.WriteByte(2);
            output.WriteByte((byte)(data[i] - (i < columns ? 0 : data[i - columns])));
        }
        return output.ToArray();
    }

    // ---------- Text ----------

    private static IEnumerable<Packing> Texts()
    {
        yield return new("Text mit Kennzeichen UTF-8", "x.txt", data => [0xEF, 0xBB, 0xBF, .. data]);
        yield return new("Text in UTF-16", "x.txt", data => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(Encoding.ASCII.GetString(data))]);
        yield return new("Text in UTF-16, grosse Ordnung", "x.txt", data => [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(Encoding.ASCII.GetString(data))]);
        yield return Text("Base64 in XML", "a.xml", """<?xml version="1.0"?><a><b>Text</b><c>{0}</c></a>""");
        yield return Text("Base64 in XML, CDATA", "a.xml", """<?xml version="1.0"?><a><![CDATA[{0}]]></a>""");
        yield return Text("Bild in SVG", "a.svg", """<svg xmlns="http://www.w3.org/2000/svg" xmlns:x="http://www.w3.org/1999/xlink"><image x:href="data:image/png;base64,{0}"/></svg>""");
        yield return Text("Verweis in SVG", "a.svg", """<svg xmlns="http://www.w3.org/2000/svg"><a href=" DATA:application/octet-stream;base64,{0}">x</a></svg>""");
        yield return Text("Bild in XHTML", "a.xhtml", """<html xmlns="http://www.w3.org/1999/xhtml"><head><title>a</title></head><body><img src="data:image/png;base64,{0}" alt=""/></body></html>""");

        static Packing Text(string name, string file, string text) => new(name, file, data => Encoding.UTF8.GetBytes(text.Replace("{0}", Convert.ToBase64String(data), StringComparison.Ordinal)));
    }

    // ---------- Ineinander ----------

    private static IEnumerable<Packing> Layers()
    {
        foreach (var (name, inner, build) in new (string, string, Func<byte[], byte[]>)[]
        {
            ("ZIP64", "b.zip", Large), ("ZIP64-Ende", "b.zip", d => ZipForge.Of([Deflated(new(Inner, d))], Zip64.End)), ("7z mit BZip2", "b.7z", d => SevenZipForge.Of([(Inner, d)], true, SevenZipCoder.BZip2)),
            ("GZ mit falscher Pruefsumme", "x.txt.gz", d => Gzip(d, 2, wrongSum: true)), ("altes TAR", "b.tar", d => Tar(TarEntryFormat.V7, (Inner, d))),
        })
        {
            yield return new(name + " im ZIP", "a.zip", d => Zip.Of((inner, build(d))));
            yield return new(name + " im TAR", "a.tar", d => Tar(TarEntryFormat.Pax, (inner, build(d))));
            yield return new(name + " im GZ", inner + ".gz", d => Gzip(build(d)));
            yield return new(name + " im 7z", "a.7z", d => SevenZipForge.Of([(inner, build(d))], true, SevenZipCoder.Lzma2));
        }
        yield return new("fuenf ZIP ineinander", "a.zip", d => Nested(d, 5));
        yield return new("sechs ZIP ineinander", "a.zip", d => Nested(d, 6), true);
        yield return new("ZIP64 in vier ZIP", "a.zip", d => Nested(Large(d), 4, "b.zip"));

        static byte[] Nested(byte[] data, int depth, string name = Inner)
        {
            for (var i = 0; i < depth; i++) data = Zip.Of((i == 0 ? name : "b.zip", data));
            return data;
        }
    }

    // ---------- Verfahren ----------

    private static byte[] Lines(int length)
    {
        var line = "Zeile 1234567890 abcdefghij\r\n"u8;
        var result = new byte[length];
        for (var at = 0; at < length; at += line.Length) line[..Math.Min(line.Length, length - at)].CopyTo(result.AsSpan(at));
        return result;
    }

    public static byte[] BZip2(byte[] data)
    {
        var output = new MemoryStream();
        using (var stream = new BZip2Stream(output, SharpCompress.Compressors.CompressionMode.Compress, false)) stream.Write(data);
        return output.ToArray();
    }

    /// <summary>LZMA im ZIP: Fassung, Länge der Eigenschaften, Eigenschaften, Daten.</summary>
    private static byte[] Lzma(byte[] data)
    {
        var (packed, properties) = SevenZipCoder.Lzma.Encode(data);
        return [9, 20, 5, 0, .. properties, .. packed];
    }

    /// <summary>Ein Rahmen mit einem ungepackten Block.</summary>
    private static byte[] Zstandard(byte[] data) => [0x28, 0xB5, 0x2F, 0xFD, 0x20, (byte)data.Length, .. BitConverter.GetBytes(data.Length << 3 | 1)[..3], .. data];

    /// <summary>Ein Strom mit einem ungepackten Block von LZMA2.</summary>
    private static byte[] Xz(byte[] data)
    {
        byte[] flags = [0, 1];
        byte[] head = [2, 0, 0x21, 1, 0, 0, 0, 0];
        byte[] block = [.. head, .. Sum(head), 1, (byte)(data.Length - 1 >> 8), (byte)(data.Length - 1), .. data, 0];
        var size = block.Length + 4;
        block = [.. block, .. new byte[(4 - block.Length % 4) % 4]];
        byte[] index = [0, 1, (byte)size, (byte)data.Length];
        byte[] end = [.. BitConverter.GetBytes((index.Length + 4) / 4 - 1), .. flags];
        return [0xFD, .. "7zXZ"u8, 0, .. flags, .. Sum(flags), .. block, .. Sum(data), .. index, .. Sum(index), .. Sum(end), .. end, .. "YZ"u8];

        static byte[] Sum(byte[] part) => BitConverter.GetBytes(Zip.Crc(part));
    }
}
