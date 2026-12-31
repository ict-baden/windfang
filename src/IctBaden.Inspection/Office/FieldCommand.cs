// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Office;

/// <summary>
/// Name eines Feldbefehls, Zeichen für Zeichen gelesen: Leerraum und Anführungszeichen davor zählen nicht, wie viele es auch sind. Was hinter dem Namen steht, spielt keine Rolle. Dieselben
/// Regeln gelten für .docx, .doc und .rtf.
/// </summary>
internal sealed class FieldCommand
{
    private const int LongestName = 64;

    /// <summary>Steht für ein Feld, dessen Befehl schon gelesen ist.</summary>
    public static readonly FieldCommand Finished = new() { IsDone = true };

    private readonly char[] _name = new char[LongestName];
    private int _length;

    /// <summary>Der Name ist zu Ende; alles Weitere sind seine Angaben.</summary>
    public bool IsDone { get; private set; }

    /// <summary>Bis hierher kam nur Leerraum.</summary>
    public bool IsEmpty => _length == 0;

    /// <summary>DDE oder DDEAUTO: Das Feld startet ein anderes Programm.</summary>
    public bool IsDde
    {
        get
        {
            var name = _name.AsSpan(0, _length);
            // „ddeWerte“ wäre eine Textmarke; hinter DDEAUTO wird darauf nicht gewettet
            return name.StartsWith("DDE", StringComparison.OrdinalIgnoreCase) && (name.Length == 3 || !char.IsLetterOrDigit(name[3]) && name[3] != '_' || name[3..].StartsWith("AUTO", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>Im Namen stehen unsichtbare oder fremde Zeichen. Alle Befehle bestehen aus einfachen Buchstaben; was ein Programm daraus macht, ist offen.</summary>
    public bool IsOdd => _name.AsSpan(0, _length).ContainsAnyExceptInRange('!', '~');

    public void Add(char c)
    {
        if (IsDone) return;
        var gap = IsGap(c);
        if (gap && _length == 0) return;
        if (gap || c == '\\' && _length > 0 || _length == LongestName) IsDone = true;
        else _name[_length++] = c;
    }

    /// <summary>Leerraum oder Anführungszeichen; vor dem Namen übergeht Word beides.</summary>
    public static bool IsGap(char c) => char.IsWhiteSpace(c) || c is '"' or '“' or '”' or '„';

    /// <summary>Beginnt dieser Text mit einem DDE-Befehl?</summary>
    public static bool StartsDde(ReadOnlySpan<char> text)
    {
        var command = new FieldCommand();
        foreach (var c in text)
        {
            command.Add(c);
            if (command.IsDone) break;
        }
        return command.IsDde;
    }
}
