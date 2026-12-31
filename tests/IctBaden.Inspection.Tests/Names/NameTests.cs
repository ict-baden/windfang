// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Tests.Names;

public sealed class NameTests
{
    [Theory]
    [InlineData("rechnung\u202Efdp.txt", FindingIds.NameBidi, Verdict.Blocked)]
    [InlineData("a\u0007.txt", FindingIds.NameControl, Verdict.Blocked)]
    [InlineData("a\u200B.txt", FindingIds.NameInvisible, Verdict.Blocked)]
    [InlineData("a\U000E0041.txt", FindingIds.NameInvisible, Verdict.Blocked)]
    [InlineData("a:b.txt", FindingIds.NameForbidden, Verdict.Blocked)]
    [InlineData("..\\a.txt", FindingIds.NameForbidden, Verdict.Blocked)]
    [InlineData("../a.txt", FindingIds.NameForbidden, Verdict.Blocked)]
    [InlineData("con.txt", FindingIds.NameReserved, Verdict.Blocked)]
    [InlineData("COM¹", FindingIds.NameReserved, Verdict.Blocked)]
    [InlineData("nul .tar.txt", FindingIds.NameReserved, Verdict.Blocked)]
    [InlineData("a.txt.", FindingIds.NameTrailing, Verdict.Blocked)]
    [InlineData("a.txt ", FindingIds.NameTrailing, Verdict.Blocked)]
    [InlineData("  ", FindingIds.NameEmpty, Verdict.Blocked)]
    [InlineData("rechnung.pdf.exe", FindingIds.NameDoubleExtension, Verdict.Blocked)]
    [InlineData("rechnung.pdf          .exe", FindingIds.NameSpaces, Verdict.Notice)]
    [InlineData("rechnung.pdf          .exe", FindingIds.NameDoubleExtension, Verdict.Blocked)]
    [InlineData("Rеzept.txt", FindingIds.NameMixedScripts, Verdict.Notice)] // kyrillisches „е“
    [InlineData("rezept．txt", FindingIds.NameFullwidth, Verdict.Notice)]
    public async Task Reports(string name, string id, Verdict verdict) => (await Inspect.File(name, "Hallo")).Has(id, verdict);

    [Theory]
    [InlineData("Rezept v2.1 (Linie 3).txt"), InlineData("Prüfung_ÄÖÜß.txt"), InlineData("配方 A.txt"), InlineData("рецепт.txt"), InlineData("Messung 5µm 10Ω ΔT.txt"), InlineData("Hersteller.Json.txt"), InlineData("COM10.txt"), InlineData("Console.txt"), InlineData("a.tar.txt"), InlineData("grün🙂.txt"), InlineData("m².txt")]
    public async Task LeavesOrdinaryNamesAlone(string name) => (await Inspect.File(name, "Hallo")).IsClean("text");

    [Fact]
    public async Task TooLongCountsBytesAsWell()
    {
        (await Inspect.File(new string('a', 252) + ".txt", "x")).Has(FindingIds.NameLong, Verdict.Blocked);
        (await Inspect.File(new string('ä', 130) + ".txt", "x")).Has(FindingIds.NameLong, Verdict.Blocked);
        (await Inspect.File(new string('a', 251) + ".txt", "x")).IsClean("text");
    }

    /// <summary>Kein Theorem: Halbe Zeichen überleben den Weg durch den Testläufer nicht.</summary>
    [Fact]
    public async Task HalfCharacters() => (await Inspect.File("a\uD800.txt", "x")).Has(FindingIds.NameInvisible, Verdict.Blocked, "");

    [Fact]
    public async Task HostileNamesAreShownReadably()
    {
        var report = await Inspect.File("a.zip", Zip.Of("x\u202Ecod.txt", "x"));
        report.Has(FindingIds.NameBidi, Verdict.Blocked, "x\\u202Ecod.txt");
    }
}
