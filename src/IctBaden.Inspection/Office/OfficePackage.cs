// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;
using IctBaden.Inspection.Archives;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;
using IctBaden.Inspection.Text;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Office;

/// <summary>
/// Dokumente im ZIP-Behälter: Office ab 2007, Visio und OpenDocument. Es wird gesagt, was darin steckt, nie bewertet, ob ein Makro harmlos ist.
/// </summary>
internal sealed class OfficePackage
{
    private const string ContentTypes = "[Content_Types].xml";
    private const int LongestTypeList = 16 << 20;

    /// <summary>Haupttypen, wie sie in <c>[Content_Types].xml</c> stehen.</summary>
    private static readonly (string Prefix, string Type, string? Macro)[] MainTypes =
    [
        ("application/vnd.openxmlformats-officedocument.wordprocessingml.", "docx", null),
        ("application/vnd.openxmlformats-officedocument.spreadsheetml.", "xlsx", null),
        ("application/vnd.openxmlformats-officedocument.presentationml.", "pptx", null),
        ("application/vnd.ms-word.", "docm", null),
        ("application/vnd.ms-excel.", "xlsm", null),
        ("application/vnd.ms-powerpoint.", "pptm", null),
        ("application/vnd.ms-visio.", "vsdx", "vsdm"),
    ];

    private readonly ZipFile _zip;
    private readonly ExaminedFile _file;
    private readonly FindingList _findings;
    private readonly HashSet<string> _sheetMacros;
    private readonly bool _openDocument;
    private Surroundings? _inside;

    private OfficePackage(ZipFile zip, string type, HashSet<string> sheetMacros, bool openDocument)
    {
        _zip = zip;
        _file = zip.File;
        _findings = zip.File.Findings;
        Type = type;
        _sheetMacros = sheetMacros;
        _openDocument = openDocument;
    }

    /// <summary>Kennung des Dokumenttyps.</summary>
    public string Type { get; }

    /// <summary>Typ laut Endung, wenn sie zu einem Dokument dieser Art gehört.</summary>
    public static string? TypeByExtension(FileTypeInfo? claimed) => claimed?.Id is "docx" or "docm" or "xlsx" or "xlsm" or "xlsb" or "pptx" or "pptm" or "vsdx" or "vsdm" or "odt" or "ods" or "odp" ? claimed.Id : null;

    /// <summary>Erkennt das Dokument an seinen Angaben; <c>null</c> für ein gewöhnliches ZIP.</summary>
    public static OfficePackage? Classify(ZipFile zip)
    {
        if (zip.Find("mimetype") is { Method: 0, Encrypted: false, Length: < 200 } mime)
        {
            var kind = Encoding.ASCII.GetString(zip.File.Content.Take(mime.DataOffset, (int)mime.Length)).Trim();
            var type = kind switch
            {
                _ when kind.StartsWith("application/vnd.oasis.opendocument.text", StringComparison.Ordinal) => "odt",
                _ when kind.StartsWith("application/vnd.oasis.opendocument.spreadsheet", StringComparison.Ordinal) => "ods",
                _ when kind.StartsWith("application/vnd.oasis.opendocument.presentation", StringComparison.Ordinal) => "odp",
                _ => null,
            };
            if (type is not null) return new OfficePackage(zip, type, [], true);
        }

        if (zip.Find(ContentTypes) is not { Length: < LongestTypeList } list) return null;
        using var content = zip.Open(list, zip.File.Path);
        if (content is null) return null;
        string? main = null;
        var macroSheets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var stream = content.OpenStream();
            XmlCheck.Read(stream, zip.File.Examination.Cancelled, reader =>
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName is not ("Override" or "Default")) return;
                var type = reader.GetAttribute("ContentType") ?? "";
                if (type.Contains("macrosheet", StringComparison.OrdinalIgnoreCase) && reader.GetAttribute("PartName") is { } part) macroSheets.Add(part.TrimStart('/'));
                if (MainType(type) is not { } found) return;
                // Zwei Haupttypen: Das gefährlichere zählt
                if (main is null || found is "docm" or "xlsm" or "pptm" or "vsdm") main = found;
            });
        }
        catch (XmlRejectedException)
        {
            // Der Teil selbst wird beim Durchgehen noch einmal gelesen und gemeldet
            return TypeByExtension(zip.File.Claimed) is { } claimed ? new OfficePackage(zip, claimed, macroSheets, false) : null;
        }
        return main is null ? null : new OfficePackage(zip, main, macroSheets, false);
    }

    private static string? MainType(string type)
    {
        if (type.Equals("application/vnd.ms-excel.sheet.binary.macroEnabled.main", StringComparison.OrdinalIgnoreCase)) return "xlsb";
        if (!type.EndsWith(".main+xml", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var (prefix, plain, macro) in MainTypes)
            if (type.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return macro is not null && type.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase) ? macro : plain;
        return null;
    }

    /// <summary>Geht alle Teile durch.</summary>
    public void Inspect()
    {
        var around = new Surroundings(_file.Path, 0, null);
        var names = new ArchiveNames(_findings, around);
        var macros = false;
        foreach (var entry in _zip.Entries)
        {
            var path = around.Of(entry.Name);
            var name = names.Check(entry.Name, entry.IsFolder) ?? entry.Name;
            if (entry.Link) _findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
            if (entry.Link) continue;
            if (entry.IsFolder)
            {
                _zip.CheckFolder(entry, path);
                continue;
            }
            _file.Examination.CheckEntrySize(entry.Length, path);
            using var content = _zip.Open(entry, path);
            if (content is not null) Part(entry.Name, name, content, path, ref macros);
        }
        if (!macros) return;
        // In .docx, .xlsx und .pptx dürfen keine Makros stecken; hier hat jemand nachgeholfen
        if (!_openDocument && Type is "docx" or "xlsx" or "pptx" or "vsdx") _findings.Add(FindingIds.OfficeMacrosHidden, Verdict.Blocked, _file.Path);
        else _findings.Add(FindingIds.OfficeMacros, _file.Examination.Active, _file.Path);
    }

    private void Part(string full, string name, FileContent content, string path, ref bool macros)
    {
        var lower = full.ToLowerInvariant();
        var active = _file.Examination.Active;
        if (_sheetMacros.Contains(full) || lower.Contains("/macrosheets/", StringComparison.Ordinal)) _findings.Add(FindingIds.OfficeExcel4, active, path);
        if (lower.Contains("/activex/", StringComparison.Ordinal) && lower.EndsWith(".xml", StringComparison.Ordinal)) _findings.Add(FindingIds.OfficeActiveX, active, path);
        if (_openDocument && (lower.StartsWith("basic/", StringComparison.Ordinal) || lower.StartsWith("scripts/", StringComparison.Ordinal)) && content.Length > 0) macros = true;
        if (content.Length == 0) return;

        var type = TypeDetector.Detect(content);
        switch (type)
        {
            case "ole":
                var inner = CompoundFile.Open(content, _file.Examination);
                if (inner is not null && OleCheck.HasMacros(inner))
                {
                    macros = true;
                    OleCheck.Embedded(inner, _file.Examination, path, Inside());
                    return;
                }
                // Zustände von ActiveX-Elementen liegen ebenfalls in OLE; der Rest ist ein eingebettetes Objekt
                if (lower.Contains("/activex/", StringComparison.Ordinal) && inner is not null && !OleCheck.HasPackage(inner)) return;
                _findings.Add(FindingIds.OfficeOle, active, path);
                if (inner is not null) OleCheck.Embedded(inner, _file.Examination, path, Inside());
                return;
            case null:
                break;
            case "png" or "jpeg" or "gif" or "bmp" or "tiff" or "webp" or "ico":
                if (ZipDirectory.EndsLikeZip(content)) _findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
                return;
            default:
                _findings.Add(FindingIds.OfficeEmbedded, Verdict.Notice, path);
                _file.Examination.Examine(name, content, path, Inside());
                return;
        }

        if (lower.EndsWith(".rels", StringComparison.Ordinal)) Relations(content, path);
        else if (lower.EndsWith(".xml", StringComparison.Ordinal)) Xml(lower, content, path);
        // Im Dokument liegende Dateien ohne Kennbytes: ein Skript als Anhang, eine Webseite als eingefügter Abschnitt (altChunk)
        else if (lower.Contains("/embeddings/", StringComparison.Ordinal) || FileTypes.ByExtension(NameRules.Extension(name)) is { Group: FileTypeGroup.Script } or { Id: "html" })
        {
            _findings.Add(FindingIds.OfficeEmbedded, Verdict.Notice, path);
            _file.Examination.Examine(name, content, path, Inside());
        }
    }

    private Surroundings Inside() => _inside ??= _file.Enter();

    /// <summary>Verweise nach außen. Gewöhnliche Links, die ein Mensch anklickt, zählen nicht.</summary>
    private void Relations(FileContent content, string path) => Report(content, path, reader =>
    {
        if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship") return;
        if (!string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase)) return;
        var kind = reader.GetAttribute("Type") ?? "";
        kind = kind[(kind.LastIndexOf('/') + 1)..].ToLowerInvariant();
        var target = reader.GetAttribute("Target") ?? "";
        if (kind == "hyperlink") return;
        // Bilder und verknüpfte Arbeitsmappen fragt Office vorher ab oder zeigt sie nur an; eine Vorlage von der eigenen Platte ist üblich
        var quiet = kind is "image" or "video" or "audio" or "media" or "externallinkpath" or "externallinklongpath" or "xlpathmissing" or "xlstartup" or "xllibrary" || kind == "attachedtemplate" && IsLocal(target);
        _findings.Add(quiet ? FindingIds.OfficeLink : FindingIds.OfficeExternal, quiet ? Verdict.Notice : _file.Examination.Active, path, ("target", target));
    });

    internal static bool IsLocal(string target)
    {
        var plain = Uri.UnescapeDataString(target).Replace('\\', '/');
        if (plain.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) plain = plain[5..].StartsWith("///", StringComparison.Ordinal) ? plain[8..] : plain[5..];
        // „C:/…“ oder ein Name ohne Ordner; „//rechner/…“ und „http:“ sind fremd
        return plain.Length > 2 && char.IsAsciiLetter(plain[0]) && plain[1] == ':' && plain[2] == '/' || !plain.Contains(':') && !plain.StartsWith('/');
    }

    private void Xml(string lower, FileContent content, string path)
    {
        var commands = new StringBuilder();
        var inCommand = false;
        var dde = false;
        var hidden = false;
        var encrypted = false;
        var fine = Report(content, path, reader =>
        {
            if (inCommand && reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace)
            {
                if (inCommand && commands.Length < 1 << 20) commands.Append(reader.Value);
                return;
            }
            if (reader.NodeType is not (XmlNodeType.Element or XmlNodeType.EndElement)) return;
            // Word verteilt einen Feldbefehl gern auf mehrere Stücke
            if (reader.LocalName == "instrText") inCommand = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
            if (reader.NodeType != XmlNodeType.Element) return;
            switch (reader.LocalName)
            {
                case "fldSimple": commands.Append(' ').Append(reader.GetAttribute("instr", reader.NamespaceURI)).Append(' '); break;
                case "fldChar": commands.Append('\n'); break;
                case "ddeLink" or "dde-source": dde = true; break;
                case "sheet" when reader.GetAttribute("state") == "veryHidden": hidden = true; break;
                case "encryption-data": encrypted = true; break;
            }
        });
        if (!fine) return;
        dde |= IsDdeCommand(commands.ToString());
        if (dde) _findings.Add(FindingIds.OfficeDde, _file.Examination.Active, path);
        if (hidden) _findings.Add(FindingIds.OfficeHiddenSheet, Verdict.Notice, _file.Path);
        if (encrypted && _openDocument && lower == "meta-inf/manifest.xml") _findings.Add(FindingIds.OfficeEncrypted, Verdict.Unchecked, _file.Path);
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

    private bool Report(FileContent content, string path, Action<XmlReader> visit)
    {
        try
        {
            using var stream = content.OpenStream();
            XmlCheck.Read(stream, _file.Examination.Cancelled, visit);
            return true;
        }
        catch (XmlRejectedException)
        {
            // Verschlüsselte OpenDocument-Teile sehen aus wie kaputtes XML; der Grund steht dann im Manifest
            if (_openDocument && IsEncrypted()) return false;
            _findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
            return false;
        }
    }

    private bool? _encrypted;

    private bool IsEncrypted()
    {
        if (_encrypted is { } known) return known;
        var found = false;
        if (_zip.Find("META-INF/manifest.xml") is { } entry)
        {
            using var content = _zip.Open(entry, _file.Path);
            try
            {
                if (content is not null)
                {
                    using var stream = content.OpenStream();
                    XmlCheck.Read(stream, _file.Examination.Cancelled, reader => found |= reader is { NodeType: XmlNodeType.Element, LocalName: "encryption-data" });
                }
            }
            catch (XmlRejectedException)
            {
                found = false;
            }
        }
        _encrypted = found;
        return found;
    }
}
