// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection;

/// <summary>Eine Datei, während ihr Typ bestimmt und ihr Inhalt zerlegt wird.</summary>
internal sealed class ExaminedFile(Examination examination, string name, string extension, FileTypeInfo? claimed, FileContent content, string path, Surroundings around, CustomFileType? custom)
{
    public Examination Examination => examination;
    public FindingList Findings => examination.Findings;
    public string Name => name;
    public string Extension => extension;

    /// <summary>Typ, den die Endung verspricht.</summary>
    public FileTypeInfo? Claimed => claimed;

    private string ShownExtension => extension.Length == 0 ? "–" : extension;

    public FileContent Content => content;
    public string Path => path;

    /// <summary>Eine Ebene tiefer, für das, was in dieser Datei steckt.</summary>
    public Surroundings Enter() => examination.Enter(around, path, custom?.Container is null ? null : custom.Name);

    /// <summary>
    /// Der Typ steht fest: mit Endung, Strecke und Betreiberregeln vergleichen, dann den Inhalt untersuchen. Der Inhalt wird auch dann untersucht, wenn schon
    /// etwas sperrt, damit der Absender alles auf einmal erfährt.
    /// </summary>
    public string Decide(string type, Action? inspect = null)
    {
        var info = FileTypes.Find(type)!;
        // Programme bleiben Programme, auch unter der Endung eines eigenen Typs
        if (info.Group == FileTypeGroup.Program || claimed?.Group == FileTypeGroup.Program) Findings.Add(FindingIds.ProgramExecutable, examination.Executable, path, ("actual", Examination.TypeKey(info.Group == FileTypeGroup.Program ? type : claimed!.Id)));
        if (info.Group == FileTypeGroup.Script && claimed?.Group != FileTypeGroup.Script) Findings.Add(FindingIds.ProgramScript, examination.Executable, path, ("extension", ShownExtension));

        var result = type;
        if (custom is not null)
        {
            result = custom.Id;
            if (!FitsContainer(custom.Container, type)) Findings.Add(FindingIds.TypeCustomContainer, Verdict.Blocked, path, ("name", custom.Name), ("expected", Examination.TypeKey(custom.Container!)));
            else if (info.Group is not (FileTypeGroup.Program or FileTypeGroup.Script)) Findings.Add(FindingIds.TypeCustom, Verdict.Notice, path, ("name", custom.Name));
        }
        else CompareExtension(info);

        CheckAllowed(result, custom?.Name ?? Examination.TypeKey(type));
        if (!info.Inspected && custom is null) Findings.Add(FindingIds.TypeUnsupported, Verdict.Unchecked, path, ("actual", Examination.TypeKey(type)));
        inspect?.Invoke();
        return result;
    }

    /// <summary>Kein bekannter Aufbau.</summary>
    public string? Unknown()
    {
        if (custom is not null)
        {
            if (custom.Container is not null) Findings.Add(FindingIds.TypeCustomContainer, Verdict.Blocked, path, ("name", custom.Name), ("expected", Examination.TypeKey(custom.Container)));
            else Findings.Add(FindingIds.TypeCustom, Verdict.Notice, path, ("name", custom.Name));
            CheckAllowed(custom.Id, custom.Name);
            return custom.Id;
        }
        if (claimed?.Group == FileTypeGroup.Program)
        {
            Findings.Add(FindingIds.ProgramExecutable, examination.Executable, path, ("actual", Examination.TypeKey(claimed.Id)));
            Findings.Add(FindingIds.TypeNotAsNamed, Verdict.Unchecked, path, ("expected", Examination.TypeKey(claimed.Id)));
            return claimed.Id;
        }
        // Schon als Skript gemeldet; einen festen Aufbau haben .chm oder .pyc hier nicht
        if (claimed?.Group == FileTypeGroup.Script)
        {
            CheckAllowed(claimed.Id, Examination.TypeKey(claimed.Id));
            return claimed.Id;
        }
        if (around.Custom is not null) Findings.Add(FindingIds.TypeOpaque, Verdict.Notice, path, ("name", around.Custom));
        else if (claimed is not null) Findings.Add(FindingIds.TypeNotAsNamed, Verdict.Blocked, path, ("expected", Examination.TypeKey(claimed.Id)));
        else Findings.Add(FindingIds.TypeUnknown, Verdict.Unchecked, path, ("extension", ShownExtension));
        if (around.Custom is null) CheckAllowed("", Examination.TypeKey("unknown"));
        return null;
    }

    /// <summary>Text, der nicht den Aufbau hat, den seine Endung verspricht.</summary>
    public string? NotAsNamed(string type)
    {
        if (custom is not null) return Unknown();
        Findings.Add(FindingIds.TypeNotAsNamed, around.Custom is null ? Verdict.Blocked : Verdict.Notice, path, ("expected", Examination.TypeKey(type)));
        return null;
    }

    private void CompareExtension(FileTypeInfo info)
    {
        if (info.Extensions.Contains(extension)) return;
        if (claimed is null || around.Custom is not null)
        {
            Findings.Add(FindingIds.TypeExtension, Verdict.Notice, path, ("extension", ShownExtension), ("actual", Examination.TypeKey(info.Id)));
            return;
        }
        Findings.Add(FindingIds.TypeMismatch, Verdict.Blocked, path, ("expected", Examination.TypeKey(claimed.Id)), ("actual", Examination.TypeKey(info.Id)));
    }

    private void CheckAllowed(string id, string shown)
    {
        var allowed = examination.Policy.AllowedTypes;
        // Bestandteile eines erlaubten eigenen Typs muss niemand einzeln aufzählen
        if (allowed.Count == 0 || around.Custom is not null || allowed.Contains(id, StringComparer.Ordinal)) return;
        Findings.Add(FindingIds.TypeNotAllowed, Verdict.Blocked, path, ("actual", shown));
    }

    private static bool FitsContainer(string? container, string type) => container is null || container == type || container switch
    {
        "zip" => type is "docx" or "docm" or "xlsx" or "xlsm" or "xlsb" or "pptx" or "pptm" or "vsdx" or "vsdm" or "odt" or "ods" or "odp" or "odg" or "odf" or "java" or "package",
        "ole" => type is "doc" or "xls" or "ppt" or "msi",
        "xml" => type is "l5x" or "svg",
        _ => false,
    };
}
