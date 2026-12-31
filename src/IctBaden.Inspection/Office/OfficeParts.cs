// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Archives;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;
using IctBaden.Inspection.Text;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Office;

/// <summary>Ein Teil eines Dokuments, wie es ihn selbst beschreibt.</summary>
/// <param name="Name">Voller Name, wie er im Dokument steht.</param>
/// <param name="Type">Inhaltstyp, klein geschrieben; leer, wenn keiner angegeben ist.</param>
/// <param name="Relations">Arten der Beziehungen, die auf ihn zeigen, klein geschrieben.</param>
internal sealed record OfficePart(string Name, string Type, IReadOnlyCollection<string> Relations)
{
    public string Lower { get; } = Name.ToLowerInvariant();

    public string FileName => Name[(Name.LastIndexOf('/') + 1)..];

    /// <summary>ActiveX-Steuerelement.</summary>
    public bool IsControl => !Lower.EndsWith(".rels", StringComparison.Ordinal) && (Type.Contains("activex", StringComparison.Ordinal) || Relations.Any(r => r is "control" or "activexcontrolbinary") || Lower.Contains("/activex/", StringComparison.Ordinal));

    /// <summary>Der Typ sagt, dass es XML ist.</summary>
    public bool IsXml => Type.EndsWith("+xml", StringComparison.Ordinal) || Type.EndsWith("/xml", StringComparison.Ordinal) || Lower.EndsWith(".rels", StringComparison.Ordinal);
}

/// <summary>
/// Prüft die Teile eines Dokuments. Was ein Teil ist, sagen sein Inhalt, sein Inhaltstyp und die Beziehungen, die auf ihn zeigen; Ordner und Namen sind frei wählbar und zählen nur zusätzlich.
/// Bekannte harmlose Teile gehen durch, alles andere heißt „nicht prüfbar“.
/// </summary>
/// <param name="file">Das Dokument.</param>
/// <param name="openDocument">OpenDocument statt Office.</param>
/// <param name="binarySheets">Arbeitsmappe im binären Format, deren Teile kein XML sind.</param>
/// <param name="encrypted">Fragt, ob das Dokument verschlüsselt ist; dann sehen seine Teile wie kaputtes XML aus.</param>
internal sealed class OfficeParts(ExaminedFile file, bool openDocument, bool binarySheets, Func<bool> encrypted)
{
    private readonly Examination _examination = file.Examination;
    private readonly FindingList _findings = file.Findings;
    private Surroundings? _inside;

    /// <summary>Irgendwo stecken Makros.</summary>
    public bool Macros { get; set; }

    private Surroundings Inside() => _inside ??= file.Enter();

    /// <summary>Was schon Typ und Beziehungen eines Teils sagen, noch ohne seinen Inhalt.</summary>
    public void Announced(OfficePart part, string path)
    {
        var active = _examination.Active;
        if (part.Type.Contains("macrosheet", StringComparison.Ordinal) || part.Relations.Any(r => r is "xlmacrosheet" or "xlintlmacrosheet") || part.Lower.Contains("/macrosheets/", StringComparison.Ordinal)) _findings.Add(FindingIds.OfficeExcel4, active, path);
        if (part.IsControl) _findings.Add(FindingIds.OfficeActiveX, active, path);
        if (part.Type.EndsWith(".vbaproject", StringComparison.Ordinal) || part.Relations.Contains("vbaproject")) Macros = true;
    }

    /// <summary>Prüft einen Teil.</summary>
    public void Check(OfficePart part, FileContent content, string path)
    {
        // Auch ein eingebettetes Dokument („Object 1/…“) hat diese Ordner
        if (openDocument && content.Length > 0 && part.Lower.Split('/')[..^1].Any(f => f is "basic" or "scripts")) Macros = true;
        if (content.Length == 0) return;

        var type = TypeDetector.Detect(content);
        switch (type)
        {
            case "ole":
                Object(content, path, part.IsControl);
                return;
            case null:
                break;
            case "png" or "jpeg" or "gif" or "bmp" or "tiff" or "webp" or "ico":
                if (ZipDirectory.EndsLikeZip(content)) _findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
                _examination.Image(type, content, path);
                return;
            case "gzip" when IsPackedPicture(part) && PackedPicture(content, path):
                return;
            default:
                Embedded(part, content, path);
                return;
        }

        if (ZipDirectory.HoldsZip(content)) _findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
        // Dateien ohne Kennbytes, die jemand herausholen und öffnen kann: ein Skript als Anhang, eine Webseite als eingefügter Abschnitt (altChunk)
        else if (part.Relations.Any(r => r is "afchunk" or "package" or "oleobject") || part.Lower.Contains("/embeddings/", StringComparison.Ordinal) || FileTypes.ByExtension(NameRules.Extension(part.FileName)) is { Group: FileTypeGroup.Script } or { Id: "html" }) Embedded(part, content, path);
        else if (part.IsXml || openDocument && NameRules.Extension(part.FileName) is "xml" or "rdf" || LooksLikeXml(content)) Xml(part, content, path);
        else if (binarySheets && part.Type.StartsWith("application/vnd.ms-excel.", StringComparison.Ordinal)) BinarySheet(part, content, path);
        else if (OfficeBinary.IsHarmless(content, part.Type) || openDocument && part.Lower is "mimetype" or "layout-cache") return;
        else if (TextProbe.Probe(content) is not null) Embedded(part, content, path);
        else _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
    }

    /// <summary>Meldet, was beim Lesen eines XML-Teils auffiel.</summary>
    public void Report(OfficeMarkup markup, string path)
    {
        markup.Finish();
        var active = _examination.Active;
        Macros |= markup.Macros;
        if (markup.Control) _findings.Add(FindingIds.OfficeActiveX, active, path);
        if (markup.Dde) _findings.Add(FindingIds.OfficeDde, active, path);
        else if (markup.ComputedCommand) _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
        if (markup.HiddenSheet) _findings.Add(FindingIds.OfficeHiddenSheet, Verdict.Notice, file.Path);
        foreach (var (kind, target, external) in markup.Relations)
        {
            // Gewöhnliche Links, die ein Mensch anklickt, zählen nicht
            if (!external || kind == "hyperlink") continue;
            // Bilder und verknüpfte Arbeitsmappen fragt Office vorher ab oder zeigt sie nur an; eine Vorlage von der eigenen Platte ist üblich
            var quiet = kind is "image" or "video" or "audio" or "media" or "externallinkpath" or "externallinklongpath" or "xlpathmissing" or "xlstartup" or "xllibrary" || kind == "attachedtemplate" && IsLocal(target);
            _findings.Add(quiet ? FindingIds.OfficeLink : FindingIds.OfficeExternal, quiet ? Verdict.Notice : active, path, ("target", target));
        }
    }

    internal static bool IsLocal(string target)
    {
        var plain = Uri.UnescapeDataString(target).Replace('\\', '/');
        if (plain.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) plain = plain[5..].StartsWith("///", StringComparison.Ordinal) ? plain[8..] : plain[5..];
        // „C:/…“ oder ein Name ohne Ordner; „//rechner/…“ und „http:“ sind fremd
        return plain.Length > 2 && char.IsAsciiLetter(plain[0]) && plain[1] == ':' && plain[2] == '/' || !plain.Contains(':') && !plain.StartsWith('/');
    }

    private void Object(FileContent content, string path, bool control)
    {
        var inner = CompoundFile.Open(content, _examination);
        if (inner is null)
        {
            _findings.Add(FindingIds.OfficeOle, _examination.Active, path);
            // Hineingesehen hat niemand; das gilt auch, wo aktive Inhalte erlaubt sind
            _findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
            return;
        }
        if (OleCheck.HasMacros(inner)) Macros = true;
        // Zustände von ActiveX-Elementen liegen ebenfalls in OLE; der Rest ist ein eingebettetes Objekt
        else if (!control || OleCheck.HasPackage(inner)) _findings.Add(FindingIds.OfficeOle, _examination.Active, path);
        // Eine alte Arbeitsmappe im Dokument kann alles, was eine einzelne auch kann
        OleCheck.Documents(inner, _examination, path);
        OleCheck.Streams(inner, _examination, path, Inside);
    }

    private void Embedded(OfficePart part, FileContent content, string path)
    {
        _findings.Add(FindingIds.OfficeEmbedded, Verdict.Notice, path);
        _examination.Examine(part.FileName, content, path, Inside());
    }

    private void Xml(OfficePart part, FileContent content, string path)
    {
        var markup = new OfficeMarkup(openDocument);
        try
        {
            using var stream = content.OpenStream();
            XmlCheck.Read(stream, _examination.Cancelled, markup.Visit, openDocument ? DocumentTypes.Reference : DocumentTypes.None);
        }
        catch (XmlRejectedException ex)
        {
            // Der Grund steht dann im Manifest
            if (openDocument && encrypted()) return;
            if (ex.Id == FindingIds.XmlDamaged && part.Type.EndsWith(".vmldrawing", StringComparison.Ordinal))
            {
                Drawing(content, path);
                return;
            }
            // Wo gar kein XML angekündigt war, ist es wohl keines
            if (part.IsXml || openDocument) _findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
            else _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
            return;
        }
        Report(markup, path);
        if (markup.Encrypted && openDocument && part.Lower == "meta-inf/manifest.xml") _findings.Add(FindingIds.OfficeEncrypted, Verdict.Unchecked, file.Path);
        // Gelesen ist er, aber das Programm behandelt ihn vielleicht als etwas anderes
        if (!openDocument && !part.IsXml && !part.Type.EndsWith(".vmldrawing", StringComparison.Ordinal) && !part.Type.StartsWith("image/svg", StringComparison.Ordinal)) _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
    }

    /// <summary>
    /// Zeichnung im alten VML, die kein sauberes XML ist: Excel schreibt darin selbst „&lt;br&gt;“ und liest sie wie eine Webseite. Genauso wird sie hier gelesen.
    /// </summary>
    private void Drawing(FileContent content, string path)
    {
        if (TextProbe.Probe(content) is not { } kind)
        {
            _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
            return;
        }
        var page = HtmlCheck.Run(content, kind, _examination.Cancelled);
        if (page.Active) _findings.Add(FindingIds.MarkupActive, _examination.Active, path);
        else if (page.Ambiguous || page.Unclear) _findings.Add(FindingIds.MarkupUnclear, page.Ambiguous ? Verdict.Blocked : Verdict.Unchecked, path);
    }

    /// <summary>EMF und WMF liegen oft gepackt in einem Dokument.</summary>
    private static bool IsPackedPicture(OfficePart part) => part.Type is "image/x-emz" or "image/x-wmz" or "image/emz" or "image/wmz" || NameRules.Extension(part.FileName) is "emz" or "wmz";

    private bool PackedPicture(FileContent content, string path)
    {
        using var picture = GzipCheck.Unpack(content, _examination);
        if (picture is null || !OfficeBinary.IsMetafile(picture)) return false;
        _examination.CheckEntrySize(picture.Length, path);
        _examination.HandOver(picture, "emf");
        return true;
    }

    /// <summary>
    /// Teil einer .xlsb. Der Aufbau ist bekannt, gelesen wird nur, was etwas auslösen kann: In einer Verknüpfung nennt der erste Satz, ob sie zu einer Arbeitsmappe führt oder über DDE zu einem Programm.
    /// </summary>
    private void BinarySheet(OfficePart part, FileContent content, string path)
    {
        if (!part.Type.Contains("externallink", StringComparison.Ordinal) && !part.Relations.Contains("externallink")) return;
        // Satz 355 (BrtBeginSupBook): Nummer in zwei Byte, Länge in ein bis vier, dann die Art
        var head = content.Take(0, 8);
        var at = 2;
        while (at < head.Length && at < 6 && (head[at] & 0x80) != 0) at++;
        if (head.Length < at + 3 || head[0] != 0xE3 || head[1] != 0x02) _findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
        else if (BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(at + 1)) != 0) _findings.Add(FindingIds.OfficeDde, _examination.Active, path);
    }

    /// <summary>Beginnt der Inhalt mit „&lt;“, in welcher Kodierung auch immer?</summary>
    private static bool LooksLikeXml(FileContent content)
    {
        foreach (var b in content.Take(0, 4096))
        {
            if (b is 0xEF or 0xBB or 0xBF or 0xFE or 0xFF or 0 or 9 or 10 or 13 or 32) continue;
            return b == '<';
        }
        return false;
    }
}
