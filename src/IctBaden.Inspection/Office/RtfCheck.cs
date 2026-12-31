// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Office;

/// <summary>RTF: sucht Steuerwörter für eingebettete Objekte, nachgeladene Vorlagen und DDE.</summary>
internal static class RtfCheck
{
    public static void Run(ExaminedFile file)
    {
        var (objects, dde) = (false, false);
        StringBuilder? template = null;
        var inTemplate = false;
        var word = new StringBuilder(64);
        var recent = new StringBuilder(64);
        var buffer = new byte[64 * 1024];
        var inWord = false;
        // Feldbefehle dürfen durch Gruppen und Steuerwörter zerteilt sein; verglichen wird nur der sichtbare Text
        for (long at = 0; at < file.Content.Length;)
        {
            file.Examination.Cancelled.ThrowIfCancellationRequested();
            var read = file.Content.Read(at, buffer);
            at += read;
            foreach (var b in buffer.AsSpan(0, read))
            {
                var c = (char)b;
                if (inTemplate)
                {
                    if (c is '}' or '{' || template!.Length >= 300) inTemplate = false;
                    else template.Append(c);
                }
                if (inWord)
                {
                    if (char.IsAsciiLetter(c) && word.Length < 32)
                    {
                        word.Append(char.ToLowerInvariant(c));
                        continue;
                    }
                    inWord = false;
                    switch (word.ToString())
                    {
                        case "objdata" or "objocx" or "objemb" or "objupdate" or "objautlink" or "objlink": objects = true; break;
                        case "template":
                            (template, inTemplate) = (new StringBuilder(), true);
                            if (c is not (' ' or '}')) template.Append(c);
                            break;
                        case "fldinst": recent.Clear(); break;
                    }
                }
                if (c == '\\')
                {
                    inWord = true;
                    word.Clear();
                }
                else if (char.IsAsciiLetter(c))
                {
                    if (recent.Length >= 32) recent.Remove(0, 16);
                    recent.Append(char.ToLowerInvariant(c));
                    if (c is 'E' or 'e' or 'O' or 'o') dde |= Ends(recent, "ddeauto");
                }
                else if (c == ' ') dde |= recent.Length == 3 && Ends(recent, "dde");
            }
        }
        var active = file.Examination.Active;
        // Was in dem Objekt steckt, sieht hier niemand an; auch wo aktive Inhalte erlaubt sind, ist es deshalb nicht geprüft
        if (objects) file.Findings.Add(FindingIds.OfficeOle, active == Verdict.Notice ? Verdict.Unchecked : active, file.Path);
        // Word schreibt die eigene Vorlage („C:\\…\\Normal.dotm“) in jede RTF; nur eine fremde lädt etwas nach
        var target = template?.ToString().Trim().Replace("\\\\", "\\", StringComparison.Ordinal);
        if (!string.IsNullOrEmpty(target)) file.Findings.Add(OfficePackage.IsLocal(target) ? FindingIds.OfficeLink : FindingIds.OfficeExternal, OfficePackage.IsLocal(target) ? Verdict.Notice : active, file.Path, ("target", target));
        if (dde) file.Findings.Add(FindingIds.OfficeDde, active, file.Path);
    }

    private static bool Ends(StringBuilder text, string word)
    {
        if (text.Length < word.Length) return false;
        for (var i = 0; i < word.Length; i++) if (text[text.Length - word.Length + i] != word[i]) return false;
        return true;
    }
}
