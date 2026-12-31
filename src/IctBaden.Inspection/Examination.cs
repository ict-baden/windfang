// SPDX-License-Identifier: MIT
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
internal sealed class Examination(InspectionPolicy policy, HeldMemory memory, long fileLength, CancellationToken ct)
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
            "png" or "jpeg" or "gif" or "bmp" or "webp" => file.Decide(type, () => Image(file, type)),
            not null => file.Decide(type),
            null => Unnamed(file),
        };
    }

    private void Image(ExaminedFile file, string type)
    {
        var end = ImageProbe.End(type, file.Content);
        if (end is null) return;
        if (end < 0) Findings.Add(FindingIds.TypeNotAsNamed, Verdict.Blocked, file.Path, ("expected", TypeKey(type)));
        else if (end < file.Content.Length) Findings.Add(FindingIds.TypeTrailing, Verdict.Notice, file.Path, ("bytes", file.Content.Length - end));
    }

    /// <summary>Alles ohne Kennbytes: Text oder unbekannt.</summary>
    private string? Unnamed(ExaminedFile file)
    {
        var kind = TextProbe.Probe(file.Content);
        if (kind is null) return file.Unknown();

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
            "html" => file.Decide("html", () =>
            {
                TextCheck.Characters(file.Content, kind, file.Path, Findings, false, ct);
                if (TextCheck.HasActiveMarkup(file.Content, kind, ct)) Findings.Add(FindingIds.MarkupActive, Active, file.Path);
            }),
            "intelhex" or "srec" => TextCheck.Firmware(type, file.Content, kind, file.Path, Findings, ct) is null ? file.NotAsNamed(type) : file.Decide(type),
            "step" when !start.StartsWith("iso-10303-21;", StringComparison.Ordinal) => file.NotAsNamed(type),
            _ => file.Decide(type, () => TextCheck.Characters(file.Content, kind, file.Path, Findings, false, ct)),
        };
    }

    private string? Xml(ExaminedFile file, string type)
    {
        string? root = null;
        var active = false;
        var stylesheet = false;
        var fine = XmlCheck.Report(file.Content, file.Path, Findings, ct, reader =>
        {
            if (reader.NodeType == System.Xml.XmlNodeType.ProcessingInstruction) stylesheet |= reader.Name == "xml-stylesheet";
            if (reader.NodeType != System.Xml.XmlNodeType.Element) return;
            root ??= reader.LocalName;
            active |= IsActive(reader);
        });
        if (!fine) return file.Decide(type);
        var actual = root switch { "svg" => "svg", "RSLogix5000Content" => "l5x", "html" => "html", _ => "xml" };
        // SVG und L5X heißen oft einfach .xml, das ist kein Widerspruch
        if (type == "xml" && actual is "l5x" or "svg") actual = file.Claimed?.Id == "xml" ? "xml" : actual;
        return file.Decide(actual, () =>
        {
            if (active) Findings.Add(FindingIds.MarkupActive, Active, file.Path);
            if (stylesheet) Findings.Add(FindingIds.XmlStylesheet, Verdict.Notice, file.Path);
        });
    }

    /// <summary>Skripte und Ereignisse in SVG und XHTML, dazu Skripte in Stylesheets.</summary>
    private static bool IsActive(System.Xml.XmlReader reader)
    {
        var markup = reader.NamespaceURI is "http://www.w3.org/2000/svg" or "http://www.w3.org/1999/xhtml";
        if (reader.LocalName == "script" && (markup || reader.NamespaceURI == "urn:schemas-microsoft-com:xslt")) return true;
        if (!markup) return false;
        if (reader.LocalName is "foreignObject" or "iframe" or "object" or "embed") return true;
        for (var i = 0; i < reader.AttributeCount; i++)
        {
            reader.MoveToAttribute(i);
            var value = reader.Value.AsSpan().TrimStart();
            var hit = reader.LocalName.StartsWith("on", StringComparison.OrdinalIgnoreCase) || value.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || value.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase);
            if (!hit) continue;
            reader.MoveToElement();
            return true;
        }
        reader.MoveToElement();
        return false;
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
