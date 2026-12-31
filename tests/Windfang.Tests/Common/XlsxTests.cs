// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Xml.Linq;
using Windfang.Core;

namespace Windfang.Tests.Common;

/// <summary>Arbeitsmappen schreiben.</summary>
public sealed class XlsxTests
{
    [Fact]
    public async Task Text_stays_text_and_the_sheet_is_valid()
    {
        using var target = new MemoryStream();
        var book = await XlsxWriter.StartAsync(target, "Rechner: Halle [1]", [new XlsxColumn("Name"), new XlsxColumn("Art", ["PC", "Server"]), new XlsxColumn("Zahl"), new XlsxColumn("Zeit"), new XlsxColumn("An")], TimeZoneInfo.Utc);
        await book.RowAsync("=1+1 <b> & \"Ä\" \u0001 \U0001F600", "PC", 12.5m, new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero), true);
        await book.RowAsync(null, "Server");
        await book.CompleteAsync();
        var bytes = target.ToArray();
        using (var zip = new ZipArchive(new MemoryStream(bytes))) foreach (var part in zip.Entries.Where(e => e.Name.EndsWith(".xml", StringComparison.Ordinal))) XDocument.Load(part.Open());
        var sheet = XDocument.Parse(SheetOf(bytes));
        var rows = sheet.Descendants().Where(e => e.Name.LocalName == "row").ToList();
        Assert.Equal(3, rows.Count);
        Assert.Contains("=1+1 <b> & \"Ä\"", rows[1].Value);
        Assert.DoesNotContain(sheet.Descendants(), e => e.Name.LocalName == "f"); // keine Formel
    }

    /// <summary>XML des ersten Blatts.</summary>
    internal static string SheetOf(byte[] book)
    {
        using var zip = new ZipArchive(new MemoryStream(book));
        using var reader = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }
}
