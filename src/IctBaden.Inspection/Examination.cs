// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection.Archives;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;
using IctBaden.Inspection.Office;
using IctBaden.Inspection.Pdf;
using IctBaden.Inspection.Signatures;
using IctBaden.Inspection.Text;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection;

/// <summary>Eine Grenze der Strecke ist erreicht: Die Prüfung endet hier, die Datei ist gesperrt.</summary>
internal sealed class LimitReachedException(string id, long limit) : Exception
{
    public string Id => id;
    public long Limit => limit;
}

/// <summary>Umgebung, in der eine Datei liegt.</summary>
/// <param name="Path">Ort bis hierher, leer für die Datei selbst.</param>
/// <param name="Depth">So viele Archive liegen darum herum.</param>
/// <param name="Custom">Name des eigenen Dateityps, dessen Behälter das ist.</param>
internal sealed record Surroundings(string Path, int Depth, string? Custom)
{
    public static readonly Surroundings Outside = new("", 0, null);

    /// <summary>Ort eines Eintrags.</summary>
    public string Of(string entry) => Path.Length == 0 ? entry : Path + " › " + entry;
}

/// <summary>
/// Die Prüfung einer Datei mit allem, was darin steckt. Läuft auf einem Thread; Grenzen gelten über alle Ebenen zusammen.
/// </summary>
internal sealed class Examination(InspectionPolicy policy, HeldMemory memory, UnpackedBundle unpacked, long fileLength, CancellationToken ct)
{
    private const long RatioFrom = 100_000_000;
    private long _entries;
    private long _expanded;

    public InspectionPolicy Policy => policy;
    public FindingList Findings { get; } = new();
    public HeldMemory Memory => memory;
    public CancellationToken Cancelled => ct;

    /// <summary>Urteil über Makros und andere aktive Inhalte.</summary>
    public Verdict Active => policy.AllowActiveContent ? Verdict.Notice : Verdict.Blocked;

    /// <summary>Urteil über Programme und Skripte.</summary>
    public Verdict Executable => policy.AllowExecutables ? Verdict.Notice : Verdict.Blocked;

    /// <summary>Zählt Einträge. Archive melden ihre Zahl, bevor sie Speicher dafür belegen.</summary>
    public void CountEntries(long count)
    {
        _entries += count;
        if (_entries > policy.MaxEntries) throw new LimitReachedException(FindingIds.LimitEntries, policy.MaxEntries);
    }

    /// <summary>Zählt entpackte Bytes.</summary>
    public void CountExpanded(long bytes)
    {
        ct.ThrowIfCancellationRequested();
        // Ein Archiv kann beliebige Längen ankündigen; die Summe darf nicht überlaufen
        _expanded = bytes > long.MaxValue - _expanded ? long.MaxValue : _expanded + bytes;
        if (_expanded > policy.MaxExpandedBytes) throw new LimitReachedException(FindingIds.LimitSize, Math.Max(1, policy.MaxExpandedBytes / 1_000_000));
        if (_expanded > RatioFrom && _expanded / Math.Max(1, fileLength) >= policy.MaxRatio) throw new LimitReachedException(FindingIds.LimitRatio, policy.MaxRatio);
    }

    /// <summary>Meldet einen Eintrag, den die Virenscanner nicht ganz prüfen. Untersucht wird er trotzdem: Ein Programm darin soll sperren, nicht nur „nicht prüfbar“ heißen.</summary>
    public void CheckEntrySize(long length, string path)
    {
        if (policy.MaxEntryBytes is { } limit && length > limit) Findings.Add(FindingIds.LimitEntrySize, Verdict.Unchecked, path, ("limit", Math.Max(1, limit >> 20)));
    }

    /// <summary>
    /// Gibt den Virenscannern etwas, das in einer Datei steckt. Wer etwas auspackt oder herausholt, ruft das auf: Ob ein Scanner dieselbe Verpackung auch öffnet, ist nie gewiss.
    /// </summary>
    public void HandOver(FileContent content, string extension) => unpacked.Add(content, extension);

    /// <summary>Betritt ein Archiv oder ein Dokument mit eingebetteten Dateien.</summary>
    public Surroundings Enter(Surroundings around, string path, string? custom)
    {
        if (around.Depth >= policy.MaxDepth) throw new LimitReachedException(FindingIds.LimitDepth, policy.MaxDepth);
        return new Surroundings(path, around.Depth + 1, custom ?? around.Custom);
    }

    /// <summary>Entpackt einen Strom und zählt mit. Der Aufrufer gibt das Ergebnis frei.</summary>
    /// <param name="stream">Quelle.</param>
    /// <param name="longest">Mehr darf nicht herauskommen; danach bricht es ab.</param>
    /// <param name="crc">Prüfsumme des Entpackten.</param>
    /// <param name="tooLong">Es kam mehr heraus.</param>
    public HeldContent Hold(Stream stream, long longest, out uint crc, out bool tooLong)
    {
        var held = new HeldContent(memory);
        try
        {
            var sum = new Crc32();
            var buffer = new byte[64 * 1024];
            tooLong = false;
            int read;
            while ((read = stream.Read(buffer)) > 0)
            {
                CountExpanded(read);
                if (held.Length + read > longest)
                {
                    tooLong = true;
                    break;
                }
                sum.Append(buffer.AsSpan(0, read));
                held.Append(buffer.AsSpan(0, read));
            }
            crc = sum.Value;
            return held.Finish();
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Der Entpacker hat die Daten abgelehnt. Die zweite Ausnahme ist nicht öffentlich und sonst nicht von einem Plattenfehler zu unterscheiden.</summary>
    public static bool IsBrokenData(Exception ex) => ex is InvalidDataException || ex.GetType().Name == "ZLibException";

    /// <summary>
    /// Prüft einen Inhalt, der je nach Programm unter verschiedenen Namen herauskommt. Jede Endung zählt einmal; das schlechteste Urteil gewinnt ohnehin.
    /// </summary>
    public void ExamineAs(IEnumerable<string> names, FileContent content, Surroundings around)
    {
        foreach (var name in names.DistinctBy(NameRules.Extension)) Examine(name, content, around.Of(name), around);
    }

    /// <summary>
    /// Prüft eine Datei: echter Typ, Vergleich mit der Endung, dann der Inhalt. Der Name selbst ist schon geprüft. Liefert die Kennung des Typs.
    /// </summary>
    public string? Examine(string name, FileContent content, string path, Surroundings around)
    {
        ct.ThrowIfCancellationRequested();
        var extension = NameRules.Extension(name);
        var claimed = FileTypes.ByExtension(extension);
        if (claimed?.Group == FileTypeGroup.Script) Findings.Add(FindingIds.ProgramScript, Executable, path, ("extension", extension));
        if (content.Length == 0)
        {
            Findings.Add(FindingIds.TypeEmpty, Verdict.Notice, path);
            return null;
        }

        var custom = MatchCustom(extension, content, path);
        var file = new ExaminedFile(this, name, extension, claimed, content, path, around, custom);
        var type = TypeDetector.Detect(content);
        var doubts = Findings.Doubts;
        var result = Inspect(file, type);
        // Von einem bloßen Behälter haben die Scanner schon jede Datei einzeln. Ihn selbst brauchen sie nur, wo daran etwas nicht stimmt: Vielleicht öffnen sie, was hier niemand lesen konnte. Ein ZIP mit
        // Mängeln nähmen sie nicht an (Scanners.ZipDirectory)
        if (around.Depth > 0 && result != "zip" && !(result is "tar" or "gzip" or "7z" && Findings.Doubts == doubts)) HandOver(content, extension);
        return result;
    }

    private string? Inspect(ExaminedFile file, string? type)
    {
        var (content, path, claimed) = (file.Content, file.Path, file.Claimed);
        // Ein ZIP-Verzeichnis am Ende einer anderen Datei: Das eine Programm zeigt ein Bild, das andere öffnet ein Archiv.
        if (type != "zip" && ZipDirectory.EndsLikeZip(content))
        {
            // Programme dürfen das (selbstentpackende Archive), solange sie sich nicht als Archiv ausgeben. Hineingesehen hat aber niemand
            if (type is "pe" or "elf" or "macho" && claimed?.Group == FileTypeGroup.Program) Findings.Add(FindingIds.ProgramArchive, Verdict.Unchecked, path);
            else Findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
            if (type is null) return file.Decide("zip");
        }

        return type switch
        {
            "zip" => ZipCheck.Run(file),
            "ole" => OleCheck.Run(file),
            "tar" => TarCheck.Run(file),
            "gzip" => GzipCheck.Run(file),
            "7z" => SevenZipCheck.Run(file),
            "pdf" => file.Decide("pdf", () => PdfCheck.Run(file)),
            "rtf" => file.Decide("rtf", () => RtfCheck.Run(file)),
            "pe" => file.Decide("pe", () => PeCheck.Run(file)),
            "png" or "jpeg" or "gif" or "bmp" or "webp" => file.Decide(type, () => Image(type, content, path)),
            not null => file.Decide(type),
            null => Unnamed(file),
        };
    }

    /// <summary>Ein Bild: Sein Aufbau stimmt, und dahinter steht nichts mehr.</summary>
    public void Image(string type, FileContent content, string path)
    {
        var end = ImageProbe.End(type, content);
        if (end is null) return;
        if (end >= 0 && end < content.Length) HandOver(content.Slice(end.Value, content.Length - end.Value), "bin");
        if (end < 0) Findings.Add(FindingIds.TypeNotAsNamed, Verdict.Blocked, path, ("expected", TypeKey(type)));
        else if (end < content.Length)
        {
            // Hinter Fotos stehen oft weitere Bilder der Kamera, ein Archiv gehört dort nicht hin
            if (!ZipDirectory.EndsLikeZip(content) && ZipDirectory.HoldsZip(content.Slice(end.Value, content.Length - end.Value))) Findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
            Findings.Add(FindingIds.TypeTrailing, Verdict.Notice, path, ("bytes", content.Length - end));
        }
    }

    /// <summary>Alles ohne Kennbytes: Text oder unbekannt.</summary>
    private string? Unnamed(ExaminedFile file)
    {
        var kind = TextProbe.Probe(file.Content);
        if (kind is null) return file.Unknown();

        HandOverPlain(file, kind);
        var start = TextCheck.Start(file.Content, kind);
        if (TextCheck.IsScript(start))
        {
            Findings.Add(FindingIds.ProgramScriptStart, Executable, file.Path);
            if (file.Claimed is not { Group: FileTypeGroup.Script or FileTypeGroup.Text }) return file.Decide("script");
        }

        var type = file.Claimed is { Group: FileTypeGroup.Text or FileTypeGroup.Script } ? file.Claimed.Id
            : file.Claimed?.Id is "svg" or "mail" ? file.Claimed.Id
            : TextCheck.IsHtml(start) ? "html"
            : start.StartsWith("<?xml", StringComparison.Ordinal) ? "xml"
            : start.StartsWith("iso-10303-21;", StringComparison.Ordinal) ? "step"
            : "text";
        // Eine Webseite gibt sich als Tabelle oder Textdatei aus
        if (type is not ("html" or "script" or "link" or "xml" or "mail") && TextCheck.IsHtml(start)) return file.Decide("html");
        return type switch
        {
            "script" or "link" => file.Decide(type),
            "xml" or "svg" or "l5x" => Xml(file, type),
            "csv" => file.Decide("csv", () =>
            {
                TextCheck.Characters(file.Content, kind, file.Path, Findings, true, ct);
                TextCheck.Csv(file.Content, kind, file.Path, Findings, Active, ct);
            }),
            "json" => file.Decide("json", () =>
            {
                TextCheck.Characters(file.Content, kind, file.Path, Findings, false, ct);
                TextCheck.Json(file.Content, kind, file.Path, Findings, ct);
            }),
            // Browser lesen .xhtml als XML; dort sind Namensräume und die Schreibweise der Elemente andere als in HTML
            "html" when file.Extension == "xhtml" => Xml(file, type),
            "html" => file.Decide("html", () =>
            {
                TextCheck.Characters(file.Content, kind, file.Path, Findings, false, ct);
                var page = HtmlCheck.Run(file.Content, kind, ct);
                if (page.Active) Findings.Add(FindingIds.MarkupActive, Active, file.Path);
                // Nach dem ersten Fund ist der Rest nicht gelesen; das zählt nur, wo aktive Inhalte erlaubt sind, und dort ändert es nichts
                else if (page.Ambiguous || page.Unclear) Findings.Add(FindingIds.MarkupUnclear, page.Ambiguous ? Verdict.Blocked : Verdict.Unchecked, file.Path);
            }),
            "intelhex" or "srec" => TextCheck.Firmware(type, file.Content, kind, file.Path, Findings, ct) is null ? file.NotAsNamed(type) : file.Decide(type),
            "step" when !start.StartsWith("iso-10303-21;", StringComparison.Ordinal) => file.NotAsNamed(type),
            _ => file.Decide(type, () => TextCheck.Characters(file.Content, kind, file.Path, Findings, false, ct)),
        };
    }

    /// <summary>Text in UTF-16 oder mit Kennzeichen am Anfang bekommen die Scanner auch in schlichtem UTF-8: Ihre Muster stehen nur in dieser Form da.</summary>
    private void HandOverPlain(ExaminedFile file, TextKind kind)
    {
        var content = file.Content;
        if (kind.Encoding is not UnicodeEncoding)
        {
            if (content.Take(0, 3) is [0xEF, 0xBB, 0xBF]) HandOver(content.Slice(3, content.Length - 3), file.Extension);
            return;
        }
        using var plain = new HeldContent(memory);
        using var reader = TextProbe.Open(content, kind.Encoding);
        var characters = new char[16 * 1024];
        var bytes = new byte[3 * characters.Length + 3];
        var encoder = new UTF8Encoding(false).GetEncoder();
        int read;
        while ((read = reader.Read(characters)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            plain.Append(bytes.AsSpan(0, encoder.GetBytes(characters.AsSpan(0, read), bytes, false)));
        }
        plain.Finish();
        CheckEntrySize(plain.Length, file.Path);
        HandOver(plain, file.Extension);
    }

    private string? Xml(ExaminedFile file, string type)
    {
        string? root = null;
        FlatDocument? office = null;
        var (active, stylesheet, application) = (false, false, false);
        using var binary = new EncodedParts(this, file.Path);
        try
        {
            var fine = XmlCheck.Report(file.Content, file.Path, Findings, ct, reader =>
            {
                if (reader.NodeType == System.Xml.XmlNodeType.ProcessingInstruction)
                {
                    stylesheet |= reader.Name == "xml-stylesheet";
                    application |= reader.Name == "mso-application";
                }
                if (reader.NodeType == System.Xml.XmlNodeType.Element)
                {
                    if (root is null) office = FlatDocument.For(file, reader, application);
                    root ??= reader.LocalName;
                    active |= IsActive(reader, stylesheet);
                }
                // Office-Dokumente holen ihre Beilagen selbst heraus
                if (office is null) binary.Visit(reader);
                else office.Visit(reader);
            }, type == "html" ? DocumentTypes.Xhtml : DocumentTypes.None);
            if (!fine) return file.Decide(type);
            var actual = root switch { "svg" => "svg", "RSLogix5000Content" => "l5x", "html" => "html", _ => "xml" };
            // SVG und L5X heißen oft einfach .xml, das ist kein Widerspruch
            if (type == "xml" && actual is "l5x" or "svg") actual = file.Claimed?.Id == "xml" ? "xml" : actual;
            return file.Decide(actual, () =>
            {
                if (active) Findings.Add(FindingIds.MarkupActive, Active, file.Path);
                if (stylesheet) Findings.Add(FindingIds.XmlStylesheet, Verdict.Notice, file.Path);
                office?.Finish();
            });
        }
        finally
        {
            office?.Dispose();
        }
    }

    /// <summary>Skripte und Ereignisse in SVG und XHTML, dazu Skripte in Stylesheets.</summary>
    /// <param name="reader">Steht auf einem Element.</param>
    /// <param name="styled">Ein Stylesheet baut aus der Datei eine Webseite; dann gilt „script“ auch ohne Namensraum.</param>
    private static bool IsActive(System.Xml.XmlReader reader, bool styled)
    {
        const string transform = "http://www.w3.org/1999/XSL/Transform";
        var (name, space) = (reader.LocalName, reader.NamespaceURI);
        var page = space == "http://www.w3.org/1999/xhtml";
        var markup = page || space is "http://www.w3.org/2000/svg" or "http://www.w3.org/1998/Math/MathML";
        if (name == "script" && (markup || styled || space == "urn:schemas-microsoft-com:xslt")) return true;
        if (styled && space == transform && name == "element" && reader.GetAttribute("name") is { } made && made.EndsWith("script", StringComparison.OrdinalIgnoreCase)) return true;
        if (!markup) return false;
        if (name == "foreignObject" || MarkupRules.IsActiveElement(name)) return true;
        if (page && name == "meta" && reader.GetAttribute("http-equiv")?.Trim().Equals("refresh", StringComparison.OrdinalIgnoreCase) == true) return true;
        var hit = false;
        for (var more = reader.MoveToFirstAttribute(); more && !hit; more = !hit && reader.MoveToNextAttribute())
        {
            hit = MarkupRules.IsActiveAttribute(reader.LocalName) || MarkupRules.IsActiveValue(reader.Value) || MarkupRules.IsActiveAnimation(reader.LocalName, reader.Value);
        }
        reader.MoveToElement();
        return hit;
    }

    /// <summary>
    /// Eigener Typ des Betreibers zu dieser Datei. Passt nur die Endung, aber nicht der Rest, ist das ein Verstoß: Er hat gesagt, wie solche Dateien aussehen.
    /// </summary>
    private CustomFileType? MatchCustom(string extension, FileContent content, string path)
    {
        var candidates = policy.CustomTypes.Where(t => t.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) return null;
        var found = candidates.FirstOrDefault(t => HasMagic(t, content) && HasSize(t, content.Length));
        if (found is not null) return found;
        found = candidates.FirstOrDefault(t => HasMagic(t, content));
        if (found is not null) Findings.Add(FindingIds.TypeCustomSize, Verdict.Blocked, path, ("name", found.Name), ("bytes", content.Length));
        else Findings.Add(FindingIds.TypeCustomMagic, Verdict.Blocked, path, ("name", candidates[0].Name));
        return found ?? candidates[0];
    }

    private static bool HasMagic(CustomFileType type, FileContent content)
    {
        if (string.IsNullOrEmpty(type.Magic)) return true;
        byte[] magic;
        try
        {
            magic = Convert.FromHexString(type.Magic.Replace(" ", "", StringComparison.Ordinal));
        }
        catch (FormatException)
        {
            // Eine unlesbare Regel darf nichts durchlassen
            return false;
        }
        return content.Take(0, magic.Length).AsSpan().SequenceEqual(magic);
    }

    private static bool HasSize(CustomFileType type, long length) => length >= (type.MinBytes ?? 0) && length <= (type.MaxBytes ?? long.MaxValue);

    /// <summary>Wert für den Klartext, der selbst ein Text der Sprachdateien ist.</summary>
    public static string TypeKey(string id) => "findings.type." + id;
}
