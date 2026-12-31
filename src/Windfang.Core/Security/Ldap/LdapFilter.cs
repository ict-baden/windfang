// SPDX-License-Identifier: MIT
using System.Formats.Asn1;
using System.Text;

namespace Windfang.Core.Security.Ldap;

/// <summary>Suchfilter in Textform (RFC 4515) und ihre Übertragung (RFC 4511).</summary>
internal static class LdapFilter
{
    private const int MaxDepth = 20;

    /// <summary>Macht aus einem Wert Text, der im Filter nur Wert sein kann: Klammern, Stern und Rückstrich wirken nicht mehr.</summary>
    public static string Escape(string value) => Escape(Encoding.UTF8.GetBytes(value));

    /// <summary>Binärer Wert, z. B. eine <c>objectGUID</c>.</summary>
    public static string Escape(ReadOnlySpan<byte> value)
    {
        var text = new StringBuilder(value.Length + 8);
        foreach (var b in value)
        {
            if (b is (>= (byte)'0' and <= (byte)'9') or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (byte)'-' or (byte)'_' or (byte)'.' or (byte)'@' or (byte)' ' or (byte)',' or (byte)'=') text.Append((char)b);
            else text.Append('\\').Append(b.ToString("x2"));
        }
        return text.ToString();
    }

    /// <summary>Prüft einen Filter; <c>false</c>, wenn er sich nicht übertragen lässt.</summary>
    public static bool IsValid(string filter)
    {
        try
        {
            Write(new AsnWriter(AsnEncodingRules.BER), filter);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Schreibt den Filter in eine Suchanfrage.</summary>
    public static void Write(AsnWriter writer, string filter)
    {
        var text = filter.Trim();
        var at = 0;
        Component(writer, text, ref at, 0);
        if (at != text.Length) throw new FormatException("Filter hat Text nach der letzten Klammer.");
    }

    private static void Component(AsnWriter writer, string text, ref int at, int depth)
    {
        if (depth > MaxDepth) throw new FormatException("Filter ist zu tief verschachtelt.");
        Expect(text, ref at, '(');
        switch (at < text.Length ? text[at] : '\0')
        {
            case '&' or '|':
                var tag = Context(text[at++] == '&' ? 0 : 1, true);
                using (writer.PushSetOf(tag))
                {
                    while (IsNext(text, ref at, '(')) Component(writer, text, ref at, depth + 1);
                }
                break;
            case '!':
                at++;
                using (writer.PushSequence(Context(2, true))) Component(writer, text, ref at, depth + 1);
                break;
            default:
                var end = text.IndexOf(')', at);
                if (end < 0) throw new FormatException("Im Filter fehlt eine schließende Klammer.");
                Item(writer, text[at..end]);
                at = end;
                break;
        }
        Expect(text, ref at, ')');
    }

    private static void Item(AsnWriter writer, string item)
    {
        var equals = item.IndexOf('=');
        if (equals <= 0) throw new FormatException("Im Filter fehlt ein Gleichheitszeichen.");
        var left = item[..equals];
        var right = item[(equals + 1)..];
        var tag = 3;
        switch (left[^1])
        {
            case '>': (tag, left) = (5, left[..^1]); break;
            case '<': (tag, left) = (6, left[..^1]); break;
            case '~': (tag, left) = (8, left[..^1]); break;
            case ':': Extensible(writer, left[..^1], right); return;
        }
        CheckAttribute(left);
        if (tag == 3 && right == "*")
        {
            writer.WriteOctetString(Encoding.ASCII.GetBytes(left), Context(7, false));
            return;
        }
        if (tag == 3 && right.Contains('*'))
        {
            Substrings(writer, left, right.Split('*'));
            return;
        }
        using (writer.PushSequence(Context(tag, true)))
        {
            writer.WriteOctetString(Encoding.ASCII.GetBytes(left));
            writer.WriteOctetString(Unescape(right));
        }
    }

    private static void Substrings(AsnWriter writer, string attribute, string[] parts)
    {
        using (writer.PushSequence(Context(4, true)))
        {
            writer.WriteOctetString(Encoding.ASCII.GetBytes(attribute));
            using (writer.PushSequence())
            {
                for (var i = 0; i < parts.Length; i++)
                {
                    if (parts[i].Length > 0) writer.WriteOctetString(Unescape(parts[i]), Context(i == 0 ? 0 : i == parts.Length - 1 ? 2 : 1, false));
                }
            }
        }
    }

    /// <summary><c>attribut:regel:=wert</c>, in Active Directory für Bits und verschachtelte Gruppen.</summary>
    private static void Extensible(AsnWriter writer, string left, string value)
    {
        var parts = left.Split(':');
        var dn = parts.Skip(1).Any(p => p.Equals("dn", StringComparison.OrdinalIgnoreCase));
        var rule = parts.Skip(1).FirstOrDefault(p => !p.Equals("dn", StringComparison.OrdinalIgnoreCase));
        if (parts[0].Length == 0 && rule is null) throw new FormatException("Im Filter fehlt das Attribut.");
        using (writer.PushSequence(Context(9, true)))
        {
            if (rule is not null)
            {
                CheckAttribute(rule);
                writer.WriteOctetString(Encoding.ASCII.GetBytes(rule), Context(1, false));
            }
            if (parts[0].Length > 0)
            {
                CheckAttribute(parts[0]);
                writer.WriteOctetString(Encoding.ASCII.GetBytes(parts[0]), Context(2, false));
            }
            writer.WriteOctetString(Unescape(value), Context(3, false));
            if (dn) writer.WriteBoolean(true, Context(4, false));
        }
    }

    private static byte[] Unescape(string value)
    {
        var bytes = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\')
            {
                if (i + 2 >= value.Length || !byte.TryParse(value.AsSpan(i + 1, 2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var b)) throw new FormatException("Im Filter folgt auf \\ keine Hexzahl.");
                bytes.Add(b);
                i += 2;
                continue;
            }
            if (value[i] is '(' or '\0') throw new FormatException("Im Filter steht ein Zeichen, das maskiert werden muss.");
            var length = char.IsHighSurrogate(value[i]) && i + 1 < value.Length ? 2 : 1;
            bytes.AddRange(Encoding.UTF8.GetBytes(value.Substring(i, length)));
            i += length - 1;
        }
        return [.. bytes];
    }

    private static void CheckAttribute(string name)
    {
        if (name.Length is 0 or > 200 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or ';' or '_')) throw new FormatException($"„{name}“ ist kein Name eines Attributs.");
    }

    private static void Expect(string text, ref int at, char c)
    {
        if (!IsNext(text, ref at, c)) throw new FormatException($"Im Filter fehlt „{c}“.");
        at++;
        if (c == '(') SkipSpace(text, ref at);
    }

    private static bool IsNext(string text, ref int at, char c)
    {
        SkipSpace(text, ref at);
        return at < text.Length && text[at] == c;
    }

    private static void SkipSpace(string text, ref int at)
    {
        while (at < text.Length && char.IsWhiteSpace(text[at])) at++;
    }

    private static Asn1Tag Context(int number, bool constructed) => new(TagClass.ContextSpecific, number, constructed);
}
