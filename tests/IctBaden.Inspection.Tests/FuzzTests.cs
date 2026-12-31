// SPDX-License-Identifier: MIT
using System.Formats.Tar;
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>
/// Zufällig veränderte Dateien gegen alle Zerleger, mit festem Startwert. Kein Zerleger darf eine Ausnahme durchlassen, hängen oder außerhalb seiner Grenzen arbeiten;
/// ein unerwarteter Fehler stünde als <c>inspection.failed</c> im Bericht.
/// </summary>
public sealed class FuzzTests
{
    public static TheoryData<string> Names => [.. Files().Keys];

    private static Dictionary<string, byte[]> Files()
    {
        var tar = new MemoryStream();
        using (var writer = new TarWriter(tar, TarEntryFormat.Pax, true))
        {
            writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "ordner/ä.txt") { DataStream = new MemoryStream("Hallo"u8.ToArray()) });
            writer.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, new string('n', 150) + ".txt") { DataStream = new MemoryStream(new byte[700]) });
        }
        var gzip = new MemoryStream();
        using (var stream = new GZipStream(gzip, CompressionLevel.Fastest, true)) stream.Write(tar.ToArray());
        var packed = new MemoryStream();
        using (var stream = new ZLibStream(packed, CompressionLevel.Fastest, true)) stream.Write("1 0 <</S/JavaScript/JS(x)>>"u8);
        byte[] pdf =
        [
            .. "%PDF-1.7\n1 0 obj\n<</Type/Catalog/Names[(a)<41>/B#43 1.5 true]>>\nendobj\n"u8, .. Encoding.ASCII.GetBytes($"2 0 obj\n<</Type/ObjStm/Filter/FlateDecode/Length {packed.Length}>>\nstream\n"), .. packed.ToArray(),
            .. "\nendstream\nendobj\n3 0 obj\n<</Type/EmbeddedFile/Filter/A85/Length 9>>\nstream\n87cURD]~>\nendstream\nendobj\ntrailer\n<</Root 1 0 R>>\n%%EOF"u8,
        ];
        using var signer = new Signer();
        return new Dictionary<string, byte[]>
        {
            ["a.zip"] = Zip.Of(("a.csv", "a;b\n1;2\n"u8.ToArray()), ("innen.zip", Zip.Of("b.txt", "Hallo")), ("ä/c.json", "{\"a\":1}"u8.ToArray())),
            ["bzip2.zip"] = Samples.ZipWithBZip2,
            ["a.tar"] = tar.ToArray(),
            ["a.tar.gz"] = gzip.ToArray(),
            ["a.7z"] = Samples.SevenZip,
            ["a.docx"] = Samples.Office(Samples.Word, "", [("word/document.xml", "<a><instrText>DDE</instrText></a>"u8.ToArray()), ("word/vbaProject.bin", Ole.Of(default, ("VBA", null), ("dir", new byte[100])))]),
            ["a.doc"] = Ole.Of(default, ("WordDocument", Ole.WordStream(false, "\u0013 DDE x")), ("\u0001Ole10Native", Ole.Native("a.txt", "x"u8.ToArray()))),
            ["b.doc"] = Ole.Of(default, [.. Ole.Word97("Normal", "\u0013 PAGE \u00141\u0015", "Hallo \u0013", "HYPERLINK x\u0014a\u0015"), ("Daten", null), ("Daten/x", "Hallo"u8.ToArray())]),
            ["a.xls"] = Ole.Of(default, ("Workbook", Ole.Workbook((0x85, [0, 0, 0, 0, 0, 1, 1, 0, 65]), (0x1AE, [1, 0, 3, 0, 3, 3])))),
            ["a.pdf"] = pdf,
            ["b.pdf"] = PdfFile.Packed([(0, 0, 0), (1, 1, -1), (4, 1, -1), (5, 1, -1), (9, 2, 5)],
                ["1 0 obj\n<</Type/Catalog/AF[<</F(a.txt)/EF<</F 4 0 R>>>>]>>\nendobj"u8.ToArray(), PdfFile.Stream(4, "/Filter/FlateDecode", PdfFile.Flate("Hallo"u8.ToArray())), PdfFile.Stream(5, "/N 1/First 4", "9 0 <</EF 1 0 R>>"u8.ToArray())], true),
            ["flach.xml"] = Encoding.UTF8.GetBytes($"<w:wordDocument xmlns:w=\"http://schemas.microsoft.com/office/word/2003/wordml\"><w:binData w:name=\"a.png\">{Convert.ToBase64String(Samples.Png)}</w:binData><w:instrText>PAGE</w:instrText></w:wordDocument>"),
            ["a.xhtml"] = "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.0 Strict//EN\" \"http://www.w3.org/TR/xhtml1/DTD/xhtml1-strict.dtd\"><html xmlns=\"http://www.w3.org/1999/xhtml\"><p>&nbsp;</p></html>"u8.ToArray(),
            ["b.html"] = "<html><!--[if mso]><b x='1'><![endif]--><style><!-- a{} --></style><svg><![CDATA[ > ]]></svg><noscript><p title=\"&#106;\"></noscript><textarea>a<b c='</textarea><p d=' e></p>"u8.ToArray(),
            ["a.rtf"] = Encoding.ASCII.GetBytes(@"{\rtf1{\*\template C:\\a.dotm}{\field{\*\fldinst DDE x}}\'e4}"),
            ["b.rtf"] = Encoding.ASCII.GetBytes(@"{\rtf1\uc2{\pict\bin5 \obj{}{\*\x a{\b \u-10 ab}}{\field{\*\fldinst {\b  PAGE}\tab x}{\fldrslt 1}}}"),
            ["a.odg"] = Zip.Raw([new RawEntry("mimetype", "application/vnd.oasis.opendocument.graphics"), new RawEntry("META-INF/manifest.xml", "<m><file-entry full-path=\"/\" media-type=\"application/vnd.oasis.opendocument.graphics\"/></m>"), new RawEntry("content.xml", "<a/>")]),
            ["a.exe"] = signer.Sign(Samples.Program),
            ["a.png"] = Samples.Png,
            ["a.gif"] = Samples.Gif,
            ["a.jpg"] = [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 1, 0xFF, 0xDA, 0, 3, 1, 5, 6, 0xFF, 0, 7, 0xFF, 0xD9],
            ["a.csv"] = "a;\"b\"\n=1;-2\n+c|'d' ! (e);-f | g h!\n"u8.ToArray(),
            ["a.xml"] = "<?xml version=\"1.0\"?><a b=\"c\"><!-- x --><d>&amp;</d></a>"u8.ToArray(),
            ["a.json"] = "{\"a\":[1,2.5e3,\"\\u00e4\",null]}"u8.ToArray(),
            ["a.html"] = "<html><p on=1 onclick=\"x\">&lt;</p></html>"u8.ToArray(),
            ["a.hex"] = ":10010000214601360121470136007EFE09D2190140\n:00000001FF\n"u8.ToArray(),
        };
    }

    [Theory]
    [MemberData(nameof(Names))]
    public async Task NothingEscapes(string name)
    {
        var original = Files()[name];
        var random = new Random(4711);
        var policy = new InspectionPolicy { MaxExpandedBytes = 20_000_000, MaxEntries = 500 };
        for (var round = 0; round < 600; round++)
        {
            var file = Mutate(original, random);
            var report = await new FileInspector().InspectAsync(name, new MemorySource(file), policy, CancellationToken.None);
            Inspect.Check(report);
            Assert.True(report.Findings.All(f => f.Id is not (FindingIds.InspectionFailed or FindingIds.InspectionTimeout or FindingIds.InspectionReadFailed or FindingIds.InspectionMemory)), $"Runde {round}: {Inspect.Show(report)} {Convert.ToBase64String(file)}");
        }
    }

    private static byte[] Mutate(byte[] original, Random random)
    {
        var file = original.ToList();
        for (var changes = random.Next(1, 5); changes > 0 && file.Count > 0; changes--)
        {
            var at = random.Next(file.Count);
            switch (random.Next(6))
            {
                case 0: file[at] ^= (byte)(1 << random.Next(8)); break;
                case 1: file[at] = (byte)random.Next(256); break;
                case 2: file.RemoveRange(at, Math.Min(random.Next(1, 40), file.Count - at)); break;
                case 3: file.InsertRange(at, file.GetRange(at, Math.Min(random.Next(1, 40), file.Count - at))); break;
                case 4: for (var i = at; i < Math.Min(at + 4, file.Count); i++) file[i] = random.Next(2) == 0 ? (byte)0xFF : (byte)0; break;
                case 5: file.RemoveRange(at, file.Count - at); break;
            }
        }
        return [.. file];
    }
}
