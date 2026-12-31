// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Text;

/// <summary>
/// Liest eine Tabelle Zeichen für Zeichen nach RFC 4180. Trennzeichen ist, was in der ersten Zeile außerhalb von Anführungszeichen am häufigsten steht. Welches ein Tabellenprogramm nimmt, hängt
/// aber von seinem Rechner ab: Befehle werden deshalb in jeder Lesart gesucht, Zeilen und Spalten nur in der wahrscheinlichsten geprüft.
/// </summary>
internal sealed class CsvCheck(FindingList findings, string path, Verdict active)
{
    private static readonly char[] Separators = [';', ',', '\t', '|'];

    public void Run(TextReader reader, CancellationToken ct)
    {
        var buffer = new char[64 * 1024];
        var length = reader.ReadBlock(buffer);
        var head = buffer.AsSpan(0, length);
        var start = 0;
        var separator = '\0';
        // „sep=;“ in der ersten Zeile ist eine Angabe für Excel, keine Daten
        if (length >= 5 && head[..4].Equals("sep=", StringComparison.OrdinalIgnoreCase))
        {
            separator = head[4];
            start = 5;
            while (start < length && head[start] is '\r' or '\n') start++;
        }
        if (separator == '\0') separator = FindSeparator(head);

        var main = new Reading(separator, start > 0 ? 2 : 1);
        Reading[] all = [main, .. Separators.Where(s => s != separator).Select(s => new Reading(s, main.Row))];
        while (length > 0)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var reading in all) foreach (var c in buffer.AsSpan(start, length - start)) reading.Next(c);
            start = 0;
            length = reader.Read(buffer);
        }
        foreach (var reading in all) reading.End();

        if (main.OddRow > 0) findings.Add(FindingIds.CsvColumns, Verdict.Notice, path, ("row", main.OddRow), ("expected", main.Expected), ("actual", main.OddColumns));
        if (main.OpenQuoteRow > 0) findings.Add(FindingIds.CsvQuote, Verdict.Blocked, path, ("row", main.OpenQuoteRow));
        if (all.FirstOrDefault(r => r.CommandRow > 0) is { } command) findings.Add(FindingIds.CsvCommand, active, path, ("row", command.CommandRow));
        // In den anderen Lesarten beginnt eine Zelle auch mitten in einem Satz; dort zählt nur ein Gleichheitszeichen
        var formulas = main.Formulas > 0 ? main : all.FirstOrDefault(r => r.Calculations > 0);
        if (formulas is not null) findings.Add(FindingIds.CsvFormula, Verdict.Notice, path, ("row", formulas == main ? main.FirstFormula : formulas.FirstCalculation), ("count", formulas == main ? main.Formulas : formulas.Calculations));
    }

    private static char FindSeparator(ReadOnlySpan<char> head)
    {
        Span<int> counts = stackalloc int[Separators.Length];
        var quoted = false;
        var any = false;
        foreach (var c in head)
        {
            if (c == '"') quoted = !quoted;
            if (quoted) continue;
            if (c is '\r' or '\n')
            {
                if (any) break;
                continue;
            }
            any = true;
            var index = Array.IndexOf(Separators, c);
            if (index >= 0) counts[index]++;
        }
        var best = 0;
        for (var i = 1; i < counts.Length; i++) if (counts[i] > counts[best]) best = i;
        return Separators[best];
    }

    /// <summary>Die Tabelle, wie sie mit einem bestimmten Trennzeichen aussieht.</summary>
    private sealed class Reading(char separator, long row)
    {
        private readonly Cell _cell = new();
        private long _columns = 1;
        private bool _quoted;
        private bool _pendingQuote;
        private bool _wasQuoted;
        private bool _first = true;
        private bool _skipLineFeed;
        private long _quoteRow;

        public long Row { get; private set; } = row;
        public long Expected { get; private set; }
        public long OddRow { get; private set; }
        public long OddColumns { get; private set; }

        /// <summary>Hier beginnt ein Anführungszeichen, das bis zum Ende offen bleibt.</summary>
        public long OpenQuoteRow { get; private set; }

        public long CommandRow { get; private set; }
        public long Formulas { get; private set; }

        /// <summary>Formeln, die mit einem Gleichheitszeichen beginnen.</summary>
        public long Calculations { get; private set; }

        public long FirstFormula { get; private set; }
        public long FirstCalculation { get; private set; }

        public void Next(char c)
        {
            if (_quoted)
            {
                if (!_pendingQuote)
                {
                    if (c == '"') _pendingQuote = true;
                    else _cell.Add(c);
                    return;
                }
                _pendingQuote = false;
                if (c == '"')
                {
                    _cell.Add(c);
                    return;
                }
                _quoted = false;
            }
            if (_skipLineFeed)
            {
                _skipLineFeed = false;
                if (c == '\n') return;
            }
            if (c == '"' && _first && !_wasQuoted)
            {
                _quoted = _wasQuoted = true;
                _quoteRow = Row;
            }
            else if (c == separator)
            {
                EndCell();
                _columns++;
                (_first, _wasQuoted) = (true, false);
            }
            else if (c is '\r' or '\n')
            {
                _skipLineFeed = c == '\r';
                EndRow(_first && !_wasQuoted);
                (_first, _wasQuoted) = (true, false);
            }
            else
            {
                _first = false;
                _cell.Add(c);
            }
        }

        public void End()
        {
            if (_quoted && !_pendingQuote) OpenQuoteRow = _quoteRow;
            if (!_first || _wasQuoted || _columns > 1) EndRow(false);
        }

        private void EndCell()
        {
            if (_cell.IsCommand)
            {
                if (CommandRow == 0) CommandRow = Row;
            }
            else if (_cell.IsFormula)
            {
                if (Formulas++ == 0) FirstFormula = Row;
                if (_cell.IsCalculation && Calculations++ == 0) FirstCalculation = Row;
            }
            _cell.Clear();
        }

        private void EndRow(bool emptyLastCell)
        {
            EndCell();
            // Leere Zeilen sind keine Datensätze
            if (_columns > 1 || !emptyLastCell)
            {
                if (Expected == 0) Expected = _columns;
                else if (_columns != Expected && OddRow == 0) (OddRow, OddColumns) = (Row, _columns);
            }
            _columns = 1;
            Row++;
        }
    }

    /// <summary>Beurteilt eine Zelle, während ihre Zeichen vorbeikommen. Gemerkt wird kein Text, deshalb hilft es nicht, das Wesentliche weit nach hinten zu schieben.</summary>
    private sealed class Cell
    {
        private const string Numeric = "0123456789.,eE+-% /()°'";

        /// <summary>Dahinter kann in einer Formel ein Programmname beginnen.</summary>
        private const string Operators = "=+-*/&^(<>@%!";

        private char _sign;
        private int _length;
        private bool _value = true;
        private bool _remark;
        private bool _bar;
        private Part _part;
        private char _before;
        private int _brackets;
        private bool _callable;
        private bool _letter;
        private bool _quoted;
        private bool _spaced;
        private bool _inner;

        /// <summary><c>programm|thema!eintrag</c>: startet ein Programm.</summary>
        public bool IsCommand { get; private set; }

        /// <summary>Beginnt wie eine Formel. „-3,5“, „+49 721 123“, „-“ und „--“ sind Werte.</summary>
        public bool IsFormula => _length > 1 && _sign is '=' or '+' or '-' or '@' && !(_sign is '+' or '-' && _value) && !_remark;

        public bool IsCalculation => IsFormula && _sign == '=';

        public void Clear()
        {
            (_sign, _length, _value) = ('\0', 0, true);
            _remark = _bar = IsCommand = false;
            Restart('\0');
            _brackets = 0;
        }

        public void Add(char c)
        {
            if (_length == 0)
            {
                if (char.IsWhiteSpace(c)) return;
                // Tabellenprogramme mit ostasiatischer Eingabe lesen auch die breiten Zeichen
                _sign = c switch { '＝' => '=', '＋' => '+', '－' => '-', '＠' => '@', _ => c };
                _length = 1;
                Restart(_sign);
                return;
            }
            if (_length < int.MaxValue) _length++;
            if (_sign is not ('=' or '+' or '-' or '@') || IsCommand) return;
            if (_length == 2) _remark = _sign == '-' && c is ' ' or '-';
            _value &= Numeric.Contains(c);
            // Nach „=“ genügt die Form. Nach anderen Zeichen steht oft gewöhnlicher Text; dort muss es wirklich ein Aufruf sein
            if (_sign == '=')
            {
                if (c == '|') _bar = true;
                else if (c == '!' && _bar) IsCommand = true;
            }
            else Follow(c);
        }

        private void Restart(char before) => (_part, _before, _callable, _letter, _quoted, _spaced, _inner) = (Part.Start, before, false, false, false, false, false);

        /// <summary>
        /// Folgt der Schreibweise von DDE: Name, „|“, Thema, „!“, Eintrag. Der Name steht am Anfang oder hinter einem Rechenzeichen, und das Thema steht in Hochkommas oder enthält keine
        /// Satz- und Trennzeichen. „-12.5,Pumpe|Motor,Achtung!Stopp“ ist deshalb keiner, in welcher Lesart auch immer.
        /// </summary>
        private void Follow(char c)
        {
            switch (_part)
            {
                case Part.Start or Part.Name or Part.AfterName:
                    if (char.IsWhiteSpace(c))
                    {
                        if (_part == Part.Name) _part = Part.AfterName;
                    }
                    else if (c == '|' && _callable && _letter) (_part, _spaced, _quoted, _inner) = (Part.BeforeTopic, _part == Part.AfterName, false, false);
                    else if (char.IsLetterOrDigit(c) || c is '_' or '.' or '\'' or '"' or '\\' or ':' or '~' or '$')
                    {
                        // „Grad Pumpe“: Vor dem zweiten Wort steht kein Rechenzeichen
                        if (_part != Part.Name) (_callable, _letter) = (_part == Part.Start && (Operators.Contains(_before) || _before is ',' or ';' && _brackets > 0), false);
                        _letter |= char.IsLetter(c);
                        // Ein Name in Hochkommas darf Leerzeichen enthalten
                        _part = c == '\'' && _part != Part.Name ? Part.QuotedName : Part.Name;
                    }
                    else
                    {
                        if (c == '(') _brackets++;
                        else if (c == ')' && _brackets > 0) _brackets--;
                        Restart(c);
                    }
                    break;
                case Part.QuotedName:
                    if (c == '\'') _part = Part.Name;
                    else _letter |= char.IsLetter(c);
                    break;
                case Part.BeforeTopic:
                    if (char.IsWhiteSpace(c)) _spaced = true;
                    else if (c == '\'') (_part, _quoted) = (Part.Quoted, true);
                    else if (IsTopic(c)) _part = Part.Topic;
                    else Restart(c);
                    break;
                case Part.Quoted:
                    if (c == '\'') _part = Part.AfterTopic;
                    break;
                case Part.Topic:
                    if (c == '!') _part = Part.Item;
                    else if (c == '\t' || !char.IsWhiteSpace(c) && !IsTopic(c)) Restart(c);
                    else if (char.IsWhiteSpace(c)) _part = Part.TopicGap;
                    break;
                // Ein Leerzeichen im Thema oder nur dahinter?
                case Part.TopicGap:
                    if (c == '!') (_part, _spaced) = (Part.Item, true);
                    else if (IsTopic(c)) (_part, _inner) = (Part.Topic, true);
                    else if (c == '\t' || !char.IsWhiteSpace(c)) Restart(c);
                    break;
                case Part.AfterTopic:
                    if (c == '!') _part = Part.Item;
                    // Zwei Hochkommas hintereinander sind eines im Text
                    else if (c == '\'') _part = Part.Quoted;
                    else if (!char.IsWhiteSpace(c)) Restart(c);
                    break;
                case Part.Item:
                    if (char.IsWhiteSpace(c)) _spaced = true;
                    // „- Pumpe | Ventil! Bitte prüfen“ ist ein Satz
                    else if ((char.IsLetterOrDigit(c) || c is '\'' or '"' or '_' or '$') && (_quoted || !_spaced || !_inner && !_remark)) IsCommand = true;
                    else Restart(c);
                    break;
            }
        }

        private static bool IsTopic(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '\\' or '/' or ':' or '-' or '$' or '~' or '%' or '"' or '[' or ']' or '#';

        private enum Part { Start, Name, QuotedName, AfterName, BeforeTopic, Topic, TopicGap, Quoted, AfterTopic, Item }
    }
}
