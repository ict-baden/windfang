// SPDX-License-Identifier: MIT
using System.Text;
using System.Xml;
using IctBaden.Inspection.Archives;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Text;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Office;

/// <summary>
/// Dokumente im ZIP-Behälter: Office ab 2007, Visio und OpenDocument. Es wird gesagt, was darin steckt, nie bewertet, ob ein Makro harmlos ist.
/// </summary>
internal sealed class OfficePackage
{
    private const string ContentTypes = "[Content_Types].xml";
    private const string Manifest = "META-INF/manifest.xml";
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
    private readonly ContentTypeList _types;
    private readonly bool _openDocument;
    private bool _ambiguous;
    private bool? _encrypted;

    private OfficePackage(ZipFile zip, string type, ContentTypeList types, bool openDocument)
    {
        _zip = zip;
        _file = zip.File;
        _findings = zip.File.Findings;
        Type = type;
        _types = types;
        _openDocument = openDocument;
    }

    /// <summary>Kennung des Dokumenttyps.</summary>
    public string Type { get; }

    /// <summary>Typ laut Endung, wenn sie zu einem Dokument dieser Art gehört.</summary>
    public static string? TypeByExtension(FileTypeInfo? claimed) => claimed?.Id is "docx" or "docm" or "xlsx" or "xlsm" or "xlsb" or "pptx" or "pptm" or "vsdx" or "vsdm" or "odt" or "ods" or "odp" or "odg" or "odf" ? claimed.Id : null;

    /// <summary>Erkennt das Dokument an seinen Angaben; <c>null</c> für ein gewöhnliches ZIP.</summary>
    public static OfficePackage? Classify(ZipFile zip)
    {
        if (OpenDocumentType(zip, out var open) is { } kind) return new OfficePackage(zip, kind, new ContentTypeList(), true) { _ambiguous = open };

        if (zip.Find(ContentTypes) is not { Length: < LongestTypeList } list) return null;
        using var content = zip.Open(list, zip.File.Path, report: false);
        if (content is null) return null;
        string? main = null;
        var types = new ContentTypeList();
        try
        {
            using var stream = content.OpenStream();
            XmlCheck.Read(stream, zip.File.Examination.Cancelled, reader =>
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName is not ("Override" or "Default")) return;
                var type = reader.GetAttribute("ContentType") ?? "";
                types.Add(reader.GetAttribute("PartName"), reader.GetAttribute("Extension"), type);
                if (MainType(type) is not { } found) return;
                // Zwei Haupttypen: Das gefährlichere zählt
                if (main is null || found is "docm" or "xlsm" or "pptm" or "vsdm") main = found;
            });
        }
        catch (XmlRejectedException)
        {
            // Der Teil selbst wird beim Durchgehen noch einmal gelesen und gemeldet
            return TypeByExtension(zip.File.Claimed) is { } claimed ? new OfficePackage(zip, claimed, types, false) : null;
        }
        return main is null ? null : new OfficePackage(zip, main, types, false);
    }

    /// <summary>
    /// OpenDocument nennt seine Art an zwei Stellen: in <c>mimetype</c> und im Manifest. Eine genügt; widersprechen sie sich oder ist es zugleich ein Dokument von Office, hat die Datei zwei Lesarten.
    /// </summary>
    private static string? OpenDocumentType(ZipFile zip, out bool ambiguous)
    {
        var first = zip.Find("mimetype") is { Length: < 200 } entry ? KindOf(Text(zip, entry)) : null;
        var second = default(string);
        ReadPart(zip, Manifest, reader =>
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "file-entry") return;
            string? path = null, type = null;
            for (var more = reader.MoveToFirstAttribute(); more; more = reader.MoveToNextAttribute())
            {
                if (reader.LocalName == "full-path") path = reader.Value;
                else if (reader.LocalName == "media-type") type = reader.Value;
            }
            reader.MoveToElement();
            if (path == "/" && type is not null) second ??= KindOf(type);
        });
        ambiguous = first is not null && second is not null && first != second || (first ?? second) is not null && zip.Find(ContentTypes) is not null;
        return first ?? second;
    }

    /// <summary>Kennung zu einem Medientyp; Vorlagen und Sammeldokumente gehören zu ihrer Art. Was hier niemand kennt, bleibt trotzdem OpenDocument und wird auf Makros geprüft.</summary>
    private static string? KindOf(string type)
    {
        const string open = "application/vnd.oasis.opendocument.", old = "application/vnd.sun.xml.";
        type = type.Trim();
        if (type.StartsWith(old, StringComparison.OrdinalIgnoreCase)) return "odf";
        if (!type.StartsWith(open, StringComparison.OrdinalIgnoreCase)) return null;
        return type[open.Length..].ToLowerInvariant().Split('-', ';')[0].Trim() switch { "text" => "odt", "spreadsheet" => "ods", "presentation" => "odp", "graphics" => "odg", _ => "odf" };
    }

    private static string Text(ZipFile zip, ZipEntry entry)
    {
        using var content = zip.Open(entry, zip.File.Path, report: false);
        return content is null ? "" : Encoding.ASCII.GetString(content.Take(0, 200));
    }

    /// <summary>Liest einen XML-Teil vorab. Was daran nicht stimmt, meldet der Durchgang durch alle Teile.</summary>
    private static void ReadPart(ZipFile zip, string name, Action<XmlReader> visit)
    {
        if (zip.Find(name) is not { } entry) return;
        using var content = zip.Open(entry, zip.File.Path, report: false);
        if (content is null) return;
        try
        {
            using var stream = content.OpenStream();
            XmlCheck.Read(stream, zip.File.Examination.Cancelled, visit, DocumentTypes.Reference);
        }
        catch (XmlRejectedException)
        {
            // gemeldet wird es später
        }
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
        var parts = new OfficeParts(_file, _openDocument, Type == "xlsb", IsEncrypted);
        if (_ambiguous) _findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, _file.Path);
        if (_types.Ambiguous) _findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, around.Of(ContentTypes));
        var relations = Relations();
        foreach (var entry in _zip.Entries)
        {
            var path = around.Of(entry.Name);
            names.Check(entry.Name, entry.IsFolder);
            if (entry.Link) _findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
            if (entry.Link) continue;
            if (entry.IsFolder)
            {
                _zip.CheckFolder(entry, path);
                continue;
            }
            _file.Examination.CheckEntrySize(entry.Length, path);
            using var content = _zip.Open(entry, path);
            if (content is null) continue;
            var key = ContentTypeList.Key(entry.Name);
            var part = new OfficePart(entry.Name, key == ContentTypeList.Key(ContentTypes) ? "text/xml" : _types.Of(key), relations.GetValueOrDefault(key) ?? []);
            parts.Announced(part, path);
            parts.Check(part, content, path);
            _file.Examination.HandOver(content, Names.NameRules.Extension(part.FileName));
        }
        if (!parts.Macros) return;
        // In .docx, .xlsx und .pptx dürfen keine Makros stecken; hier hat jemand nachgeholfen
        if (!_openDocument && Type is "docx" or "xlsx" or "pptx" or "vsdx") _findings.Add(FindingIds.OfficeMacrosHidden, Verdict.Blocked, _file.Path);
        else _findings.Add(FindingIds.OfficeMacros, _file.Examination.Active, _file.Path);
    }

    /// <summary>Welche Beziehungen zeigen auf welchen Teil? Danach öffnet Office ihn, gleich wie er heißt.</summary>
    private Dictionary<string, HashSet<string>> Relations()
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        if (_openDocument) return result;
        foreach (var entry in _zip.Entries.Where(e => !e.IsFolder && !e.Link && e.Name.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)))
        {
            var markup = new OfficeMarkup(false);
            // Was hier nicht stimmt, meldet der Durchgang durch alle Teile
            using var content = _zip.Open(entry, _file.Path, report: false);
            if (content is null) continue;
            try
            {
                using var stream = content.OpenStream();
                XmlCheck.Read(stream, _file.Examination.Cancelled, markup.Visit);
            }
            catch (XmlRejectedException)
            {
                continue;
            }
            foreach (var (kind, target, external) in markup.Relations)
            {
                if (external) continue;
                var part = ContentTypeList.Resolve(entry.Name, target);
                if (!result.TryGetValue(part, out var kinds)) result[part] = kinds = new HashSet<string>(StringComparer.Ordinal);
                kinds.Add(kind);
            }
        }
        return result;
    }

    private bool IsEncrypted()
    {
        if (_encrypted is { } known) return known;
        var found = false;
        ReadPart(_zip, Manifest, reader => found |= reader is { NodeType: XmlNodeType.Element, LocalName: "encryption-data" });
        _encrypted = found;
        return found;
    }
}

/// <summary>Inhalt von <c>[Content_Types].xml</c>: Ein Teil hat den Typ, der für ihn selbst dasteht, sonst den seiner Endung.</summary>
internal sealed class ContentTypeList
{
    private readonly Dictionary<string, string> _parts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _endings = new(StringComparer.Ordinal);

    /// <summary>Für denselben Teil oder dieselbe Endung stehen zwei Typen da.</summary>
    public bool Ambiguous { get; private set; }

    public void Add(string? part, string? ending, string type)
    {
        type = type.Trim().ToLowerInvariant();
        // Angaben hinter dem Strichpunkt ändern den Typ nicht
        if (type.IndexOf(';') is var end and >= 0) type = type[..end].TrimEnd();
        if (part is not null) Add(_parts, Key(part), type);
        if (ending is not null) Add(_endings, ending.TrimStart('.').ToLowerInvariant(), type);
    }

    /// <summary>Typ eines Teils, leer ohne Angabe.</summary>
    public string Of(string key) => _parts.GetValueOrDefault(key) ?? _endings.GetValueOrDefault(key[(key.LastIndexOf('.') + 1)..]) ?? "";

    /// <summary>Teilnamen sind Adressen: ohne Rücksicht auf Groß- und Kleinschreibung, Sonderzeichen dürfen umschrieben sein.</summary>
    public static string Key(string name) => Uri.UnescapeDataString(name).TrimStart('/').ToLowerInvariant();

    /// <summary>Ziel einer Beziehung. Es gilt ab dem Ordner des Teils, zu dem sie gehört: <c>word/_rels/document.xml.rels</c> beschreibt <c>word/document.xml</c>.</summary>
    public static string Resolve(string relations, string target)
    {
        target = target.Replace('\\', '/');
        if (target.IndexOfAny(['#', '?']) is var end and >= 0) target = target[..end];
        // „/word/…“ gilt ab der Wurzel
        var parts = target.StartsWith('/') ? [] : Key(relations).Split('/')[..^1].ToList();
        if (parts.Count > 0 && parts[^1] == "_rels") parts.RemoveAt(parts.Count - 1);
        foreach (var part in Key(target).Split('/'))
        {
            if (part is "" or ".") continue;
            if (part != "..") parts.Add(part);
            else if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
        }
        return string.Join('/', parts);
    }

    private void Add(Dictionary<string, string> list, string key, string type)
    {
        if (!list.TryAdd(key, type) && list[key] != type) Ambiguous = true;
    }
}
