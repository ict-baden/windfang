// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Windfang.Core;

/// <summary>
/// Schreibt CSV-Zeilen (RFC 4180) für Tabellenprogramme. Werte, die dort als Formel gelten würden, bekommen einen Apostroph vorangestellt, auch mitten im Text: Trennt das Programm an einem
/// anderen Zeichen als die Datei, beginnt dort eine Zelle, und Anführungszeichen schützen dann nicht mehr.
/// </summary>
public static partial class Csv
{
    /// <summary>Kennung am Dateianfang, damit Tabellenprogramme UTF-8 erkennen.</summary>
    public const string ByteOrderMark = "\uFEFF";

    /// <summary>Übliches Trennzeichen: Semikolon, wo das Komma die Nachkommastellen trennt.</summary>
    public static char Separator(string language) => language is "de" or "es" or "fr" ? ';' : ',';

    /// <summary>Eine Zeile samt Umbruch. Zeiten in ISO 8601 (UTC), Zahlen mit Punkt.</summary>
    public static string Line(char separator, params IEnumerable<object?> values)
    {
        var line = new StringBuilder();
        var first = true;
        foreach (var value in values)
        {
            if (!first) line.Append(separator);
            first = false;
            Append(line, separator, value);
        }
        return line.Append("\r\n").ToString();
    }

    private static void Append(StringBuilder line, char separator, object? value)
    {
        var text = value switch
        {
            null => "",
            string s => Harmless(s),
            DateTimeOffset time => Times.Format(time),
            bool flag => flag ? "1" : "0",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => Harmless(value.ToString() ?? ""),
        };
        if (text.Length == 0) return;
        if (text.IndexOfAny([separator, '"', '\r', '\n']) < 0 && text[0] != ' ' && text[^1] != ' ') line.Append(text);
        else line.Append('"').Append(text.Replace("\"", "\"\"")).Append('"');
    }

    private static string Harmless(string text)
    {
        if (text.Length == 0) return text;
        var clean = CellStart().Replace(text, "'");
        return text[0] is '=' or '+' or '-' or '@' or '\t' or '\r' ? "'" + clean : clean;
    }

    /// <summary>Hier begänne eine Formel, wenn das Programm an diesem Zeichen trennt.</summary>
    [GeneratedRegex("(?<=[,;\\t\\r\\n])(?=\"*[=+\\-@])", RegexOptions.CultureInvariant)]
    private static partial Regex CellStart();
}
