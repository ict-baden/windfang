// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Names;

namespace IctBaden.Inspection.Archives;

/// <summary>
/// Namen in Archiven: Jeder Teil folgt den Regeln für Dateinamen, der ganze Pfad bleibt im Zielordner, und keine zwei Einträge meinen unter Windows dieselbe Datei.
/// </summary>
internal sealed class ArchiveNames(FindingList findings, Surroundings around)
{
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Prüft einen Eintrag und liefert seinen Dateinamen; <c>null</c>, wenn der Pfad unbrauchbar ist.</summary>
    public string? Check(string entry, bool folder)
    {
        var path = around.Of(entry);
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
        for (var slash = unique.IndexOf('/'); slash >= 0; slash = unique.IndexOf('/', slash + 1))
        {
            var parent = unique[..slash];
            clash |= _files.Contains(parent);
            _folders.Add(parent);
        }
        if (folder) _folders.Add(unique);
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
