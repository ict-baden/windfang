// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace IctBaden.Inspection.Tests.Office;

/// <summary>Ein Teil eines Dokuments ist, was sein Inhaltstyp und die Beziehungen sagen, nicht wie er heißt. Was niemand kennt, gilt als nicht geprüft.</summary>
public sealed class OfficeReadingsTests
{
    private const string Main = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";
    private const string W = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"";
    private const string Hello = "<w:document " + W + "><w:body><w:p><w:r><w:t>Hallo</w:t></w:r></w:p></w:body></w:document>";
    private const string Dde = "<w:document " + W + "><w:body><w:p><w:r><w:instrText>DDEAUTO c:\\\\windows\\\\system32\\\\cmd.exe \"/k\"</w:instrText></w:r></w:p></w:body></w:document>";
    private static readonly byte[] Macros = Ole.Of(default, ("VBA", null), ("_VBA_PROJECT", [1, 2, 3]), ("dir", new byte[5000]));

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>Paket mit selbst gewählten Inhaltstypen und Beziehungen.</summary>
    private static byte[] Package(string types, string relations, params (string Name, byte[] Data)[] parts) => Zip.Of(
    [
        ("[Content_Types].xml", Bytes($"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>{types}</Types>""")),
        ("_rels/.rels", Bytes(relations)), .. parts,
    ]);

    private static byte[] Word(string types, params (string Name, byte[] Data)[] parts) =>
        Package($"<Override PartName=\"/word/document.xml\" ContentType=\"{Main}\"/>{types}", Samples.Relations(("officeDocument", "word/document.xml", false)), [("word/document.xml", Bytes(Hello)), .. parts]);

    [Fact]
    public async Task TheContentTypeDecidesNotTheName()
    {
        var dde = Package($"<Override PartName=\"/word/document.dat\" ContentType=\"{Main}\"/>", Samples.Relations(("officeDocument", "word/document.dat", false)), ("word/document.dat", Bytes(Dde)));
        (await Inspect.File("a.docx", dde)).Has(FindingIds.OfficeDde, Verdict.Blocked, "word/document.dat");

        var sheet = Package($"<Override PartName=\"/xl/workbook.xml\" ContentType=\"{Samples.ExcelMacro}\"/><Default Extension=\"mac\" ContentType=\"application/vnd.ms-excel.macrosheet+xml\"/>",
            Samples.Relations(("officeDocument", "xl/workbook.xml", false)), ("xl/workbook.xml", "<workbook/>"u8.ToArray()), ("xl/teile/a.mac", "<xm:macrosheet xmlns:xm=\"x\"/>"u8.ToArray()));
        (await Inspect.File("a.xlsm", sheet)).Has(FindingIds.OfficeExcel4, Verdict.Blocked, "xl/teile/a.mac");

        (await Inspect.File("a.docx", Word("<Default Extension=\"xml\" ContentType=\"application/vnd.ms-office.activeX+xml\"/>", ("word/teile/a.xml", "<ax:ocx xmlns:ax=\"x\"/>"u8.ToArray())))).Has(FindingIds.OfficeActiveX, Verdict.Blocked, "word/teile/a.xml");
        // Ein Makroprojekt, das hier niemand als solches lesen kann, bleibt eines
        (await Inspect.File("a.docm", Word("<Override PartName=\"/word/x.bin\" ContentType=\"application/vnd.ms-office.vbaProject\"/>", ("word/x.bin", [1, 0, 2, 0, 3])))).Has(FindingIds.OfficeMacrosHidden, Verdict.Blocked);
    }

    [Fact]
    public async Task TheRelationDecidesToo()
    {
        const string xml = "<Default Extension=\"xml\" ContentType=\"application/xml\"/>";
        (await Inspect.File("a.docx", Word(xml, ("word/teile/a.xml", "<a/>"u8.ToArray()), ("word/_rels/document.xml.rels", Bytes(Samples.Relations(("control", "teile/a.xml", false))))))).Has(FindingIds.OfficeActiveX, Verdict.Blocked, "word/teile/a.xml");
        (await Inspect.File("a.docx", Word(xml, ("word/teile/a.xml", "<a/>"u8.ToArray()), ("word/_rels/document.xml.rels", Bytes(Samples.Relations(("xlMacrosheet", "/word/teile/x/../a.xml", false))))))).Has(FindingIds.OfficeExcel4, Verdict.Blocked, "word/teile/a.xml");
        (await Inspect.File("a.docx", Word("<Default Extension=\"txt\" ContentType=\"text/plain\"/>", ("word/a.txt", "@echo off"u8.ToArray()), ("word/_rels/document.xml.rels", Bytes(Samples.Relations(("aFChunk", "a.txt", false))))))).Has(FindingIds.ProgramScriptStart, Verdict.Blocked, "word/a.txt");
    }

    [Fact]
    public async Task UnknownPartsAreNotInspected()
    {
        var noise = new byte[200_000];
        new Random(1).NextBytes(noise);
        noise[0] = 0;
        const string binary = "<Default Extension=\"bin\" ContentType=\"application/octet-stream\"/>";
        (await Inspect.File("a.docx", Word(binary, ("word/media/x.bin", noise)))).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked, "word/media/x.bin");
        // Ein ZIP hinter einem Byte Vorspann öffnet jeder Entpacker, auch wenn noch etwas dahinter steht
        byte[] prefixed = [0, .. Zip.Of(("setup.exe", Samples.Program))];
        foreach (var part in new[] { prefixed, [.. prefixed, 0, 0, 7] }) (await Inspect.File("a.docx", Word(binary, ("word/media/daten.bin", part)))).Has(FindingIds.ArchivePrefix, Verdict.Blocked, "word/media/daten.bin");
        (await Inspect.File("a.docx", Word("<Default Extension=\"png\" ContentType=\"image/png\"/>", ("word/media/a.png", [.. Samples.Png, .. prefixed, 0])))).Has(FindingIds.ArchivePrefix, Verdict.Blocked, "word/media/a.png");
        // Ohne Inhaltstyp, oder zwei verschiedene für denselben Teil
        (await Inspect.File("a.docx", Word("", ("word/fremd.xyz", "<a/>"u8.ToArray())))).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked, "word/fremd.xyz");
        (await Inspect.File("a.docx", Word("<Override PartName=\"/word/a.xml\" ContentType=\"application/xml\"/><Override PartName=\"/WORD/%61.xml\" ContentType=\"image/png\"/>", ("word/a.xml", "<a/>"u8.ToArray())))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
    }

    /// <summary>Aufbau, wie Office und andere Programme ihn schreiben. Nichts davon darf auffallen.</summary>
    [Fact]
    public async Task UsualPartsPass()
    {
        var picture = new byte[120];
        picture[0] = 1;
        " EMF"u8.CopyTo(picture.AsSpan(40));
        BinaryPrimitives.WriteInt32LittleEndian(picture.AsSpan(48), picture.Length);
        var font = new byte[400];
        for (var i = 0; i < 6; i++)
        {
            "glyf"u8.CopyTo(font.AsSpan(12 + 16 * i));
            BinaryPrimitives.WriteInt32BigEndian(font.AsSpan(20 + 16 * i), 200);
            BinaryPrimitives.WriteInt32BigEndian(font.AsSpan(24 + 16 * i), 50);
        }
        for (var i = 0; i < 32; i++) font[i] ^= (byte)(0xA5 + i);
        const string types = """
            <Default Extension="xml" ContentType="application/xml"/><Default Extension="emf" ContentType="image/x-emf"/><Default Extension="odttf" ContentType="application/vnd.openxmlformats-officedocument.obfuscatedFont"/>
            <Default Extension="vml" ContentType="application/vnd.openxmlformats-officedocument.vmlDrawing"/><Default Extension="bin" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.printerSettings"/>
            <Default Extension="mp4" ContentType="video/mp4"/><Default Extension="svg" ContentType="image/svg+xml"/><Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>
            """;
        (await Inspect.File("a.docx", Word(types, ("docProps/core.xml", "<a/>"u8.ToArray()), ("docProps/thumbnail.emf", picture), ("word/fonts/font1.odttf", font), ("word/vmlDrawing1.vml", "<xml xmlns:v=\"urn:schemas-microsoft-com:vml\"><v:shape/></xml>"u8.ToArray()),
            ("word/printerSettings1.bin", [72, 0, 80, 0, 0, 0, 1, 4, 200, 201]), ("word/media/a.mp4", [0, 0, 0, 24, .. "ftypmp42\0\0\0\0mp42isom"u8]), ("word/media/b.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray()), ("customXml/item1.xml", "<a/>"u8.ToArray()),
            ("customXml/_rels/item1.xml.rels", Bytes(Samples.Relations(("customXmlProps", "itemProps1.xml", false))))))).IsClean("docx");
    }

    [Fact]
    public async Task FieldCommandsThatAreComputedAreNotInspected()
    {
        const string nested = "<w:document " + W + "><w:fldChar w:fldCharType=\"begin\"/><w:fldChar w:fldCharType=\"begin\"/><w:instrText> QUOTE 68 68 69 </w:instrText><w:fldChar w:fldCharType=\"end\"/><w:instrText> c:\\\\x</w:instrText><w:fldChar w:fldCharType=\"end\"/></w:document>";
        const string usual = "<w:document " + W + "><w:fldChar w:fldCharType=\"begin\"/><w:instrText> IF </w:instrText><w:fldChar w:fldCharType=\"begin\"/><w:instrText> PAGE </w:instrText><w:fldChar w:fldCharType=\"end\"/><w:instrText> = 1 \"a\"</w:instrText><w:fldChar w:fldCharType=\"end\"/></w:document>";
        (await Inspect.File("a.docx", Samples.Office(Samples.Word, ("word/document.xml", nested)))).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked, "word/document.xml");
        (await Inspect.File("a.docx", Samples.Office(Samples.Word, ("word/document.xml", usual)))).IsClean("docx");
    }

    [Theory]
    [InlineData(1, FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(0, null, Verdict.Allowed)]
    public async Task LinksInBinaryWorkbooks(byte kind, string? id, Verdict verdict)
    {
        var file = Package("<Override PartName=\"/xl/workbook.bin\" ContentType=\"application/vnd.ms-excel.sheet.binary.macroEnabled.main\"/><Override PartName=\"/xl/externalLinks/externalLink1.bin\" ContentType=\"application/vnd.ms-excel.externalLink\"/>",
            Samples.Relations(("officeDocument", "xl/workbook.bin", false)), ("xl/workbook.bin", [0x83, 1, 0]), ("xl/externalLinks/externalLink1.bin", [0xE3, 0x02, 14, kind, 0, 3, 0, 0, 0, 99, 0, 109, 0, 100, 0]));
        var report = await Inspect.File("a.xlsb", file);
        Assert.Equal(verdict, report.Verdict);
        if (id is not null) report.Has(id, verdict);
    }

    // ---------- Office als eine XML-Datei ----------

    private const string Word2003 = "http://schemas.microsoft.com/office/word/2003/wordml";

    private static string Base64(byte[] data) => Convert.ToBase64String(data, Base64FormattingOptions.InsertLineBreaks);

    [Fact]
    public async Task Word2003Xml()
    {
        static string Doc(string attributes, string inner) => $"<?xml version=\"1.0\"?><?mso-application progid=\"Word.Document\"?><w:wordDocument xmlns:w=\"{Word2003}\" {attributes}>{inner}<w:body><w:p><w:r><w:t>Hallo</w:t></w:r></w:p></w:body></w:wordDocument>";
        var plain = await Inspect.File("a.xml", Doc("", ""));
        plain.Has(FindingIds.OfficeFlat, Verdict.Notice);
        Assert.Equal((Verdict.Notice, "xml"), (plain.Verdict, plain.TypeId));
        (await Inspect.File("a.xml", Doc("", $"<w:binData w:name=\"wordml://1.png\">{Base64(Samples.Png)}</w:binData>"))).Lacks(FindingIds.OfficeUnknownPart);

        (await Inspect.File("a.xml", Doc("w:macrosPresent=\"yes\"", ""))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc("", $"<w:docSuppData><w:binData w:name=\"editdata.mso\">{Base64([.. "ActiveMime\0\0"u8, .. new byte[90]])}</w:binData></w:docSuppData>"))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc("", $"<w:docOleData><w:binData w:name=\"oledata.mso\">{Base64([1, 0, 2])}</w:binData></w:docOleData>"))).Has(FindingIds.OfficeOle, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc("", $"<w:binData w:name=\"wordml://1.png\">{Base64(Samples.Program)}</w:binData>"))).Has(FindingIds.ProgramExecutable, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc("", $"<w:binData w:name=\"x\">{Base64([0, 1, 2, 3])}</w:binData>"))).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        (await Inspect.File("a.xml", Doc("", "<w:binData w:name=\"x\">kein Base64!</w:binData>"))).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        (await Inspect.File("a.xml", Doc("", "<w:docPr><w:attachedTemplate w:val=\"http://198.51.100.7/x.dotm\"/></w:docPr>"))).Has(FindingIds.OfficeExternal, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc("", "<w:instrText>DDEAUTO c:\\\\x</w:instrText>"))).Has(FindingIds.OfficeDde, Verdict.Blocked);
    }

    [Fact]
    public async Task FlatPackage()
    {
        static string Doc(params string[] parts) => $"<pkg:package xmlns:pkg=\"http://schemas.microsoft.com/office/2006/xmlPackage\"><pkg:part pkg:name=\"/word/document.xml\" pkg:contentType=\"{Main}\"><pkg:xmlData>{Hello}</pkg:xmlData></pkg:part>{string.Concat(parts)}</pkg:package>";
        static string Binary(string name, string type, byte[] data) => $"<pkg:part pkg:name=\"{name}\" pkg:contentType=\"{type}\" pkg:compression=\"store\"><pkg:binaryData>{Base64(data)}</pkg:binaryData></pkg:part>";
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.xml", Doc(Binary("/word/media/a.png", "image/png", Samples.Png)))).Verdict);
        (await Inspect.File("a.xml", Doc(Binary("/word/vbaProject.bin", "application/vnd.ms-office.vbaProject", [1, 0, 2])))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc(Binary("/word/tarnung.bin", "image/png", Macros)))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.xml", Doc($"<pkg:part pkg:name=\"/word/_rels/settings.xml.rels\" pkg:contentType=\"application/vnd.openxmlformats-package.relationships+xml\"><pkg:xmlData>{Samples.Relations(("attachedTemplate", "https://example.org/x.dotm", true))[21..]}</pkg:xmlData></pkg:part>"))).Has(FindingIds.OfficeExternal, Verdict.Blocked, "word/_rels/settings.xml.rels");
    }

    [Fact]
    public async Task OtherFlatDocuments()
    {
        static string Odf(string inner) => $"<office:document xmlns:office=\"urn:oasis:names:tc:opendocument:xmlns:office:1.0\" xmlns:ooo=\"http://openoffice.org/2004/office\" xmlns:xlink=\"x\">{inner}</office:document>";
        // So schreibt LibreOffice ein Dokument ohne Makros
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.xml", Odf("<office:scripts><office:script><ooo:libraries/></office:script></office:scripts>"))).Verdict);
        (await Inspect.File("a.xml", Odf("<office:scripts><office:script><ooo:libraries><ooo:library-embedded><ooo:module>Sub Main</ooo:module></ooo:library-embedded></ooo:libraries></office:script></office:scripts>"))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.xml", "<Workbook xmlns=\"urn:schemas-microsoft-com:office:spreadsheet\" xmlns:ss=\"urn:schemas-microsoft-com:office:spreadsheet\"><Cell ss:Formula=\"=cmd|'/c calc'!A0\"/></Workbook>")).Has(FindingIds.OfficeDde, Verdict.Blocked);
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.xml", "<Workbook xmlns=\"urn:schemas-microsoft-com:office:spreadsheet\" xmlns:ss=\"urn:schemas-microsoft-com:office:spreadsheet\"><Cell ss:Formula=\"=A1&amp;&quot;a|b!&quot;\"/></Workbook>")).Verdict);
        (await Inspect.File("a.xml", "<?mso-application progid=\"Anderes.Programm\"?><a/>")).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked);
    }

    // ---------- Alte Formate ----------

    [Fact]
    public async Task EveryWorkbookInAnOldFileCounts()
    {
        static byte[] Book(byte kind) => Ole.Workbook((0x85, [0, 0, 0, 0, 0, kind, 1, 0, (byte)'A']));
        (await Inspect.File("a.xls", Ole.Of(default, ("Daten", null), ("Daten/Workbook", Book(0)), ("Workbook", Book(1))))).Has(FindingIds.OfficeExcel4, Verdict.Blocked);
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Book(0)), ("Daten", null), ("Daten/Workbook", Book(1))))).Has(FindingIds.OfficeExcel4, Verdict.Blocked);
        (await Inspect.File("a.doc", Ole.Of(default, ("Daten", null), ("Daten/WordDocument", Ole.WordStream(false, "Text")), ("WordDocument", Ole.WordStream(false, "\u0013 DDEAUTO c:\\x"))))).Has(FindingIds.OfficeDde, Verdict.Blocked);
        (await Inspect.File("a.xls", Ole.Of(default, ("Book", Book(0)), ("Workbook", Book(0))))).IsClean("xls");
        // Liegt die Mappe nur im Unterordner, öffnet sie kein Programm als solche
        (await Inspect.File("a.xls", Ole.Of(default, ("Daten", null), ("Daten/Workbook", Book(0))))).Has(FindingIds.TypeMismatch, Verdict.Blocked);
    }

    [Fact]
    public async Task OldFilesHaveOneReading()
    {
        var word = Ole.WordStream(false, "Text");
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", word), ("worddocument", word)))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", word), ("?Workbook", Ole.Workbook())))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", word), ("Workbook", Ole.Workbook())))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
    }

    [Theory]
    [InlineData(@"{\rtf1{\*\template http://198.51.100.7/x.dotm}{\*\wfx{\*\template}{}}Text\par}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\*\template http://198.51.100.7/x.dotm}{\*\template C:\\a.dotm}}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\*\template \'68ttp://198.51.100.7/x.dotm}}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\*\template{\b http://198.51.100.7/x.dotm}}}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\*\template}}", FindingIds.OfficeUnknownPart, Verdict.Unchecked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst \'44\'44E\u65?UTO c:\\x}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    public async Task RichTextTemplates(string content, string id, Verdict verdict) => (await Inspect.File("a.rtf", content)).Has(id, verdict);
}
