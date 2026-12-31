// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests.Pdf;

public sealed class PdfTests
{
    private static byte[] Pdf(params string[] objects) => PdfOf([.. objects.Select(Encoding.Latin1.GetBytes)]);

    private static byte[] PdfOf(params byte[][] objects)
    {
        var stream = new MemoryStream();
        stream.Write("%PDF-1.7\n%\xE2\xE3\n"u8);
        stream.Write("1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n"u8);
        foreach (var o in objects)
        {
            stream.Write(o);
            stream.Write("\n"u8);
        }
        stream.Write("trailer\n<</Root 1 0 R>>\nstartxref\n0\n%%EOF\n"u8);
        return stream.ToArray();
    }

    private static byte[] Stream(int number, string dictionary, byte[] data, bool length = true) =>
        [.. Encoding.Latin1.GetBytes($"{number} 0 obj\n<<{dictionary}{(length ? $"/Length {data.Length}" : "/Length 99 0 R")}>>\nstream\n"), .. data, .. "\nendstream\nendobj"u8];

    private static byte[] Flate(byte[] data)
    {
        var stream = new MemoryStream();
        using (var zlib = new ZLibStream(stream, CompressionLevel.Optimal, true)) zlib.Write(data);
        return stream.ToArray();
    }

    [Fact]
    public async Task Ordinary()
    {
        (await Inspect.File("a.pdf", PdfOf("2 0 obj\n<</Type/Pages/Kids[3 0 R]/Count 1>>\nendobj"u8.ToArray(), Stream(4, "/Filter/FlateDecode", Flate("BT (Hallo) Tj ET"u8.ToArray())), Stream(5, "", "x"u8.ToArray(), false)))).IsClean("pdf");
        (await Inspect.File("a.pdf", Pdf("3 0 obj\n<</A<</S/URI/URI(https://example.org/a\\)b)>>>>\nendobj"))).IsClean("pdf");
    }

    [Theory]
    [InlineData("<</OpenAction<</S/JavaScript/JS(app.alert\\(1\\))>>>>", "JavaScript")]
    [InlineData("<</S/J#61vaScr#69pt/JS 7 0 R>>", "JavaScript")]
    [InlineData("<</AA<</O<</S/Launch/F(cmd.exe)>>>>>>", "Launch")]
    [InlineData("<</AcroForm<</XFA 9 0 R>>>>", "XFA")]
    public async Task Active(string content, string kind)
    {
        var report = await Inspect.File("a.pdf", Pdf($"3 0 obj\n{content}\nendobj"));
        report.Has(FindingIds.PdfActive, Verdict.Blocked);
        Assert.Contains(kind, report.Findings.Single(f => f.Id == FindingIds.PdfActive).Values["kinds"], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ActiveInsidePackedObjects()
    {
        var inner = "10 0 11 20 <</Type/Page>> <</S/JavaScript/JS(x)>>"u8.ToArray();
        (await Inspect.File("a.pdf", PdfOf(Stream(5, "/Type/ObjStm/N 2/First 11/Filter/FlateDecode", Flate(inner))))).Has(FindingIds.PdfActive, Verdict.Blocked);
        (await Inspect.File("a.pdf", PdfOf(Stream(5, "/Type/ObjStm/N 2/First 11/Filter[/ASCIIHexDecode/FlateDecode]", Encoding.ASCII.GetBytes(Convert.ToHexString(Flate(inner)) + ">"))))).Has(FindingIds.PdfActive, Verdict.Blocked);
        // Nicht lesbar heißt nicht „nichts gefunden“
        (await Inspect.File("a.pdf", PdfOf(Stream(5, "/Type/ObjStm/Filter/LZWDecode", inner)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        (await Inspect.File("a.pdf", PdfOf(Stream(5, "/Type/ObjStm/Filter/FlateDecode", inner)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
    }

    [Fact]
    public async Task HiddenObjects()
    {
        var hidden = "7 0 obj <</S/Launch>> endobj"u8.ToArray();
        (await Inspect.File("a.pdf", PdfOf(Stream(5, "/Type/XObject", hidden)))).Has(FindingIds.PdfHiddenObject, Verdict.Unchecked);
        (await Inspect.File("a.pdf", Pdf("% 7 0 obj <</S/Launch>> endobj"))).Has(FindingIds.PdfHiddenObject, Verdict.Unchecked);
        (await Inspect.File("a.pdf", Pdf("3 0 obj (7 0 obj <</S/Launch>> endobj) endobj"))).Has(FindingIds.PdfHiddenObject, Verdict.Unchecked);
    }

    [Fact]
    public async Task Attachments()
    {
        var name = "4 0 obj\n<</Type/Filespec/F(werkzeug.exe)/EF<</F 5 0 R>>>>\nendobj"u8.ToArray();
        var report = await Inspect.File("a.pdf", PdfOf(name, Stream(5, "/Type/EmbeddedFile/Filter/FlateDecode", Flate(Samples.Program))));
        report.Has(FindingIds.PdfEmbedded, Verdict.Notice, "werkzeug.exe");
        report.Has(FindingIds.ProgramExecutable, Verdict.Blocked, "werkzeug.exe");
        var invoice = "4 0 obj\n<</Type/Filespec/UF(factur-x.xml)/F(x)/EF<</F 5 0 R>>>>\nendobj"u8.ToArray();
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.pdf", PdfOf(invoice, Stream(5, "/Type/EmbeddedFile", "<a/>"u8.ToArray())))).Verdict);
    }

    [Fact]
    public async Task EncryptedOrBroken()
    {
        var encrypted = Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(Pdf()).Replace("/Root 1 0 R", "/Root 1 0 R/Encrypt 9 0 R", StringComparison.Ordinal));
        (await Inspect.File("a.pdf", encrypted)).Has(FindingIds.PdfEncrypted, Verdict.Unchecked);
        (await Inspect.File("a.pdf", Pdf()[..^10])).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        (await Inspect.File("a.pdf", [.. Pdf(), .. "Anhang"u8])).Has(FindingIds.TypeTrailing, Verdict.Notice);
        (await Inspect.File("a.pdf", Pdf("3 0 obj " + new string('[', 5000)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        (await Inspect.File("a.pdf", [.. Pdf(), .. Zip.Of("a.txt", "x")])).Has(FindingIds.ArchivePrefix, Verdict.Blocked);
    }
}
