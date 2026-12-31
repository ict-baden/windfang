// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Names;

/// <summary>Regeln für einen Dateinamen ohne Ordner: Er muss unter Windows gültig sein und darf nicht täuschen.</summary>
internal static class NameRules
{
    /// <summary>Längster Name; ext4 zählt Byte, NTFS Zeichen.</summary>
    public const int Longest = 255;

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>Prüft einen Namen und meldet alles, was auffällt.</summary>
    public static void Check(string name, string path, FindingList findings)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            findings.Add(FindingIds.NameEmpty, Verdict.Blocked, path);
            return;
        }

        var (control, bidi, invisible) = (false, false, false);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (IsBidi(c)) bidi = true;
            else if (!char.IsSurrogate(c) || !char.IsSurrogatePair(name, i))
            {
                switch (char.GetUnicodeCategory(c))
                {
                    case UnicodeCategory.Control: control = true; break;
                    case UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                        or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator: invisible = true; break;
                }
            }
            else
            {
                if (CharUnicodeInfo.GetUnicodeCategory(char.ConvertToUtf32(c, name[i + 1])) is UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned) invisible = true;
                i++;
            }
        }
        if (bidi) findings.Add(FindingIds.NameBidi, Verdict.Blocked, path);
        if (control) findings.Add(FindingIds.NameControl, Verdict.Blocked, path);
        if (invisible) findings.Add(FindingIds.NameInvisible, Verdict.Blocked, path);

        var forbidden = string.Join(' ', name.Where(c => "<>:\"/\\|?*".Contains(c, StringComparison.Ordinal)).Distinct());
        if (forbidden.Length > 0) findings.Add(FindingIds.NameForbidden, Verdict.Blocked, path, ("characters", forbidden));
        if (name[^1] is '.' || char.IsWhiteSpace(name[^1])) findings.Add(FindingIds.NameTrailing, Verdict.Blocked, path);
        // Windows schaut nur auf den Teil vor dem ersten Punkt und übersieht Leerzeichen davor
        var stem = name.Split('.', 2)[0].TrimEnd(' ');
        if (Reserved.Contains(stem)) findings.Add(FindingIds.NameReserved, Verdict.Blocked, path, ("name", stem));
        if (name.Length > Longest || Encoding.UTF8.GetByteCount(name) > Longest) findings.Add(FindingIds.NameLong, Verdict.Blocked, path, ("limit", Longest));

        var extension = Extension(name);
        // Bibliotheken heißen gern „Hersteller.Json.dll“ und starten nicht per Doppelklick
        if (extension is "exe" or "com" or "scr" or "cpl" or "msi" || FileTypes.ByExtension(extension)?.Group == FileTypeGroup.Script)
        {
            var before = name[..Math.Max(0, name.TrimEnd('.', ' ').LastIndexOf('.'))].TrimEnd();
            if (FileTypes.ByExtension(Extension(before))?.Group is FileTypeGroup.Document or FileTypeGroup.Image or FileTypeGroup.Text)
                findings.Add(FindingIds.NameDoubleExtension, Verdict.Blocked, path, ("extension", extension));
        }

        if (HasSpaceRun(name)) findings.Add(FindingIds.NameSpaces, Verdict.Notice, path);
        if (MixesScripts(name)) findings.Add(FindingIds.NameMixedScripts, Verdict.Notice, path);
        if (HasLookalikes(name)) findings.Add(FindingIds.NameFullwidth, Verdict.Notice, path);
    }

    /// <summary>Endung ohne Punkt, klein geschrieben; leer ohne Endung. Punkte und Leerzeichen am Ende zählen nicht, so wie unter Windows.</summary>
    public static string Extension(string name)
    {
        var trimmed = name.AsSpan().TrimEnd(". ");
        var dot = trimmed.LastIndexOf('.');
        return dot < 0 ? "" : trimmed[(dot + 1)..].ToString().ToLowerInvariant();
    }

    internal static bool IsBidi(char c) => c is '\u202A' or '\u202B' or '\u202C' or '\u202D' or '\u202E' or '\u2066' or '\u2067' or '\u2068' or '\u2069' or '\u200E' or '\u200F' or '\u061C';

    private static bool HasSpaceRun(string name)
    {
        var run = 0;
        foreach (var c in name)
        {
            run = char.IsWhiteSpace(c) ? run + 1 : 0;
            if (run >= 5) return true;
        }
        return false;
    }

    private static bool MixesScripts(string name)
    {
        var word = Script.None;
        foreach (var c in name)
        {
            var script = ScriptOf(c);
            if (script == Script.None)
            {
                if (!char.IsLetterOrDigit(c)) word = Script.None;
                continue;
            }
            if (word != Script.None && word != script) return true;
            word = script;
        }
        return false;
    }

    /// <summary>Nur Schriften, deren Buchstaben lateinischen gleichen. µ und Ω als Einheiten zählen nicht.</summary>
    private static Script ScriptOf(char c) => c switch
    {
        'µ' or '\u2126' or 'Ω' or 'μ' or 'Δ' => Script.None,
        (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '\u00C0' and <= '\u024F' and not '×' and not '÷') or (>= '\u1E00' and <= '\u1EFF') => Script.Latin,
        (>= '\u0370' and <= '\u03FF') or (>= '\u1F00' and <= '\u1FFF') => Script.Greek,
        (>= '\u0400' and <= '\u052F') or (>= '\u1C80' and <= '\u1C8F') or (>= '\u2DE0' and <= '\u2DFF') or (>= '\uA640' and <= '\uA69F') => Script.Cyrillic,
        >= '\u0530' and <= '\u058F' => Script.Armenian,
        (>= '\u13A0' and <= '\u13FF') or (>= '\uAB70' and <= '\uABBF') => Script.Cherokee,
        _ => Script.None,
    };

    private static bool HasLookalikes(string name)
    {
        foreach (var rune in name.EnumerateRunes())
        {
            if (rune.Value is (>= 0xFF01 and <= 0xFF5E) or (>= 0xFE50 and <= 0xFE6B) or (>= 0x1D400 and <= 0x1D7FF) or (>= 0x2024 and <= 0x2026)
                or 0x2044 or 0x2215 or 0x29F8 or 0x2236 or 0xA789 or 0x3002) return true;
        }
        return false;
    }

    private enum Script { None, Latin, Greek, Cyrillic, Armenian, Cherokee }
}
