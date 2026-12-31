// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace IctBaden.Inspection.Text;

/// <summary>Was in HTML, XHTML und SVG etwas ausführt oder nachlädt.</summary>
internal static class MarkupRules
{
    /// <summary>So viele Zeichen genügen, um das Schema einer Adresse zu erkennen.</summary>
    public const int SchemeLength = 32;

    private static readonly HashSet<string> ActiveElements = new(StringComparer.OrdinalIgnoreCase) { "script", "iframe", "frame", "object", "embed", "applet", "base", "portal", "fencedframe" };

    private static readonly string[] ActiveSchemes = ["javascript:", "vbscript:", "livescript:", "data:text/html", "data:application/xhtml", "data:text/xml", "data:application/xml"];

    /// <summary>Element, das Programmcode oder fremde Inhalte trägt.</summary>
    public static bool IsActiveElement(string localName) => ActiveElements.Contains(localName);

    /// <summary>Ereignisse wie <c>onload</c>, dazu <c>srcdoc</c>.</summary>
    public static bool IsActiveAttribute(ReadOnlySpan<char> name) => name.Length > 2 && name.StartsWith("on", StringComparison.OrdinalIgnoreCase) && char.IsAsciiLetter(name[2]) || name.Equals("srcdoc", StringComparison.OrdinalIgnoreCase);

    /// <summary>Adresse, hinter der Programmcode steht. Der Wert ist schon dekodiert; Leerraum und Steuerzeichen darin übergeht der Browser.</summary>
    public static bool IsActiveValue(string value)
    {
        var plain = new StringBuilder(SchemeLength);
        foreach (var c in value)
        {
            if (c <= ' ' || char.IsControl(c)) continue;
            plain.Append(c);
            if (plain.Length == SchemeLength) break;
        }
        var start = plain.ToString();
        return ActiveSchemes.Any(s => start.StartsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Eine Animation setzt Adressen erst später ein; dort stehen mehrere hintereinander.</summary>
    public static bool IsActiveAnimation(string name, string value) => name is "values" or "to" or "from" or "by" && value.Split(';').Any(IsActiveValue);

    /// <summary>Löst Umschreibungen wie <c>&amp;#115;</c> auf, auch ohne Strichpunkt am Ende, wie es Browser tun. Von den benannten zählen nur die, mit denen sich ein Schema schreiben lässt.</summary>
    public static string Decode(string text)
    {
        if (!text.Contains('&')) return text;
        var result = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '&' || i + 1 >= text.Length)
            {
                result.Append(text[i]);
                continue;
            }
            if (text[i + 1] == '#')
            {
                var hex = i + 2 < text.Length && text[i + 2] is 'x' or 'X';
                var at = i + (hex ? 3 : 2);
                var digits = at;
                long value = 0;
                for (; at < text.Length && (hex ? char.IsAsciiHexDigit(text[at]) : char.IsAsciiDigit(text[at])); at++)
                {
                    value = Math.Min(0x110000, value * (hex ? 16 : 10) + int.Parse(text.AsSpan(at, 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                }
                if (at > digits)
                {
                    if (value is > 0 and < 0x110000 and not (>= 0xD800 and < 0xE000)) result.Append(new Rune((int)value).ToString());
                    i = at < text.Length && text[at] == ';' ? at : at - 1;
                    continue;
                }
            }
            var named = Named.FirstOrDefault(n => text.AsSpan(i).StartsWith(n.Text, StringComparison.Ordinal));
            if (named.Text is null)
            {
                result.Append('&');
                continue;
            }
            result.Append(named.Value);
            i += named.Text.Length - 1;
        }
        return result.ToString();
    }

    private static readonly (string Text, string Value)[] Named = [("&colon;", ":"), ("&Tab;", "\t"), ("&NewLine;", "\n"), ("&sol;", "/"), ("&plus;", "+"), ("&amp;", "&")];
}
