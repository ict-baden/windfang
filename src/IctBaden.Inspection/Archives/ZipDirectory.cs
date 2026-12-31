// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Archives;

/// <summary>Ein Eintrag, dessen beide Beschreibungen übereinstimmen.</summary>
/// <param name="Index">Platz im Verzeichnis.</param>
/// <param name="Name">Pfad im Archiv.</param>
/// <param name="Method">Packverfahren.</param>
/// <param name="Encrypted">Verschlüsselt.</param>
/// <param name="Link">Verknüpfung (Unix).</param>
/// <param name="Crc">Angekündigte Prüfsumme.</param>
/// <param name="PackedLength">Länge der gepackten Daten.</param>
/// <param name="Length">Angekündigte Länge entpackt.</param>
/// <param name="DataOffset">Anfang der gepackten Daten.</param>
internal sealed record ZipEntry(int Index, string Name, int Method, bool Encrypted, bool Link, uint Crc, long PackedLength, long Length, long DataOffset)
{
    public bool IsFolder => Name.EndsWith('/');
}

/// <summary>
/// Strenge Strukturprüfung eines ZIP. Verschiedene Programme lesen ein mehrdeutiges ZIP verschieden, deshalb muss es genau eine Lesart geben: ein Ende am Dateiende,
/// ein Verzeichnis direkt davor, Einträge lückenlos ab Byte 0, und der Kopf vor den Daten sagt dasselbe wie das Verzeichnis.
/// </summary>
internal static class ZipDirectory
{
    private const uint LocalSignature = 0x04034B50;
    private const uint CentralSignature = 0x02014B50;
    private const uint EndSignature = 0x06054B50;
    private const uint End64Signature = 0x06064B50;
    private const uint Locator64Signature = 0x07064B50;
    private const uint DescriptorSignature = 0x08074B50;
    private const int EndBytes = 22;
    private static readonly Encoding Dos = CodePagesEncodingProvider.Instance.GetEncoding(437)!;

    /// <summary>Shift-JIS, GBK, Koreanisch, Big5 und GB18030.</summary>
    private static readonly Encoding[] DoubleByte = [.. new[] { 932, 936, 949, 950, 54936 }.Select(page => CodePagesEncodingProvider.Instance.GetEncoding(page, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!)];

    /// <summary>Endet irgendeine Datei mit einem vollständigen ZIP-Verzeichnis?</summary>
    public static bool EndsLikeZip(FileContent content)
    {
        var end = FindEnd(content, out _);
        return end >= 0 && IsEnd(content, end);
    }

    /// <summary>
    /// Steckt am Ende ein ZIP, auch wenn dahinter noch etwas steht? Entpacker suchen das Verzeichnis auf den letzten 64 KB. Nur für Daten, in denen ein Archiv nichts verloren hat: In einem TAR
    /// oder einem alten Word-Dokument liegt ein eingebettetes ZIP mit Recht so.
    /// </summary>
    public static bool HoldsZip(FileContent content)
    {
        if (EndsLikeZip(content)) return true;
        var bytes = (int)Math.Min(content.Length, ushort.MaxValue + EndBytes);
        var from = content.Length - bytes;
        var tail = content.Take(from, bytes).AsSpan();
        for (int at; (at = tail.LastIndexOf("PK\x05\x06"u8)) >= 0; tail = tail[..at])
        {
            // Ein leeres Verzeichnis könnte Zufall sein und enthält ohnehin nichts
            if (content.Length - from - at >= EndBytes && BinaryPrimitives.ReadUInt32LittleEndian(content.Take(from + at + 12, 4)) != 0 && IsEnd(content, from + at)) return true;
        }
        return false;
    }

    private static bool IsEnd(FileContent content, long end)
    {
        var record = content.Take(end, EndBytes);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(12));
        if (size == uint.MaxValue) return true;
        if (size == 0) return BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(10)) == 0;
        return size <= end && Signature(content, end - size) is CentralSignature or End64Signature || size + 76 <= end && Signature(content, end - size - 76) == CentralSignature;
    }

    /// <summary>Liest alle Einträge in der Reihenfolge der Daten. <c>null</c>: nicht eindeutig oder nicht prüfbar, der Grund steht in den Befunden.</summary>
    public static List<ZipEntry>? Read(FileContent content, string path, Examination examination)
    {
        var findings = examination.Findings;
        var end = FindEnd(content, out var other);
        if (end < 0)
        {
            return Fail(other || HasEarlierEnd(content) ? FindingIds.ArchiveAppended : FindingIds.ArchiveDamaged);
        }
        // Ein zweites Ende im Kommentar: Manche Programme nehmen das andere
        if (other) return Fail(FindingIds.ArchiveAppended);

        var record = content.Take(end, EndBytes).AsSpan();
        var disk = BinaryPrimitives.ReadUInt16LittleEndian(record[4..]);
        var directoryDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[6..]);
        long onDisk = BinaryPrimitives.ReadUInt16LittleEndian(record[8..]);
        long count = BinaryPrimitives.ReadUInt16LittleEndian(record[10..]);
        long size = BinaryPrimitives.ReadUInt32LittleEndian(record[12..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(record[16..]);
        var directoryEnd = end;

        Span<byte> locator = stackalloc byte[20];
        if (content.TryRead(end - 20, locator) && BinaryPrimitives.ReadUInt32LittleEndian(locator) == Locator64Signature)
        {
            var at = (long)BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);
            var large = new byte[56];
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator[16..]) > 1) return Fail(FindingIds.ArchiveMultipart, Verdict.Unchecked);
            if (!content.TryRead(end - 20 - 56, large) || BinaryPrimitives.ReadUInt32LittleEndian(large) != End64Signature || BinaryPrimitives.ReadUInt64LittleEndian(large.AsSpan(4)) != 44) return Fail(FindingIds.ArchiveDamaged);
            directoryEnd = end - 20 - 56;
            if (at != directoryEnd) return Fail(at < directoryEnd ? FindingIds.ArchivePrefix : FindingIds.ArchiveDamaged);
            var (onDisk64, count64, size64, offset64) = (Long(large, 24), Long(large, 32), Long(large, 40), Long(large, 48));
            // Die kleinen Felder sagen dasselbe oder verweisen ausdrücklich auf die großen
            if (Differs(count, ushort.MaxValue, count64) || Differs(onDisk, ushort.MaxValue, onDisk64) || Differs(size, uint.MaxValue, size64) || Differs(offset, uint.MaxValue, offset64)) return Fail(FindingIds.ArchiveMismatch);
            (onDisk, count, size, offset) = (onDisk64, count64, size64, offset64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(large.AsSpan(16)) != 0 || BinaryPrimitives.ReadUInt32LittleEndian(large.AsSpan(20)) != 0) return Fail(FindingIds.ArchiveMultipart, Verdict.Unchecked);
        }
        else if (disk != 0 || directoryDisk != 0) return Fail(FindingIds.ArchiveMultipart, Verdict.Unchecked);
        if (onDisk != count) return Fail(FindingIds.ArchiveMismatch);
        if (count < 0 || size < 0 || offset < 0 || size > directoryEnd || offset > directoryEnd) return Fail(FindingIds.ArchiveDamaged);
        var start = directoryEnd - size;
        if (offset < start) return Fail(FindingIds.ArchivePrefix);
        if (offset > start) return Fail(FindingIds.ArchiveDamaged);
        if (count > size / 46) return Fail(FindingIds.ArchiveDamaged);
        examination.CountEntries(count);

        var central = new List<Central>((int)count);
        var position = start;
        for (var i = 0; i < count; i++)
        {
            examination.Cancelled.ThrowIfCancellationRequested();
            var entry = ReadCentral(content, i, ref position, directoryEnd);
            if (entry is null) return Fail(FindingIds.ArchiveDamaged);
            central.Add(entry);
        }
        if (position != directoryEnd) return Fail(FindingIds.ArchiveGap);

        central.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        var entries = new List<ZipEntry>(central.Count);
        long expected = 0;
        for (var i = 0; i < central.Count; i++)
        {
            examination.Cancelled.ThrowIfCancellationRequested();
            var entry = central[i];
            if (entry.Offset < expected) return Fail(FindingIds.ArchiveOverlap, entry: entry.Shown);
            if (entry.Offset > expected) return Fail(i == 0 ? FindingIds.ArchivePrefix : FindingIds.ArchiveGap, entry: entry.Shown);
            var next = i + 1 < central.Count ? central[i + 1].Offset : start;
            var problem = ReadLocal(content, entry, next, out expected, out var data, out var local);
            if (problem is not null) return Fail(problem, entry: entry.Shown);
            var name = Name(entry, local, out problem);
            if (name is null) return Fail(problem!, entry: entry.Shown);
            entries.Add(new ZipEntry(entry.Index, name, entry.Method, (entry.Flags & 0x2041) != 0, entry.IsLink, entry.Crc, entry.Packed, entry.Length, data));
        }
        if (expected != start) return Fail(FindingIds.ArchiveGap);
        return entries;

        List<ZipEntry>? Fail(string id, Verdict verdict = Verdict.Blocked, string? entry = null)
        {
            findings.Add(id, verdict, entry is null ? path : path.Length == 0 ? entry : path + " › " + entry);
            return null;
        }
    }

    /// <summary>
    /// Ende-Satz, dessen Kommentar genau bis zum Dateiende reicht; sonst -1. <paramref name="other"/>: Es gibt noch einen weiteren.
    /// </summary>
    private static long FindEnd(FileContent content, out bool other)
    {
        other = false;
        var bytes = (int)Math.Min(content.Length, ushort.MaxValue + EndBytes);
        if (bytes < EndBytes) return -1;
        var tail = content.Take(content.Length - bytes, bytes).AsSpan();
        long found = -1;
        for (var search = tail; search.LastIndexOf("PK\x05\x06"u8) is var at and >= 0; search = search[..at])
        {
            if (at + EndBytes <= tail.Length && at + EndBytes + BinaryPrimitives.ReadUInt16LittleEndian(tail[(at + 20)..]) == tail.Length && found < 0) found = content.Length - bytes + at;
            // Ein eingepacktes (ungepackt abgelegtes) ZIP weiter vorn ist kein zweites Ende; es liegt vor dem Verzeichnis
            else if (found < 0) other = true;
        }
        return found;
    }

    /// <summary>Liegt das Ende weiter vorn, wurde etwas angehängt; sonst fehlt es. Beides sperrt, nur der Satz ist ein anderer.</summary>
    private static bool HasEarlierEnd(FileContent content)
    {
        const int Overlap = 3;
        var buffer = new byte[1 << 20];
        var stop = Math.Max(0, content.Length - (64L << 20));
        for (var end = content.Length; end > stop; end -= buffer.Length - Overlap)
        {
            var start = Math.Max(stop, end - buffer.Length);
            if (buffer.AsSpan(0, content.ReadUpTo(start, buffer.AsSpan(0, (int)(end - start)))).IndexOf("PK\x05\x06"u8) >= 0) return true;
            if (start == stop) break;
        }
        return false;
    }

    private static Central? ReadCentral(FileContent content, int index, ref long position, long end)
    {
        Span<byte> head = stackalloc byte[46];
        if (position + head.Length > end || !content.TryRead(position, head) || BinaryPrimitives.ReadUInt32LittleEndian(head) != CentralSignature) return null;
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head[28..]);
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(head[30..]);
        var commentLength = BinaryPrimitives.ReadUInt16LittleEndian(head[32..]);
        if (position + 46 + nameLength + extraLength + commentLength > end || BinaryPrimitives.ReadUInt16LittleEndian(head[34..]) is not (0 or ushort.MaxValue)) return null;
        var name = content.Take(position + 46, nameLength);
        var extra = content.Take(position + 46 + nameLength, extraLength);
        position += 46 + nameLength + extraLength + commentLength;

        long packed = BinaryPrimitives.ReadUInt32LittleEndian(head[20..]);
        long length = BinaryPrimitives.ReadUInt32LittleEndian(head[24..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(head[42..]);
        if (packed == uint.MaxValue || length == uint.MaxValue || offset == uint.MaxValue)
        {
            var large = Extra(extra, 0x0001);
            if (length == uint.MaxValue && !Next(ref large, ref length) || packed == uint.MaxValue && !Next(ref large, ref packed) || offset == uint.MaxValue && !Next(ref large, ref offset)) return null;
        }
        if (packed < 0 || length < 0 || offset < 0) return null;
        // Nur Unix (3) und macOS (19) legen Dateiarten in den oberen 16 Bit ab
        var link = head[5] is 3 or 19 && BinaryPrimitives.ReadUInt32LittleEndian(head[38..]) >> 28 == 0xA;
        return new Central(index, BinaryPrimitives.ReadUInt16LittleEndian(head[8..]), BinaryPrimitives.ReadUInt16LittleEndian(head[10..]), BinaryPrimitives.ReadUInt32LittleEndian(head[16..]), packed, length, offset, name, extra, link);
    }

    /// <summary>Vergleicht den Kopf vor den Daten mit dem Verzeichnis und liefert, wo der Eintrag wirklich endet.</summary>
    private static string? ReadLocal(FileContent content, Central entry, long next, out long end, out long data, out byte[] extra)
    {
        end = data = 0;
        extra = [];
        Span<byte> head = stackalloc byte[30];
        if (!content.TryRead(entry.Offset, head) || BinaryPrimitives.ReadUInt32LittleEndian(head) != LocalSignature) return FindingIds.ArchiveMismatch;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(head[6..]);
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(head[26..]);
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(head[28..]);
        var name = content.Take(entry.Offset + 30, nameLength);
        if (name.Length != nameLength || !name.AsSpan().SequenceEqual(entry.Name) || BinaryPrimitives.ReadUInt16LittleEndian(head[8..]) != entry.Method) return FindingIds.ArchiveMismatch;
        // Verschlüsselung und nachgestellte Längen müssen gleich angekündigt sein; die Zeichenkodierung nur, wenn sie etwas ändert
        if (((flags ^ entry.Flags) & 0x2049) != 0 || ((flags ^ entry.Flags) & 0x0800) != 0 && name.Any(b => b >= 0x80)) return FindingIds.ArchiveMismatch;

        data = entry.Offset + 30 + nameLength + extraLength;
        end = data + entry.Packed;
        if (end < data || end > next) return FindingIds.ArchiveOverlap;
        long packed = BinaryPrimitives.ReadUInt32LittleEndian(head[18..]);
        long length = BinaryPrimitives.ReadUInt32LittleEndian(head[22..]);
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(head[14..]);
        extra = content.Take(entry.Offset + 30 + nameLength, extraLength);
        if (HasTwice(extra) || HasTwice(entry.Extra)) return FindingIds.ArchiveMismatch;
        var large = Extra(extra, 0x0001);
        var hasLarge = large.Length > 0;
        if (length == uint.MaxValue && !Next(ref large, ref length) || packed == uint.MaxValue && !Next(ref large, ref packed)) return FindingIds.ArchiveMismatch;

        if ((flags & 8) == 0) return crc == entry.Crc && packed == entry.Packed && length == entry.Length ? null : FindingIds.ArchiveMismatch;
        // Die Angaben stehen hinter den Daten; vorn darf nur null stehen oder dasselbe
        if (crc != 0 && crc != entry.Crc || packed != 0 && packed != entry.Packed || length != 0 && length != entry.Length) return FindingIds.ArchiveMismatch;
        var descriptor = content.Take(end, 24).AsSpan();
        foreach (var signed in (ReadOnlySpan<bool>)[true, false])
        {
            foreach (var wide in (ReadOnlySpan<bool>)[hasLarge, !hasLarge])
            {
                var bytes = (signed ? 4 : 0) + (wide ? 20 : 12);
                if (descriptor.Length < bytes || end + bytes > next) continue;
                var part = descriptor[..bytes];
                if (signed)
                {
                    if (BinaryPrimitives.ReadUInt32LittleEndian(part) != DescriptorSignature) continue;
                    part = part[4..];
                }
                var same = BinaryPrimitives.ReadUInt32LittleEndian(part) == entry.Crc && (wide
                    ? BinaryPrimitives.ReadInt64LittleEndian(part[4..]) == entry.Packed && BinaryPrimitives.ReadInt64LittleEndian(part[12..]) == entry.Length
                    : BinaryPrimitives.ReadUInt32LittleEndian(part[4..]) == entry.Packed && BinaryPrimitives.ReadUInt32LittleEndian(part[8..]) == entry.Length);
                // Beide Breiten können zufällig passen; richtig ist die, hinter der es lückenlos weitergeht
                if (!same || end + bytes != next) continue;
                end += bytes;
                return null;
            }
        }
        return FindingIds.ArchiveMismatch;
    }

    /// <summary>
    /// Name in Unicode. Ein zusätzlicher Unicode-Name (Info-ZIP) steht neben dem alten, und jedes Programm zeigt einen von beiden: Er darf nur dort abweichen, wo der alte ein Zeichen nicht
    /// darstellen kann, und nie in der Endung.
    /// </summary>
    private static string? Name(Central entry, byte[] local, out string? problem)
    {
        problem = FindingIds.ArchiveNameInvalid;
        string name;
        var strict = new UTF8Encoding(false, true);
        try
        {
            name = (entry.Flags & 0x0800) != 0 ? strict.GetString(entry.Name) : Old(entry.Name);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        var first = Extra(entry.Extra, 0x7075);
        var second = Extra(local, 0x7075);
        if (first.Length == 0 && second.Length == 0) return name;
        problem = FindingIds.ArchiveMismatch;
        if (first.Length > 0 && second.Length > 0 && !first.SequenceEqual(second)) return null;
        var unicode = first.Length > 0 ? first : second;
        // Mit falscher Prüfsumme gilt das Feld nicht, aber nicht jedes Programm rechnet nach
        var sum = new Crc32();
        sum.Append(entry.Name);
        if (unicode.Length <= 5 || unicode[0] != 1 || BinaryPrimitives.ReadUInt32LittleEndian(unicode[1..]) != sum.Value) return null;
        try
        {
            var better = strict.GetString(unicode[5..]);
            return better == name || IsSameName(entry.Name, better) ? better : null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Beide Namen meinen dasselbe: Alles, was ASCII ist, steht in beiden gleich, und für jedes andere Zeichen steht im alten ein fremdes Byte oder ein Lückenbüßer.</summary>
    private static bool IsSameName(byte[] old, string better)
    {
        var dot = Array.LastIndexOf(old, (byte)'.');
        var extension = dot < 0 ? [] : old.AsSpan(dot);
        // Eine Endung mit fremden Zeichen sieht in jedem Programm anders aus
        if (extension.ContainsAnyInRange((byte)0x80, (byte)0xFF) || !better.EndsWith(Encoding.ASCII.GetString(extension), StringComparison.Ordinal)) return false;
        if (better.LastIndexOf('.') != (dot < 0 ? -1 : better.Length - extension.Length)) return false;
        // In Ostasien besteht ein Zeichen oft aus zwei Byte, und das zweite kann ein ASCII-Zeichen sein. Dann muss der alte Name in einer dieser Kodierungen genau der neue sein
        if (DoubleByte.Any(e => IsText(e, old, better))) return true;
        if (old.Length != better.Length) return old.Where(b => b < 0x80).Select(b => (char)b).SequenceEqual(better.Where(c => c < 0x80));
        for (var i = 0; i < old.Length; i++)
        {
            if (better[i] < 0x80 ? old[i] != better[i] : old[i] is < 0x80 and not ((byte)'_' or (byte)'?')) return false;
        }
        return true;
    }

    private static bool IsText(Encoding encoding, byte[] bytes, string text)
    {
        try
        {
            return encoding.GetString(bytes) == text;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Ohne Kennzeichen ist es DOS-Kodierung; viele Programme schreiben trotzdem UTF-8.</summary>
    private static string Old(byte[] name)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(name);
        }
        catch (DecoderFallbackException)
        {
            return Dos.GetString(name);
        }
    }

    /// <summary>Lange Größen oder der Unicode-Name stehen doppelt da; welche Angabe gilt, entscheidet das Programm.</summary>
    private static bool HasTwice(ReadOnlySpan<byte> extra)
    {
        var (sizes, names) = (0, 0);
        while (extra.Length >= 4)
        {
            var id = BinaryPrimitives.ReadUInt16LittleEndian(extra);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (id == 0x0001) sizes++;
            if (id == 0x7075) names++;
            if (size > extra.Length - 4) break;
            extra = extra[(4 + size)..];
        }
        return sizes > 1 || names > 1;
    }

    private static ReadOnlySpan<byte> Extra(ReadOnlySpan<byte> extra, ushort id)
    {
        while (extra.Length >= 4)
        {
            var size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (size > extra.Length - 4) return default;
            if (BinaryPrimitives.ReadUInt16LittleEndian(extra) == id) return extra.Slice(4, size);
            extra = extra[(4 + size)..];
        }
        return default;
    }

    private static bool Next(ref ReadOnlySpan<byte> values, ref long value)
    {
        if (values.Length < 8) return false;
        value = BinaryPrimitives.ReadInt64LittleEndian(values);
        values = values[8..];
        return true;
    }

    private static long Long(ReadOnlySpan<byte> record, int at) => BinaryPrimitives.ReadInt64LittleEndian(record[at..]);

    private static bool Differs(long small, long marker, long large) => small != marker && small != large;

    private static uint Signature(FileContent content, long at)
    {
        Span<byte> four = stackalloc byte[4];
        return content.TryRead(at, four) ? BinaryPrimitives.ReadUInt32LittleEndian(four) : 0;
    }

    private sealed record Central(int Index, ushort Flags, int Method, uint Crc, long Packed, long Length, long Offset, byte[] Name, byte[] Extra, bool IsLink)
    {
        /// <summary>Für Meldungen, auch wenn der Name sonst nicht lesbar ist.</summary>
        public string Shown => Encoding.UTF8.GetString(Name);
    }
}
