// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Tests.Office;

public sealed class OfficeTests
{
    private const string Document = """<?xml version="1.0"?><w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body><w:p><w:r><w:t>Hallo</w:t></w:r></w:p></w:body></w:document>""";
    private static readonly byte[] Macros = Ole.Of(default, ("VBA", null), ("_VBA_PROJECT", [1, 2, 3]), ("dir", new byte[5000]));
    private static readonly InspectionPolicy Relaxed = new() { AllowActiveContent = true };

    private static byte[] Word(params (string Name, string Text)[] parts) => Samples.Office(Samples.Word, [("word/document.xml", Document), .. parts]);

    [Fact]
    public async Task OrdinaryDocuments()
    {
        (await Inspect.File("a.docx", Word(("word/_rels/document.xml.rels", Samples.Relations(("hyperlink", "https://example.org/", true), ("image", "media/a.png", false)))))).IsClean("docx");
        (await Inspect.File("a.xlsx", Samples.Office(Samples.Excel, ("xl/workbook.xml", "<workbook/>")))).IsClean("xlsx");
        (await Inspect.File("a.docm", Samples.Office(Samples.WordMacro, ("word/document.xml", Document)))).IsClean("docm");
    }

    [Fact]
    public async Task Macros_()
    {
        var file = Samples.Office(Samples.WordMacro, "", [("word/document.xml", Encoding.UTF8.GetBytes(Document)), ("word/vbaProject.bin", Macros)]);
        (await Inspect.File("a.docm", file)).Has(FindingIds.OfficeMacros, Verdict.Blocked, "");
        (await Inspect.File("a.docm", file, Relaxed)).Has(FindingIds.OfficeMacros, Verdict.Notice);
        // .docm als .docx umbenannt
        var renamed = await Inspect.File("a.docx", file, Relaxed);
        renamed.Has(FindingIds.TypeMismatch, Verdict.Blocked);
        Assert.Equal("docm", renamed.TypeId);
        // Inhaltstyp ohne Makros, das Projekt unter anderem Namen dabei
        (await Inspect.File("a.docx", Samples.Office(Samples.Word, "", [("word/document.xml", Encoding.UTF8.GetBytes(Document)), ("word/media/bild.png", Macros)]), Relaxed)).Has(FindingIds.OfficeMacrosHidden, Verdict.Blocked);
    }

    [Theory]
    [InlineData("attachedTemplate", "https://example.org/vorlage.dotm", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData("attachedTemplate", "file:///\\\\rechner\\freigabe\\vorlage.dotm", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData("attachedTemplate", "file:///C:\\Vorlagen\\Brief.dotx", FindingIds.OfficeLink, Verdict.Notice)]
    [InlineData("oleObject", "https://example.org/a", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData("frame", "https://example.org/a", FindingIds.OfficeExternal, Verdict.Blocked)]
    [InlineData("externalLinkPath", "Mappe2.xlsx", FindingIds.OfficeLink, Verdict.Notice)]
    public async Task TargetsOutside(string type, string target, string id, Verdict verdict)
    {
        var report = await Inspect.File("a.docx", Word(("word/_rels/settings.xml.rels", Samples.Relations((type, target, true)))));
        report.Has(id, verdict, "word/_rels/settings.xml.rels");
        Assert.Equal(verdict, report.Verdict);
    }

    [Fact]
    public async Task ActiveParts()
    {
        var dde = Document.Replace("<w:t>Hallo</w:t>", "<w:fldChar/><w:instrText> DDE</w:instrText><w:instrText>AUTO c:\\\\x \"y\"</w:instrText>", StringComparison.Ordinal);
        (await Inspect.File("a.docx", Samples.Office(Samples.Word, ("word/document.xml", dde)))).Has(FindingIds.OfficeDde, Verdict.Blocked, "word/document.xml");
        (await Inspect.File("a.docx", Word(("word/activeX/activeX1.xml", "<ocx/>")))).Has(FindingIds.OfficeActiveX, Verdict.Blocked);
        var sheet = Samples.Office(Samples.ExcelMacro, """<Override PartName="/xl/tarnung/a.xml" ContentType="application/vnd.ms-excel.macrosheet+xml"/>""", [("xl/workbook.xml", "<workbook><sheets><sheet state=\"veryHidden\"/></sheets></workbook>"u8.ToArray()), ("xl/tarnung/a.xml", "<a/>"u8.ToArray())]);
        var report = await Inspect.File("a.xlsm", sheet);
        report.Has(FindingIds.OfficeExcel4, Verdict.Blocked, "xl/tarnung/a.xml");
        report.Has(FindingIds.OfficeHiddenSheet, Verdict.Notice);
        (await Inspect.File("a.xlsx", Samples.Office(Samples.Excel, ("xl/externalLinks/externalLink1.xml", "<externalLink><ddeLink ddeService=\"cmd\"/></externalLink>")))).Has(FindingIds.OfficeDde, Verdict.Blocked);
    }

    [Fact]
    public async Task EmbeddedFilesAreInspected()
    {
        var program = Samples.Office(Samples.Word, "", [("word/document.xml", Encoding.UTF8.GetBytes(Document)), ("word/embeddings/oleObject1.bin", Ole.Of(default, ("\u0001Ole10Native", Ole.Native("rechnung.exe", Samples.Program))))]);
        var report = await Inspect.File("a.docx", program, Relaxed);
        report.Has(FindingIds.OfficeOle, Verdict.Notice);
        report.Has(FindingIds.ProgramExecutable, Verdict.Blocked, "rechnung.exe");
        var table = Samples.Office(Samples.Word, "", [("word/document.xml", Encoding.UTF8.GetBytes(Document)), ("word/embeddings/Mappe.xlsx", Samples.Office(Samples.Excel, ("xl/workbook.xml", "<workbook/>")))]);
        var harmless = await Inspect.File("a.docx", table);
        harmless.Has(FindingIds.OfficeEmbedded, Verdict.Notice, "word/embeddings/Mappe.xlsx");
        Assert.Equal(Verdict.Notice, harmless.Verdict);
        (await Inspect.File("a.docx", Word(("word/afchunk.mht", "MIME-Version: 1.0")))).Has(FindingIds.ProgramScript, Verdict.Blocked, "word/afchunk.mht");
        (await Inspect.File("a.docx", Samples.Office(Samples.Word, "", [("word/media/bild.png", Samples.Program)]))).Has(FindingIds.ProgramExecutable, Verdict.Blocked);
    }

    [Fact]
    public async Task BrokenPartsBlock()
    {
        (await Inspect.File("a.docx", Word(("word/settings.xml", "<offen>")))).Has(FindingIds.OfficeDamaged, Verdict.Blocked, "word/settings.xml");
        (await Inspect.File("a.docx", Word(("word/settings.xml", "<!DOCTYPE a [<!ENTITY b \"c\">]><a>&b;</a>")))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
        (await Inspect.File("a.docx", Zip.Of("a.txt", "kein Dokument"))).Has(FindingIds.TypeMismatch, Verdict.Blocked);
    }

    [Fact]
    public async Task OldWord()
    {
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(false, "Text")), ("ObjectPool", null)))).IsClean("doc");
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(false, "")), ("Macros", null), ("VBA", null)))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(true, ""))))).Has(FindingIds.OfficeEncrypted, Verdict.Unchecked);
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", Ole.WordStream(false, "\u0013 DDEAUTO c:\\x"))))).Has(FindingIds.OfficeDde, Verdict.Blocked);
        (await Inspect.File("a.doc", Ole.Of(default, ("WordDocument", new byte[5000])))).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
    }

    [Fact]
    public async Task OldExcel()
    {
        static byte[] Sheet(byte state, byte kind) => [0, 0, 0, 0, state, kind, 1, 0, (byte)'A'];
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Ole.Workbook((0x85, Sheet(0, 0))))))).IsClean("xls");
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Ole.Workbook((0x85, Sheet(2, 1))))))).Has(FindingIds.OfficeExcel4, Verdict.Blocked);
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Ole.Workbook((0x85, Sheet(2, 0))))))).Has(FindingIds.OfficeHiddenSheet, Verdict.Notice);
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Ole.Workbook((0x2F, new byte[54])))))).Has(FindingIds.OfficeEncrypted, Verdict.Unchecked);
        (await Inspect.File("a.xls", Ole.Of(default, ("Workbook", Ole.Workbook()), ("_VBA_PROJECT_CUR", null)))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        // Als .xls gespeicherte Webseite
        (await Inspect.File("a.xls", "<html><table></table></html>")).Has(FindingIds.TypeMismatch, Verdict.Blocked);
    }

    [Fact]
    public async Task OtherContainers()
    {
        (await Inspect.File("a.ppt", Ole.Of(default, ("PowerPoint Document", new byte[100])))).Has(FindingIds.OfficePptMacros, Verdict.Unchecked);
        var locked = await Inspect.File("a.docx", Ole.Of(default, ("EncryptedPackage", new byte[6000]), ("EncryptionInfo", new byte[10])));
        locked.Has(FindingIds.OfficeEncrypted, Verdict.Unchecked);
        Assert.Equal("docx", locked.TypeId);
        Assert.Equal(Verdict.Unchecked, locked.Verdict);
        var installer = await Inspect.File("a.msi", Ole.Of(new Guid("000C1084-0000-0000-C000-000000000046"), ("x", new byte[10])));
        installer.Has(FindingIds.ProgramExecutable, Verdict.Blocked);
        Assert.Equal("msi", installer.TypeId);
        (await Inspect.File("a.doc", [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1, .. new byte[600]])).Has(FindingIds.OfficeDamaged, Verdict.Blocked);
    }

    [Fact]
    public async Task OpenDocument()
    {
        static byte[] Odt(params RawEntry[] more) => Zip.Raw([new RawEntry("mimetype", "application/vnd.oasis.opendocument.text"), new RawEntry("content.xml", "<a/>"), .. more]);
        (await Inspect.File("a.odt", Odt())).IsClean("odt");
        (await Inspect.File("a.odt", Odt(new RawEntry("Basic/Standard/Module1.xml", "<a/>")))).Has(FindingIds.OfficeMacros, Verdict.Blocked);
        var manifest = new RawEntry("META-INF/manifest.xml", "<m><encryption-data/></m>");
        var locked = await Inspect.File("a.odt", Odt(manifest, new RawEntry("styles.xml", [1, 2, 3, 4])));
        locked.Has(FindingIds.OfficeEncrypted, Verdict.Unchecked);
        Assert.Equal(Verdict.Unchecked, locked.Verdict);
    }

    [Fact]
    public async Task RichText()
    {
        (await Inspect.File("a.rtf", @"{\rtf1\ansi Hallo {\*\template C:\\Vorlagen\\Normal.dotm} und mehr}")).Has(FindingIds.OfficeLink, Verdict.Notice);
        (await Inspect.File("a.rtf", @"{\rtf1\ansi Hallo {\b fett}}")).IsClean("rtf");
        (await Inspect.File("a.rtf", @"{\rtf1{\*\template https://example.org/a.dotm}}")).Has(FindingIds.OfficeExternal, Verdict.Blocked);
        (await Inspect.File("a.rtf", @"{\rtf1{\object\objemb{\*\objdata 0105}}}")).Has(FindingIds.OfficeOle, Verdict.Blocked);
        (await Inspect.File("a.rtf", @"{\rtf1{\field{\*\fldinst DDE{\b AUTO} c:\\x}}}")).Has(FindingIds.OfficeDde, Verdict.Blocked);
    }
}
