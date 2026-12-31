// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Office;

/// <summary>
/// Text einer alten Word-Datei (.doc). Er liegt in Stücken, und nur eine Tabelle sagt, in welcher Reihenfolge und Kodierung sie gelten. Gelesen wird er wie von Word, Feld für Feld; dazu sucht
/// eine zweite Lesart ohne diese Tabelle in den rohen Bytes.
/// </summary>
internal sealed class OldWord
{
    private const char FieldBegin = '\u0013';
    private const char FieldSeparator = '\u0014';
    private const char FieldEnd = '\u0015';
    private const int DeepestField = 1000;

    /// <summary>Ab dieser Nummer gilt der Aufbau von Word 97; ältere Fassungen (6 und 95) haben keine zweite Tabelle.</summary>
    private const int Word97 = 0x00C1;

    /// <summary>Ein Stück Text.</summary>
    private readonly record struct Piece(long Start, long Characters, bool Wide);

    private readonly byte[] _data;
    private readonly Stack<FieldCommand> _fields = new();

    private OldWord(byte[] data) => _data = data;

    /// <summary>DDE in einem Feld.</summary>
    public bool Dde { get; private set; }

    /// <summary>Der Text oder ein Feldbefehl darin lässt sich nicht sicher lesen.</summary>
    public bool Unclear { get; private set; }

    /// <summary>Dokumentvorlage, die Word beim Öffnen lädt; <c>null</c> ohne Angabe.</summary>
    public string? Template { get; private set; }

    /// <summary>Liest das Dokument.</summary>
    /// <param name="data">Strom <c>WordDocument</c>, mindestens 32 Byte.</param>
    /// <param name="table">Liefert einen Strom daneben, <c>0Table</c> oder <c>1Table</c>.</param>
    public static OldWord Read(byte[] data, Func<string, FileContent?> table)
    {
        var word = new OldWord(data);
        var modern = word.Short(2) >= Word97;
        // Kennung und Fassung gehören zusammen; sonst nimmt das eine Programm diesen Aufbau, das andere jenen
        if (modern != (word.Short(0) == 0xA5EC)) word.Unclear = true;
        var pieces = modern ? word.Modern(table) : word.Old();
        if (pieces is null) word.Unclear = true;
        else foreach (var piece in pieces) word.Text(piece);
        while (word._fields.TryPop(out var field)) word.EndField(field);
        word.Dde |= HasRawDde(data);
        return word;
    }

    private int Short(int at) => at + 2 <= _data.Length ? BinaryPrimitives.ReadUInt16LittleEndian(_data.AsSpan(at)) : 0;

    private long Long(int at) => at + 4 <= _data.Length ? BinaryPrimitives.ReadUInt32LittleEndian(_data.AsSpan(at)) : 0;

    /// <summary>Word 6 und 95: ein zusammenhängender Text. Schnell gespeicherte Dateien haben auch dort Stücke; die liest hier niemand.</summary>
    private List<Piece>? Old()
    {
        var (start, end) = (Long(0x18), Long(0x1C));
        if ((Short(10) & 0x0004) != 0 || start > end || end > _data.Length) return null;
        var wide = (Short(10) & 0x1000) != 0;
        return [new Piece(start, wide ? (end - start) / 2 : end - start, wide)];
    }

    /// <summary>Word 97 bis 2003: Im Kopf steht, wo in der Tabelle die Liste der Stücke liegt.</summary>
    private List<Piece>? Modern(Func<string, FileContent?> table)
    {
        const int Template = 410, Pieces = 418;
        if (Short(32) != 14 || Short(62) != 22 || Short(152) < 0x5D || table((Short(10) & 0x0200) != 0 ? "1Table" : "0Table") is not { } content) return null;
        using (content)
        {
            ReadTemplate(Part(content, Template, 1 << 20));
            var list = Part(content, Pieces, 64 << 20);
            var at = 0;
            // Davor können Angaben zur Formatierung stehen
            while (at + 3 <= list.Length && list[at] == 1) at += 3 + BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(at + 1));
            if (at + 5 > list.Length || list[at] != 2) return null;
            var size = BinaryPrimitives.ReadUInt32LittleEndian(list.AsSpan(at + 1));
            if (size < 16 || size > list.Length - at - 5 || (size - 4) % 12 != 0) return null;
            var places = list.AsSpan(at + 5, (int)size);
            var count = (places.Length - 4) / 12;
            var pieces = new List<Piece>(count);
            for (var i = 0; i < count; i++)
            {
                var characters = (long)BinaryPrimitives.ReadInt32LittleEndian(places[(4 * i + 4)..]) - BinaryPrimitives.ReadInt32LittleEndian(places[(4 * i)..]);
                var place = BinaryPrimitives.ReadUInt32LittleEndian(places[(4 * (count + 1) + 8 * i + 2)..]);
                var wide = (place & 0x40000000) == 0;
                long start = place & 0x3FFFFFFF;
                if (!wide) start /= 2;
                if (characters < 0 || start + characters * (wide ? 2 : 1) > _data.Length) return null;
                pieces.Add(new Piece(start, characters, wide));
            }
            return pieces;
        }
    }

    private byte[] Part(FileContent table, int entry, int longest) => Long(entry + 4) is > 0 and var length && length <= longest ? table.Take(Long(entry), (int)length) : [];

    /// <summary>Liste von Texten zum Dokument: je zwei Byte Länge, dann die Zeichen. Der zweite ist die Vorlage.</summary>
    private void ReadTemplate(byte[] list)
    {
        if (list.Length < 8 || BinaryPrimitives.ReadUInt16LittleEndian(list) != 0xFFFF) return;
        var at = 6;
        for (var i = 0; i < 2; i++)
        {
            if (at + 2 > list.Length) return;
            var bytes = 2 * BinaryPrimitives.ReadUInt16LittleEndian(list.AsSpan(at));
            at += 2;
            if (at + bytes > list.Length) return;
            if (i == 1 && bytes > 0) Template = Encoding.Unicode.GetString(list, at, bytes).Trim('\0', ' ');
            at += bytes;
        }
        if (string.IsNullOrEmpty(Template)) Template = null;
    }

    private void Text(Piece piece)
    {
        var bytes = _data.AsSpan((int)piece.Start, (int)(piece.Characters * (piece.Wide ? 2 : 1)));
        for (var i = 0; i < bytes.Length; i += piece.Wide ? 2 : 1)
        {
            var c = piece.Wide ? (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes[i..]) : (char)bytes[i];
            switch (c)
            {
                case FieldBegin:
                    // Steht der Befehl noch aus, ist er das Ergebnis des inneren Feldes; welcher es wird, steht nirgends
                    if (_fields.TryPeek(out var outer) && !outer.IsDone) Unclear = true;
                    if (_fields.Count < DeepestField) _fields.Push(new FieldCommand());
                    else Unclear = true;
                    break;
                case FieldSeparator:
                    // Ab hier folgt das Ergebnis; dafür steht ein schon beendeter Befehl
                    if (!_fields.TryPop(out var named)) break;
                    EndField(named);
                    _fields.Push(FieldCommand.Finished);
                    break;
                case FieldEnd:
                    if (_fields.TryPop(out var field)) EndField(field);
                    break;
                default:
                    if (_fields.TryPeek(out var open)) open.Add(c);
                    break;
            }
        }
    }

    private void EndField(FieldCommand field)
    {
        if (field == FieldCommand.Finished) return;
        Dde |= field.IsDde;
        Unclear |= field.IsEmpty || field.IsOdd;
    }

    /// <summary>Feldanfang, beliebig viel Leerraum, dann DDE; je Zeichen ein oder zwei Byte. Findet auch Text, den die Tabelle nicht nennt.</summary>
    private static bool HasRawDde(ReadOnlySpan<byte> data)
    {
        for (int at; (at = data.IndexOf((byte)FieldBegin)) >= 0;)
        {
            data = data[(at + 1)..];
            if (IsDde(data, 1) || data.Length > 1 && data[0] == 0 && IsDde(data[1..], 2)) return true;
        }
        return false;

        static bool IsDde(ReadOnlySpan<byte> text, int width)
        {
            // Die meisten Fundstellen sind Zufall
            var command = new FieldStart();
            for (var i = 0; i + width <= text.Length; i += width)
            {
                if (command.Next(width == 1 ? (char)text[i] : (char)BinaryPrimitives.ReadUInt16LittleEndian(text[i..])) is { } found) return found;
            }
            return false;
        }
    }

    /// <summary>Beginnt der Befehl mit DDE? Ohne Speicher, denn gefragt wird bei jedem passenden Byte.</summary>
    private ref struct FieldStart
    {
        private int _matched;

        public bool? Next(char c)
        {
            if (_matched == 0 && FieldCommand.IsGap(c)) return null;
            if (char.ToUpperInvariant(c) != "DDE"[_matched]) return false;
            return ++_matched == 3 ? true : null;
        }
    }
}
