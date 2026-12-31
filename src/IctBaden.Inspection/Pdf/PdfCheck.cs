// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Pdf;

/// <summary>
/// PDF: sucht aktive Inhalte, auch in gepackten Objektsammlungen, und prüft angehängte Dateien mit. Gelesen wird die ganze Datei der Reihe nach; danach muss jeder Eintrag im Inhaltsverzeichnis der
/// Datei auf etwas zeigen, das dabei gesehen wurde. „Nichts gefunden“ heißt es nur, wenn beides aufgeht; sonst steht ein eigener Befund dabei.
/// </summary>
internal sealed class PdfCheck
{
    private const int MostNames = 16;
    private const int MostWrong = 1000;

    private static readonly HashSet<string> ActiveNames = new(StringComparer.Ordinal) { "JavaScript", "JS", "Launch", "SubmitForm", "ImportData", "RichMedia", "RichMediaExecute", "Rendition", "Movie", "XFA", "GoToE" };

    /// <summary>Unter diesen Schlüsseln nennt ein Eintrag seine angehängte Datei; einer genügt.</summary>
    private static readonly HashSet<string> FileKeys = new(StringComparer.Ordinal) { "F", "UF", "DOS", "Mac", "Unix" };

    private readonly ExaminedFile _file;
    private readonly FileContent _content;
    private readonly Action<string> _name;
    private readonly SortedSet<string> _active = new(StringComparer.Ordinal);

    // Was beim Lesen der Reihe nach gefunden wurde
    private readonly Dictionary<long, long> _objects = [];
    private readonly Dictionary<long, long> _numbers = [];
    private readonly List<StreamPlace> _streams = [];
    private readonly HashSet<long> _tables = [];
    private readonly List<StreamPlace> _packedTables = [];

    // Was die Datei über sich selbst sagt
    private readonly List<(long Number, long Offset)> _entries = [];
    private readonly HashSet<long> _starts = [];
    private readonly HashSet<long> _collections = [];
    private long _lastStart = -1;

    // Angehängte Dateien: Nummer des Datenstroms und die Namen dazu
    private readonly SortedDictionary<long, HashSet<string>> _attachments = [];
    private readonly Dictionary<long, List<PdfDictionary>> _fileLists = [];
    private readonly List<(long Number, IReadOnlyList<string> Names)> _pendingLists = [];

    private bool _incomplete;
    private bool _hidden;
    private bool _encrypted;
    private bool _found;

    private PdfCheck(ExaminedFile file)
    {
        _file = file;
        _content = file.Content;
        _name = name =>
        {
            if (ActiveNames.Contains(name)) _active.Add(name);
        };
    }

    /// <summary>Ein Datenstrom der Datei. Gemerkt wird nur, wo er steht.</summary>
    /// <param name="Number">Nummer seines Objekts.</param>
    /// <param name="Object">Anfang seines Objekts.</param>
    /// <param name="Dictionary">Anfang seiner Beschreibung.</param>
    /// <param name="Start">Anfang der Daten.</param>
    /// <param name="End">Ende der Daten.</param>
    /// <param name="Exact">Die angekündigte Länge führt genau dorthin.</param>
    private readonly record struct StreamPlace(long Number, long Object, long Dictionary, long Start, long End, bool Exact);

    public static void Run(ExaminedFile file) => new PdfCheck(file).Run();

    private void Run()
    {
        var findings = _file.Findings;
        Scan();
        if (!_encrypted)
        {
            CrossReferences();
            Collections();
            FileLists();
            CheckEntries();
        }
        // Name „JS“ allein meint fast immer dasselbe wie JavaScript
        if (_active.Contains("JavaScript")) _active.Remove("JS");
        if (_active.Count > 0) findings.Add(FindingIds.PdfActive, _file.Examination.Active, _file.Path, ("kinds", string.Join(", ", _active)));
        if (_encrypted) findings.Add(FindingIds.PdfEncrypted, Verdict.Unchecked, _file.Path);
        else if (_attachments.Count > 0) Attachments();
        if (_hidden) findings.Add(FindingIds.PdfHiddenObject, Verdict.Unchecked, _file.Path);
        var trailing = Trailing();
        if (trailing > 0) findings.Add(FindingIds.TypeTrailing, Verdict.Notice, _file.Path, ("bytes", trailing));
        if (!_encrypted && (_incomplete || !_found || trailing < 0)) findings.Add(FindingIds.PdfIncomplete, Verdict.Unchecked, _file.Path);
    }

    private PdfReader Reader(FileContent content) => new(content, _file.Examination.Cancelled, _name, Hidden);

    // ---------- Lesen der Reihe nach ----------

    private void Scan()
    {
        var reader = Reader(_content);
        PdfValue? before = null, last = null, pushed = null;
        long beforeStart = 0, lastStart = 0;
        PdfDictionary? dictionary = null;
        long dictionaryStart = 0, number = 0, objectStart = 0;
        while ((pushed ?? reader.Next()) is { } token)
        {
            pushed = null;
            var start = reader.TokenStart;
            switch (token)
            {
                case PdfWord { Text: "obj" }:
                    number = before is PdfNumber n ? (long)n.Value : 0;
                    if (before is PdfNumber && last is PdfNumber) _objects[beforeStart] = number;
                    objectStart = beforeStart;
                    dictionary = null;
                    _found = true;
                    break;
                // „12 0 obj 345 endobj“: So stehen Längen von Datenströmen gern in einem eigenen Objekt
                case PdfWord { Text: "endobj" } when last is PdfNumber value && before is PdfWord { Text: "obj" }:
                    if (!_numbers.TryAdd(number, (long)value.Value) && _numbers[number] != (long)value.Value) _numbers[number] = -1;
                    break;
                case PdfWord { Text: "<<" or "[" }:
                    var item = reader.Object(token);
                    Learn(item, number, last is PdfWord { Text: "obj" }, 0);
                    dictionary = item as PdfDictionary;
                    dictionaryStart = start;
                    token = item!;
                    break;
                case PdfWord { Text: "stream" } when dictionary is not null:
                    reader.Position = Stream(new StreamPlace(number, objectStart, dictionaryStart, SkipLineEnd(reader.Position), 0, false), dictionary);
                    dictionary = null;
                    break;
                case PdfWord { Text: "xref" }:
                    _tables.Add(start);
                    pushed = Table(reader);
                    break;
                case PdfNumber position when last is PdfWord { Text: "startxref" }:
                    _lastStart = (long)position.Value;
                    break;
            }
            (before, beforeStart, last, lastStart) = (last, lastStart, token, start);
        }
        _incomplete |= reader.Incomplete;
    }

    /// <summary>Merkt sich einen Datenstrom und liefert sein Ende.</summary>
    private long Stream(StreamPlace place, PdfDictionary dictionary)
    {
        var number = place.Number;
        var end = StreamEnd(place.Start, dictionary, out var exact);
        if (end < 0)
        {
            _incomplete = true;
            end = _content.Length;
        }
        // Stehen die eigentlichen Daten in einer fremden Datei, ist hier nichts zu prüfen
        if (dictionary["FFilter", "FDecodeParms"] is not null || dictionary["F"] is PdfString or PdfDictionary) _incomplete = true;
        place = place with { End = end, Exact = exact };
        _streams.Add(place);

        // „Type“ ist freiwillig: Ein Strom ist, wozu die Datei ihn benutzt. Steht er doch da, muss er lesbar sein
        var type = (dictionary["Type"] as PdfName)?.Text;
        if (dictionary["Type"] is not (null or PdfName)) _incomplete = true;
        if (type == "ObjStm" || dictionary["N"] is not null && dictionary["First"] is not null) _collections.Add(number);
        if (dictionary["Extends"] is PdfReference more) _collections.Add(more.Number);
        if (type == "XRef" || dictionary["W"] is PdfArray && dictionary["Size"] is not null) _packedTables.Add(place);
        if (type == "EmbeddedFile") Attach(number, []);
        else if (type != "ObjStm") SearchHidden(_content.Slice(place.Start, end - place.Start));
        return end;
    }

    /// <summary>Querverweise als Text: je Abschnitt erste Nummer und Anzahl, dann je Objekt Stelle, Generation und „n“ (benutzt) oder „f“ (frei). Liefert den ersten Wert dahinter.</summary>
    private PdfValue? Table(PdfReader reader)
    {
        while (true)
        {
            var token = reader.Next();
            if (token is not PdfNumber first) return token;
            if (reader.Next() is not PdfNumber count) break;
            long previous = -1;
            for (long i = 0; i < count.Value; i++)
            {
                var offset = reader.Next() as PdfNumber;
                var start = reader.TokenStart;
                // Manche Programme springen je Eintrag um 20 Byte weiter, andere lesen Wort für Wort
                if (offset is null || previous >= 0 && start - previous != 20) _incomplete = true;
                previous = start;
                var generation = reader.Next() as PdfNumber;
                var kind = reader.Next();
                if (offset is null || generation is null || kind is not PdfWord { Text: "n" or "f" } word)
                {
                    _incomplete = true;
                    return kind;
                }
                if (word.Text == "n") _entries.Add(((long)first.Value + i, (long)offset.Value));
            }
        }
        _incomplete = true;
        return reader.Next();
    }

    /// <summary>Merkt sich Verschlüsselung, Ketten von Querverweisen und angehängte Dateien.</summary>
    /// <param name="value">Wert mit allem, was darin steckt.</param>
    /// <param name="number">Objekt, zu dem er gehört.</param>
    /// <param name="whole">Er ist der ganze Inhalt des Objekts.</param>
    /// <param name="depth">Tiefe.</param>
    private void Learn(PdfValue? value, long number, bool whole, int depth)
    {
        if (depth > 64) return;
        if (value is PdfArray array) foreach (var item in array.Items) Learn(item, number, false, depth + 1);
        if (value is not PdfDictionary dictionary) return;
        _incomplete |= dictionary.Unclear;
        // Steht nur im Schluss der Datei oder in einer Querverweistabelle, nie in gewöhnlichen Objekten
        if (dictionary["Encrypt"] is PdfReference or PdfDictionary) _encrypted = true;
        // Der Schluss nennt frühere Verzeichnisse
        if (dictionary["Size"] is not null)
        {
            if (dictionary["Prev"] is PdfNumber { Value: > 0 } previous) _starts.Add((long)previous.Value);
            if (dictionary["XRefStm"] is PdfNumber hybrid) _starts.Add((long)hybrid.Value);
        }
        if (dictionary["URI"] is PdfString address && Text.MarkupRules.IsActiveValue(Plain(address.Bytes))) _active.Add("JavaScript");
        if (whole && dictionary.Items.Count > 0 && dictionary.Items.Keys.All(FileKeys.Contains) && dictionary.Items.Values.All(v => v is PdfReference))
        {
            if (!_fileLists.TryGetValue(number, out var lists)) _fileLists[number] = lists = [];
            lists.Add(dictionary);
        }
        if (dictionary["EF"] is { } files) Files(files, dictionary);
        // Zugehörige Dateien: Listen aus Name und Strom
        if (dictionary["RF"] is PdfDictionary related) foreach (var item in related.Items.Values) Related(item);
        else if (dictionary["RF"] is PdfReference && dictionary["EF"] is not null) _incomplete = true;
        foreach (var item in dictionary.Items.Values) Learn(item, number, false, depth + 1);
    }

    /// <summary>Eine angehängte Datei mit allen Namen, unter denen ein Programm sie speichern könnte.</summary>
    private void Files(PdfValue files, PdfDictionary dictionary)
    {
        var names = new List<string>();
        foreach (var key in FileKeys)
        {
            if (dictionary[key] is PdfString text) names.Add(Plain(text.Bytes));
            // Der Name steht anderswo: Dann ist unbekannt, als was die Datei herauskommt
            else if (dictionary[key] is not (null or PdfWord { Text: "null" })) _incomplete = true;
        }
        switch (files)
        {
            case PdfReference list: _pendingLists.Add((list.Number, names)); break;
            case PdfDictionary direct: Attach(direct, names); break;
            case PdfWord { Text: "null" }: break;
            default: _incomplete = true; break;
        }
    }

    private void Related(PdfValue value)
    {
        if (value is not PdfArray { Items: var items })
        {
            _incomplete = true;
            return;
        }
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is PdfReference stream) Attach(stream.Number, i > 0 && items[i - 1] is PdfString text ? [Plain(text.Bytes)] : []);
        }
    }

    private void Attach(PdfDictionary files, IReadOnlyList<string> names)
    {
        foreach (var target in files.Items.Values)
        {
            if (target is PdfReference stream) Attach(stream.Number, names);
            else _incomplete = true;
        }
    }

    private void Attach(long number, IReadOnlyList<string> names)
    {
        if (!_attachments.TryGetValue(number, out var known)) _attachments[number] = known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (known.Count < MostNames) known.Add(name);
            else _incomplete = true;
        }
    }

    // ---------- Abgleich mit dem Inhaltsverzeichnis ----------

    /// <summary>Querverweise als Datenstrom: Zeilen fester Breite mit Art, Stelle und Generation oder mit Sammlung und Platz darin.</summary>
    private void CrossReferences()
    {
        foreach (var place in _packedTables)
        {
            _tables.Add(place.Object);
            using var plain = Open(place, out var dictionary);
            var widths = dictionary["W"] is PdfArray { Items: { Count: >= 3 } items } && items.All(i => i is PdfNumber { Value: >= 0 and <= 8 }) ? items.Select(i => (int)((PdfNumber)i).Value).ToArray() : null;
            var sections = Sections(dictionary);
            if (plain is null || widths is null || widths[1] == 0 || sections is null)
            {
                _incomplete = true;
                continue;
            }
            var row = new byte[widths.Sum()];
            long at = 0;
            foreach (var (first, count) in sections)
            {
                for (long i = 0; i < count; i++, at += row.Length)
                {
                    if (!plain.TryRead(at, row))
                    {
                        _incomplete = true;
                        break;
                    }
                    var kind = widths[0] == 0 ? 1 : Field(row, 0, widths[0]);
                    var where = Field(row, widths[0], widths[1]);
                    if (kind == 1) _entries.Add((first + i, where));
                    else if (kind == 2) _collections.Add(where);
                    else if (kind != 0) _incomplete = true;
                }
            }
        }

        static long Field(byte[] row, int at, int width)
        {
            long value = 0;
            for (var i = 0; i < width; i++) value = value << 8 | row[at + i];
            return value;
        }
    }

    private static List<(long First, long Count)>? Sections(PdfDictionary dictionary)
    {
        if (dictionary["Index"] is null) return dictionary["Size"] is PdfNumber size ? [(0, (long)size.Value)] : null;
        if (dictionary["Index"] is not PdfArray { Items: var items } || items.Count % 2 != 0 || !items.All(i => i is PdfNumber { Value: >= 0 })) return null;
        return [.. items.Cast<PdfNumber>().Chunk(2).Select(p => ((long)p[0].Value, (long)p[1].Value))];
    }

    /// <summary>
    /// Objektsammlungen. Vorn steht, welches Objekt wo beginnt; jede dieser Stellen muss der Anfang eines Wertes sein, sonst läse ein Programm dort etwas anderes als diese Prüfung.
    /// </summary>
    private void Collections()
    {
        if (_collections.Count == 0) return;
        var places = _streams.ToLookup(s => s.Number);
        foreach (var number in _collections.Order())
        {
            if (!places.Contains(number)) _incomplete = true;
            foreach (var place in places[number])
            {
                _file.Examination.CountEntries(1);
                using var plain = Open(place, out var dictionary);
                if (plain is null || dictionary["N"] is not PdfNumber { Value: >= 0 } count || dictionary["First"] is not PdfNumber { Value: >= 0 } first) _incomplete = true;
                else Collection(plain, (long)count.Value, (long)first.Value);
            }
        }
    }

    private void Collection(FileContent plain, long count, long first)
    {
        var reader = Reader(plain);
        var announced = new Dictionary<long, long>();
        for (long i = 0; i < count; i++)
        {
            if (reader.Next() is not PdfNumber number || reader.Next() is not PdfNumber offset || reader.TokenStart >= first)
            {
                _incomplete = true;
                break;
            }
            if (!announced.TryAdd(SkipSpace(plain, first + (long)offset.Value), (long)number.Value)) _incomplete = true;
        }
        // Zwischen Verzeichnis und erstem Objekt darf nichts stehen, sonst ist es doch gelesen: Alles ab hier zählt
        reader.Position = Math.Min(first, plain.Length);
        while (reader.Next() is { } token)
        {
            var known = announced.Remove(reader.TokenStart, out var number);
            _found = true;
            if (token is PdfWord { Text: "<<" or "[" }) Learn(reader.Object(token), number, known, 0);
        }
        _incomplete |= reader.Incomplete || announced.Count > 0;
    }

    private void FileLists()
    {
        foreach (var (number, names) in _pendingLists)
        {
            if (!_fileLists.TryGetValue(number, out var lists)) _incomplete = true;
            else foreach (var list in lists) Attach(list, names);
        }
    }

    /// <summary>
    /// Ein Programm folgt dem Verzeichnis, diese Prüfung hat von vorn bis hinten gelesen. Zeigt ein Eintrag auf ein Objekt, das dabei nicht vorkam, liegt es in etwas anderem versteckt. Stimmt das
    /// Verzeichnis nicht, sucht jedes Programm die Objekte auf seine Weise zusammen.
    /// </summary>
    private void CheckEntries()
    {
        if (_lastStart < 0) _incomplete = true;
        else _starts.Add(_lastStart);
        foreach (var start in _starts) if (!_tables.Contains(start) && !_tables.Contains(SkipSpace(_content, start))) _incomplete = true;
        var wrong = 0;
        foreach (var (number, offset) in _entries)
        {
            _file.Examination.Cancelled.ThrowIfCancellationRequested();
            // Stelle 0 ist der Kopf der Datei: So kennzeichnen manche Programme Nummern, die es nicht gibt
            if (offset == 0 || _objects.TryGetValue(offset, out var seen) && seen == number) continue;
            var start = SkipSpace(_content, offset);
            if (_objects.TryGetValue(start, out seen) && seen == number) continue;
            var reader = new PdfReader(_content, _file.Examination.Cancelled, _ => { }, _ => { }) { Position = Math.Min(start, _content.Length) };
            if (reader.Next() is PdfNumber && reader.Next() is PdfNumber && reader.Next() is PdfWord { Text: "obj" } && !_objects.ContainsKey(start)) _hidden = true;
            else _incomplete = true;
            // Mehr als „nicht prüfbar“ kommt nicht heraus; Millionen falscher Einträge nachzusehen, kostete nur Zeit
            if (_hidden && _incomplete || ++wrong >= MostWrong) return;
        }
    }

    private void Attachments()
    {
        var around = _file.Enter();
        var places = _streams.ToLookup(s => s.Number);
        var index = 0;
        foreach (var (number, known) in _attachments)
        {
            if (!places.Contains(number)) _incomplete = true;
            foreach (var place in places[number])
            {
                index++;
                _file.Examination.CountEntries(1);
                string[] names = known.Count > 0 ? [.. known] : ["attachment-" + index];
                foreach (var name in names)
                {
                    _file.Findings.Add(FindingIds.PdfEmbedded, Verdict.Notice, around.Of(name));
                    Names.NameRules.Check(name, around.Of(name), _file.Findings);
                }
                using var plain = Open(place, out _);
                if (plain is null)
                {
                    _incomplete = true;
                    continue;
                }
                _file.Examination.CheckEntrySize(plain.Length, around.Of(names[0]));
                _file.Examination.ExamineAs(names, plain, around);
            }
        }
    }

    // ---------- Einzelheiten ----------

    /// <summary>Entpackt einen gemerkten Strom, dessen Inhalt zählt; <c>null</c>, wenn das nicht geht. Der Aufrufer gibt das Ergebnis frei.</summary>
    private FileContent? Open(StreamPlace place, out PdfDictionary dictionary)
    {
        var reader = Reader(_content);
        reader.Position = place.Dictionary;
        dictionary = reader.Object(reader.Next()) as PdfDictionary ?? new PdfDictionary([]);
        if (!place.Exact)
        {
            // Die Länge steht in einem anderen Objekt. Bis zum Zeilenende vor „endstream“ darf ein Byte oder zwei fehlen
            var length = place.End - place.Start;
            if (dictionary["Length"] is not PdfReference reference || !_numbers.TryGetValue(reference.Number, out var announced) || announced > length || announced < length - 2) _incomplete = true;
        }
        return PdfFilters.Decode(_file.Examination, _content.Slice(place.Start, place.End - place.Start), dictionary);
    }

    private void Hidden(ReadOnlySpan<byte> text) => _hidden |= HasObject(text);

    private void SearchHidden(FileContent data)
    {
        if (_hidden) return;
        const int Overlap = 512;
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
            var from = i;
            while (i >= 0 && data[i] is 0 or 9 or 10 or 12 or 13 or 32)
            {
                // Auch ein Kommentar trennt; er reicht von „%“ bis zum Zeilenende
                if (data[i] is 10 or 13)
                {
                    var line = data[..i];
                    line = line[(line.LastIndexOfAny((byte)10, (byte)13) + 1)..];
                    if (line.IndexOf((byte)'%') is var comment and >= 0) i -= line.Length - comment;
                }
                i--;
            }
            if (from == i && !spaceOptional) return false;
            var digits = 0;
            while (i >= 0 && char.IsAsciiDigit((char)data[i]))
            {
                i--;
                digits++;
            }
            return digits > 0;
        }
    }

    private long SkipLineEnd(long at)
    {
        var next = _content.Take(at, 2);
        return at + (next is [13, 10] ? 2 : next is [10 or 13, ..] ? 1 : 0);
    }

    private static long SkipSpace(FileContent content, long at)
    {
        if (at < 0) return -1;
        foreach (var b in content.Take(at, 64))
        {
            if (b is not (0 or 9 or 10 or 12 or 13 or 32)) break;
            at++;
        }
        return at;
    }

    /// <summary>Ende der Daten: dort, wo die angekündigte Länge auf <c>endstream</c> trifft, sonst beim nächsten <c>endstream</c>.</summary>
    private long StreamEnd(long start, PdfDictionary dictionary, out bool exact)
    {
        exact = false;
        if (dictionary["Length"] is PdfNumber { Value: >= 0 } length && length.Value <= _content.Length - start)
        {
            var end = start + (long)length.Value;
            exact = _content.Take(end, 16).AsSpan().TrimStart(" \t\r\n\0"u8).StartsWith("endstream"u8);
            if (exact) return end;
        }
        var buffer = new byte[64 * 1024];
        for (var at = start; ;)
        {
            _file.Examination.Cancelled.ThrowIfCancellationRequested();
            var read = _content.ReadUpTo(at, buffer);
            var found = buffer.AsSpan(0, read).IndexOf("endstream"u8);
            if (found >= 0) return at + found;
            if (read < buffer.Length) return -1;
            at += read - 8;
        }
    }

    /// <summary>Bytes hinter dem letzten <c>%%EOF</c> ohne Leerzeichen am Ende; -1, wenn es fehlt.</summary>
    private long Trailing()
    {
        var bytes = (int)Math.Min(_content.Length, 64 * 1024);
        var tail = _content.Take(_content.Length - bytes, bytes).AsSpan();
        var end = tail.LastIndexOf("%%EOF"u8);
        return end < 0 ? -1 : tail[(end + 5)..].Trim(" \t\r\n\0"u8).Length;
    }

    /// <summary>Text einer Zeichenkette, mit aufgelösten Umschreibungen wie <c>\056</c>.</summary>
    private static string Plain(byte[] bytes)
    {
        var plain = new MemoryStream();
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != '\\' || ++i >= bytes.Length)
            {
                if (i < bytes.Length) plain.WriteByte(bytes[i]);
                continue;
            }
            switch ((char)bytes[i])
            {
                case >= '0' and <= '7':
                    var code = 0;
                    for (var digits = 0; digits < 3 && i < bytes.Length && bytes[i] is >= (byte)'0' and <= (byte)'7'; digits++) code = code * 8 + bytes[i++] - '0';
                    i--;
                    plain.WriteByte((byte)code);
                    break;
                case 'n': plain.WriteByte(10); break;
                case 'r': plain.WriteByte(13); break;
                case 't': plain.WriteByte(9); break;
                case 'b': plain.WriteByte(8); break;
                case 'f': plain.WriteByte(12); break;
                // Ein Rückstrich am Zeilenende setzt die Zeile nur fort
                case '\n': break;
                case '\r':
                    if (i + 1 < bytes.Length && bytes[i + 1] == '\n') i++;
                    break;
                default: plain.WriteByte(bytes[i]); break;
            }
        }
        var span = plain.ToArray().AsSpan();
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Encoding.BigEndianUnicode.GetString(span[2..]);
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return Encoding.Unicode.GetString(span[2..]);
        return span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? Encoding.UTF8.GetString(span[3..]) : Encoding.Latin1.GetString(span);
    }
}
