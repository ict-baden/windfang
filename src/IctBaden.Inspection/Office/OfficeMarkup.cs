// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;

namespace IctBaden.Inspection.Office;

/// <summary>
/// Liest einen XML-Teil eines Office-Dokuments mit, Knoten für Knoten, und merkt sich, was darin etwas ausführt oder nachlädt. Es zählt der Inhalt, nicht der Name des Teils; dieselben Regeln
/// gelten für Dokumente im ZIP und für solche, die als eine XML-Datei gespeichert sind.
/// </summary>
internal sealed class OfficeMarkup(bool openDocument)
{
    private const int KeptCommands = 1 << 20;

    private readonly StringBuilder _commands = new();
    private readonly Stack<Field> _fields = new();
    private readonly StringBuilder _formula = new();
    private bool _inCommand;
    private bool _inFormula;

    public bool IsOpenDocument => openDocument;

    /// <summary>DDE-Befehl in einem Feld, einer Formel oder einer Verknüpfung.</summary>
    public bool Dde { get; private set; }

    /// <summary>Der Name eines Feldbefehls entsteht erst beim Öffnen; welcher es ist, steht nirgends.</summary>
    public bool ComputedCommand { get; private set; }

    public bool HiddenSheet { get; private set; }

    public bool Encrypted { get; private set; }

    public bool Macros { get; private set; }

    public bool Control { get; private set; }

    /// <summary>Beziehungen zu anderen Teilen und nach außen.</summary>
    public List<(string Kind, string Target, bool External)> Relations { get; } = [];

    /// <summary>Nimmt den nächsten Knoten auf.</summary>
    public void Visit(XmlReader reader)
    {
        switch (reader.NodeType)
        {
            case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace when _inCommand || _inFormula:
                var text = reader.Value;
                if (_inFormula) _formula.Append(text);
                else Command(text);
                break;
            case XmlNodeType.EndElement:
                if (_inFormula)
                {
                    Dde |= IsDdeFormula(_formula.ToString());
                    _formula.Clear();
                }
                _inCommand = _inFormula = false;
                break;
            case XmlNodeType.Element:
                Element(reader);
                break;
        }
    }

    /// <summary>Wertet die gesammelten Feldbefehle aus.</summary>
    public void Finish() => Dde |= IsDdeCommand(_commands.ToString());

    private void Element(XmlReader reader)
    {
        var name = reader.LocalName;
        switch (name)
        {
            // Word verteilt einen Feldbefehl gern auf mehrere Stücke
            case "instrText": _inCommand = !reader.IsEmptyElement; break;
            case "fldSimple":
                _commands.Append('\n');
                Command(reader.GetAttribute("instr", reader.NamespaceURI) ?? "");
                _commands.Append('\n');
                break;
            case "fldChar": FieldMark(reader.GetAttribute("fldCharType", reader.NamespaceURI)); break;
            case "f" or "definedName" or "formula": _inFormula = !reader.IsEmptyElement; break;
            case "ddeLink" or "dde-source" or "dde-link" or "dde-connection-decl": Dde = true; break;
            case "sheet" when reader.GetAttribute("state") == "veryHidden": HiddenSheet = true; break;
            case "encryption-data": Encrypted = true; break;
            case "Relationship":
                var kind = reader.GetAttribute("Type") ?? "";
                Relations.Add((kind[(kind.LastIndexOf('/') + 1)..].ToLowerInvariant(), reader.GetAttribute("Target") ?? "", string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)));
                break;
            // Im XML von Word 2003 steht die Vorlage gleich hier, sonst in einer Beziehung
            case "attachedTemplate" when reader.GetAttribute("val", reader.NamespaceURI) is { Length: > 0 } template: Relations.Add(("attachedtemplate", template, true)); break;
            case "ocx": Control = true; break;
            case "module" or "source-code" or "VBProjectData" when openDocument || name == "VBProjectData": Macros = true; break;
            case "applet" or "plugin" when openDocument: Control = true; break;
        }
        for (var more = reader.MoveToFirstAttribute(); more; more = reader.MoveToNextAttribute())
        {
            switch (reader.LocalName)
            {
                case "Formula" or "formula" or "RefersTo": Dde |= IsDdeFormula(reader.Value); break;
                case "macrosPresent" when IsYes(reader.Value): Macros = true; break;
                case "ocxPresent" when IsYes(reader.Value): Control = true; break;
                // Ein Klick oder das Öffnen startet ein Makro, vielleicht eines, das auf dem Rechner schon liegt
                case "href" when openDocument && (reader.Value.StartsWith("vnd.sun.star.script:", StringComparison.OrdinalIgnoreCase) || reader.Value.StartsWith("macro:", StringComparison.OrdinalIgnoreCase)): Macros = true; break;
            }
        }
        reader.MoveToElement();
    }

    private static bool IsYes(string value) => value.Trim() is "yes" or "true" or "1" or "on";

    private void Command(string text)
    {
        if (_commands.Length < KeptCommands) _commands.Append(text);
        else ComputedCommand = true;
        if (_fields.TryPeek(out var field)) field.HasText |= !string.IsNullOrWhiteSpace(text);
    }

    private void FieldMark(string? kind)
    {
        _commands.Append('\n');
        switch (kind)
        {
            case "begin":
                // „{ { QUOTE … } … }“: Der Befehl selbst ist das Ergebnis eines Feldes
                if (_fields.TryPeek(out var outer) && !outer.HasText && !outer.HasResult) ComputedCommand = true;
                if (_fields.Count < 1000) _fields.Push(new Field());
                break;
            case "separate":
                if (_fields.TryPeek(out var field)) field.HasResult = true;
                break;
            case "end":
                _fields.TryPop(out _);
                break;
        }
    }

    /// <summary>Feldbefehle beginnen mit ihrem Namen; Anführungszeichen dazwischen übergeht Word.</summary>
    private static bool IsDdeCommand(string commands)
    {
        foreach (var command in commands.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var word = command.TrimStart('"', ' ').Split((char[])[' ', '\t', '"'], 2)[0];
            if (word.Equals("DDE", StringComparison.OrdinalIgnoreCase) || word.Equals("DDEAUTO", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary><c>programm|thema!eintrag</c> außerhalb von Zeichenketten, oder die Funktion DDE von OpenDocument.</summary>
    internal static bool IsDdeFormula(string formula)
    {
        if (!formula.Contains('|') && !formula.Contains("DDE", StringComparison.OrdinalIgnoreCase)) return false;
        var plain = new StringBuilder(formula.Length);
        var quoted = false;
        foreach (var c in formula)
        {
            if (c == '"') quoted = !quoted;
            else if (!quoted) plain.Append(c);
        }
        var text = plain.ToString();
        var bar = text.IndexOf('|');
        if (bar > 0 && text.IndexOf('!', bar) > 0) return true;
        for (int at = 0; (at = text.IndexOf("DDE", at, StringComparison.OrdinalIgnoreCase)) >= 0; at += 3)
        {
            if ((at == 0 || !char.IsLetterOrDigit(text[at - 1]) && text[at - 1] is not ('.' or '_')) && text.AsSpan(at + 3).TrimStart().StartsWith("(")) return true;
        }
        return false;
    }

    private sealed class Field
    {
        public bool HasText { get; set; }
        public bool HasResult { get; set; }
    }
}
