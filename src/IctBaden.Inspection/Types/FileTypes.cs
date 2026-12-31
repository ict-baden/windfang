// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Types;

/// <summary>Gruppe eines Dateityps, zum Sortieren in der Auswahl und für die Regeln.</summary>
public enum FileTypeGroup
{
    /// <summary>Lesbarer Text: Rezepte, Tabellen, Quelltext.</summary>
    Text,

    /// <summary>Dokumente.</summary>
    Document,

    /// <summary>Bilder und Zeichnungen.</summary>
    Image,

    /// <summary>Archive und Datenträgerabbilder.</summary>
    Archive,

    /// <summary>Programme und Installationspakete.</summary>
    Program,

    /// <summary>Skripte und Verknüpfungen, erkannt an der Endung.</summary>
    Script,

    /// <summary>Alles Übrige.</summary>
    Other,
}

/// <summary>Ein Dateityp, den die Prüfung kennt. Der Anzeigename steht unter <c>findings.type.&lt;id&gt;</c>.</summary>
/// <param name="Id">Feste Kennung, erscheint in <see cref="InspectionReport.TypeId"/>.</param>
/// <param name="Group">Gruppe.</param>
/// <param name="Inspected">Der Inhalt wird untersucht; sonst wird der Typ nur erkannt und gilt als nicht prüfbar.</param>
/// <param name="Extensions">Übliche Endungen, klein geschrieben, ohne Punkt.</param>
public sealed record FileTypeInfo(string Id, FileTypeGroup Group, bool Inspected, IReadOnlyList<string> Extensions);

/// <summary>Liste aller eingebauten Dateitypen.</summary>
public static class FileTypes
{
    /// <summary>Alle Typen, nach Gruppe geordnet.</summary>
    public static IReadOnlyList<FileTypeInfo> All { get; } =
    [
        // .txt und Verwandte: Hier entscheidet nur, ob es wirklich lesbarer Text ist
        Text("text", "txt", "log", "ini", "cfg", "conf", "md", "yaml", "yml", "toml", "properties", "st", "scl", "awl", "il", "nc", "cnc", "ngc", "gcode", "tap", "mpf", "spf", "dxf", "sql", "srt", "nfo", "diz", "gsd", "eds", "mf"),
        Text("csv", "csv", "tsv"),
        Text("json", "json", "geojson"),
        Text("xml", "xml", "xsd", "xsl", "xslt", "aml", "xmi", "plcopen"),
        Text("l5x", "l5x"),
        Text("html", "html", "htm", "xhtml"),
        Text("intelhex", "hex", "ihex", "ihx", "h86"),
        Text("srec", "s19", "s28", "s37", "srec", "mot", "mhx"),
        Text("step", "stp", "step", "p21"),

        Document("pdf", "pdf"),
        Document("docx", "docx", "dotx"),
        Document("docm", "docm", "dotm"),
        Document("xlsx", "xlsx", "xltx"),
        Document("xlsm", "xlsm", "xltm", "xlam"),
        Document("xlsb", "xlsb"),
        Document("pptx", "pptx", "potx", "ppsx"),
        Document("pptm", "pptm", "potm", "ppsm", "ppam"),
        Document("vsdx", "vsdx", "vstx", "vssx"),
        Document("vsdm", "vsdm", "vstm", "vssm"),
        Document("odt", "odt", "ott", "odm", "oth"),
        Document("ods", "ods", "ots"),
        Document("odp", "odp", "otp"),
        Document("odg", "odg", "otg"),
        // Datenbanken, Formeln und Diagramme sowie die Vorgänger aus StarOffice und OpenOffice 1: Nach Makros wird gesucht, der Rest ist nicht bekannt
        new("odf", FileTypeGroup.Document, false, ["odb", "odf", "odc", "odi", "otc", "oti", "sxw", "stw", "sxc", "stc", "sxi", "sti", "sxd", "std", "sxm", "sxg"]),
        Document("doc", "doc", "dot"),
        Document("xls", "xls", "xlt", "xla"),
        Document("ppt", "ppt", "pps", "pot", "ppa"),
        Document("rtf", "rtf"),
        // Anhänge stecken darin als Text; ausgepackt werden sie hier nicht
        new("mail", FileTypeGroup.Document, false, ["eml", "mbox"]),
        new("ole", FileTypeGroup.Document, false, ["vsd", "vss", "vst", "msg", "mpp", "pub"]),

        Image("png", "png"),
        Image("jpeg", "jpg", "jpeg", "jpe", "jfif"),
        Image("gif", "gif"),
        Image("bmp", "bmp", "dib"),
        Image("tiff", "tif", "tiff"),
        Image("webp", "webp"),
        Image("ico", "ico", "cur"),
        Image("svg", "svg"),
        new("dwg", FileTypeGroup.Image, false, ["dwg"]),

        new("zip", FileTypeGroup.Archive, true, ["zip"]),
        new("tar", FileTypeGroup.Archive, true, ["tar"]),
        new("gzip", FileTypeGroup.Archive, true, ["gz", "tgz", "gzip", "taz"]),
        new("7z", FileTypeGroup.Archive, true, ["7z"]),
        new("rar", FileTypeGroup.Archive, false, ["rar"]),
        new("cab", FileTypeGroup.Archive, false, ["cab"]),
        new("iso", FileTypeGroup.Archive, false, ["iso", "udf"]),
        new("bzip2", FileTypeGroup.Archive, false, ["bz2", "tbz2", "tbz"]),
        new("xz", FileTypeGroup.Archive, false, ["xz", "txz"]),
        new("zstd", FileTypeGroup.Archive, false, ["zst", "tzst"]),
        new("vhd", FileTypeGroup.Archive, false, ["vhd"]),
        new("vhdx", FileTypeGroup.Archive, false, ["vhdx"]),

        new("pe", FileTypeGroup.Program, true, ["exe", "dll", "sys", "ocx", "cpl", "scr", "com", "drv", "efi", "mui", "ax", "pyd", "xll", "node"]),
        new("elf", FileTypeGroup.Program, true, ["elf", "so", "axf", "ko", "out", "o", "appimage"]),
        new("macho", FileTypeGroup.Program, true, ["dylib"]),
        new("msi", FileTypeGroup.Program, true, ["msi", "msp", "mst", "msm"]),
        new("java", FileTypeGroup.Program, true, ["class", "jar", "war", "ear"]),
        new("package", FileTypeGroup.Program, true, ["appx", "msix", "appxbundle", "msixbundle", "apk", "deb", "rpm", "dmg", "pkg", "vsix", "xpi", "crx"]),

        new("link", FileTypeGroup.Script, true, ["lnk", "url", "pif", "scf", "appref-ms", "application", "website", "desktop"]),
        new("script", FileTypeGroup.Script, true,
        [
            "bat", "cmd", "ps1", "ps1xml", "ps2", "psc1", "psc2", "psd1", "psm1", "vbs", "vbe", "vb", "vbp", "js", "jse", "mjs", "cjs", "ws", "wsc", "wsf", "wsh", "sct", "hta", "reg", "inf", "isp",
            "sh", "bash", "zsh", "csh", "ksh", "fish", "py", "pyw", "pyc", "pyz", "pl", "rb", "tcl", "php", "asp", "aspx", "jsp", "msc", "chm", "hlp", "mht", "mhtml", "iqy", "slk", "gadget",
            "settingcontent-ms", "library-ms", "search-ms", "searchconnector-ms", "diagcab", "jnlp", "rdp", "ade", "adp", "mde", "bas", "hpj", "its", "maf", "mam", "maq", "mas",
            "mau", "mav", "maw", "msh", "msh1", "msh2", "mshxml", "msh1xml", "msh2xml", "osd", "prf", "shb", "shs", "theme", "vsmacros", "vsw", "xbap", "xnk", "ps2xml", "ahk", "au3",
        ]),

        new("sqlite", FileTypeGroup.Other, false, ["sqlite", "sqlite3", "db3"]),
        new("access", FileTypeGroup.Other, false, ["mdb", "accdb"]),
    ];

    private static readonly Dictionary<string, FileTypeInfo> ById = All.ToDictionary(t => t.Id, StringComparer.Ordinal);

    private static readonly Dictionary<string, FileTypeInfo> ByEnding = All.SelectMany(t => t.Extensions.Select(e => (e, t))).ToDictionary(p => p.e, p => p.t, StringComparer.Ordinal);

    /// <summary>Typ zu einer Kennung, sonst <c>null</c>.</summary>
    public static FileTypeInfo? Find(string? id) => id is null ? null : ById.GetValueOrDefault(id);

    /// <summary>Typ zu einer Endung (klein, ohne Punkt), sonst <c>null</c>.</summary>
    public static FileTypeInfo? ByExtension(string extension) => ByEnding.GetValueOrDefault(extension);

    private static FileTypeInfo Text(string id, params string[] extensions) => new(id, FileTypeGroup.Text, true, extensions);

    private static FileTypeInfo Document(string id, params string[] extensions) => new(id, FileTypeGroup.Document, true, extensions);

    private static FileTypeInfo Image(string id, params string[] extensions) => new(id, FileTypeGroup.Image, true, extensions);
}
