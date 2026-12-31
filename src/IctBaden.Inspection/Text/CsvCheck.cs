// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Text;

/// <summary>
/// Liest eine Tabelle Zeichen für Zeichen nach RFC 4180. Trennzeichen ist, was in der ersten Zeile außerhalb von Anführungszeichen am häufigsten steht.
/// </summary>
internal sealed class CsvCheck(FindingList findings, string path, Verdict active)
{
    private const int KeptCharacters = 256;
    private static readonly char[] Separators = [';', ',', '\t', '|'];

    private readonly StringBuilder _cell = new(KeptCharacters);
    private long _row = 1;
    private long _columns = 1;
    private long _expected;
    private long _formulas;
    private long _firstFormula;
    private bool _oddReported;
    private bool _commandReported;

    public void Run(TextReader reader, CancellationToken ct)
    {
        var head = new char[64 * 1024];
        var headLength = reader.ReadBlock(head);
        var start = 0;
        var separator = '\0';
        // „sep=;“ in der ersten Zeile ist eine Angabe für Excel, keine Daten
        if (headLength >= 5 && head.AsSpan(0, 4).Equals("sep=", StringComparison.OrdinalIgnoreCase))
        {
            separator = head[4];
            start = 5;
            while (start < headLength && head[start] is '\r' or '\n') start++;
            _row = 2;
        }
        if (separator == '\0') separator = FindSeparator(head.AsSpan(0, headLength));

        var (quoted, wasQuoted, first, skipLineFeed) = (false, false, true, false);
        long quoteRow = 0;
        var pendingQuote = false;
        var buffer = head;
        var length = headLength;
        for (var i = start; ; i++)
        {
            if (i >= length)
            {
                ct.ThrowIfCancellationRequested();
                length = reader.Read(buffer);
                i = 0;
                if (length <= 0) break;
            }
            var c = buffer[i];
            if (quoted)
            {
                if (pendingQuote)
                {
                    pendingQuote = false;
                    if (c == '"')
                    {
                        Keep(c);
                        continue;
                    }
                    quoted = false;
                }
                else
                {
                    if (c == '"') pendingQuote = true;
                    else Keep(c);
                    continue;
                }
            }
            if (skipLineFeed)
            {
                skipLineFeed = false;
                if (c == '\n') continue;
            }
            if (c == '"' && first && !wasQuoted)
            {
                quoted = wasQuoted = true;
                quoteRow = _row;
                continue;
            }
            if (c == separator)
            {
                EndCell();
                _columns++;
                (first, wasQuoted) = (true, false);
                continue;
            }
            if (c is '\r' or '\n')
            {
                skipLineFeed = c == '\r';
                EndRow(first && !wasQuoted);
                (first, wasQuoted) = (true, false);
                continue;
            }
            first = false;
            Keep(c);
        }
        if (quoted && !pendingQuote) findings.Add(FindingIds.CsvQuote, Verdict.Blocked, path, ("row", quoteRow));
        if (!first || wasQuoted || _columns > 1) EndRow(false);
        if (_formulas > 0) findings.Add(FindingIds.CsvFormula, Verdict.Notice, path, ("row", _firstFormula), ("count", _formulas));
    }

    private void Keep(char c)
    {
        if (_cell.Length < KeptCharacters) _cell.Append(c);
    }

    private void EndCell()
    {
        if (_cell.Length > 0) CheckCell();
        _cell.Clear();
    }

    private void EndRow(bool emptyLastCell)
    {
        EndCell();
        // Leere Zeilen sind keine Datensätze
        if (_columns > 1 || !emptyLastCell)
        {
            if (_expected == 0) _expected = _columns;
            else if (_columns != _expected && !_oddReported)
            {
                _oddReported = true;
                findings.Add(FindingIds.CsvColumns, Verdict.Notice, path, ("row", _row), ("expected", _expected), ("actual", _columns));
            }
        }
        _columns = 1;
        _row++;
    }

    private void CheckCell()
    {
        var cell = _cell.ToString().AsSpan().TrimStart(" \t\r\n");
        if (cell.Length < 2 || cell[0] is not ('=' or '+' or '-' or '@')) return;
        // „-3,5“, „+49 721 123“, „-“ und „--“ sind Werte, keine Formeln
        if (cell[0] is '+' or '-' && cell[1..].IndexOfAnyExcept("0123456789.,eE+-% /()°'") < 0) return;
        if (cell[0] is '-' && cell[1] is ' ' or '-') return;
        var bar = cell.IndexOf('|');
        if (bar > 0 && cell[bar..].Contains('!'))
        {
            if (!_commandReported) findings.Add(FindingIds.CsvCommand, active, path, ("row", _row));
            _commandReported = true;
            return;
        }
        if (_formulas++ == 0) _firstFormula = _row;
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
}
