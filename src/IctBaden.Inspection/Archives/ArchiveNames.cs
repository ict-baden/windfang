// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Names;

namespace IctBaden.Inspection.Archives;

/// <summary>
/// Namen in Archiven: Jeder Teil folgt den Regeln für Dateinamen, der ganze Pfad bleibt im Zielordner, und keine zwei Einträge meinen unter Windows dieselbe Datei.
/// </summary>
internal sealed class ArchiveNames(FindingList findings, Surroundings around)
{
    /// <summary>Längster Pfad. Windows öffnet ohne Weiteres nur 260 Zeichen; jeder weitere Ordner kostet hier Zeit und Speicher.</summary>
    public const int LongestPath = 1024;

    /// <summary>Tiefster Ordner.</summary>
    public const int DeepestFolder = 64;

    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Prüft einen Eintrag und liefert seinen Dateinamen; <c>null</c>, wenn der Pfad unbrauchbar ist.</summary>
    public string? Check(string entry, bool folder)
    {
        var path = around.Of(entry);
        // Zuerst die Länge: Alles Weitere rechnet je Ordner
        if (entry.Length > LongestPath || entry.AsSpan().Count('/') > DeepestFolder)
        {
            findings.Add(FindingIds.ArchivePathLong, Verdict.Blocked, path, ("limit", LongestPath));
            return null;
        }
        var trimmed = folder ? entry.TrimEnd('/') : entry;
        if (trimmed.StartsWith("./", StringComparison.Ordinal)) trimmed = trimmed[2..];
        // „./“ steht in TAR für den Ordner selbst
        if (folder && trimmed is "." or "") return "";
        var parts = trimmed.Split('/');
        if (trimmed.Length == 0 || trimmed[0] == '/' || trimmed.Contains('\\') || trimmed.Contains('\0') || trimmed.Length > 1 && trimmed[1] == ':' || parts.Any(p => p is "" or "." or ".."))
        {
            findings.Add(FindingIds.ArchivePath, Verdict.Blocked, path);
            return null;
        }
        foreach (var part in parts) NameRules.Check(part, path, findings);

        var unique = Normalized(trimmed);
        var clash = folder ? _files.Contains(unique) : !_files.Add(unique) || _folders.Contains(unique);
        if (folder) _folders.Add(unique);
        // Von unten nach oben und nur bis zum ersten bekannten Ordner: Was über ihm liegt, ist schon geprüft
        var files = _files.GetAlternateLookup<ReadOnlySpan<char>>();
        var folders = _folders.GetAlternateLookup<ReadOnlySpan<char>>();
        for (var parent = unique.AsSpan(); parent.LastIndexOf('/') is var slash and >= 0;)
        {
            parent = parent[..slash];
            clash |= files.Contains(parent);
            if (!folders.Add(parent)) break;
        }
        if (clash) findings.Add(FindingIds.ArchiveDuplicate, Verdict.Blocked, path);
        return parts[^1];
    }

    /// <summary>„ü“ gibt es als ein Zeichen und als zwei. Halbe Zeichen lassen sich nicht umformen; sie sind schon gemeldet.</summary>
    private static string Normalized(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i])) continue;
            if (!char.IsSurrogatePair(text, i)) return text;
            i++;
        }
        return text.Normalize(NormalizationForm.FormC);
    }
}
