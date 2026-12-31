// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;

namespace Windfang.Core.Operations;

/// <summary>
/// Werte für Texte, wie sie aus JSON-Spalten kommen. Zusammengesetzte werden vor dem Einsetzen selbst zu Text: <c>{ "key", "args" }</c> ist ein
/// anderer Text, eine Liste eine Aufzählung, <c>{ "time" }</c> ein Zeitpunkt, <c>{ "lines": […] }</c> mehrere Zeilen, von denen leere entfallen.
/// </summary>
internal static class TextArgs
{
    /// <summary>Text zu einem Schlüssel in einer Sprache.</summary>
    public static string Get(ITexts texts, string language, string key, IReadOnlyDictionary<string, object?>? args, TimeZoneInfo? zone = null) =>
        texts.Get(language, key, args?.ToDictionary(a => a.Key, a => Plain(texts, language, a.Value, zone, 0)));

    /// <summary>Ein einzelner Wert als Text; <c>null</c> und leer ergeben „–“.</summary>
    public static string Text(ITexts texts, string language, object? value, TimeZoneInfo? zone = null) =>
        Convert.ToString(Plain(texts, language, value, zone, 0), CultureInfo.GetCultureInfo(language)) is { Length: > 0 } text ? text : "–";

    private static object? Plain(ITexts texts, string language, object? value, TimeZoneInfo? zone, int depth)
    {
        if (value is not (null or string or JsonElement or bool) && !value.GetType().IsPrimitive && value is not decimal) value = JsonSerializer.SerializeToElement(value, WindfangJson.Column);
        if (value is not JsonElement json) return value;
        switch (json.ValueKind)
        {
            case JsonValueKind.String: return json.GetString();
            case JsonValueKind.Number: return json.TryGetInt64(out var whole) ? whole : json.GetDecimal();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return null;
            case JsonValueKind.Array when depth < 5: return string.Join(", ", json.EnumerateArray().Select(v => Convert.ToString(Plain(texts, language, v, zone, depth + 1), CultureInfo.InvariantCulture)).Where(v => !string.IsNullOrEmpty(v)));
            case JsonValueKind.Object when depth < 5:
                if (json.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
                {
                    var args = json.TryGetProperty("args", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner.EnumerateObject().ToDictionary(a => a.Name, a => Plain(texts, language, a.Value, zone, depth + 1)) : null;
                    return texts.Get(language, key.GetString()!, args);
                }
                if (json.TryGetProperty("time", out var time) && Times.TryParse(time.GetString(), out var at))
                {
                    return TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Utc).ToString("g", CultureInfo.GetCultureInfo(language));
                }
                if (json.TryGetProperty("lines", out var lines) && lines.ValueKind == JsonValueKind.Array)
                {
                    return string.Join('\n', lines.EnumerateArray().Select(l => Convert.ToString(Plain(texts, language, l, zone, depth + 1), CultureInfo.InvariantCulture)).Where(l => !string.IsNullOrEmpty(l)));
                }
                break;
        }
        return json.GetRawText();
    }
}
