// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Tests.Text;

/// <summary>Webseiten und Tabellen, die je nach Schreibweise harmlos aussehen, im Programm aber etwas ausführen.</summary>
public sealed class ReadingsTests
{
    private static readonly string Gap = new(' ', 40_000);

    public static TheoryData<string> ActivePages =>
    [
        "<html><img src=\"x:\" onerror" + Gap + "=\"document.title='x'\">",
        "<html><img src=\"x:\"" + Gap + "onerror=\"x()\">",
        "<html><meta http-equiv = \"refresh\" content=\"0;url=x\">",
        "<html><meta" + Gap + "http-equiv=\"&#114;efresh\">",
        "<html><img/onerror=x()>",
        "<html><img title=\"<!--\" onerror=x()>",
        "<html><!--><script>x()</script>-->",
        "<html><!-- a --!><script>x()</script>",
        "<html><a href=\"" + Gap + "java\n&#x73;cript&colon;x()\">a</a>",
        "<html><a href=\"&#0000000000106;avascript:x()\">a</a>",
        "<html><svg><a><animate attributeName=href values=\"x;javascript:x()\"/></a></svg>",
        "<html><!--[if mso]><script>x()</script><![endif]-->",
        "<html><noscript><meta http-equiv=refresh content=0></noscript>",
        "<html><h:script xmlns:h=\"http://www.w3.org/1999/xhtml\">x()</h:script>",
        "<html>" + new string('a', 32_760) + "<script>x()</script>",
    ];

    [Theory]
    [MemberData(nameof(ActivePages))]
    public async Task ActiveHtml(string page) => (await Inspect.File("a.html", page)).Has(FindingIds.MarkupActive, Verdict.Blocked);

    [Theory]
    [InlineData("<html><svg><style><img src=x onerror=x()></style></svg>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<html><select><title><script>x()</script></title></select>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<html><style><!-- </style><p title=\"--><script>x()</script>\">", FindingIds.MarkupUnclear, Verdict.Blocked)]
    [InlineData("<html><svg><![CDATA[ > <img title=\"]]> \" onerror=x()>", FindingIds.MarkupUnclear, Verdict.Blocked)]
    [InlineData("<html><meta charset=\"iso-2022-jp\"><p title=\"\">", FindingIds.MarkupUnclear, Verdict.Unchecked)]
    [InlineData("<html><title>a\u001B(J</title>", FindingIds.MarkupUnclear, Verdict.Unchecked)]
    [InlineData("<html><style>a{}<img onerror=x()>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<html><textarea><b title=\"</textarea><p title='\" onclick=x() '>a</p>", FindingIds.MarkupUnclear, Verdict.Blocked)]
    [InlineData("<html><textarea><b title=\"</textarea>nur Text", FindingIds.MarkupUnclear, Verdict.Unchecked)]
    [InlineData("<html><title><!--</title><title><!--</title><title><!--</title>--><b>a</b>", FindingIds.MarkupUnclear, Verdict.Blocked)]
    public async Task PagesWithTwoReadings(string page, string id, Verdict verdict) => (await Inspect.File("a.html", page)).Has(id, verdict);

    [Theory]
    [InlineData("<!DOCTYPE html><html><head><title>Bericht</title><style type=\"text/css\"><!-- p > a { color: red } --></style></head><body>on air = true, javascript: ist hier nur Text</body></html>")]
    [InlineData("<html><!-- <script>alt</script> --><p class=\"online\" data-on=\"1\" title=\"onclick=x\">Text</p></html>")]
    [InlineData("<html><!--[if gte mso 9]><xml><w:WordDocument/></xml><![endif]--><p class=MsoNormal><o:p>&nbsp;</o:p></p><![if !supportLists]>1<![endif]></html>")]
    [InlineData("<html><meta http-equiv=\"Content-Type\" content=\"text/html; charset=windows-1252\"><a href=\"https://example.org/?a=1&amp;b=2\">x</a></html>")]
    [InlineData("<html><style><b>vergessen</b> a{}</style><svg><title>Bild</title><path d=\"M0 0\"/></svg></html>")]
    [InlineData("<html><textarea>if a<b then</textarea><p class=\"online\">a</p></html>")]
    [InlineData("<html><style>/* <b */ p{}</style><style>/* a <!-- b */ p{} /* --> */</style></html>")]
    public async Task HarmlessHtml(string page) => (await Inspect.File("a.html", page)).IsClean("html");

    [Theory]
    [InlineData("<html xmlns=\"http://www.w3.org/1999/xhtml\"><body>a&#160;b</body></html>", null, Verdict.Allowed)]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.1//EN\" \"http://www.w3.org/TR/xhtml11/DTD/xhtml11.dtd\"><html xmlns=\"http://www.w3.org/1999/xhtml\"><body>a&nbsp;b</body></html>", null, Verdict.Allowed)]
    [InlineData("<h:html xmlns:h=\"http://www.w3.org/1999/xhtml\"><h:script>x()</h:script></h:html>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<html xmlns=\"http://www.w3.org/1999/xhtml\"><a href=\"java&#10;script:x()\"/></html>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<html xmlns=\"http://www.w3.org/1999/xhtml\"><meta http-equiv=\" Refresh\" content=\"0\"/></html>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("<!DOCTYPE html [<!ATTLIST body onload CDATA \"x()\">]><html xmlns=\"http://www.w3.org/1999/xhtml\"><body/></html>", FindingIds.XmlDtd, Verdict.Blocked)]
    [InlineData("<html xmlns=\"http://www.w3.org/1999/xhtml\"><p></html>", FindingIds.XmlDamaged, Verdict.Blocked)]
    public async Task Xhtml(string page, string? id, Verdict verdict)
    {
        var report = await Inspect.File("a.xhtml", page);
        if (id is null) report.IsClean("html");
        else report.Has(id, verdict);
    }

    [Fact]
    public async Task AStylesheetInsideTheFileCanWriteScripts() =>
        (await Inspect.File("a.xml", "<?xml-stylesheet type=\"text/xsl\" href=\"#s\"?><a xmlns:x=\"http://www.w3.org/1999/XSL/Transform\"><x:template match=\"/\"><script>x()</script></x:template></a>")).Has(FindingIds.MarkupActive, Verdict.Blocked);

    [Theory]
    [InlineData("a;b\n--cmd|'/c calc'!A0;2\n")]
    [InlineData("a;b\n- cmd|'/c calc'!A0;2\n")]
    [InlineData("a;b;c\n1;2;3,=cmd|'/c calc'!A0\n")]
    [InlineData("a,b,c\n1,2,3;+cmd|'/c calc'!A0\n")]
    [InlineData("a;b;c\n1;2;3,\"=cmd|\n'/c calc'!A0\"\n")]
    [InlineData("a|b|c\n=cmd|'/c calc'!A0|2\n")]
    [InlineData("sep=x\naxb\n1;=cmd|'/c calc'!A0xb\n")]
    [InlineData("a;b\n@SUM(1+1)*cmd|'/c calc'!A0;2\n")]
    [InlineData("a;b\n＝cmd|'/c calc'!A0;2\n")]
    [InlineData("a;b\n+cmd |'/c calc'!A0;2\n")]
    [InlineData("a;b\n+cmd|'/c calc'! A0;2\n")]
    [InlineData("a;b\n-1-cmd|calc!A0;2\n")]
    [InlineData("a;b\n+cmd| calc !A0;2\n")]
    [InlineData("a;b\n@A1&'C:\\a b\\cmd|x.exe'&cmd|'it''s'!A0;2\n")]
    [InlineData("a,b\n\"-1,5+cmd|'/c calc'!A0\",2\n")]
    [InlineData("a,b\n-1,5+cmd|'/c calc'!A0\n")]
    public async Task CommandsInTables(string table)
    {
        (await Inspect.File("a.csv", table)).Has(FindingIds.CsvCommand, Verdict.Blocked);
        // Weit nach hinten geschoben
        (await Inspect.File("a.csv", table.Replace("cmd|", new string(' ', 5000) + "cmd|", StringComparison.Ordinal))).Has(FindingIds.CsvCommand, Verdict.Blocked);
    }

    [Theory]
    [InlineData("Nr;Text\n1;- Pumpe | Ventil!\n2;-- entfällt --\n3;-5,2\n")]
    [InlineData("Nr|Text\n1|-abc\n-3|Achtung!\n")]
    [InlineData("a;b\nHallo, Welt;a|b!c\n")]
    [InlineData("a,b\n\"x; y\",1\n")]
    [InlineData("a,b,c\n-12.5,Pumpe|Motor,Achtung!Stopp\n")]
    [InlineData("a,b,c\n-12.5,Pumpe|Motor!Stopp,x\n")]
    [InlineData("a\tb\tc\n-3\tK1|K2\tStörung!A7\n")]
    [InlineData("a,b,c\n+49 721 123,Lager|Versand,Bitte!Anrufen\n")]
    [InlineData("a,b,c\n@meier,A|B,Hallo! Alles gut\n")]
    [InlineData("a;b\n- Pumpe | Ventil! Bitte prüfen;1\n-5 Grad Pumpe|Ventil!x;2\n+49 721|Zentrale!7;3\n")]
    public async Task OrdinaryTables(string table)
    {
        var report = await Inspect.File("a.csv", table);
        report.Lacks(FindingIds.CsvCommand);
        Assert.True(report.Verdict <= Verdict.Notice, Inspect.Show(report));
    }

    [Fact]
    public async Task FormulasBehindAnotherSeparator() => (await Inspect.File("a.csv", "a;b\n1;2,=HYPERLINK(x)\n")).Has(FindingIds.CsvFormula, Verdict.Notice);

    [Fact]
    public async Task PageBreaksInTheBufferChangeNothing()
    {
        // Dieselbe Seite, an jeder Stelle um die Grenze des Lesepuffers verschoben
        for (var shift = 0; shift < 40; shift++)
        {
            var page = "<html>" + new string('a', 32 * 1024 - 26 + shift) + "<img src=x onerror=x()>";
            (await Inspect.File("a.html", Encoding.UTF8.GetBytes(page))).Has(FindingIds.MarkupActive, Verdict.Blocked);
        }
    }
}
