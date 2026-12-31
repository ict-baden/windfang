// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Text;

/// <summary>
/// Zerlegt HTML Zeichen für Zeichen wie ein Browser (HTML-Standard, Abschnitt „Tokenization“) und sucht, was Programmcode ausführt oder nachlädt. Wo Browser je nach Umgebung verschieden lesen,
/// etwa Auszeichnungen in <c>&lt;style&gt;</c>, laufen beide Lesarten mit.
/// </summary>
internal sealed class HtmlCheck
{
    private const int KeptName = 64;
    private const int KeptValue = 512;
    private const int DeepestInner = 4;
    private const int MostBehind = 2;

    private enum State { Data, Open, EndOpen, Tag, BeforeName, Name, AfterName, BeforeValue, Quoted, Unquoted, AfterQuoted, Declaration, Cdata, Comment, Bang, Bogus, Raw }

    /// <summary>In diesen Elementen ist alles Text, bis genau ihr Ende kommt. In SVG und an manchen Stellen in Formularen gilt das nicht.</summary>
    private static readonly HashSet<string> RawElements = new(StringComparer.Ordinal) { "style", "title", "textarea", "xmp", "noembed", "noframes", "noscript" };

    /// <summary>Kodierungen, in denen jedes ASCII-Zeichen es selbst ist. In anderen kann harmloser Text zu Skript werden.</summary>
    private static readonly string[] PlainCharsets =
    [
        "utf-8", "utf8", "utf-16", "unicode", "us-ascii", "ascii", "iso-8859-", "iso8859-", "iso_8859-", "latin1", "windows-125", "windows-874", "cp125", "x-cp125", "gb2312", "gbk", "gb18030", "big5", "shift_jis", "shift-jis", "sjis", "x-sjis",
        "windows-31j", "euc-", "ks_c_5601", "koi8-", "macintosh", "tis-620", "ibm866",
    ];

    private readonly int _depth;
    private readonly StringBuilder _tag = new(KeptName);
    private readonly StringBuilder _name = new(KeptName);
    private readonly StringBuilder _value = new(KeptValue);
    private readonly StringBuilder _pending = new(KeptName);
    private readonly Dictionary<string, string> _meta = new(StringComparer.Ordinal);
    private State _state;
    private bool _ending;
    private char _quote;
    private bool _cut;
    private int _dashes;
    private bool _fresh;
    private string _raw = "";
    private HtmlCheck? _inner;

    /// <summary>Andere Lesarten, die an einem Element wie <c>style</c> begannen und an dessen Ende noch mitten in einem Tag standen.</summary>
    private List<HtmlCheck>? _behind;

    private HtmlCheck(int depth) => _depth = depth;

    /// <summary>Etwas Aktives ist gefunden; weiter zu lesen lohnt nicht.</summary>
    public bool Active { get; private set; }

    /// <summary>Die Seite hat zwei Lesarten, die ab einer Stelle ganz Verschiedenes zeigen. Aus Versehen entsteht das kaum.</summary>
    public bool Ambiguous { get; private set; }

    /// <summary>Etwas daran lässt sich hier nicht lesen, zum Beispiel eine unbekannte Zeichenkodierung.</summary>
    public bool Unclear { get; private set; }

    /// <summary>Liest die ganze Seite.</summary>
    public static HtmlCheck Run(FileContent content, TextKind kind, CancellationToken ct)
    {
        var check = new HtmlCheck(0);
        using var reader = TextProbe.Open(content, kind.Encoding);
        var buffer = new char[32 * 1024];
        int read;
        while (!check.Active && (read = reader.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var part = buffer.AsSpan(0, read);
            // Umschaltzeichen von ISO-2022-JP: Browser raten diese Kodierung, auch wenn sie nirgends steht
            check.Unclear |= part.Contains('\u001B');
            while (part.Length > 0 && !check.Active)
            {
                if (check._state == State.Data && check._behind is null)
                {
                    var next = part.IndexOf('<');
                    if (next < 0) break;
                    part = part[next..];
                }
                check.Feed(part[0]);
                part = part[1..];
            }
        }
        check.End();
        return check;
    }

    private void End()
    {
        foreach (var other in _behind ?? [])
        {
            other.End();
            // Bis zum Schluss kamen beide nicht wieder zusammen
            Unclear = true;
            Ambiguous |= other.Active || other.Ambiguous;
        }
        if (_inner is null) return;
        _inner.End();
        // Fehlt das Ende von <style> oder einem bedingten Kommentar, war alles dahinter nur in der einen Lesart Text
        Active |= _inner.Active;
        Ambiguous |= _inner.Ambiguous;
        Unclear |= _inner.Unclear;
    }

    private void Feed(char c)
    {
        Step(c);
        if (_behind is not null) Follow(c);
    }

    /// <summary>
    /// Führt die anderen Lesarten weiter. „a &lt; b“ in einem Textfeld ist in ihnen ein angefangenes Tag; meist endet es mit dem des Elements, und alles ist wieder gleich. Führt eine von ihnen
    /// vorher etwas aus, zeigt die Seite je nach Browser ganz Verschiedenes.
    /// </summary>
    private void Follow(char c)
    {
        for (var i = _behind!.Count - 1; i >= 0; i--)
        {
            var other = _behind[i];
            other.Feed(c);
            Ambiguous |= other.Active || other.Ambiguous;
            var together = _state == State.Data && other is { _state: State.Data, _behind: null };
            if (together) Unclear |= other.Unclear;
            if (together || other.Active) _behind.RemoveAt(i);
        }
        if (_behind.Count == 0) _behind = null;
    }

    private void Step(char c)
    {
        switch (_state)
        {
            case State.Data:
                if (c == '<') _state = State.Open;
                break;
            case State.Open:
                if (char.IsAsciiLetter(c)) StartTag(c, false);
                else if (c == '/') _state = State.EndOpen;
                else if (c == '!')
                {
                    _pending.Clear();
                    _state = State.Declaration;
                }
                else if (c == '?') _state = State.Bogus;
                else if (c != '<') _state = State.Data;
                break;
            case State.EndOpen:
                if (char.IsAsciiLetter(c)) StartTag(c, true);
                else _state = c == '>' ? State.Data : State.Bogus;
                break;
            case State.Tag:
                if (IsSpace(c) || c is '/' or '>') EndName(c);
                else Keep(_tag, c);
                break;
            case State.BeforeName:
                if (c == '>') CloseTag();
                else if (!IsSpace(c) && c != '/')
                {
                    _name.Clear();
                    Keep(_name, c);
                    _state = State.Name;
                }
                break;
            case State.Name:
                if (IsSpace(c) || c is '/' or '>' or '=')
                {
                    if (!_ending && MarkupRules.IsActiveAttribute(_name.ToString())) Active = true;
                    _state = State.AfterName;
                    AfterName(c);
                }
                else Keep(_name, c);
                break;
            case State.AfterName:
                AfterName(c);
                break;
            case State.BeforeValue:
                if (IsSpace(c)) break;
                _value.Clear();
                _cut = false;
                if (c == '>') CloseTag();
                else if (c is '"' or '\'') (_state, _quote) = (State.Quoted, c);
                else
                {
                    _state = State.Unquoted;
                    KeepValue(c);
                }
                break;
            case State.Quoted:
                if (c != _quote) KeepValue(c);
                else
                {
                    EndValue();
                    _state = State.AfterQuoted;
                }
                break;
            case State.Unquoted:
                if (!IsSpace(c) && c != '>') KeepValue(c);
                else
                {
                    EndValue();
                    _state = State.BeforeName;
                    if (c == '>') CloseTag();
                }
                break;
            case State.AfterQuoted:
                _state = State.BeforeName;
                Step(c);
                break;
            case State.Declaration:
                Declaration(c);
                break;
            case State.Cdata:
                Cdata(c);
                break;
            case State.Bogus:
                if (c == '>') _state = State.Data;
                break;
            case State.Comment or State.Bang:
                Comment(c);
                break;
            case State.Raw:
                Raw(c);
                break;
        }
    }

    private void StartTag(char c, bool ending)
    {
        _tag.Clear();
        _meta.Clear();
        Keep(_tag, c);
        (_state, _ending) = (State.Tag, ending);
    }

    private void EndName(char c)
    {
        var name = _tag.ToString();
        // „svg:script“ ist nur in XHTML ein Skript; dass die Datei nie so gelesen wird, weiß hier niemand
        if (!_ending && MarkupRules.IsActiveElement(name[(name.LastIndexOf(':') + 1)..])) Active = true;
        _state = State.BeforeName;
        if (c == '>') CloseTag();
    }

    private void AfterName(char c)
    {
        if (IsSpace(c)) return;
        if (c == '=') _state = State.BeforeValue;
        else
        {
            _state = State.BeforeName;
            Step(c);
        }
    }

    private void EndValue()
    {
        var value = MarkupRules.Decode(_value.ToString());
        var name = _name.ToString();
        if (_tag.Equals("meta")) _meta.TryAdd(name, value);
        if (MarkupRules.IsActiveValue(value) || MarkupRules.IsActiveAnimation(name, value)) Active = true;
        // Nur Füllstoff gelesen: Was dahinter kommt, ist nicht bekannt
        else if (_cut && value.Count(v => v > ' ' && !char.IsControl(v)) < MarkupRules.SchemeLength) Unclear = true;
    }

    private void CloseTag()
    {
        _state = State.Data;
        if (_ending) return;
        var name = _tag.ToString();
        if (name == "meta") Meta();
        if (name == "plaintext") Unclear = true;
        if (!RawElements.Contains(name)) return;
        _raw = name;
        _pending.Clear();
        _state = State.Raw;
        StartInner();
    }

    private void Meta()
    {
        if (_meta.TryGetValue("http-equiv", out var kind) && kind.Trim().Equals("refresh", StringComparison.OrdinalIgnoreCase)) Active = true;
        var charset = _meta.GetValueOrDefault("charset");
        if (charset is null && _meta.TryGetValue("content", out var content) && content.IndexOf("charset", StringComparison.OrdinalIgnoreCase) is var at and >= 0) charset = content[(at + 7)..].Trim(' ', '=', '"', '\'', '\t', '\r', '\n').Split(';')[0];
        if (charset is not null && charset.Trim() is { Length: > 0 } given && !PlainCharsets.Any(p => given.StartsWith(p, StringComparison.OrdinalIgnoreCase))) Unclear = true;
    }

    /// <summary>Hinter „&lt;!“: Kommentar, <c>[CDATA[</c>, sonst alles bis zum nächsten „&gt;“.</summary>
    private void Declaration(char c)
    {
        const string cdata = "[CDATA[";
        if (_pending.Length == 0 ? c == '-' : _pending.Length == 1 && c == '-' && _pending[0] == '-')
        {
            _pending.Append(c);
            if (_pending.Length < 2) return;
            _pending.Clear();
            (_state, _dashes, _fresh) = (State.Comment, 0, true);
        }
        else if (_pending.Length < cdata.Length && c == cdata[_pending.Length] && (_pending.Length == 0 || _pending[0] == '['))
        {
            _pending.Append(c);
            if (_pending.Length == cdata.Length) (_state, _dashes, _fresh) = (State.Cdata, 0, true);
        }
        else _state = c == '>' ? State.Data : State.Bogus;
    }

    /// <summary>In SVG reicht der Text bis „]]&gt;“, in HTML nur bis zum ersten „&gt;“. Verschieden ist das erst, wenn dazwischen Auszeichnungen beginnen.</summary>
    private void Cdata(char c)
    {
        if (c == '>' && _dashes >= 2) _state = State.Data;
        else if (c == '>') _fresh = false;
        else if (c == '<' && !_fresh) Ambiguous = true;
        _dashes = c == ']' ? _dashes + 1 : 0;
    }

    private void Comment(char c)
    {
        if (c == '>' && (_state == State.Bang || _dashes >= 2 || _fresh))
        {
            EndInner();
            _state = State.Data;
            return;
        }
        // „<!--[if …]>“: Outlook und der Internet Explorer lesen, was darin steht
        if (_inner is not null) FeedInner(c);
        else if (_pending.Length < 3 && c != '-')
        {
            _pending.Append(char.ToLowerInvariant(c));
            if (_pending.Equals("[if")) StartInner();
        }
        if (_state == State.Bang) (_state, _dashes) = (State.Comment, 0);
        if (c == '-')
        {
            _dashes++;
            return;
        }
        if (c == '!' && _dashes >= 2) _state = State.Bang;
        else (_dashes, _fresh) = (0, false);
    }

    /// <summary>Text eines Elements wie <c>style</c>. Daneben läuft die andere Lesart mit, in der darin Auszeichnungen stehen.</summary>
    private void Raw(char c)
    {
        if (_pending.Length > 0)
        {
            var at = _pending.Length;
            // „</name“, dann ein Zeichen, das den Namen beendet
            if (at == 1 && c == '/' || at >= 2 && at < _raw.Length + 2 && char.ToLowerInvariant(c) == _raw[at - 2])
            {
                _pending.Append(c);
                return;
            }
            if (at == _raw.Length + 2 && (IsSpace(c) || c is '/' or '>'))
            {
                EndInner();
                StartTag(_raw[0], true);
                _tag.Clear().Append(_raw);
                _state = State.BeforeName;
                Step(c);
                return;
            }
            var text = _pending.ToString();
            _pending.Clear();
            foreach (var kept in text) FeedInner(kept);
        }
        if (c == '<') _pending.Append(c);
        else FeedInner(c);
    }

    private void StartInner()
    {
        if (_depth >= DeepestInner) Unclear = true;
        else _inner = new HtmlCheck(_depth + 1);
    }

    private void FeedInner(char c)
    {
        if (_inner is null) return;
        _inner.Feed(c);
    }

    /// <summary>Beide Lesarten treffen sich hier wieder, wenn auch die andere gerade in gewöhnlichem Text steht; sonst läuft sie weiter mit. Was sie bis dahin fand, zählt.</summary>
    private void EndInner()
    {
        if (_inner is not { } inner) return;
        _inner = null;
        Active |= inner.Active;
        Unclear |= inner.Unclear;
        Ambiguous |= inner.Ambiguous;
        if (_state != State.Raw || inner.Active || inner is { _state: State.Data, _behind: null }) return;
        // Der Anfang des Endes („</style“) steht schon da
        for (var i = 0; i < _pending.Length; i++) inner.Feed(_pending[i]);
        _behind ??= [];
        if (_behind.Count < MostBehind) _behind.Add(inner);
        else Ambiguous = true;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static void Keep(StringBuilder text, char c)
    {
        if (text.Length < KeptName) text.Append(char.ToLowerInvariant(c));
    }

    private void KeepValue(char c)
    {
        if (c < ' ') return;
        // Leerraum am Anfang zählt nicht mit, sonst schöbe er das Wesentliche hinaus
        if (c == ' ' && _value.Length == 0) return;
        if (_value.Length < KeptValue) _value.Append(c);
        else _cut = true;
    }
}
