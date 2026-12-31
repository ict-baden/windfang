// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Tests.Pdf;

/// <summary>Was ein PDF-Programm findet, muss auch die Prüfung finden, gleich wie die Datei ihre Teile benennt.</summary>
public sealed class PdfReadingsTests
{
    private static readonly byte[] Script = "<</S/#4AavaScript/#4AS(app.alert\\(1\\))>>"u8.ToArray();

    private static byte[] Text(string text) => Encoding.Latin1.GetBytes(text);

    /// <summary>Eine gepackte Objektsammlung mit Objekt 9 darin.</summary>
    private static byte[] Collection(string dictionary, string content = "<</S/JavaScript/JS(app.alert\\(1\\))>>", int offset = 0)
    {
        var head = $"9 {offset} ";
        return PdfFile.Stream(5, $"{dictionary}/N 1/First {head.Length}/Filter/FlateDecode", PdfFile.Flate(Text(head + content)));
    }

    [Theory]
    [InlineData("/Type/EmbeddedFile")]
    [InlineData("")]
    [InlineData("/Subtype/application#2Foctet-stream")]
    [InlineData("/Type/XObject/Subtype/Form")]
    public async Task AnAttachmentIsWhatAFileEntryPointsTo(string dictionary)
    {
        var name = Text("4 0 obj\n<</Type/Filespec/F(setup.exe)/EF<</F 5 0 R>>>>\nendobj");
        var file = PdfFile.Stream(5, dictionary + "/Filter/FlateDecode", PdfFile.Flate(Samples.Program));
        // Der Strom darf vor oder hinter dem Eintrag stehen
        foreach (var pdf in new[] { PdfFile.Of(name, file), PdfFile.Of(file, name) })
        {
            var report = await Inspect.File("a.pdf", pdf);
            report.Has(FindingIds.PdfEmbedded, Verdict.Notice, "setup.exe");
            report.Has(FindingIds.ProgramExecutable, Verdict.Blocked, "setup.exe");
        }
        // Die Liste der Dateien steht in einem eigenen Objekt
        var indirect = await Inspect.File("a.pdf", PdfFile.Of(Text("4 0 obj\n<</F(setup.exe)/EF 6 0 R>>\nendobj"), Text("6 0 obj\n<</F 5 0 R>>\nendobj"), file));
        indirect.Has(FindingIds.ProgramExecutable, Verdict.Blocked, "setup.exe");
    }

    [Theory]
    [InlineData("<</F(a.txt)/EF<</F 7 0 R>>>>")] // den Strom gibt es nicht
    [InlineData("<</F(a.txt)/EF 7 0 R>>")] // die Liste auch nicht
    [InlineData("<</F 7 0 R/EF<</F 5 0 R>>>>")] // der Name steht anderswo
    [InlineData("<</F(a.txt)/EF<</F 5 0 R>>/EF<</F 6 0 R>>>>")] // zweimal derselbe Schlüssel
    public async Task AttachmentsNobodyCanFollowAreNotInspected(string entry) =>
        (await Inspect.File("a.pdf", PdfFile.Of(Text($"4 0 obj\n{entry}\nendobj"), PdfFile.Stream(5, "", "Hallo"u8.ToArray())))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);

    [Fact]
    public async Task EveryNameOfAnAttachmentCounts()
    {
        var file = PdfFile.Stream(5, "/Type/EmbeddedFile", "start calc.exe"u8.ToArray());
        (await Inspect.File("a.pdf", PdfFile.Of(Text("4 0 obj\n<</UF(notiz.txt)/F(notiz.bat)/EF<</F 5 0 R>>>>\nendobj"), file))).Has(FindingIds.ProgramScript, Verdict.Blocked, "notiz.bat");
        // „\056“ ist ein Punkt
        (await Inspect.File("a.pdf", PdfFile.Of(Text("4 0 obj\n<</F(notiz\\056bat)/EF<</F 5 0 R>>>>\nendobj"), file))).Has(FindingIds.ProgramScript, Verdict.Blocked, "notiz.bat");
        Assert.Equal(Verdict.Notice, (await Inspect.File("a.pdf", PdfFile.Of(Text("4 0 obj\n<</F(notiz.txt)/EF<</F 5 0 R>>>>\nendobj"), file))).Verdict);
    }

    [Theory]
    [InlineData("/Type/ObjStm")]
    [InlineData("")]
    [InlineData("/Type 7 0 R")]
    public async Task PackedObjectsAreReadWhateverTheyAreCalled(string dictionary)
    {
        (await Inspect.File("a.pdf", PdfFile.Of(Collection(dictionary)))).Has(FindingIds.PdfActive, Verdict.Blocked);
        // Auch wenn nur das gepackte Verzeichnis sagt, dass es eine Sammlung ist
        (await Inspect.File("a.pdf", PdfFile.Packed([(1, 1, -1), (5, 1, -1), (9, 2, 5)], [Text("1 0 obj\n<</Type/Catalog>>\nendobj"), Collection(dictionary)], true))).Has(FindingIds.PdfActive, Verdict.Blocked);
    }

    [Fact]
    public async Task OrdinaryPackedFilesPass()
    {
        foreach (var predictor in new[] { false, true })
            (await Inspect.File("a.pdf", PdfFile.Packed([(0, 0, 0), (1, 1, -1), (5, 1, -1), (9, 2, 5)], [Text("1 0 obj\n<</Type/Catalog>>\nendobj"), Collection("/Type/ObjStm", "<</Type/Pages>>")], predictor))).IsClean("pdf");
    }

    [Fact]
    public async Task PackedObjectsMustStartWhereTheirListSays()
    {
        // Die Stelle zeigt mitten in eine Zeichenkette; ein Programm läse dort ein Wörterbuch
        (await Inspect.File("a.pdf", PdfFile.Of(Collection("/Type/ObjStm", "(<</S/#4AavaScript>>)", 1)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        // Das Verzeichnis nennt eine Sammlung, die es nicht gibt
        (await Inspect.File("a.pdf", PdfFile.Packed([(1, 1, -1), (9, 2, 6)], [Text("1 0 obj\n<</Type/Catalog>>\nendobj")]))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
    }

    [Theory]
    [InlineData("9 0 obj")]
    [InlineData("9 0%\nobj")]
    [InlineData("9 % 1 2\r\n0%x\n%y\nobj")]
    public async Task ObjectsInsideAStreamAreHidden(string head)
    {
        byte[] inside = [.. "q Q "u8, .. Text(head), .. Script, .. " endobj"u8];
        (await Inspect.File("a.pdf", PdfFile.With("9 ", PdfFile.Stream(5, "", inside)))).Has(FindingIds.PdfHiddenObject, Verdict.Unchecked);
        // Auch ohne Eintrag: Ein Programm, das die Datei repariert, fände es
        (await Inspect.File("a.pdf", PdfFile.Of(PdfFile.Stream(5, "", inside)))).Has(FindingIds.PdfHiddenObject, Verdict.Unchecked);
    }

    [Fact]
    public async Task TheTableMustPointToWhatWasRead()
    {
        var page = Text("3 0 obj\n<</Type/Page>>\nendobj");
        // Ein Verweis ins Leere, einer auf ein anderes Objekt, und ein Anfang, an dem kein Verzeichnis steht
        (await Inspect.File("a.pdf", PdfFile.With("PDF-1.7", page))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        (await Inspect.File("a.pdf", PdfFile.With("3 0 obj", page))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        var good = Encoding.Latin1.GetString(PdfFile.Of(page));
        (await Inspect.File("a.pdf", Text(good))).IsClean("pdf");
        (await Inspect.File("a.pdf", Text(good.Replace("startxref\n", "startxref\n1", StringComparison.Ordinal)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
        (await Inspect.File("a.pdf", Text(good.Replace("startxref", "startxxxx", StringComparison.Ordinal)))).Has(FindingIds.PdfIncomplete, Verdict.Unchecked);
    }
}
