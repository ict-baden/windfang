// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Office;

/// <summary>
/// RTF: sucht Steuerwörter für eingebettete Objekte, nachgeladene Vorlagen und DDE. Gruppen spielen dabei keine Rolle: Auch was ein Leser überspringen soll, zählt, denn darauf verlassen kann man
/// sich nicht.
/// </summary>
internal sealed class RtfCheck
{
    private const int LongestWord = 32;
    private const int LongestTarget = 300;
    private const int MostTemplates = 100;

    private readonly List<string> _templates = [];
    private readonly StringBuilder _word = new(LongestWord);
    private readonly StringBuilder _recent = new(64);
    private StringBuilder? _template;
    private int _depth;
    private bool _objects;
    private bool _dde;
    private bool _unclear;

    public static void Run(ExaminedFile file)
    {
        var check = new RtfCheck();
        check.Read(file);
        check.Report(file);
    }

    private void Read(ExaminedFile file)
    {
        var buffer = new byte[64 * 1024];
        var state = State.Text;
        var (hex, digits) = (0, 0);
        var number = new StringBuilder(8);
        for (long at = 0; at < file.Content.Length;)
        {
            file.Examination.Cancelled.ThrowIfCancellationRequested();
            var read = file.Content.Read(at, buffer);
            at += read;
            foreach (var b in buffer.AsSpan(0, read))
            {
                var c = (char)b;
                switch (state)
                {
                    case State.Escape when c == '\'':
                        (state, hex, digits) = (State.Hex, 0, 0);
                        continue;
                    case State.Escape when char.IsAsciiLetter(c):
                        _word.Clear().Append(char.ToLowerInvariant(c));
                        state = State.Word;
                        continue;
                    case State.Escape:
                        // „\\“, „\{“ und „\}“ sind die Zeichen selbst, alles andere ist ein Zeichen zum Trennen
                        if (c is '\\' or '{' or '}') Text(c);
                        state = State.Text;
                        continue;
                    // „\'44“ ist ein Zeichen, auch mitten in einem Feldbefehl oder einer Adresse
                    case State.Hex when char.IsAsciiHexDigit(c):
                        hex = hex * 16 + Convert.ToInt32(c.ToString(), 16);
                        if (++digits < 2) continue;
                        Text((char)hex);
                        state = State.Text;
                        continue;
                    case State.Hex:
                        state = State.Text;
                        break;
                    case State.Word when char.IsAsciiLetter(c) && _word.Length < LongestWord:
                        _word.Append(char.ToLowerInvariant(c));
                        continue;
                    case State.Word when c == '-' || char.IsAsciiDigit(c):
                        number.Clear().Append(c);
                        state = State.Number;
                        continue;
                    case State.Word:
                        Word(null);
                        state = State.Text;
                        if (c == ' ') continue;
                        break;
                    case State.Number when char.IsAsciiDigit(c) && number.Length < 12:
                        number.Append(c);
                        continue;
                    case State.Number:
                        Word(long.TryParse(number.ToString(), out var value) ? value : null);
                        state = State.Text;
                        if (c == ' ') continue;
                        break;
                }
                if (c == '\\') state = State.Escape;
                else if (c is '{' or '}') Group(c == '{');
                else if (c is not ('\r' or '\n')) Text(c);
            }
        }
        _depth = 0;
        Group(false);
    }

    private void Word(long? number)
    {
        var word = _word.ToString();
        // „\u68“ ist ein Zeichen, geschrieben als Zahl
        if (word == "u" && number is { } code)
        {
            Text((char)(ushort)code);
            return;
        }
        // Ein Steuerwort mitten in der Adresse: Was daraus wird, weiß nur das Programm. Der Text dahinter zählt trotzdem weiter mit
        if (_template is not null)
        {
            _unclear = true;
            if (word == "template") EndTemplate();
        }
        switch (word)
        {
            case "object" or "objdata" or "objocx" or "objemb" or "objupdate" or "objautlink" or "objlink" or "objsub" or "objpub" or "objicemb" or "objhtml": _objects = true; break;
            case "template": (_template, _depth) = (new StringBuilder(), 0); break;
            case "fldinst": _recent.Clear(); break;
        }
    }

    private void Group(bool opens)
    {
        if (_template is null) return;
        if (opens)
        {
            _unclear = true;
            _depth++;
        }
        else if (_depth-- == 0) EndTemplate();
    }

    private void EndTemplate()
    {
        var target = _template!.ToString().Trim();
        _template = null;
        // Eine leere Angabe schreibt kein Programm; sie stünde nur da, um eine andere zu verdecken
        if (target.Length == 0) _unclear = true;
        else if (_templates.Count < MostTemplates) _templates.Add(target);
        else _unclear = true;
    }

    private void Text(char c)
    {
        if (_template is not null)
        {
            if (_template.Length < LongestTarget) _template.Append(c);
            return;
        }
        // Feldbefehle dürfen durch Gruppen und Steuerwörter zerteilt sein; verglichen wird nur der sichtbare Text
        if (char.IsAsciiLetter(c))
        {
            if (_recent.Length >= 32) _recent.Remove(0, 16);
            _recent.Append(char.ToLowerInvariant(c));
            if (c is 'E' or 'e' or 'O' or 'o') _dde |= Ends("ddeauto");
        }
        else if (c == ' ') _dde |= _recent.Length == 3 && Ends("dde");
    }

    private void Report(ExaminedFile file)
    {
        var active = file.Examination.Active;
        // Was in dem Objekt steckt, sieht hier niemand an; auch wo aktive Inhalte erlaubt sind, ist es deshalb nicht geprüft
        if (_objects) file.Findings.Add(FindingIds.OfficeOle, active == Verdict.Notice ? Verdict.Unchecked : active, file.Path);
        // Word schreibt die eigene Vorlage („C:\\…\\Normal.dotm“) in jede RTF; nur eine fremde lädt etwas nach
        foreach (var target in _templates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var local = OfficeParts.IsLocal(target);
            file.Findings.Add(local ? FindingIds.OfficeLink : FindingIds.OfficeExternal, local ? Verdict.Notice : active, file.Path, ("target", target));
        }
        if (_dde) file.Findings.Add(FindingIds.OfficeDde, active, file.Path);
        if (_unclear) file.Findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, file.Path);
    }

    private bool Ends(string word)
    {
        if (_recent.Length < word.Length) return false;
        for (var i = 0; i < word.Length; i++) if (_recent[_recent.Length - word.Length + i] != word[i]) return false;
        return true;
    }

    private enum State { Text, Escape, Word, Number, Hex }
}
