// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests.Office;

/// <summary>Was ein Programm überspringt, anders zusammensetzt oder beiseitelegt, sieht die Prüfung trotzdem.</summary>
public sealed class HiddenPartsTests
{
    private static async Task Expect(string name, byte[] file, string? id, Verdict verdict)
    {
        var report = await Inspect.File(name, file);
        if (id is null) Assert.True(report.Verdict == verdict && report.Findings.Count == 0, Inspect.Show(report));
        else report.Has(id, verdict);
    }

    // ---------- RTF ----------

    [Theory]
    // Daten hinter \bin überspringt ein Leser und mit ihnen den ersten Rückstrich
    [InlineData(@"{\rtf1{\bin1 \\object\bin1 \\objemb{\*\bin1 \\objclass Package}{\*\bin1 \\objdata 0105}}}", FindingIds.OfficeOle, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\*\bin1 \\template http://198.51.100.7/x.dotm}}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\bin1\\object}}", FindingIds.OfficeOle, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\pict{\bin1 \\object}}}", FindingIds.OfficeOle, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst DD\bin3 xyzEAUTO c:\\x}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1 a\bin2 xyb}", FindingIds.OfficeUnknownPart, Verdict.Unchecked)]
    [InlineData(@"{\rtf1{\pict\bin99 x}}", FindingIds.OfficeUnknownPart, Verdict.Unchecked)]
    // Text unbekannter Ziele gehört nicht zum Befehl
    [InlineData(@"{\rtf1{\field{\*\fldinst DDE{\*\unbekannt x}AUTO c:\\x.exe ""a""}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst DD{\pict abcd}EAUTO c:\\x}}}", FindingIds.OfficeUnknownPart, Verdict.Unchecked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst {\field{\*\fldinst QUOTE 68 68 69}{\fldrslt DDE}} c:\\x}}}", FindingIds.OfficeUnknownPart, Verdict.Unchecked)]
    // Ersatzzeichen hinter \u, je Gruppe verschieden viele
    [InlineData(@"{\rtf1{\field{\*\fldinst \u68 x\u68 x\u69 x\u65 x\u85 x\u84 x\u79 x c:\\x.exe}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst \u-65468 x\u68\'78\u69 \{ c:\\x.exe}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\uc2{\*\template \u104 :/\u116 ab\u116 ab\u112 ab://198.51.100.7/x.dotm}}}", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\uc3 a}{\field{\*\fldinst DD\u69 xAUTO c:\\x}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    // Was den Namen beendet
    [InlineData(@"{\rtf1{\field{\*\fldinst DDE\tab c:\\x.exe}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst DDE""c:\\x.exe""}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    [InlineData(@"{\rtf1{\field{\*\fldinst \tab\~ """" DDE\\x}}}", FindingIds.OfficeDde, Verdict.Blocked)]
    public Task RichText(string content, string id, Verdict verdict) => Expect("a.rtf", Encoding.Latin1.GetBytes(content), id, verdict);

    [Theory]
    [InlineData(@"{\rtf1{\field{\*\fldinst {\rtlch\fcs1 \af0 \ltrch\fcs0 \insrsid123  HYPERLINK ""https://example.org/"" }{\rtlch {\*\datafield 00d0c9ea}}}{\fldrslt a}}}")]
    [InlineData(@"{\rtf1{\field{\*\fldinst  IF {\field{\*\fldinst  PAGE }{\fldrslt 1}} = 1 ""a""}{\fldrslt a}}}")]
    [InlineData(@"{\rtf1 Gr\u252\'fc\u223 ?e, \uc0\u8364 5, {\pict\pngblip\bin7 \object} DDE ist nur Text {\*\unbekannt a{\b b}}}")]
    public Task UsualRichText(string content) => Expect("a.rtf", Encoding.Latin1.GetBytes(content), null, Verdict.Allowed);

    [Fact]
    public async Task ReplacementCharactersAreNotPartOfThePath()
    {
        var report = await Inspect.File("a.rtf", @"{\rtf1{\*\template C:\\Vorlagen\\B\u252 ?ro.dotm}}");
        Assert.Equal((Verdict.Notice, @"C:\Vorlagen\Büro.dotm"), (report.Verdict, Assert.Single(report.Findings).Values["target"]));
    }

    // ---------- Altes Word ----------

    [Fact]
    public async Task FieldsInOldWord()
    {
        const string dde = "DDEAUTO c:\\x.exe \"a\"\u0015";
        async Task Word(string? id, Verdict verdict, params string[] pieces) => await Expect("a.doc", Ole.Of(default, Ole.Word97(null, pieces)), id, verdict);
        await Word(null, Verdict.Allowed, "Hallo \u0013 PAGE \u00141\u0015, DDE ist nur Text", "\u0013HYPERLINK \"https://example.org/\"\u0014Seite\u0015");
        await Word(FindingIds.OfficeDde, Verdict.Blocked, "\u0013" + new string(' ', 42) + dde);
        await Word(FindingIds.OfficeDde, Verdict.Blocked, "Text", "\u0013" + new string(' ', 5000) + "\t\"" + dde);
        // Der Befehl liegt in Stücken über die Datei verteilt
        await Word(FindingIds.OfficeDde, Verdict.Blocked, "\u0013 D", "DEA", "UTO c:\\x\u0015");
        await Word(FindingIds.OfficeUnknownPart, Verdict.Unchecked, "\u0013" + new string(' ', 42) + "\u0015");
        await Word(FindingIds.OfficeUnknownPart, Verdict.Unchecked, "\u0013 \u0013QUOTE 68\u0014D\u0015 c:\\x\u0015");
        await Word(null, Verdict.Allowed, "\u0013 IF \u0013PAGE\u00141\u0015 = 1 \"a\"\u0014a\u0015");
        await Expect("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(false, "\u0013" + new string(' ', 300) + dde))), FindingIds.OfficeDde, Verdict.Blocked);
    }

    [Fact]
    public async Task OldWordWithoutItsTableIsNotInspected()
    {
        var parts = Ole.Word97(null, "Hallo");
        await Expect("a.doc", Ole.Of(default, parts[0]), FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        await Expect("a.doc", Ole.Of(default, parts[0], ("Daten", null), ("Daten/1Table", parts[1].Data)), FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        await Expect("a.doc", Ole.Of(default, parts[0], ("1Table", [2, 200, 0, 0, 0, 0])), FindingIds.OfficeUnknownPart, Verdict.Unchecked);
    }

    [Theory]
    [InlineData("http://198.51.100.7/x.dotm", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"\\198.51.100.7\a\x.dot", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData(@"C:\Vorlagen\Normal.dot", null, Verdict.Allowed)]
    [InlineData("Normal", null, Verdict.Allowed)]
    public Task TemplateOfOldWord(string template, string? id, Verdict verdict) => Expect("a.doc", Ole.Of(default, Ole.Word97(template, "Hallo")), id, verdict);

    // ---------- Fremde Ströme ----------

    [Fact]
    public async Task ForeignStreamsInOldFiles()
    {
        var word = Ole.Word97(null, "Hallo");
        async Task With(string? id, Verdict verdict, params (string, byte[]?)[] more)
        {
            await Expect("a.doc", Ole.Of(default, [.. word, .. more]), id, verdict);
            await Expect("a.xls", Ole.Of(default, [("Workbook", Ole.Workbook()), .. more]), id, verdict);
        }
        var noise = new byte[5000];
        new Random(1).NextBytes(noise);
        noise[0] = 0;
        await With(FindingIds.ProgramExecutable, Verdict.Blocked, ("setup.exe", Samples.Program));
        await With(FindingIds.ProgramExecutable, Verdict.Blocked, ("Daten", null), ("Daten/x", Samples.Program));
        // Auch unter einem Namen, den Office selbst benutzt
        await With(FindingIds.ProgramExecutable, Verdict.Blocked, ("Data", Samples.Program));
        await With(FindingIds.ProgramExecutable, Verdict.Blocked, ("Daten", Zip.Of(("setup.exe", Samples.Program))));
        await With(FindingIds.ArchivePrefix, Verdict.Blocked, ("Daten", [0, .. Zip.Of(("setup.exe", Samples.Program)), 0, 0]));
        await With(FindingIds.OfficeUnknownPart, Verdict.Unchecked, ("Data", [0, .. Zip.Of(("setup.exe", Samples.Program))]));
        await With(FindingIds.ProgramScript, Verdict.Blocked, ("start.bat", "rem Wartung"u8.ToArray()));
        await With(FindingIds.OfficeUnknownPart, Verdict.Unchecked, ("Daten", noise));
        await With(FindingIds.OfficeUnknownPart, Verdict.Unchecked, ("Item", noise));
        // So legen es Office und LibreOffice an
        await With(null, Verdict.Allowed, ("\u0001CompObj", noise), ("\u0005SummaryInformation", noise), ("\u0005DocumentSummaryInformation", noise), ("\u0001Ole", noise[..20]), ("ObjectPool", null), ("Data", noise),
            ("MsoDataStore", null), ("MsoDataStore/ABC==", null), ("MsoDataStore/ABC==/Item", "<a/>"u8.ToArray()), ("MsoDataStore/ABC==/Properties", "<b/>"u8.ToArray()), ("_SX_DB_CUR", null), ("_SX_DB_CUR/0001", noise));
    }

    [Fact]
    public async Task ForeignStreamsInObjectsAndMacros()
    {
        var relaxed = new InspectionPolicy { AllowActiveContent = true };
        static byte[] With(string part, byte[] data) => Samples.Office(Samples.WordMacro, "<Override PartName=\"/word/vbaProject.bin\" ContentType=\"application/vnd.ms-office.vbaProject\"/>", [("word/document.xml", "<a/>"u8.ToArray()), (part, data)]);
        var noise = new byte[100];
        noise[50] = 1;
        (await Inspect.File("a.docm", With("word/embeddings/oleObject1.bin", Ole.Of(default, ("\u0001CompObj", noise), ("fremd", noise))), relaxed)).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        (await Inspect.File("a.docm", With("word/embeddings/oleObject1.bin", Ole.Of(default, ("fremd", Samples.Program))), relaxed)).Has(FindingIds.ProgramExecutable, Verdict.Blocked);
        // Die Module eines Makroprojekts heißen, wie sie wollen; ein Programm darf auch dort nicht liegen
        (string, byte[]?)[] project = [("VBA", null), ("VBA/_VBA_PROJECT", noise), ("VBA/dir", noise), ("VBA/Modul1", noise), ("PROJECT", "ID=1"u8.ToArray()), ("Eingabe", null), ("Eingabe/f", noise)];
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.docm", With("word/vbaProject.bin", Ole.Of(default, project)), relaxed)).Verdict);
        (await Inspect.File("a.docm", With("word/vbaProject.bin", Ole.Of(default, [.. project, ("x", Samples.Program)])), relaxed)).Has(FindingIds.ProgramExecutable, Verdict.Blocked);
        var document = Ole.Of(default, [.. Ole.Word97(null, "Hallo"), ("Macros", null), ("Macros/VBA", null), ("Macros/VBA/_VBA_PROJECT", noise), ("Macros/VBA/Modul1", noise), ("Macros/PROJECT", noise)]);
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.doc", document, relaxed)).Verdict);
        (await Inspect.File("a.doc", Ole.Of(default, [.. Ole.Word97(null, "Hallo"), ("Macros", null), ("Macros/VBA", null), ("fremd", noise)]), relaxed)).Has(FindingIds.OfficeUnknownPart, Verdict.Unchecked);
    }

    // ---------- OpenDocument ----------

    private const string Open = "application/vnd.oasis.opendocument.";

    private static byte[] OpenDocument(string? mimetype, string? manifest, params RawEntry[] more) => Zip.Raw(
    [
        .. mimetype is null ? Array.Empty<RawEntry>() : [new RawEntry("mimetype", mimetype)], new RawEntry("content.xml", "<a/>"),
        .. manifest is null ? Array.Empty<RawEntry>() : [new RawEntry("META-INF/manifest.xml", $"<!DOCTYPE manifest:manifest PUBLIC \"-//OpenOffice.org//DTD Manifest 1.0//EN\" \"Manifest.dtd\"><manifest:manifest xmlns:manifest=\"x\"><manifest:file-entry manifest:media-type=\"{manifest}\" manifest:full-path=\"/\"/></manifest:manifest>")],
        .. more,
    ]);

    [Theory]
    [InlineData("a.odg", Open + "graphics", "odg")]
    [InlineData("a.otg", Open + "graphics-template", "odg")]
    [InlineData("a.odt", Open + "text", "odt")]
    [InlineData("a.odm", Open + "text-master", "odt")]
    [InlineData("a.odb", Open + "base", "odf")]
    [InlineData("a.odf", Open + "formula", "odf")]
    [InlineData("a.odc", Open + "chart", "odf")]
    [InlineData("a.xyz", Open + "neu", "odf")]
    [InlineData("a.sxw", "application/vnd.sun.xml.writer", "odf")]
    public async Task EveryOpenDocumentIsSearchedForMacros(string name, string mimetype, string type)
    {
        var module = new RawEntry("Basic/Standard/Module1.xml", "<!DOCTYPE script:module PUBLIC \"-//OpenOffice.org//DTD OfficeDocument 1.0//EN\" \"module.dtd\"><script:module xmlns:script=\"x\">Sub Main</script:module>");
        // Die Art steht an zwei Stellen, eine davon genügt
        foreach (var file in new[] { OpenDocument(mimetype, null, module), OpenDocument(null, mimetype, module), OpenDocument(mimetype, mimetype, module with { Name = "Object 1/Basic/Standard/Module1.xml" }) })
        {
            var report = await Inspect.File(name, file);
            report.Has(FindingIds.OfficeMacros, Verdict.Blocked);
            report.Lacks(FindingIds.OfficeDamaged);
            Assert.Equal(type, report.TypeId);
        }
        var plain = await Inspect.File(name, OpenDocument(mimetype, mimetype));
        Assert.Equal(type == "odf" ? Verdict.Unchecked : Verdict.Allowed, plain.Verdict);
    }

    [Fact]
    public async Task AnOpenDocumentIsOnlyOneThing()
    {
        await Expect("a.odt", OpenDocument(Open + "text", Open + "spreadsheet"), FindingIds.OfficeDamaged, Verdict.Blocked);
        await Expect("a.odt", OpenDocument(Open + "text", null, new RawEntry("[Content_Types].xml", "<Types/>")), FindingIds.OfficeDamaged, Verdict.Blocked);
        await Expect("a.odt", OpenDocument(Open + "text", null, new RawEntry("styles.xml", "<!DOCTYPE a [<!ATTLIST a b CDATA \"c\">]><a/>")), FindingIds.OfficeDamaged, Verdict.Blocked);
        await Expect("a.zip", OpenDocument("application/epub+zip", null), FindingIds.TypeExtension, Verdict.Notice);
    }

    // ---------- Übliche Teile ----------

    private const string Vml = "application/vnd.openxmlformats-officedocument.vmlDrawing";

    private static byte[] Workbook(string type, string part, byte[] data) => Zip.Of(
    [
        ("[Content_Types].xml", Encoding.UTF8.GetBytes($"""<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Override PartName="/xl/workbook.xml" ContentType="{Samples.Excel}"/><Override PartName="/{part}" ContentType="{type}"/></Types>""")),
        ("_rels/.rels", Encoding.UTF8.GetBytes(Samples.Relations(("officeDocument", "xl/workbook.xml", false)))), ("xl/workbook.xml", "<workbook/>"u8.ToArray()), (part, data),
    ]);

    [Theory]
    [InlineData("<v:textbox><div>Zeile 1<br>Zeile 2</div></v:textbox>", null, Verdict.Allowed)]
    [InlineData("<v:textbox><br><script>x()</script></v:textbox>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<v:textbox><br><div onclick=\"x()\">a</div></v:textbox>", FindingIds.MarkupActive, Verdict.Blocked)]
    public Task DrawingsLikeExcelWritesThem(string inner, string? id, Verdict verdict) =>
        Expect("a.xlsx", Workbook(Vml, "xl/drawings/vmlDrawing1.vml", Encoding.UTF8.GetBytes($"<xml xmlns:v=\"urn:schemas-microsoft-com:vml\"><v:shape>{inner}</v:shape></xml>")), id, verdict);

    private static byte[] Gzip(byte[] data)
    {
        var stream = new MemoryStream();
        using (var gzip = new GZipStream(stream, CompressionLevel.Optimal, true)) gzip.Write(data);
        return stream.ToArray();
    }

    [Fact]
    public async Task UsualBinaryParts()
    {
        const string property = "application/vnd.openxmlformats-officedocument.spreadsheetml.customProperty";
        await Expect("a.xlsx", Workbook(property, "xl/customProperty1.bin", Encoding.Unicode.GetBytes("Bericht für Übersicht 1")), null, Verdict.Allowed);
        await Expect("a.xlsx", Workbook(property, "xl/customProperty1.bin", [1, 0, 2, 0, 0, 0xD8]), FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        await Expect("a.xlsx", Workbook("application/octet-stream", "xl/customProperty1.bin", Encoding.Unicode.GetBytes("Bericht")), FindingIds.OfficeUnknownPart, Verdict.Unchecked);

        byte[] metafile = [0xD7, 0xCD, 0xC6, 0x9A, .. new byte[80]];
        await Expect("a.xlsx", Workbook("image/x-wmz", "xl/media/image1.wmz", Gzip(metafile)), null, Verdict.Allowed);
        await Expect("a.xlsx", Workbook("image/x-wmz", "xl/media/image1.wmz", Gzip(Samples.Program)), FindingIds.ProgramExecutable, Verdict.Blocked);
        await Expect("a.xlsx", Workbook("image/x-pict", "xl/media/image1.pict", [0, 9, 0, 0, 0, 0, 0, 9, 0, 9, 0, 0x11, 2, 0xFF, 0x0C, 0, 0, 0]), null, Verdict.Allowed);
        await Expect("a.xlsx", Workbook("model/gltf.binary", "xl/media/model1.glb", [.. "glTF"u8, 2, 0, 0, 0, 24, 0, 0, 0, .. new byte[12]]), null, Verdict.Allowed);
        await Expect("a.xlsx", Workbook("model/gltf.binary", "xl/media/model1.glb", [.. "glTF"u8, 2, 0, 0, 0, 20, 0, 0, 0, .. new byte[12]]), FindingIds.OfficeUnknownPart, Verdict.Unchecked);
        await Expect("a.xlsx", Workbook("application/vnd.openxmlformats-officedocument.model+data", "xl/model/item.data", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("STREAM_STORAGE_SIGNATURE_)!@#$%^&*("), 0, 1]), null, Verdict.Allowed);
    }
}
