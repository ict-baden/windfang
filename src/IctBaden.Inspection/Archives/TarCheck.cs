// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;
using IctBaden.Inspection.Types;

namespace IctBaden.Inspection.Archives;

/// <summary>
/// TAR: nur gewöhnliche Dateien und Ordner, jeder Kopf mit richtiger Prüfsumme, hinter dem Ende nichts als Nullen. Die Köpfe werden selbst gelesen: Bei TAR stehen Name und Länge gern an
/// mehreren Stellen, und die Programme sind sich nicht einig, welche gilt. Erlaubt ist deshalb nur, was alle gleich lesen.
/// </summary>
internal static class TarCheck
{
    private const int BlockBytes = 512;

    /// <summary>Größte Sammlung zusätzlicher Angaben zu einem Eintrag.</summary>
    private const int LargestAttributes = 1 << 20;

    /// <summary>Zusätzliche Angaben, die nichts daran ändern, was herauskommt.</summary>
    private static readonly HashSet<string> Harmless = new(StringComparer.Ordinal) { "comment", "mtime", "atime", "ctime", "uid", "gid", "uname", "gname", "charset", "LIBARCHIVE.creationtime", "RHT.security.selinux" };

    private static readonly string[] HarmlessPrefixes = ["SCHILY.xattr.", "SCHILY.acl.", "LIBARCHIVE.xattr.", "MSWINDOWS."];

    private static readonly HashSet<string> HarmlessNumbers = new(StringComparer.Ordinal) { "SCHILY.dev", "SCHILY.ino", "SCHILY.nlink", "SCHILY.fflags" };

    public static string? Run(ExaminedFile file) => file.Decide("tar", () => Entries(file));

    private static void Entries(ExaminedFile file)
    {
        var content = file.Content;
        var inside = file.Enter();
        var names = new ArchiveNames(file.Findings, inside);
        var head = new byte[BlockBytes];
        var pending = new Pending();
        long at = 0;
        while (true)
        {
            if (at == content.Length && at > 0)
            {
                // Zu den Angaben fehlt der Eintrag
                file.Findings.Add(pending.Any ? FindingIds.ArchiveDamaged : FindingIds.ArchiveNoEnd, pending.Any ? Verdict.Blocked : Verdict.Notice, file.Path);
                return;
            }
            if (!content.TryRead(at, head)) break;
            if (head.AsSpan().IndexOfAnyExcept((byte)0) < 0)
            {
                if (pending.Any) break;
                CheckEnd(file, at);
                return;
            }
            if (!TypeDetector.IsTar(head) || Number(head.AsSpan(124, 12)) is not { } length) break;
            file.Examination.CountEntries(1);
            var kind = (char)head[156];
            var data = at + BlockBytes;

            if (kind is 'x' or 'g' or 'L' or 'K')
            {
                if (length > LargestAttributes || length > content.Length - data) break;
                file.Examination.CountExpanded(length);
                var bytes = content.Take(data, (int)length);
                if (kind is 'x' or 'g')
                {
                    if (Attributes(bytes) is not { } attributes) break;
                    // Sie gälten für alle folgenden Einträge; dort liest sie aber nicht jedes Programm
                    if (kind == 'g' && attributes.Any(a => !IsHarmless(a.Key)) || kind == 'x' && !pending.Add(attributes))
                    {
                        file.Findings.Add(FindingIds.ArchiveMismatch, Verdict.Blocked, file.Path);
                        return;
                    }
                }
                else if (!pending.Add(kind, bytes)) break;
                at = data + Padded(length);
                continue;
            }

            var stored = StoredName(head);
            var name = pending.Path ?? pending.LongName ?? stored;
            var path = inside.Of(name);
            if (pending.LongName is not null && pending.Path is not null && pending.LongName != pending.Path || !FitsStored(stored, name) || pending.Size is { } large && large != length && length != 0)
            {
                file.Findings.Add(FindingIds.ArchiveMismatch, Verdict.Blocked, path);
                return;
            }
            length = pending.Size ?? length;
            if (pending.Sparse) file.Findings.Add(FindingIds.ArchiveSpecial, Verdict.Blocked, path);
            else if (pending.Unknown) file.Findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, path);
            pending = new Pending();

            // Sehr alte Archive kennen keine Ordner: Dort endet der Name mit einem Schrägstrich
            var folder = kind == '5' || kind == '\0' && name.EndsWith('/');
            // Ob hinter einem Ordner oder einer Verknüpfung mit Länge noch Daten kommen, sieht jedes Programm anders
            if (length != 0 && (folder || kind is not ('0' or '\0' or '7')))
            {
                file.Findings.Add(kind is '0' or '\0' or '5' ? FindingIds.ArchiveMismatch : kind is '1' or '2' ? FindingIds.ArchiveLink : FindingIds.ArchiveSpecial, Verdict.Blocked, path);
                return;
            }
            var plain = names.Check(name, folder);
            switch (kind)
            {
                case '1' or '2':
                    file.Findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
                    break;
                case '0' or '\0' or '7' when !folder:
                    if (length > content.Length - data)
                    {
                        file.Findings.Add(FindingIds.ArchiveDamaged, Verdict.Blocked, file.Path);
                        return;
                    }
                    file.Examination.CountExpanded(length);
                    file.Examination.CheckEntrySize(length, path);
                    using (var part = content.Slice(data, length)) file.Examination.Examine(plain ?? name, part, path, inside);
                    break;
                default:
                    if (!folder) file.Findings.Add(FindingIds.ArchiveSpecial, Verdict.Blocked, path);
                    break;
            }
            at = data + Padded(length);
        }
        file.Findings.Add(FindingIds.ArchiveDamaged, Verdict.Blocked, file.Path);
    }

    /// <summary>Hinter dem ersten leeren Block steht nichts mehr. Fehlt der zweite, ist das Archiv vielleicht abgeschnitten.</summary>
    private static void CheckEnd(ExaminedFile file, long end)
    {
        if (file.Content.Length < end + 2 * BlockBytes) file.Findings.Add(FindingIds.ArchiveNoEnd, Verdict.Notice, file.Path);
        var buffer = new byte[64 * 1024];
        int read;
        for (var at = end; (read = file.Content.Read(at, buffer)) > 0; at += read)
        {
            file.Examination.Cancelled.ThrowIfCancellationRequested();
            if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) < 0) continue;
            file.Findings.Add(FindingIds.ArchiveAppended, Verdict.Blocked, file.Path);
            return;
        }
    }

    private static long Padded(long length) => (length + BlockBytes - 1) / BlockBytes * BlockBytes;

    /// <summary>Zahl im Kopf: oktal, oder binär mit gesetztem ersten Bit (GNU, für große Dateien).</summary>
    private static long? Number(ReadOnlySpan<byte> field)
    {
        if (field[0] == 0x80) return field[1..4].IndexOfAnyExcept((byte)0) < 0 && BinaryPrimitives.ReadInt64BigEndian(field[4..]) is >= 0 and < long.MaxValue / 2 and var large ? large : null;
        var text = field.TrimStart((byte)' ');
        long value = 0;
        var digits = 0;
        while (digits < text.Length && text[digits] is >= (byte)'0' and <= (byte)'7') value = value * 8 + text[digits++] - '0';
        // Dahinter nur noch Füllzeichen: „10 7“ läse mancher als 10, mancher als 107
        return text[digits..].IndexOfAnyExcept((byte)' ', (byte)0) < 0 ? value : null;
    }

    /// <summary>Name aus dem Kopf selbst. Nur in Köpfen nach POSIX steht vorn noch ein Ordner.</summary>
    private static string StoredName(ReadOnlySpan<byte> head)
    {
        var name = Text(head[..100]);
        return head[257..263].SequenceEqual("ustar\0"u8) && head[345] != 0 ? Text(head[345..500]) + "/" + name : name;
    }

    private static string Text(ReadOnlySpan<byte> bytes)
    {
        var end = bytes.IndexOf((byte)0);
        if (end >= 0) bytes = bytes[..end];
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }

    /// <summary>
    /// Der Name im Kopf ist nur die Notlösung, wenn der richtige nicht hineinpasst: gekürzt oder ohne Umlaute. Ein Programm, das die zusätzlichen Angaben nicht kennt, legt trotzdem genau ihn an.
    /// </summary>
    private static bool FitsStored(string stored, string name)
    {
        if (stored == name || stored == name.TrimEnd('/')) return true;
        // Ältere Fassungen von GNU tar lassen im Kopf immer Platz für eine Null: Von genau 100 Zeichen stehen dort nur 99
        var shortened = name.Length == 100 && stored.Length == 99 && name.StartsWith(stored, StringComparison.Ordinal);
        if (name.Length <= 100 && Ascii.IsValid(name) && !shortened) return false;
        var extension = NameRules.Extension(stored);
        return extension == NameRules.Extension(name) || FileTypes.ByExtension(extension)?.Group is not (FileTypeGroup.Script or FileTypeGroup.Program);
    }

    private static bool IsHarmless(string key) => Harmless.Contains(key) || HarmlessNumbers.Contains(key) || HarmlessPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal));

    /// <summary>„Länge Schlüssel=Wert“ je Zeile; <c>null</c>, wenn der Aufbau nicht stimmt.</summary>
    private static List<KeyValuePair<string, byte[]>>? Attributes(ReadOnlySpan<byte> bytes)
    {
        var result = new List<KeyValuePair<string, byte[]>>();
        while (bytes.Length > 0)
        {
            var space = bytes.IndexOf((byte)' ');
            if (space is < 1 or > 9 || !int.TryParse(bytes[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var length)) return null;
            if (length < space + 3 || length > bytes.Length || bytes[length - 1] != '\n') return null;
            var record = bytes[(space + 1)..(length - 1)];
            var equals = record.IndexOf((byte)'=');
            if (equals < 1) return null;
            result.Add(new(Encoding.UTF8.GetString(record[..equals]), record[(equals + 1)..].ToArray()));
            bytes = bytes[length..];
        }
        return result;
    }

    /// <summary>Was die Köpfe davor über den nächsten Eintrag sagen.</summary>
    private sealed class Pending
    {
        private bool _attributes;

        public string? Path { get; private set; }
        public string? LongName { get; private set; }
        public long? Size { get; private set; }

        /// <summary>Datei mit Löchern: Name und Aufbau stehen nur in den Angaben von GNU.</summary>
        public bool Sparse { get; private set; }

        public bool Unknown { get; private set; }

        public bool Any => _attributes || LongName is not null || _link;

        private bool _link;

        /// <summary><c>false</c>: Dieselbe Angabe steht zweimal da oder ist nicht lesbar.</summary>
        public bool Add(List<KeyValuePair<string, byte[]>> attributes)
        {
            if (_attributes || attributes.DistinctBy(a => a.Key).Count() != attributes.Count) return false;
            _attributes = true;
            foreach (var (key, value) in attributes)
            {
                switch (key)
                {
                    case "path":
                        if (value.Length == 0 || value.Contains((byte)0)) return false;
                        Path = Text(value);
                        break;
                    case "size":
                        if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size > long.MaxValue / 2) return false;
                        Size = size;
                        break;
                    // Verknüpfungen sind ohnehin gesperrt
                    case "linkpath": break;
                    default:
                        Sparse |= key.StartsWith("GNU.sparse.", StringComparison.Ordinal) || key == "SCHILY.realsize";
                        Unknown |= !IsHarmless(key);
                        break;
                }
            }
            return true;
        }

        public bool Add(char kind, byte[] name)
        {
            if (kind == 'K') return !_link && (_link = true);
            if (LongName is not null) return false;
            LongName = Text(name);
            return LongName.Length > 0;
        }
    }
}
