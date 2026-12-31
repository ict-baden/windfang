// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Pdf;

/// <summary>Ein Wert in einem PDF.</summary>
internal abstract record PdfValue;

/// <summary>Name wie <c>/JavaScript</c>, Verschleierung mit <c>#xx</c> schon aufgelöst.</summary>
internal sealed record PdfName(string Text) : PdfValue;

/// <summary>Zahl.</summary>
internal sealed record PdfNumber(double Value) : PdfValue;

/// <summary>Zeichenkette, gekürzt auf die ersten Bytes.</summary>
internal sealed record PdfString(byte[] Bytes) : PdfValue;

/// <summary>Verweis auf ein anderes Objekt.</summary>
internal sealed record PdfReference(long Number) : PdfValue;

/// <summary>Schlüsselwort oder Satzzeichen.</summary>
internal sealed record PdfWord(string Text) : PdfValue;

/// <summary>Liste.</summary>
internal sealed record PdfArray(List<PdfValue> Items) : PdfValue;

/// <summary>Wörterbuch.</summary>
internal sealed record PdfDictionary(Dictionary<string, PdfValue> Items) : PdfValue
{
    /// <summary>Programme lesen es verschieden.</summary>
    public bool Unclear { get; init; }

    public PdfValue? this[params ReadOnlySpan<string> keys]
    {
        get
        {
            foreach (var key in keys) if (Items.TryGetValue(key, out var value)) return value;
            return null;
        }
    }
}

/// <summary>
/// Zerlegt ein PDF der Reihe nach, ohne dem Inhaltsverzeichnis der Datei zu trauen. Jeder Name wird gemeldet, egal wo er steht. Kommentare und Zeichenketten gehen
/// an <paramref name="hidden"/>, weil das Verzeichnis auch dorthin zeigen kann.
/// </summary>
internal sealed class PdfReader(FileContent content, CancellationToken ct, Action<string> name, Action<ReadOnlySpan<byte>> hidden)
{
    private const int DeepestValue = 64;
    private const int KeptString = 64 * 1024;
    private const int MostItems = 1_000_000;

    private readonly byte[] _buffer = new byte[64 * 1024];
    private long _bufferStart;
    private int _bufferLength;
    private int _items;

    /// <summary>Stelle des nächsten Bytes.</summary>
    public long Position { get; set; }

    /// <summary>Hier begann der zuletzt gelesene Wert.</summary>
    public long TokenStart { get; private set; }

    /// <summary>Etwas war zu tief, zu groß oder endete mittendrin: Es kann etwas übersehen worden sein.</summary>
    public bool Incomplete { get; private set; }

    /// <summary>Nächster Wert; <c>null</c> am Ende. Verweise erkennt nur <see cref="Object"/>.</summary>
    public PdfValue? Next()
    {
        while (true)
        {
            TokenStart = Position;
            var c = Read();
            switch (c)
            {
                case -1: return null;
                case 0 or 9 or 10 or 12 or 13 or 32: continue;
                case '%': Comment(); continue;
                case '/': return Name();
                case '(': return Text();
                case '<':
                    if (Peek() != '<') return Hex();
                    Position++;
                    return new PdfWord("<<");
                case '>':
                    if (Peek() == '>') Position++;
                    return new PdfWord(">>");
                case '[' or ']' or '{' or '}' or ')': return new PdfWord(((char)c).ToString());
                default: return Word(c);
            }
        }
    }

    /// <summary>Liest einen ganzen Wert mit allem, was darin steckt. <paramref name="first"/> ist sein erstes Zeichen.</summary>
    public PdfValue? Object(PdfValue? first, int depth = 0)
    {
        if (first is not PdfWord { Text: "<<" or "[" } open) return first;
        if (depth == 0) _items = 0;
        if (depth >= DeepestValue)
        {
            Incomplete = true;
            return first;
        }
        var items = new List<PdfValue>();
        var close = open.Text == "[" ? "]" : ">>";
        while (true)
        {
            var next = Next();
            if (next is null)
            {
                Incomplete = true;
                break;
            }
            if (next is PdfWord { Text: "]" or ">>" } end)
            {
                if (end.Text == close) break;
                continue;
            }
            // Ein neues Objekt mitten im alten: Der Rest fehlt, nichts davon verschlucken
            if (next is PdfWord { Text: "endobj" or "stream" or "obj" })
            {
                Incomplete = true;
                break;
            }
            if (next is PdfWord { Text: "R" } && items is [.., PdfNumber number, PdfNumber])
            {
                items.RemoveRange(items.Count - 2, 2);
                items.Add(new PdfReference((long)number.Value));
                continue;
            }
            if (++_items > MostItems)
            {
                // Weiterlesen, aber nichts mehr merken: Namen werden trotzdem gemeldet
                Incomplete = true;
                _ = Object(next, depth + 1);
                continue;
            }
            items.Add(Object(next, depth + 1)!);
        }
        if (close == "]") return new PdfArray(items);
        var entries = new Dictionary<string, PdfValue>(StringComparer.Ordinal);
        // Fehlt ein Wert oder steht ein Schlüssel zweimal da, ordnet jedes Programm anders zu
        var unclear = items.Count % 2 != 0;
        for (var i = 0; i + 1 < items.Count; i += 2)
        {
            if (items[i] is not PdfName key)
            {
                unclear = true;
                i--;
                continue;
            }
            unclear |= !entries.TryAdd(key.Text, items[i + 1]) && entries[key.Text] != items[i + 1];
        }
        return new PdfDictionary(entries) { Unclear = unclear };
    }

    private int Read()
    {
        var c = Peek();
        if (c >= 0) Position++;
        return c;
    }

    private int Peek()
    {
        if (Position < _bufferStart || Position >= _bufferStart + _bufferLength)
        {
            ct.ThrowIfCancellationRequested();
            _bufferStart = Position;
            _bufferLength = content.Read(Position, _buffer);
            if (_bufferLength == 0) return -1;
        }
        return _buffer[Position - _bufferStart];
    }

    private void Comment()
    {
        var text = new MemoryStream();
        for (int c; (c = Peek()) >= 0 && c is not (10 or 13); Position++) Keep(text, c);
        hidden(text.GetBuffer().AsSpan(0, (int)text.Length));
    }

    private PdfName Name()
    {
        var text = new StringBuilder();
        for (int c; (c = Peek()) >= 0 && !IsDelimiter(c);)
        {
            Position++;
            if (c == '#')
            {
                var high = Peek();
                if (high >= 0 && char.IsAsciiHexDigit((char)high))
                {
                    Position++;
                    var low = Peek();
                    if (low >= 0 && char.IsAsciiHexDigit((char)low))
                    {
                        Position++;
                        c = byte.Parse([(char)high, (char)low], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    }
                    else Position--;
                }
            }
            // Länger als 127 Byte darf ein Name nicht sein
            if (text.Length < 256) text.Append((char)c);
        }
        var result = text.ToString();
        name(result);
        return new PdfName(result);
    }

    private PdfString Text()
    {
        var text = new MemoryStream();
        for (var open = 1; ;)
        {
            var c = Read();
            if (c < 0)
            {
                Incomplete = true;
                break;
            }
            if (c == '\\')
            {
                Keep(text, c);
                c = Read();
                if (c >= 0) Keep(text, c);
                continue;
            }
            if (c == '(') open++;
            if (c == ')' && --open == 0) break;
            Keep(text, c);
        }
        var bytes = text.ToArray();
        hidden(bytes);
        return new PdfString(bytes);
    }

    private void Keep(MemoryStream text, int c)
    {
        if (text.Length < KeptString) text.WriteByte((byte)c);
        else Incomplete = true;
    }

    private PdfString Hex()
    {
        var bytes = new MemoryStream();
        var high = -1;
        for (int c; (c = Read()) is not ('>' or -1);)
        {
            if (!char.IsAsciiHexDigit((char)c)) continue;
            var digit = Convert.ToInt32(((char)c).ToString(), 16);
            if (high < 0)
            {
                high = digit;
                continue;
            }
            if (bytes.Length < KeptString) bytes.WriteByte((byte)(high << 4 | digit));
            high = -1;
        }
        if (high >= 0) bytes.WriteByte((byte)(high << 4));
        return new PdfString(bytes.ToArray());
    }

    private PdfValue Word(int first)
    {
        var text = new StringBuilder().Append((char)first);
        for (int c; (c = Peek()) >= 0 && !IsDelimiter(c); Position++)
        {
            if (text.Length >= 64) break;
            text.Append((char)c);
        }
        var word = text.ToString();
        if (word[0] is '+' or '-' or '.' || char.IsAsciiDigit(word[0]))
        {
            if (double.TryParse(word, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)) return new PdfNumber(number);
            // „0obj“ ohne Leerzeichen lesen manche Programme trotzdem
            var digits = 0;
            while (digits < word.Length && char.IsAsciiDigit(word[digits])) digits++;
            if (digits > 0 && word.AsSpan(digits).StartsWith("obj", StringComparison.Ordinal))
            {
                Position -= word.Length - digits;
                return new PdfNumber(double.Parse(word.AsSpan(0, digits), CultureInfo.InvariantCulture));
            }
        }
        // „objstream“ oder „endobj12“: Schlüsselwörter enden notfalls auch ohne Trennzeichen
        foreach (var known in (ReadOnlySpan<string>)["endobj", "endstream", "stream", "obj"])
        {
            if (word.Length <= known.Length || !word.StartsWith(known, StringComparison.Ordinal)) continue;
            Position -= word.Length - known.Length;
            return new PdfWord(known);
        }
        return new PdfWord(word);
    }

    private static bool IsDelimiter(int c) => c is 0 or 9 or 10 or 12 or 13 or 32 or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%';
}
