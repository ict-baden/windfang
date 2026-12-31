// SPDX-License-Identifier: MIT
using System.Text.Json;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Api;

/// <summary>Spalte einer CSV-Datei: Textschlüssel der Überschrift und Wert.</summary>
internal sealed record ExportColumn<T>(string Key, Func<T, object?> Value);

/// <summary>Export einer Liste als CSV oder Arbeitsmappe mit übersetzten Überschriften oder als JSON-Zeilen.</summary>
internal static class ExportFile
{
    /// <summary>Angaben eines Exports, die nicht zur Liste gehören.</summary>
    public static readonly string[] Parameters = ["format", "language"];

    /// <summary>
    /// Schreibt die Datei <paramref name="name"/>. <paramref name="run"/> bekommt Anfrage, Format und den Abnehmer der Einträge;
    /// <paramref name="columns"/> bekommt die Übersetzung in die Sprache der Datei.
    /// <paramref name="own"/> nennt weitere Angaben, die der Aufrufer selbst liest.
    /// </summary>
    public static async Task WriteAsync<T>(HttpContext context, string name, Func<ExportTexts, IReadOnlyList<ExportColumn<T>>> columns, Func<ListQuery, string, Func<T, Task>, Task> run, params string[] own)
    {
        var format = context.Request.Query["format"] is [{ Length: > 0 } wanted, ..] ? wanted : "csv";
        if (format is not ("csv" or "xlsx" or "jsonl")) throw ListRequest.BadParameter("format");
        var query = ListRequest.Read(context, [.. Parameters, .. own]).Query;
        var services = context.RequestServices;
        var file = $"{name}-{services.GetRequiredService<Clock>().Now:yyyy-MM-dd}.{format}";
        if (format == "jsonl")
        {
            var lines = ExportStream.Start(context, file, "application/x-ndjson; charset=utf-8");
            await run(query, format, async item => await lines.WriteAsync(JsonSerializer.Serialize(item, WindfangJson.Api) + "\n"));
            await lines.FlushAsync();
            return;
        }
        var texts = await ExportTexts.CreateAsync(context);
        var fields = columns(texts);
        if (format == "xlsx")
        {
            var book = await WorkbookAsync(context, file, name, fields.Select(f => texts.Get(f.Key)));
            await run(query, format, async item => await book.RowAsync(fields.Select(f => f.Value(item))));
            await book.CompleteAsync();
            return;
        }
        var csv = ExportStream.Start(context, file, "text/csv; charset=utf-8");
        await csv.WriteAsync(Csv.ByteOrderMark + Csv.Line(texts.Separator, fields.Select(f => texts.Get(f.Key))));
        await run(query, format, async item => await csv.WriteAsync(Csv.Line(texts.Separator, fields.Select(f => f.Value(item)))));
        await csv.FlushAsync();
    }

    /// <summary>Beginnt eine Arbeitsmappe in der Antwort; Zeiten stehen darin in der Zeitzone des Servers.</summary>
    public static async Task<XlsxWriter> WorkbookAsync(HttpContext context, string file, string sheet, IEnumerable<string> titles)
    {
        var zone = (await context.RequestServices.GetRequiredService<ISettings>().GetAsync<GeneralSettings>(context.RequestAborted)).Zone();
        ExportStream.SetAttachment(context, file);
        context.Response.ContentType = XlsxWriter.ContentType;
        return await XlsxWriter.StartAsync(context.Response.BodyWriter.AsStream(leaveOpen: true), sheet, [.. titles.Select(t => new XlsxColumn(t))], zone, context.RequestAborted);
    }
}

/// <summary>Texte in der Sprache der Datei.</summary>
internal sealed class ExportTexts(ITexts texts, string language)
{
    /// <summary>Trennzeichen dieser Sprache.</summary>
    public char Separator { get; } = Csv.Separator(language);

    /// <summary>Texte für die Sprache, die Anfrage, Browser oder Server vorgeben.</summary>
    public static async Task<ExportTexts> CreateAsync(HttpContext context) =>
        new(context.RequestServices.GetRequiredService<ITexts>(), await ExportStream.LanguageAsync(context, context.RequestServices.GetRequiredService<ISettings>()));

    /// <summary>Text zu einem Schlüssel.</summary>
    public string Get(string key, IReadOnlyDictionary<string, object?>? args = null) => Core.Operations.TextArgs.Get(texts, language, key, args);

    /// <summary>Text zu einem festen Wert; unübersetzte Werte neuerer Module bleiben als ihr Name lesbar.</summary>
    public string? Of(string prefix, string? value) => value is null ? null : texts.Has(prefix + value) ? texts.Get(language, prefix + value) : value;

    /// <summary>Text eines Fehlers samt technischer Einzelheit.</summary>
    public string? Error(ErrorInfo? error)
    {
        if (error is null) return null;
        var text = texts.Has(error.Key) ? Get(error.Key, error.Args) : error.Key;
        return string.IsNullOrEmpty(error.Code) ? text : $"{text} ({error.Code})";
    }
}
