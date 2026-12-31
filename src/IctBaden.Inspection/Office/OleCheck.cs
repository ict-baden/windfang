// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using IctBaden.Inspection.Archives;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Office;

/// <summary>Alte Office-Dateien (.doc, .xls, .ppt), verschlüsselte neue und Installationspakete: alles im OLE-Behälter.</summary>
internal static class OleCheck
{
    private const int LargestStream = 256 << 20;

    /// <summary>Ströme an der Wurzel, die sagen, was für ein Dokument es ist.</summary>
    private static readonly string[] Roots = ["WordDocument", "Workbook", "Book", "PowerPoint Document"];

    private static readonly Guid Installer = new("000C1084-0000-0000-C000-000000000046");
    private static readonly Guid Patch = new("000C1086-0000-0000-C000-000000000046");
    private static readonly Guid Transform = new("000C1082-0000-0000-C000-000000000046");

    public static string? Run(ExaminedFile file)
    {
        var ole = CompoundFile.Open(file.Content, file.Examination);
        if (ole is null)
        {
            file.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, file.Path);
            return file.Decide(file.Claimed?.Id is "doc" or "xls" or "ppt" or "msi" or "ole" ? file.Claimed.Id : "ole");
        }
        if (ole.Ambiguous) file.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, file.Path);
        if (ole.RootClass == Installer || ole.RootClass == Patch || ole.RootClass == Transform) return file.Decide("msi");
        if (ole.HasAtRoot("EncryptedPackage") && !ole.HasAtRoot("WordDocument") && !ole.HasAtRoot("Workbook"))
        {
            // Eine .docx mit Kennwort ist außen OLE; das ist kein Widerspruch zur Endung
            file.Findings.Add(FindingIds.OfficeEncrypted, Verdict.Unchecked, file.Path);
            return file.Decide(OfficePackage.TypeByExtension(file.Claimed) ?? "ole");
        }

        // Zwei Hauptteile nebeneinander: Die Endung entscheidet, welches Programm welchen öffnet. „Workbook“ und „Book“ zusammen schreibt Excel selbst, für ältere Fassungen
        var main = new List<string>();
        if (ole.HasAtRoot("WordDocument")) main.Add("doc");
        if (ole.HasAtRoot("Workbook") || ole.HasAtRoot("Book")) main.Add("xls");
        if (ole.HasAtRoot("PowerPoint Document")) main.Add("ppt");
        if (main.Count > 1) file.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, file.Path);
        return file.Decide(main.FirstOrDefault() ?? "ole", () => Inspect(file, ole));
    }

    /// <summary>Alle Ströme mit Text oder Tabellen zählen, auch in Unterordnern: Dort liegen eingebettete Dokumente, die ein Doppelklick öffnet.</summary>
    private static void Inspect(ExaminedFile file, CompoundFile ole)
    {
        Common(file, ole);
        Documents(ole, file.Examination, file.Path);
        if (ole.Has("PowerPoint Document")) file.Findings.Add(FindingIds.OfficePptMacros, Verdict.Unchecked, file.Path);
    }

    public static void Documents(CompoundFile ole, Examination examination, string path)
    {
        foreach (var word in ole.Streams("WordDocument")) Word(examination, path, ole, word);
        foreach (var book in ole.Streams("Workbook", "Book")) Excel(examination, path, ole, book);
    }

    /// <summary>VBA-Projekt: Ordner <c>VBA</c> mit seinen festen Strömen, egal wo es hängt.</summary>
    public static bool HasMacros(CompoundFile ole) => ole.Has("_VBA_PROJECT") || ole.Has("_VBA_PROJECT_CUR") || ole.Entries.Any(e => !e.IsStream && e.Name.Equals("VBA", StringComparison.OrdinalIgnoreCase));

    /// <summary>Enthält eine fremde Datei, nicht nur den Zustand eines Elements.</summary>
    public static bool HasPackage(CompoundFile ole) => ole.Has("\u0001Ole10Native") || ole.Has("Package");

    /// <summary>
    /// Geht alle Ströme durch. Eingebettete Dateien werden herausgeholt und geprüft, ebenso jedes Programm und jedes Archiv, gleich wie der Strom heißt. Was nicht zu einem Dokument gehört und
    /// sich nicht erkennen lässt, ist nicht prüfbar.
    /// </summary>
    /// <param name="ole">Behälter.</param>
    /// <param name="examination">Prüfung.</param>
    /// <param name="path">Sein Ort.</param>
    /// <param name="enter">Eine Ebene tiefer; erst gefragt, wenn wirklich etwas darin steckt.</param>
    public static void Streams(CompoundFile ole, Examination examination, string path, Func<Surroundings> enter)
    {
        if (ole.Ambiguous) examination.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
        var macros = HasMacros(ole);
        // In „vbaProject.bin“ liegt nichts als das Projekt; in einem Dokument hat es seinen eigenen Ordner
        var project = macros && !Roots.Any(ole.HasAtRoot);
        foreach (var entry in ole.Entries)
        {
            if (!entry.IsStream || entry.Length == 0) continue;
            examination.Cancelled.ThrowIfCancellationRequested();
            var file = entry.Name is "\u0001Ole10Native" or "Package" or "CONTENTS" or "EmbeddedOdf";
            var known = file || OleNames.IsKnown(entry) || macros && (project || OleNames.IsMacroPart(entry));
            using var content = ole.Open(entry);
            if (content is null)
            {
                examination.Findings.Add(file ? FindingIds.OfficeDamaged : FindingIds.OfficeUnknownPart, file ? Verdict.Blocked : Verdict.Unchecked, path);
                continue;
            }
            if (file) Embedded(entry, content, examination, path, enter());
            else Stream(entry, content, known, examination, path, enter);
        }
    }

    /// <summary>Holt die Datei heraus, die ein Doppelklick öffnen würde, und prüft sie.</summary>
    private static void Embedded(CompoundEntry entry, FileContent content, Examination examination, string path, Surroundings around)
    {
        examination.CountExpanded(content.Length);
        if (entry.Name != "\u0001Ole10Native")
        {
            Examine(entry.Name.ToLowerInvariant(), content);
            return;
        }
        if (content.Length > LargestStream)
        {
            examination.Findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, path);
            return;
        }
        var (name, data) = Native(content.Take(0, LargestStream));
        if (data.Length == 0) return;
        using var file = new MemoryContent(data);
        Examine(name, file);

        void Examine(string shown, FileContent part)
        {
            examination.CheckEntrySize(part.Length, around.Of(shown));
            examination.Examine(shown, part, around.Of(shown), around);
        }
    }

    /// <summary>Ein Strom, der keine eingebettete Datei sein soll.</summary>
    private static void Stream(CompoundEntry entry, FileContent content, bool known, Examination examination, string path, Func<Surroundings> enter)
    {
        var findings = examination.Findings;
        var name = OleNames.Shown(entry.Name);
        var type = TypeDetector.Detect(content);
        if (type is "png" or "jpeg" or "gif" or "bmp" or "tiff" or "webp" or "ico")
        {
            examination.Image(type, content, path);
            if (ZipDirectory.EndsLikeZip(content)) findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
            return;
        }
        // Ohne Kennbytes sagt nur der Name, dass jemand den Strom als Skript oder Webseite wieder herausholen soll
        if (type is not null || !known && FileTypes.ByExtension(NameRules.Extension(name)) is { Group: FileTypeGroup.Script or FileTypeGroup.Program } or { Id: "html" })
        {
            var around = enter();
            findings.Add(FindingIds.OfficeEmbedded, Verdict.Notice, path);
            examination.CountExpanded(content.Length);
            examination.CheckEntrySize(content.Length, around.Of(name));
            examination.Examine(name, content, around.Of(name), around);
        }
        else if (!known && ZipDirectory.HoldsZip(content)) findings.Add(FindingIds.ArchivePrefix, Verdict.Blocked, path);
        // Neuere Fassungen von Word legen in ihren eigenen Strömen Formen als ZIP ab, aber mittendrin
        else if (!known || ZipDirectory.EndsLikeZip(content)) findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
    }

    private static void Common(ExaminedFile file, CompoundFile ole)
    {
        Surroundings? inside = null;
        // Andere Dokumente (.msg, .vsd) sind ohnehin nicht prüfbar; ihre Ströme heißen, wie sie wollen
        if (Roots.Any(ole.HasAtRoot) || HasPackage(ole)) Streams(ole, file.Examination, file.Path, () => inside ??= file.Enter());
        var active = file.Examination.Active;
        if (HasMacros(ole)) file.Findings.Add(FindingIds.OfficeMacros, active, file.Path);
        // Word legt den Ordner „ObjectPool“ auch leer an; erst diese Einträge gehören zu einem Objekt
        if (ole.Entries.Any(e => e.Name is "\u0001Ole10Native" or "\u0003ObjInfo" || !e.IsStream && e.Name.StartsWith("MBD", StringComparison.Ordinal)))
            file.Findings.Add(FindingIds.OfficeOle, active, file.Path);
        if (ole.Entries.Any(e => e.Name.Equals("\u0003OCXNAME", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("OCXDATA", StringComparison.OrdinalIgnoreCase))) file.Findings.Add(FindingIds.OfficeActiveX, active, file.Path);
    }

    private static void Word(Examination examination, string path, CompoundFile ole, CompoundEntry entry)
    {
        var data = ole.Read(entry, LargestStream);
        if (data is null || data.Length < 32 || BinaryPrimitives.ReadUInt16LittleEndian(data) is not (0xA5EC or 0xA5DC))
        {
            examination.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
            return;
        }
        examination.CountExpanded(data.Length);
        var encrypted = (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(10)) & 0x0100) != 0;
        if (encrypted) examination.Findings.Add(FindingIds.OfficeEncrypted, Verdict.Unchecked, path);
        if (entry.Length > LargestStream) examination.Findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, path);
        var word = OldWord.Read(data, Beside);
        if (word.Dde) examination.Findings.Add(FindingIds.OfficeDde, examination.Active, path);
        if (word.Unclear && !encrypted) examination.Findings.Add(FindingIds.OfficeUnknownPart, Verdict.Unchecked, path);
        // Die eigene Vorlage nennt jede Datei; nur eine fremde lädt etwas nach
        if (word.Template is { } template && !encrypted && !OfficeParts.IsLocal(template)) examination.Findings.Add(FindingIds.OfficeExternal, examination.Active, path, ("target", template));

        // Die Tabelle liegt im selben Ordner; ein eingebettetes Dokument hat seine eigene
        FileContent? Beside(string name) =>
            ole.Entries.FirstOrDefault(e => e.IsStream && e.Folder == entry.Folder && e.AtRoot == entry.AtRoot && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } table ? ole.Open(table) : null;
    }

    /// <summary>Sätze der Arbeitsmappe: Makroblätter, Verschlüsselung, DDE-Verknüpfungen.</summary>
    private static void Excel(Examination examination, string path, CompoundFile ole, CompoundEntry entry)
    {
        var data = ole.Read(entry, LargestStream);
        if (data is null || data.Length < 8 || (BinaryPrimitives.ReadUInt16LittleEndian(data) & 0xFF) != 0x09)
        {
            examination.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
            return;
        }
        examination.CountExpanded(data.Length);
        var active = examination.Active;
        var (excel4, encrypted, hidden, dde, ended) = (false, false, false, false, false);
        for (var at = 0; at + 4 <= data.Length;)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
            var size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at + 2));
            if (at + 4 + size > data.Length) break;
            var record = data.AsSpan(at + 4, size);
            at += 4 + size;
            switch (id)
            {
                // Beginn eines Teils: Art 0x40 ist ein Makroblatt, auch wenn es im Verzeichnis anders heißt
                case 0x0809 when size >= 4 && BinaryPrimitives.ReadUInt16LittleEndian(record[2..]) == 0x0040:
                    excel4 = true;
                    break;
                case 0x0085 when size >= 6:
                    excel4 |= record[5] == 1;
                    hidden |= (record[4] & 3) == 2;
                    break;
                case 0x002F:
                    encrypted = true;
                    break;
                case 0x01AE when size > 4 && BinaryPrimitives.ReadUInt16LittleEndian(record[2..]) is not (0x0401 or 0x3A01):
                    dde |= record[4..].Contains((byte)3);
                    break;
                case 0x000A:
                    ended = true;
                    break;
            }
            // Hinter der Verschlüsselung sind nur noch die Kopfdaten der Sätze lesbar
            if (encrypted) break;
        }
        if (excel4) examination.Findings.Add(FindingIds.OfficeExcel4, active, path);
        if (hidden) examination.Findings.Add(FindingIds.OfficeHiddenSheet, Verdict.Notice, path);
        if (dde) examination.Findings.Add(FindingIds.OfficeDde, active, path);
        if (encrypted) examination.Findings.Add(FindingIds.OfficeEncrypted, Verdict.Unchecked, path);
        else if (!ended) examination.Findings.Add(FindingIds.OfficeDamaged, Verdict.Blocked, path);
        if (entry.Length > LargestStream) examination.Findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, path);
    }

    /// <summary>„Ole10Native“ des Objektpaketierers: Länge, Kennung, Beschriftung, Dateiname, Pfad, dann die Datei.</summary>
    private static (string Name, ReadOnlyMemory<byte> File) Native(byte[] data)
    {
        const string Unknown = "object";
        try
        {
            var at = 6;
            Text(data, ref at);
            var name = Text(data, ref at);
            at += 4;
            var pathLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
            at = checked(at + 4 + pathLength);
            var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at));
            at += 4;
            if (length <= 0 || length > data.Length - at) return (Unknown, data.AsMemory(4));
            name = name[(name.LastIndexOfAny(['\\', '/']) + 1)..];
            return (name.Length == 0 ? Unknown : name, data.AsMemory(at, length));
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            // Andere Programme legen hier ihre Daten ohne diesen Kopf ab
            return (Unknown, data.AsMemory(Math.Min(4, data.Length)));
        }
    }

    private static string Text(byte[] data, ref int at)
    {
        var end = Array.IndexOf(data, (byte)0, at);
        if (end < 0) throw new ArgumentException("Text ohne Ende.");
        var text = Encoding.Latin1.GetString(data, at, end - at);
        at = end + 1;
        return text;
    }
}
