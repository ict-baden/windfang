// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Pdf;

/// <summary>
/// PDF: sucht aktive Inhalte, auch in gepackten Objektsammlungen, und prüft angehängte Dateien mit. „Nichts gefunden“ heißt es nur, wenn alles lesbar war; sonst
/// steht ein eigener Befund dabei.
/// </summary>
internal sealed class PdfCheck
{
    private static readonly HashSet<string> ActiveNames = new(StringComparer.Ordinal) { "JavaScript", "JS", "Launch", "SubmitForm", "ImportData", "RichMedia", "RichMediaExecute", "Rendition", "Movie", "XFA", "GoToE" };

    private readonly ExaminedFile _file;
    private readonly SortedSet<string> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _names = [];
    private readonly List<(long Number, FileContent Data, PdfDictionary Dictionary)> _attachments = [];
    private readonly List<(FileContent Data, PdfDictionary Dictionary)> _collections = [];
    private bool _incomplete;
    private bool _hidden;
    private bool _encrypted;
    private long _objects;

    private PdfCheck(ExaminedFile file) => _file = file;

    public static void Run(ExaminedFile file) => new PdfCheck(file).Run();

    private void Run()
    {
        var findings = _file.Findings;
        Scan();
        if (!_encrypted) foreach (var (data, dictionary) in _collections) Collection(data, dictionary);
        // Name „JS“ allein meint fast immer dasselbe wie JavaScript
        if (_active.Contains("JavaScript")) _active.Remove("JS");
        if (_active.Count > 0) findings.Add(FindingIds.PdfActive, _file.Examination.Active, _file.Path, ("kinds", string.Join(", ", _active)));
        if (_encrypted) findings.Add(FindingIds.PdfEncrypted, Verdict.Unchecked, _file.Path);
        else if (_attachments.Count > 0) Attachments();
        if (_hidden) findings.Add(FindingIds.PdfHiddenObject, Verdict.Unchecked, _file.Path);
        var trailing = Trailing();
        if (trailing > 0) findings.Add(FindingIds.TypeTrailing, Verdict.Notice, _file.Path, ("bytes", trailing));
        if (!_encrypted && (_incomplete || _objects == 0 || trailing < 0)) findings.Add(FindingIds.PdfIncomplete, Verdict.Unchecked, _file.Path);
    }

    private void Scan()
    {
        var content = _file.Content;
        var reader = new PdfReader(content, _file.Examination.Cancelled, Name, Hidden);
        PdfValue? before = null, last = null;
        PdfDictionary? dictionary = null;
        long number = 0;
        while (reader.Next() is { } token)
        {
            switch (token)
            {
                case PdfWord { Text: "obj" }:
                    number = before is PdfNumber n ? (long)n.Value : 0;
                    dictionary = null;
                    _objects++;
                    break;
                case PdfWord { Text: "<<" or "[" }:
                    var value = reader.Object(token);
                    Learn(value, 0);
                    dictionary = value as PdfDictionary;
                    token = value!;
                    break;
                case PdfWord { Text: "stream" } when dictionary is not null:
                    var start = SkipLineEnd(content, reader.Position);
                    var end = StreamEnd(content, start, dictionary);
                    if (end < 0)
                    {
                        _incomplete = true;
                        end = content.Length;
                    }
                    Stream(number, content.Slice(start, end - start), dictionary);
                    reader.Position = end;
                    dictionary = null;
                    break;
            }
            (before, last) = (last, token);
        }
        _incomplete |= reader.Incomplete;
    }

    private void Stream(long number, FileContent data, PdfDictionary dictionary)
    {
        var type = (dictionary["Type"] as PdfName)?.Text;
        // Stehen die eigentlichen Daten in einer fremden Datei, ist hier nichts zu prüfen
        if (dictionary["FFilter", "FDecodeParms"] is not null || dictionary["F"] is PdfString or PdfDictionary) _incomplete = true;
        switch (type)
        {
            case "ObjStm":
                _file.Examination.CountEntries(1);
                _collections.Add((data, dictionary));
                break;
            case "EmbeddedFile":
                _file.Examination.CountEntries(1);
                _attachments.Add((number, data, dictionary));
                break;
            default:
                SearchHidden(data);
                break;
        }
    }

    private void Collection(FileContent data, PdfDictionary dictionary)
    {
        using var plain = Decode(data, dictionary);
        if (plain is null)
        {
            _incomplete = true;
            return;
        }
        var reader = new PdfReader(plain, _file.Examination.Cancelled, Name, Hidden);
        while (reader.Next() is { } token)
        {
            if (token is not PdfWord { Text: "<<" or "[" }) continue;
            _objects++;
            Learn(reader.Object(token), 0);
        }
        _incomplete |= reader.Incomplete;
    }

    private void Attachments()
    {
        var around = _file.Enter();
        var index = 0;
        foreach (var (number, data, dictionary) in _attachments)
        {
            index++;
            var name = _names.GetValueOrDefault(number, "attachment-" + index);
            var path = around.Of(name);
            _file.Findings.Add(FindingIds.PdfEmbedded, Verdict.Notice, path);
            Names.NameRules.Check(name, path, _file.Findings);
            using var plain = Decode(data, dictionary);
            if (plain is null) _incomplete = true;
            else
            {
                _file.Examination.CheckEntrySize(plain.Length, path);
                _file.Examination.Examine(name, plain, path, around);
            }
        }
    }

    /// <summary>Merkt sich Verschlüsselung und die Namen angehängter Dateien.</summary>
    private void Learn(PdfValue? value, int depth)
    {
        if (depth > 64) return;
        switch (value)
        {
            case PdfArray array:
                foreach (var item in array.Items) Learn(item, depth + 1);
                break;
            case PdfDictionary dictionary:
                // Steht nur im Schluss der Datei oder in einer Querverweistabelle, nie in gewöhnlichen Objekten
                if (dictionary["Encrypt"] is PdfReference or PdfDictionary) _encrypted = true;
                if (dictionary["EF"] is PdfDictionary files && dictionary["UF", "F"] is PdfString text)
                    foreach (var target in files.Items.Values.OfType<PdfReference>()) _names[target.Number] = Text(text.Bytes);
                foreach (var item in dictionary.Items.Values) Learn(item, depth + 1);
                break;
        }
    }

    private void Name(string name)
    {
        if (ActiveNames.Contains(name)) _active.Add(name);
    }

    private void Hidden(ReadOnlySpan<byte> text) => _hidden |= HasObject(text);

    private void SearchHidden(FileContent data)
    {
        if (_hidden) return;
        const int Overlap = 32;
        var buffer = new byte[64 * 1024];
        var kept = 0;
        for (long at = 0; at < data.Length;)
        {
            var read = data.ReadUpTo(at, buffer.AsSpan(kept));
            at += read;
            var part = buffer.AsSpan(0, kept + read);
            if (HasObject(part))
            {
                _hidden = true;
                return;
            }
            kept = Math.Min(Overlap, part.Length);
            part[^kept..].CopyTo(buffer);
        }
    }

    /// <summary>„12 0 obj“: So beginnt ein Objekt. In Bilddaten oder Kommentaren hat es nichts verloren.</summary>
    private static bool HasObject(ReadOnlySpan<byte> data)
    {
        var rest = data;
        var skipped = 0;
        for (int at; (at = rest.IndexOf("obj"u8)) >= 0;)
        {
            var i = skipped + at - 1;
            if (Digits(data, ref i, true) && Digits(data, ref i, false)) return true;
            skipped += at + 3;
            rest = rest[(at + 3)..];
        }
        return false;

        static bool Digits(ReadOnlySpan<byte> data, ref int i, bool spaceOptional)
        {
            var spaces = 0;
            while (i >= 0 && data[i] is 0 or 9 or 10 or 12 or 13 or 32)
            {
                i--;
                spaces++;
            }
            if (spaces == 0 && !spaceOptional) return false;
            var digits = 0;
            while (i >= 0 && char.IsAsciiDigit((char)data[i]))
            {
                i--;
                digits++;
            }
            return digits > 0;
        }
    }

    private static long SkipLineEnd(FileContent content, long at)
    {
        var next = content.Take(at, 2);
        return at + (next is [13, 10] ? 2 : next is [10 or 13, ..] ? 1 : 0);
    }

    /// <summary>Ende der Daten: dort, wo die angekündigte Länge auf <c>endstream</c> trifft, sonst beim nächsten <c>endstream</c>.</summary>
    private long StreamEnd(FileContent content, long start, PdfDictionary dictionary)
    {
        if (dictionary["Length"] is PdfNumber { Value: >= 0 } length && length.Value <= content.Length - start)
        {
            var end = start + (long)length.Value;
            if (content.Take(end, 16).AsSpan().TrimStart(" \t\r\n\0"u8).StartsWith("endstream"u8)) return end;
        }
        var buffer = new byte[64 * 1024];
        for (var at = start; ;)
        {
            _file.Examination.Cancelled.ThrowIfCancellationRequested();
            var read = content.ReadUpTo(at, buffer);
            var found = buffer.AsSpan(0, read).IndexOf("endstream"u8);
            if (found >= 0) return at + found;
            if (read < buffer.Length) return -1;
            at += read - 8;
        }
    }

    /// <summary>Entpackt Daten; <c>null</c>, wenn ein Verfahren unbekannt ist oder etwas nicht stimmt.</summary>
    private FileContent? Decode(FileContent data, PdfDictionary dictionary)
    {
        List<string> filters = dictionary["Filter"] switch
        {
            null => [],
            PdfName one => [one.Text],
            PdfArray many when many.Items.All(i => i is PdfName) => [.. many.Items.Cast<PdfName>().Select(n => n.Text)],
            _ => ["?"],
        };
        if (filters.Count > 8 || HasPredictor(dictionary["DecodeParms"])) return null;
        var current = data;
        var owned = false;
        try
        {
            foreach (var filter in filters)
            {
                using var stream = current.OpenStream();
                using Stream? decoder = filter switch
                {
                    "FlateDecode" or "Fl" => new ZLibStream(stream, CompressionMode.Decompress),
                    "ASCIIHexDecode" or "AHx" => new MemoryStream(FromHex(stream)),
                    "ASCII85Decode" or "A85" => new MemoryStream(FromAscii85(stream)),
                    _ => null,
                };
                if (decoder is null) return Give(null);
                var next = _file.Examination.Hold(decoder, long.MaxValue, out _, out _);
                if (owned) current.Dispose();
                (current, owned) = (next, true);
            }
            return current;
        }
        catch (Exception ex) when (Examination.IsBrokenData(ex))
        {
            return Give(null);
        }

        FileContent? Give(FileContent? result)
        {
            if (owned) current.Dispose();
            return result;
        }
    }

    private static bool HasPredictor(PdfValue? parameters) => parameters switch
    {
        PdfDictionary dictionary => dictionary["Predictor"] is PdfNumber { Value: > 1 } or PdfReference,
        PdfArray array => array.Items.Any(HasPredictor),
        PdfReference => true,
        _ => false,
    };

    private byte[] FromHex(Stream stream)
    {
        var result = new MemoryStream();
        var high = -1;
        foreach (var b in Small(stream))
        {
            if (b == '>') break;
            if (char.IsWhiteSpace((char)b) || b == 0) continue;
            if (!char.IsAsciiHexDigit((char)b)) throw new InvalidDataException();
            var digit = b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;
            if (high < 0)
            {
                high = digit;
                continue;
            }
            result.WriteByte((byte)(high << 4 | digit));
            high = -1;
        }
        if (high >= 0) result.WriteByte((byte)(high << 4));
        return result.ToArray();
    }

    private byte[] FromAscii85(Stream stream)
    {
        var result = new MemoryStream();
        ulong word = 0;
        var count = 0;
        foreach (var b in Small(stream))
        {
            if (b == '~') break;
            if (char.IsWhiteSpace((char)b) || b == 0) continue;
            if (b == 'z' && count == 0)
            {
                result.Write([0, 0, 0, 0]);
                continue;
            }
            if (b is < (byte)'!' or > (byte)'u') throw new InvalidDataException();
            word = word * 85 + b - '!';
            if (++count < 5) continue;
            if (word > uint.MaxValue) throw new InvalidDataException();
            result.Write([(byte)(word >> 24), (byte)(word >> 16), (byte)(word >> 8), (byte)word]);
            (word, count) = (0, 0);
        }
        if (count == 1) throw new InvalidDataException();
        if (count > 1)
        {
            for (var i = count; i < 5; i++) word = word * 85 + 84;
            for (var i = 0; i < count - 1; i++) result.WriteByte((byte)(word >> (24 - 8 * i)));
        }
        return result.ToArray();
    }

    /// <summary>Textkodierte Daten sind selten und klein; Größeres gilt als nicht lesbar.</summary>
    private static byte[] Small(Stream stream)
    {
        const int Largest = 64 << 20;
        if (stream.Length > Largest) throw new InvalidDataException();
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Bytes hinter dem letzten <c>%%EOF</c> ohne Leerzeichen am Ende; -1, wenn es fehlt.</summary>
    private long Trailing()
    {
        var bytes = (int)Math.Min(_file.Content.Length, 64 * 1024);
        var tail = _file.Content.Take(_file.Content.Length - bytes, bytes).AsSpan();
        var end = tail.LastIndexOf("%%EOF"u8);
        return end < 0 ? -1 : tail[(end + 5)..].Trim(" \t\r\n\0"u8).Length;
    }

    private static string Text(byte[] bytes)
    {
        // Umgeschriebene Klammern und Rückstriche; alles andere bleibt, wie es ist
        var plain = new MemoryStream();
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == '\\' && i + 1 < bytes.Length && bytes[i + 1] is (byte)'(' or (byte)')' or (byte)'\\') i++;
            plain.WriteByte(bytes[i]);
        }
        var span = plain.ToArray().AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(span[2..]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode.GetString(span[2..]);
        return span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? Encoding.UTF8.GetString(span[3..]) : Encoding.Latin1.GetString(span);
    }
}
