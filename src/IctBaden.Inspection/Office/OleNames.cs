// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Office;

/// <summary>Namen der Ströme, die Word, Excel, PowerPoint und LibreOffice in alten Dokumenten selbst anlegen, auch für eingebettete Objekte. Alles andere hat jemand dazugelegt.</summary>
internal static class OleNames
{
    private static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        // Word, Excel, PowerPoint
        "WordDocument", "0Table", "1Table", "Data", "Workbook", "Book", "User Names", "Revision Log", "XCB", "Ctls", "List Data", "PowerPoint Document", "Current User", "Pictures", "encryption", "_signatures",
        // Eingebettete Objekte und Steuerelemente
        "\u0001CompObj", "\u0001Ole", "\u0003ObjInfo", "\u0003LinkInfo", "\u0003EPRINT", "\u0003PRINT", "\u0003META", "\u0003PIC", "\u0003OCXNAME", "OCXNAME", "OCXDATA", "\u0003OCXDATA", "\u0003VBFrame", "contents", "Equation Native",
    };

    /// <summary>Ordner, deren Ströme durchnummeriert sind: Zwischenspeicher von Pivot-Tabellen, Signaturen.</summary>
    private static readonly HashSet<string> Numbered = new(StringComparer.OrdinalIgnoreCase) { "_SX_DB_CUR", "_SX_DB", "_xmlsignatures" };

    private static readonly HashSet<string> MacroFolders = new(StringComparer.OrdinalIgnoreCase) { "Macros", "VBA", "_VBA_PROJECT", "_VBA_PROJECT_CUR" };

    public static bool IsKnown(CompoundEntry entry)
    {
        var name = entry.Name;
        if (Known.Contains(name)) return true;
        // Sammlungen von Eigenschaften (Titel, Verfasser) und Vorschaubilder eines Objekts
        if (name.StartsWith('\u0005') || name.StartsWith("\u0002OlePres", StringComparison.Ordinal) && Digits(name.AsSpan(8))) return true;
        if (entry.Folder is { } folder && Numbered.Contains(folder.Name) && name.All(char.IsAsciiHexDigit)) return true;
        // Eigenes XML, in alten Dateien je Teil in einem Ordner mit frei gewähltem Namen
        return name is "Item" or "Properties" && entry.Folder?.Folder is { Name: "MsoDataStore" };
    }

    /// <summary>Gehört zu einem Makroprojekt. Module und Formulare darin heißen, wie ihr Verfasser will.</summary>
    public static bool IsMacroPart(CompoundEntry entry) => entry.Folders().Any(f => MacroFolders.Contains(f.Name));

    /// <summary>Name für Befunde: Steuerzeichen am Anfang sind nur Kennzeichen von OLE.</summary>
    public static string Shown(string name) => string.Concat(name.Where(c => !char.IsControl(c))) is { Length: > 0 } shown ? shown : "stream";

    private static bool Digits(ReadOnlySpan<char> text) => !text.ContainsAnyExceptInRange('0', '9');
}
