// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Tests.Text;

public sealed class TextTests
{
    [Theory]
    [InlineData("a;b;c\n1;2;3\n4;5;6\n")]
    [InlineData("a,b\r\n\"Zeile\r\nzwei, mit \"\"Zitat\"\"\",2\r\n")]
    [InlineData("sep=;\na;b\n1;2")]
    [InlineData("Name\tWert\n-3,5\t+49 721 123\n-\t--\n")]
    [InlineData("eine Spalte\n1\n\n2\n")]
    [InlineData("a;b\n=1;2\n", FindingIds.CsvFormula, Verdict.Notice)]
    [InlineData("a;b\n\" =SUM(A1)\";2\n", FindingIds.CsvFormula, Verdict.Notice)]
    [InlineData("a;b\n=cmd|'/c rechner'!A0;2\n", FindingIds.CsvCommand, Verdict.Blocked)]
    [InlineData("a;b\n1;2;3\n", FindingIds.CsvColumns, Verdict.Notice)]
    [InlineData("a;b\n\"offen;2\n", FindingIds.CsvQuote, Verdict.Blocked)]
    [InlineData("a;b\n1\u0001;2\n", FindingIds.TextControl, Verdict.Blocked)]
    [InlineData("a;b\n1\0;2\n", FindingIds.TypeNotAsNamed, Verdict.Blocked)]
    [InlineData("<html><body>", FindingIds.TypeMismatch, Verdict.Blocked)]
    public async Task Tables(string content, string? id = null, Verdict verdict = Verdict.Allowed)
    {
        var report = await Inspect.File("rezept.csv", content);
        if (id is null) report.IsClean("csv");
        else report.Has(id, verdict);
        Assert.Equal(verdict, report.Verdict);
    }

    [Fact]
    public async Task Encodings()
    {
        (await Inspect.File("a.csv", [.. "Größe;"u8, .. new byte[] { (byte)'M', 0xFC, (byte)'l' }])).Has(FindingIds.TextEncoding, Verdict.Notice);
        (await Inspect.File("a.csv", [0xFF, 0xFE, .. Encoding.Unicode.GetBytes("a;b\n1;2\n")])).IsClean("csv");
        // Ein Zeichen genau auf der Grenze des Lesepuffers
        for (var shift = 0; shift < 4; shift++) (await Inspect.File("a.txt", new string('a', 65535 - shift) + "€ü🙂" + new string('b', 70000))).IsClean("text");
        (await Inspect.File("a.txt", "if (x \u202E) {}")).Has(FindingIds.TextBidi, Verdict.Notice);
    }

    [Theory]
    [InlineData("a.xml", "<?xml version=\"1.0\" encoding=\"windows-1252\"?><a b=\"c\">d</a>", null, Verdict.Allowed)]
    [InlineData("a.xml", "<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><a>&x;</a>", FindingIds.XmlDtd, Verdict.Blocked)]
    [InlineData("a.xml", "<a>\n<b></a>", FindingIds.XmlDamaged, Verdict.Blocked)]
    [InlineData("a.xml", "kein XML", FindingIds.XmlDamaged, Verdict.Blocked)]
    [InlineData("a.xml", "<?xml-stylesheet href=\"a.xsl\"?><a/>", FindingIds.XmlStylesheet, Verdict.Notice)]
    [InlineData("a.l5x", "<RSLogix5000Content/>", null, Verdict.Allowed)]
    [InlineData("a.l5x", "<anderes/>", FindingIds.TypeMismatch, Verdict.Blocked)]
    [InlineData("a.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><path d=\"\"/></svg>", null, Verdict.Allowed)]
    [InlineData("a.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"x()\"/>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("a.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>x</script></svg>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("a.html", "<html><head><meta http-equiv=\"Content-Type\" content=\"text/html\"></head><body>Nur Text on air</body></html>", null, Verdict.Allowed)]
    [InlineData("a.html", "<html><a href=\"java&#115;cript:x\">", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("a.html", "<html><img src=x onerror=y>", FindingIds.MarkupActive, Verdict.Blocked)]
    [InlineData("a.json", "{\"a\":[1,2,{\"b\":null}]}", null, Verdict.Allowed)]
    [InlineData("a.json", "{\"a\":[1,2}", FindingIds.JsonDamaged, Verdict.Blocked)]
    [InlineData("a.hex", ":10010000214601360121470136007EFE09D2190140\n:00000001FF\n", null, Verdict.Allowed)]
    [InlineData("a.hex", ":10010000214601360121470136007EFE09D2190141\n:00000001FF\n", FindingIds.FirmwareChecksum, Verdict.Blocked)]
    [InlineData("a.hex", "nur Text", FindingIds.TypeNotAsNamed, Verdict.Blocked)]
    [InlineData("a.s19", "S00F000068656C6C6F202020202000003C\nS9030000FC\n", null, Verdict.Allowed)]
    [InlineData("a.stp", "ISO-10303-21;\nHEADER;\n", null, Verdict.Allowed)]
    public async Task Structured(string name, string content, string? id, Verdict verdict)
    {
        var report = await Inspect.File(name, content);
        if (id is null) Assert.Empty(report.Findings);
        else report.Has(id, verdict);
        Assert.Equal(verdict, report.Verdict);
    }

    [Fact]
    public async Task LargeJsonAcrossBuffers()
    {
        var json = "[" + string.Join(",", Enumerable.Range(0, 30_000).Select(i => $"{{\"n\":{i}}}")) + ",\"" + new string('x', 200_000) + "\"]";
        (await Inspect.File("a.json", json)).IsClean("json");
        (await Inspect.File("a.json", json[..^1])).Has(FindingIds.JsonDamaged, Verdict.Blocked);
    }
}
