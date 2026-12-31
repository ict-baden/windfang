// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Windfang.Core;

/// <summary>Spalte einer Arbeitsmappe.</summary>
/// <param name="Title">Überschrift.</param>
/// <param name="Choices">Auswahlliste, die das Tabellenprogramm in jeder Zelle anbietet.</param>
/// <param name="Width">Breite in Zeichen; ohne Angabe nach der Überschrift.</param>
public sealed record XlsxColumn(string Title, IReadOnlyList<string>? Choices = null, double? Width = null);

/// <summary>
/// Schreibt eine Arbeitsmappe (Office Open XML) mit einem Blatt fortlaufend in einen Strom. Text steht immer als Text darin und gilt nie als
/// Formel; Zeiten sind echte Datumswerte.
/// </summary>
public sealed class XlsxWriter : IAsyncDisposable
{
    /// <summary>Medientyp.</summary>
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    /// <summary>Mehr Zeilen fasst ein Blatt nicht.</summary>
    public const int MaxRows = 1_048_576;

    private const int MaxText = 32_767;
    private const int FlushAt = 64 * 1024;
    private readonly ZipArchive _zip;
    private readonly IReadOnlyList<XlsxColumn> _columns;
    private readonly TimeZoneInfo _zone;
    private readonly CancellationToken _ct;
    private readonly StringBuilder _buffer = new();
    private Stream? _sheet;
    private int _row;

    private XlsxWriter(ZipArchive zip, IReadOnlyList<XlsxColumn> columns, TimeZoneInfo zone, CancellationToken ct) => (_zip, _columns, _zone, _ct) = (zip, columns, zone, ct);

    /// <summary>Beginnt die Mappe und schreibt die Überschriften.</summary>
    /// <param name="target">Ziel; muss nicht spulen können und bleibt offen.</param>
    /// <param name="sheet">Name des Blatts.</param>
    /// <param name="columns">Spalten.</param>
    /// <param name="zone">Zeitzone für Zeiten; ein Tabellenprogramm kennt keine.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<XlsxWriter> StartAsync(Stream target, string sheet, IReadOnlyList<XlsxColumn> columns, TimeZoneInfo zone, CancellationToken ct = default)
    {
        var writer = new XlsxWriter(await ZipArchive.CreateAsync(target, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct), columns, zone, ct);
        await writer.BeginAsync(SheetName(sheet));
        return writer;
    }

    /// <summary>Schreibt eine Zeile. Wirft <see cref="InvalidOperationException"/>, wenn das Blatt voll ist.</summary>
    public async ValueTask RowAsync(params IEnumerable<object?> values)
    {
        if (_row >= MaxRows) throw new InvalidOperationException("Das Blatt fasst keine weitere Zeile.");
        Append(values, header: false);
        if (_buffer.Length >= FlushAt) await FlushAsync();
    }

    /// <summary>Schließt die Mappe ab. Ohne diesen Aufruf bleibt sie unvollständig, damit niemand eine halbe für ganz hält.</summary>
    public async Task CompleteAsync()
    {
        _buffer.Append("</sheetData>");
        if (_columns.Count > 0 && _row > 1) _buffer.Append(CultureInfo.InvariantCulture, $"<autoFilter ref=\"A1:{ColumnName(_columns.Count - 1)}{_row}\"/>");
        var lists = _columns.Select((c, i) => (c.Choices, Index: i)).Where(c => c.Choices is { Count: > 0 }).ToList();
        if (lists.Count > 0)
        {
            _buffer.Append(CultureInfo.InvariantCulture, $"<dataValidations count=\"{lists.Count}\">");
            foreach (var ((choices, index), at) in lists.Select((l, i) => (l, i)))
            {
                var name = ColumnName(index);
                // Vorschläge, keine Sperre: Was die Liste nicht kennt, meldet die Prüfung beim Einlesen besser.
                _buffer.Append(CultureInfo.InvariantCulture, $"<dataValidation type=\"list\" errorStyle=\"information\" allowBlank=\"1\" sqref=\"{name}2:{name}{MaxRows}\"><formula1>{ListSheet}!${ColumnName(at)}$1:${ColumnName(at)}${choices!.Count}</formula1></dataValidation>");
            }
            _buffer.Append("</dataValidations>");
        }
        _buffer.Append("</worksheet>");
        await FlushAsync();
        await _sheet!.DisposeAsync();
        _sheet = null;
        await _zip.DisposeAsync();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask; // siehe CompleteAsync

    private const string ListSheet = "Listen";
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Header = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\n";

    private async Task BeginAsync(string sheet)
    {
        var lists = _columns.Where(c => c.Choices is { Count: > 0 }).Select(c => c.Choices!).ToList();
        var second = lists.Count > 0;
        await PartAsync("[Content_Types].xml", $"""
            <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>{(second ? "<Override PartName=\"/xl/worksheets/sheet2.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" : "")}</Types>
            """);
        await PartAsync("_rels/.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Relations}/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        await PartAsync("xl/_rels/workbook.xml.rels", $"""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="{Relations}/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="{Relations}/styles" Target="styles.xml"/>{(second ? $"<Relationship Id=\"rId3\" Type=\"{Relations}/worksheet\" Target=\"worksheets/sheet2.xml\"/>" : "")}</Relationships>""");
        await PartAsync("xl/workbook.xml", $"""<workbook xmlns="{Main}" xmlns:r="{Relations}"><sheets><sheet name="{Escape(sheet)}" sheetId="1" r:id="rId1"/>{(second ? $"<sheet name=\"{ListSheet}\" sheetId=\"2\" state=\"hidden\" r:id=\"rId3\"/>" : "")}</sheets></workbook>""");
        await PartAsync("xl/styles.xml", $"""<styleSheet xmlns="{Main}"><numFmts count="1"><numFmt numFmtId="164" formatCode="yyyy\-mm\-dd\ hh:mm:ss"/></numFmts><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="3"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs></styleSheet>""");
        if (second)
        {
            var text = new StringBuilder($"<worksheet xmlns=\"{Main}\"><sheetData>");
            for (var row = 0; row < lists.Max(l => l.Count); row++)
            {
                text.Append(CultureInfo.InvariantCulture, $"<row r=\"{row + 1}\">");
                for (var column = 0; column < lists.Count; column++) if (row < lists[column].Count) Text(text, ColumnName(column) + (row + 1).ToString(CultureInfo.InvariantCulture), lists[column][row], 0);
                text.Append("</row>");
            }
            await PartAsync("xl/worksheets/sheet2.xml", text.Append("</sheetData></worksheet>").ToString());
        }
        _sheet = await _zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.Fastest).OpenAsync(_ct);
        _buffer.Append(Header).Append($"<worksheet xmlns=\"{Main}\"><sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
        if (_columns.Count > 0)
        {
            _buffer.Append("<cols>");
            for (var i = 0; i < _columns.Count; i++)
                _buffer.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{_columns[i].Width ?? Math.Clamp(_columns[i].Title.Length + 4, 14, 40)}\" customWidth=\"1\"/>");
            _buffer.Append("</cols>");
        }
        _buffer.Append("<sheetData>");
        Append(_columns.Select(c => c.Title), header: true);
    }

    private async Task PartAsync(string name, string content)
    {
        await using var part = await _zip.CreateEntry(name, CompressionLevel.Fastest).OpenAsync(_ct);
        await part.WriteAsync(Encoding.UTF8.GetBytes(Header + content.Trim()), _ct);
    }

    private async Task FlushAsync()
    {
        await _sheet!.WriteAsync(Encoding.UTF8.GetBytes(_buffer.ToString()), _ct);
        _buffer.Clear();
    }

    private void Append(IEnumerable<object?> values, bool header)
    {
        var row = (++_row).ToString(CultureInfo.InvariantCulture);
        _buffer.Append("<row r=\"").Append(row).Append("\">");
        var column = 0;
        foreach (var value in values)
        {
            var cell = ColumnName(column++) + row;
            switch (value)
            {
                case null or "": break;
                case string text: Text(_buffer, cell, text, header ? 1 : 0); break;
                case DateTimeOffset time: Number(cell, TimeZoneInfo.ConvertTime(time, _zone).DateTime.ToOADate().ToString("R", CultureInfo.InvariantCulture), 2); break;
                case bool flag: _buffer.Append("<c r=\"").Append(cell).Append("\" t=\"b\"><v>").Append(flag ? '1' : '0').Append("</v></c>"); break;
                case sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal: Number(cell, ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture), 0); break;
                default: Text(_buffer, cell, value is IFormattable other ? other.ToString(null, CultureInfo.InvariantCulture) : value.ToString() ?? "", 0); break;
            }
        }
        _buffer.Append("</row>");

        void Number(string cell, string number, int style) => _buffer.Append("<c r=\"").Append(cell).Append(style == 0 ? "\"" : "\" s=\"2\"").Append("><v>").Append(number).Append("</v></c>");
    }

    private static void Text(StringBuilder target, string cell, string text, int style) =>
        target.Append("<c r=\"").Append(cell).Append(style == 0 ? "\"" : "\" s=\"1\"").Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">").Append(Escape(text.Length > MaxText ? text[..MaxText] : text)).Append("</t></is></c>");

    /// <summary>Text für XML; Zeichen, die es dort nicht geben darf, entfallen.</summary>
    private static string Escape(string text)
    {
        var result = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) result.Append(c).Append(text[++i]);
            else if (c == '<') result.Append("&lt;");
            else if (c == '>') result.Append("&gt;");
            else if (c == '&') result.Append("&amp;");
            else if (c == '"') result.Append("&quot;");
            else if (c == '\r') result.Append("&#13;");
            else if (XmlConvert.IsXmlChar(c)) result.Append(c);
        }
        return result.ToString();
    }

    private static string ColumnName(int index)
    {
        var name = "";
        for (var i = index + 1; i > 0; i = (i - 1) / 26) name = (char)('A' + (i - 1) % 26) + name;
        return name;
    }

    /// <summary>Blattnamen haben höchstens 31 Zeichen und einige sind verboten.</summary>
    private static string SheetName(string name)
    {
        var clean = new string([.. name.Select(c => c is ':' or '\\' or '/' or '?' or '*' or '[' or ']' || char.IsControl(c) ? ' ' : c)]).Trim(' ', '\'');
        return clean.Length == 0 ? "1" : clean.Length > 31 ? clean[..31] : clean;
    }
}
