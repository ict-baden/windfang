// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Office;

/// <summary>
/// RTF: sucht Steuerwörter für eingebettete Objekte, nachgeladene Vorlagen und DDE. Zwei Lesarten laufen nebeneinander: eine wie Word, die Binärdaten, Ersatzzeichen und unbekannte Ziele
/// überspringt, und eine, die nichts überspringt. Das schlechtere Urteil zählt, denn verlassen kann man sich auf keine.
/// </summary>
internal static class RtfCheck
{
    public static void Run(ExaminedFile file)
    {
        var (skipping, literal) = (new RtfReading(true), new RtfReading(false));
        var buffer = new byte[64 * 1024];
        for (long at = 0; at < file.Content.Length;)
        {
            file.Examination.Cancelled.ThrowIfCancellationRequested();
            var read = file.Content.Read(at, buffer);
            at += read;
            skipping.Read(buffer.AsSpan(0, read));
            literal.Read(buffer.AsSpan(0, read));
        }
        skipping.End();
        literal.End();
        Report(file, skipping, literal);
    }

    private static void Report(ExaminedFile file, RtfReading skipping, RtfReading literal)
    {
        var active = file.Examination.Active;
        // Was in dem Objekt steckt, sieht hier niemand an; auch wo aktive Inhalte erlaubt sind, ist es deshalb nicht geprüft
        if (skipping.Objects || literal.Objects) file.Findings.Add(FindingIds.OfficeOle, active == Verdict.Notice ? Verdict.Unchecked : active, file.Path);
        // Word schreibt die eigene Vorlage („C:\\…\\Normal.dotm“) in jede RTF; nur eine fremde lädt etwas nach. Die zweite Lesart zählt nur, wenn sie eine solche zeigt
        foreach (var target in skipping.Templates.Concat(literal.Templates.Where(t => !OfficeParts.IsLocal(t))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var local = OfficeParts.IsLocal(target);
            file.Findings.Add(local ? FindingIds.OfficeLink : FindingIds.OfficeExternal, local ? Verdict.Notice : active, file.Path, ("target", target));
        }
        if (skipping.Dde || literal.Dde) file.Findings.Add(FindingIds.OfficeDde, active, file.Path);
        if (skipping.Unclear || literal.Unclear) file.Findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, file.Path);
    }
}

/// <summary>Eine Lesart einer RTF-Datei.</summary>
/// <param name="skips">
/// Überspringt, was ein Leser überspringen soll: die Daten hinter <c>\bin</c>, die Ersatzzeichen hinter <c>\u</c> und den Text unbekannter Ziele (<c>{\*\…}</c>). Steuerwörter darin zählen immer.
/// </param>
internal sealed class RtfReading(bool skips)
{
    private const int LongestWord = 32;
    private const int LongestTarget = 300;
    private const int MostTemplates = 100;
    private const int DeepestGroup = 1000;

    /// <summary>
    /// Steuerwörter, die nur das Aussehen ändern. Zwischen Feldanfang und Befehlsnamen darf nichts anderes stehen: Was ein unbekanntes Wort dort aus dem Text macht, weiß nur das Programm.
    /// </summary>
    private static readonly HashSet<string> Formatting = new(StringComparer.Ordinal)
    {
        "b", "i", "v", "ul", "ulnone", "ulw", "uld", "uldb", "ulwave", "ulth", "uldash", "uldashd", "uldashdd", "ulhair", "ulhwave", "ulldash", "ululdbwave", "ulthd", "ulthdash", "ulthdashd", "ulthdashdd", "ulthldash", "ulc",
        "strike", "striked", "scaps", "caps", "outl", "shad", "embo", "impr", "sub", "super", "nosupersub", "up", "dn", "f", "fs", "cf", "cb", "highlight", "charscalex", "expnd", "expndtw", "kerning", "cgrid", "g", "gcw",
        "ab", "ai", "aul", "aulnone", "aulw", "auld", "auldb", "astrike", "ascaps", "acaps", "aoutl", "ashad", "aup", "adn", "af", "afs", "acf", "aexpnd", "alang", "fcs", "loch", "hich", "dbch", "ltrch", "rtlch", "cchs",
        "lang", "langfe", "langnp", "langfenp", "noproof", "plain", "cs", "s", "ls", "ilvl", "insrsid", "charrsid", "delrsid", "pararsid", "sectrsid", "revised", "revauth", "revdttm", "crauth", "crdate", "webhidden", "animtext",
        "accnone", "accdot", "acccomma", "acccircle", "accunderdot", "chbrdr", "chcbpat", "chcfpat", "chshdng", "brdrnone", "brdrs", "brdrw", "brdrcf", "brsp", "fittext", "horzvert", "twoinone", "nosectexpand",
        "pard", "ltrpar", "rtlpar", "ql", "qr", "qc", "qj", "li", "ri", "lin", "rin", "fi", "sb", "sa", "sl", "slmult", "sbauto", "saauto", "widctlpar", "nowidctlpar", "wrapdefault", "aspalpha", "aspnum", "faauto", "adjustright",
        "itap", "intbl", "keep", "keepn", "hyphpar", "outlinelevel", "nooverflow", "contextualspace", "yts", "tx", "tqr", "tqc", "tldot", "uc", "u", "fldedit", "flddirty", "fldlock", "fldpriv",
    };

    private readonly List<string> _templates = [];
    private readonly StringBuilder _word = new(LongestWord);
    private readonly StringBuilder _number = new(12);
    private readonly StringBuilder _recent = new(64);
    private readonly Stack<Group> _groups = new();
    private readonly Stack<(int Depth, FieldCommand Command)> _fields = new();
    private Group _group = new(1, false, false);
    private StringBuilder? _template;
    private State _state;
    private int _hex;
    private int _digits;
    private int _depth;
    private int _buried;
    private int _replacements;
    private long _binary;
    private bool _starred;

    /// <summary>Ein eingebettetes oder verknüpftes Objekt.</summary>
    public bool Objects { get; private set; }

    public bool Dde { get; private set; }

    /// <summary>Etwas daran lässt sich auf zwei Arten lesen.</summary>
    public bool Unclear { get; private set; }

    /// <summary>Angegebene Dokumentvorlagen.</summary>
    public IReadOnlyList<string> Templates => _templates;

    public void Read(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (_binary > 0)
            {
                _binary--;
                continue;
            }
            var c = (char)b;
            switch (_state)
            {
                case State.Escape when c == '\'':
                    (_state, _hex, _digits) = (State.Hex, 0, 0);
                    continue;
                case State.Escape when char.IsAsciiLetter(c):
                    _word.Clear().Append(char.ToLowerInvariant(c));
                    _state = State.Word;
                    continue;
                case State.Escape:
                    _state = State.Text;
                    Symbol(c);
                    continue;
                // „\'44“ ist ein Zeichen, auch mitten in einem Feldbefehl oder einer Adresse
                case State.Hex when char.IsAsciiHexDigit(c):
                    _hex = _hex * 16 + Convert.ToInt32(c.ToString(), 16);
                    if (++_digits < 2) continue;
                    _state = State.Text;
                    Visible((char)_hex);
                    continue;
                case State.Hex:
                    _state = State.Text;
                    break;
                case State.Word when char.IsAsciiLetter(c):
                    if (_word.Length < LongestWord) _word.Append(char.ToLowerInvariant(c));
                    else Unclear = true;
                    continue;
                case State.Word when c == '-' || char.IsAsciiDigit(c):
                    _number.Clear().Append(c);
                    _state = State.Number;
                    continue;
                case State.Number when char.IsAsciiDigit(c):
                    if (_number.Length < 12) _number.Append(c);
                    else Unclear = true;
                    continue;
                case State.Word or State.Number:
                    EndWord();
                    // Ein Leerzeichen gehört zum Steuerwort, jedes andere Zeichen schon zu dem, was folgt
                    if (c == ' ') continue;
                    if (_binary > 0)
                    {
                        _binary--;
                        continue;
                    }
                    break;
            }
            if (c == '\\') _state = State.Escape;
            else if (c == '{') Open();
            else if (c == '}') Close();
            else if (c is not ('\r' or '\n')) Visible(c);
        }
    }

    /// <summary>Alles ist gelesen; was noch offen ist, endet hier.</summary>
    public void End()
    {
        if (_state is State.Word or State.Number) EndWord();
        // Die angekündigten Binärdaten reichen über das Ende hinaus
        if (_binary > 0) Unclear = true;
        if (_template is not null) EndTemplate();
        while (_fields.Count > 0) EndField();
    }

    private void EndWord()
    {
        long? number = _state == State.Number && long.TryParse(_number.ToString(), out var value) ? value : null;
        _state = State.Text;
        Word(_word.ToString(), number);
    }

    private void Word(string word, long? number)
    {
        _replacements = 0;
        var starred = _starred;
        _starred = false;
        var naming = _fields.TryPeek(out var field) && !field.Command.IsDone;
        if (naming && word is "tab" or "line" or "par" or "emspace" or "enspace" or "qmspace") Text(' ');
        else if (naming && word is "ldblquote" or "rdblquote") Text('"');
        // Auch als Zahl geschriebene Buchstaben: Kein Programm hat einen Grund, einen Befehl so zu schreiben
        else if (naming && (word == "u" || !Formatting.Contains(word))) Unclear = true;

        // „\u68“ ist ein Zeichen, geschrieben als Zahl; dahinter stehen Ersatzzeichen für Programme, die das nicht kennen
        if (word == "u" && number is { } code)
        {
            Text((char)(ushort)code);
            if (skips) _replacements = _group.Replacements;
            return;
        }
        // Ein Steuerwort mitten in der Adresse: Was daraus wird, weiß nur das Programm. Der Text dahinter zählt trotzdem weiter mit
        if (_template is not null && word != "uc")
        {
            Unclear = true;
            if (word == "template") EndTemplate();
        }
        switch (word)
        {
            case "uc":
                _group = _group with { Replacements = (int)Math.Clamp(number ?? 1, 0, int.MaxValue) };
                break;
            case "pict":
                _group = _group with { IsPicture = true };
                break;
            case "bin":
                // Nur Bilder enthalten so etwas. Anderswo verstecken die übersprungenen Bytes höchstens den Anfang eines Steuerworts
                if (!_group.IsPicture || number is not >= 0) Unclear = true;
                if ((skips || _group.IsPicture) && number > 0) _binary = number.Value;
                break;
            case "template":
                (_template, _depth) = (new StringBuilder(), 0);
                _group = _group with { IsIgnored = false };
                break;
            case "fldinst":
                _recent.Clear();
                _group = _group with { IsIgnored = false };
                if (_fields.Count < DeepestGroup) _fields.Push((_groups.Count, new FieldCommand()));
                else Unclear = true;
                break;
            case "ud":
                break;
            default:
                Objects |= word.StartsWith("obj", StringComparison.Ordinal);
                if (starred) _group = _group with { IsIgnored = true };
                break;
        }
    }

    /// <summary>„\“ und ein Zeichen, das kein Buchstabe ist.</summary>
    private void Symbol(char c)
    {
        switch (c)
        {
            case '\\' or '{' or '}': Visible(c); break;
            case '~': Visible(' '); break;
            case '*': _starred = true; break;
            // Zeichen zum Trennen und Ähnliches stehen nie in einem Befehlsnamen; ein Zeilenende hier ist ein neuer Absatz
            case '\r' or '\n' or '\t': Visible(' '); break;
            default:
                if (_fields.TryPeek(out var field) && !field.Command.IsDone) Unclear = true;
                break;
        }
    }

    private void Open()
    {
        (_replacements, _starred) = (0, false);
        if (_groups.Count < DeepestGroup) _groups.Push(_group);
        else
        {
            _buried++;
            Unclear = true;
        }
        _group = _group with { IsPicture = false };
        if (_template is null) return;
        Unclear = true;
        _depth++;
    }

    private void Close()
    {
        (_replacements, _starred) = (0, false);
        if (_template is not null && _depth-- == 0) EndTemplate();
        if (_buried > 0)
        {
            _buried--;
            return;
        }
        while (_fields.TryPeek(out var field) && field.Depth >= _groups.Count) EndField();
        if (_groups.TryPop(out var outer)) _group = outer;
    }

    private void EndField()
    {
        var (_, command) = _fields.Pop();
        Dde |= command.IsDde;
        Unclear |= command.IsOdd;
    }

    private void EndTemplate()
    {
        var target = _template!.ToString().Trim();
        _template = null;
        // Eine leere Angabe schreibt kein Programm; sie stünde nur da, um eine andere zu verdecken
        if (target.Length == 0) Unclear = true;
        else if (_templates.Count < MostTemplates) _templates.Add(target);
        else Unclear = true;
    }

    /// <summary>Ein Zeichen, wie es dasteht; vielleicht nur der Ersatz für das davor.</summary>
    private void Visible(char c)
    {
        _starred = false;
        if (_replacements > 0) _replacements--;
        else Text(c);
    }

    private void Text(char c)
    {
        if (skips && _group.IsIgnored) return;
        if (_template is not null)
        {
            if (_template.Length < LongestTarget) _template.Append(c);
            return;
        }
        if (_fields.TryPeek(out var field)) field.Command.Add(c);
        // Auch außerhalb eines erkennbaren Feldes; der Befehl darf durch Gruppen und Steuerwörter zerteilt sein
        if (!char.IsAsciiLetter(c)) return;
        if (_recent.Length >= 32) _recent.Remove(0, 16);
        _recent.Append(char.ToLowerInvariant(c));
        if (c is 'O' or 'o') Dde |= Ends("ddeauto");
    }

    private bool Ends(string word)
    {
        if (_recent.Length < word.Length) return false;
        for (var i = 0; i < word.Length; i++) if (_recent[_recent.Length - word.Length + i] != word[i]) return false;
        return true;
    }

    /// <summary>Was in einer Gruppe gilt und mit ihr endet.</summary>
    /// <param name="Replacements">So viele Ersatzzeichen folgen auf <c>\u</c>.</param>
    /// <param name="IsIgnored">Ziel, das ein Leser überspringt, wenn er es nicht kennt.</param>
    /// <param name="IsPicture">Bild.</param>
    private readonly record struct Group(int Replacements, bool IsIgnored, bool IsPicture);

    private enum State { Text, Escape, Word, Number, Hex }
}
