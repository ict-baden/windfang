// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace Windfang.Hosting;

/// <summary>
/// Setzt Werte in Texte der Sprachdateien ein. Gleiche Schreibweise wie in der Oberfläche (<c>ui/i18n.js</c>): <c>{name}</c>,
/// <c>{n, number}</c>, <c>{n, plural, =0 {…} one {# …} other {…}}</c>, <c>{x, select, a {…} other {…}}</c>, <c>''</c> und <c>'{'</c>.
/// </summary>
internal static class MessageFormat
{
    /// <summary>Formatiert; ein fehlerhafter Text kommt unverändert zurück.</summary>
    public static string Format(string text, string language, IReadOnlyDictionary<string, object?>? args)
    {
        if (text.AsSpan().IndexOfAny("{}'") < 0) return text;
        var output = new StringBuilder(text.Length + 32);
        try
        {
            var reader = new Reader(text, language, args ?? new Dictionary<string, object?>());
            reader.Text(output, null, 0);
            return reader.AtEnd ? output.ToString() : text;
        }
        catch (FormatException)
        {
            return text;
        }
    }

    /// <summary>Mehrzahlform nach den Regeln der fünf Sprachen für ganze Zahlen.</summary>
    private static string Plural(string language, decimal number) => language switch
    {
        "zh-Hans" => "other",
        "fr" => Math.Abs(number) < 2 ? "one" : "other",
        _ => Math.Abs(number) == 1 ? "one" : "other",
    };

    private ref struct Reader(string source, string language, IReadOnlyDictionary<string, object?> args)
    {
        private readonly CultureInfo _culture = CultureInfo.GetCultureInfo(language);
        private int _at;

        public readonly bool AtEnd => _at >= source.Length;

        public void Text(StringBuilder? output, decimal? count, int depth)
        {
            if (depth > 10) throw new FormatException("zu tief verschachtelt");
            while (_at < source.Length)
            {
                var c = source[_at];
                switch (c)
                {
                    case '\'':
                        Quote(output, count is not null);
                        break;
                    case '{':
                        _at++;
                        Argument(output, count, depth);
                        break;
                    case '}':
                        return;
                    case '#' when count is not null:
                        output?.Append(Number(count.Value));
                        _at++;
                        break;
                    default:
                        output?.Append(c);
                        _at++;
                        break;
                }
            }
        }

        private void Quote(StringBuilder? output, bool inPlural)
        {
            var next = _at + 1 < source.Length ? source[_at + 1] : '\0';
            if (next == '\'')
            {
                output?.Append('\'');
                _at += 2;
                return;
            }
            if (next is not ('{' or '}' or '|') && !(inPlural && next == '#'))
            {
                output?.Append('\'');
                _at++;
                return;
            }
            _at++;
            while (_at < source.Length)
            {
                if (source[_at] == '\'')
                {
                    _at++;
                    if (_at >= source.Length || source[_at] != '\'') return;
                }
                output?.Append(source[_at++]);
            }
        }

        private void Argument(StringBuilder? output, decimal? count, int depth)
        {
            var name = Word();
            if (name.Length == 0) throw new FormatException("Platzhalter ohne Namen");
            var value = args.GetValueOrDefault(name);
            if (Take('}'))
            {
                output?.Append(Plain(value));
                return;
            }
            Expect(',');
            var kind = Word();
            switch (kind)
            {
                case "number" or "date" or "time":
                    if (Take(',')) _ = Word();
                    Expect('}');
                    output?.Append(Plain(value));
                    return;
                case "plural" or "select":
                    Expect(',');
                    Choice(output, value, kind == "plural", count, depth);
                    return;
                default:
                    throw new FormatException($"unbekannte Art {kind}");
            }
        }

        private void Choice(StringBuilder? output, object? value, bool plural, decimal? outer, int depth)
        {
            decimal? number = plural ? Decimal(value) ?? 0 : outer;
            var wanted = plural ? Plural(language, number!.Value) : Plain(value);
            var exact = plural ? "=" + number!.Value.ToString(CultureInfo.InvariantCulture) : null;
            StringBuilder? best = null;
            var rank = 0;
            while (!Take('}'))
            {
                var name = Word();
                if (name.Length == 0) throw new FormatException("Auswahl ohne Namen");
                Expect('{');
                var match = name == exact ? 3 : name == wanted ? 2 : name == "other" ? 1 : 0;
                var part = match > rank ? new StringBuilder() : null;
                Text(part, number, depth + 1);
                Expect('}');
                if (part is null) continue;
                best = part;
                rank = match;
            }
            output?.Append(best ?? throw new FormatException("„other“ fehlt"));
        }

        private readonly string Plain(object? value) => value switch
        {
            null => "",
            string text => text,
            DateTimeOffset time => time.ToString("G", _culture),
            System.Collections.IEnumerable list => string.Join(", ", list.Cast<object?>()),
            _ when Decimal(value) is { } number => Number(number),
            _ => value.ToString() ?? "",
        };

        private readonly string Number(decimal value) => value.ToString("#,0.######", _culture);

        private static decimal? Decimal(object? value) => value switch
        {
            int or long or short or byte or decimal or double or float or uint => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
            _ => null,
        };

        private string Word()
        {
            Skip();
            var start = _at;
            while (_at < source.Length && !char.IsWhiteSpace(source[_at]) && source[_at] is not (',' or '{' or '}')) _at++;
            return source[start.._at];
        }

        private bool Take(char c)
        {
            Skip();
            if (_at >= source.Length || source[_at] != c) return false;
            _at++;
            return true;
        }

        private void Expect(char c)
        {
            if (!Take(c)) throw new FormatException($"{c} erwartet");
        }

        private void Skip()
        {
            while (_at < source.Length && char.IsWhiteSpace(source[_at])) _at++;
        }
    }
}
