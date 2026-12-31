// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Windfang.Core.Package;

/// <summary>Namen im Paket.</summary>
public static class PackageNames
{
    internal const string Manifest = "windfang.json";
    internal const string Signature = "windfang.sig";
    internal const string Slip = "slip.html";

    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "CLOCK$", .. Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" }), "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Weg einer Datei im Paket: <c>files/&lt;Stelle&gt;/&lt;Name&gt;</c>. Die Stelle trennt gleiche Namen. Ein Name, den nicht jedes System als gewöhnlichen Dateinamen nimmt, wird durch <c>file</c>
    /// ersetzt; der ursprüngliche steht dann nur als Text im Verzeichnis. Die Prüfung sperrt solche Namen schon, aber ein Paket verlässt sich nicht darauf.
    /// </summary>
    public static string PathOf(int position, string name) => $"files/{position.ToString(CultureInfo.InvariantCulture)}/{(IsPlain(name) ? name : "file")}";

    /// <summary>Lässt sich unter Windows, Linux und macOS unverändert als Dateiname benutzen und täuscht nicht.</summary>
    private static bool IsPlain(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || Encoding.UTF8.GetByteCount(name) > 255 || name[^1] == '.' || char.IsWhiteSpace(name[^1]) || char.IsWhiteSpace(name[0]) || name.AsSpan().IndexOfAny("<>:\"/\\|?*") >= 0) return false;
        foreach (var rune in name.EnumerateRunes())
        {
            // ein halbes Zeichen erscheint hier als Ersatzzeichen
            if (rune == Rune.ReplacementChar || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) return false;
        }
        return !Reserved.Contains(name.Split('.', 2)[0].TrimEnd(' '));
    }
}

/// <summary>Ein Eintrag im ZIP.</summary>
internal sealed record PackageEntry(string Name, long Size, uint Crc);

/// <summary>
/// Aufbau des ZIP, vollständig festgelegt: ungepackt, feste Reihenfolge, nur Felder, die sich aus Namen, Größen, CRC-32 und Zeit ergeben. Zu einem Verzeichnis gibt es genau eine richtige Folge
/// von Bytes. Der Leser rechnet sie nach und vergleicht, statt Angaben aus dem ZIP zu glauben.
/// </summary>
internal sealed class PackageLayout
{
    private const uint Saturated = uint.MaxValue;
    private readonly IReadOnlyList<PackageEntry> _entries;
    private readonly (ushort Time, ushort Date) _stamp;

    public PackageLayout(IReadOnlyList<PackageEntry> entries, DateTimeOffset time)
    {
        _entries = entries;
        _stamp = Stamp(time);
        var offsets = new long[entries.Count];
        long at = 0;
        for (var i = 0; i < entries.Count; i++)
        {
            offsets[i] = at;
            at += LocalHeader(i).Length + entries[i].Size;
        }
        End = Directory(offsets, at);
        Size = at + End.Length;
    }

    /// <summary>Alles hinter der letzten Datei: Inhaltsverzeichnis und Ende.</summary>
    public byte[] End { get; }

    /// <summary>Größe des Pakets.</summary>
    public long Size { get; }

    /// <summary>Kopf vor einem Eintrag.</summary>
    public byte[] LocalHeader(int index)
    {
        var entry = _entries[index];
        var name = Encoding.UTF8.GetBytes(entry.Name);
        var large = entry.Size >= Saturated;
        var header = new Writer();
        header.U32(0x04034B50);
        Common(header, entry, large);
        header.U16(name.Length);
        header.U16(large ? 20 : 0);
        header.Bytes(name);
        if (!large) return header.ToArray();
        header.U16(1);
        header.U16(16);
        header.U64(entry.Size);
        header.U64(entry.Size);
        return header.ToArray();
    }

    /// <summary>Kopf, wie ihn der Leser vor dem Verzeichnis erwartet, solange er die Zeit noch nicht kennt: nur Name und Größe zählen.</summary>
    public static (string Name, long Size)? ReadHead(ReadOnlySpan<byte> head, ReadOnlySpan<byte> name) =>
        BinaryPrimitives.ReadUInt32LittleEndian(head) == 0x04034B50 && BinaryPrimitives.ReadUInt16LittleEndian(head[8..]) == 0 && BinaryPrimitives.ReadUInt16LittleEndian(head[28..]) == 0
        && BinaryPrimitives.ReadUInt32LittleEndian(head[18..]) == BinaryPrimitives.ReadUInt32LittleEndian(head[22..]) ? (Encoding.UTF8.GetString(name), BinaryPrimitives.ReadUInt32LittleEndian(head[22..])) : null;

    private void Common(Writer header, PackageEntry entry, bool large)
    {
        header.U16(large ? 45 : 20); // nötige Fassung: 4.5 für ZIP64
        header.U16(0x0800); // Namen in UTF-8
        header.U16(0); // ungepackt
        header.U16(_stamp.Time);
        header.U16(_stamp.Date);
        header.U32(entry.Crc);
        header.U32(large ? Saturated : (uint)entry.Size);
        header.U32(large ? Saturated : (uint)entry.Size);
    }

    private byte[] Directory(long[] offsets, long start)
    {
        var end = new Writer();
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            var name = Encoding.UTF8.GetBytes(entry.Name);
            var (large, far) = (entry.Size >= Saturated, offsets[i] >= Saturated);
            var extra = (large ? 16 : 0) + (far ? 8 : 0);
            end.U32(0x02014B50);
            end.U16(45);
            Common(end, entry, large || far);
            if (!large && far) end.Patch(-8, (uint)entry.Size, (uint)entry.Size);
            end.U16(name.Length);
            end.U16(extra == 0 ? 0 : extra + 4);
            end.U16(0); // Bemerkung
            end.U16(0); // Datenträger
            end.U16(0);
            end.U32(0);
            end.U32(far ? Saturated : (uint)offsets[i]);
            end.Bytes(name);
            if (extra == 0) continue;
            end.U16(1);
            end.U16(extra);
            if (large)
            {
                end.U64(entry.Size);
                end.U64(entry.Size);
            }
            if (far) end.U64(offsets[i]);
        }
        var size = end.Length;
        var (many, beyond) = (_entries.Count >= ushort.MaxValue, start >= Saturated); // das Verzeichnis selbst wird nie so groß
        if (many || beyond)
        {
            end.U32(0x06064B50);
            end.U64(44);
            end.U16(45);
            end.U16(45);
            end.U32(0);
            end.U32(0);
            end.U64(_entries.Count);
            end.U64(_entries.Count);
            end.U64(size);
            end.U64(start);
            end.U32(0x07064B50);
            end.U32(0);
            end.U64(start + size);
            end.U32(1);
        }
        end.U32(0x06054B50);
        end.U16(0);
        end.U16(0);
        end.U16(many ? ushort.MaxValue : _entries.Count);
        end.U16(many ? ushort.MaxValue : _entries.Count);
        end.U32((uint)size);
        end.U32(beyond ? Saturated : (uint)start);
        end.U16(0);
        return end.ToArray();
    }

    /// <summary>Zeit in der Schreibweise von DOS, in UTC, auf zwei Sekunden genau.</summary>
    private static (ushort Time, ushort Date) Stamp(DateTimeOffset at)
    {
        var time = at.UtcDateTime;
        if (time.Year is < 1980 or > 2107) return (0, 0x21); // 1. Januar 1980
        return ((ushort)(time.Hour << 11 | time.Minute << 5 | time.Second / 2), (ushort)((time.Year - 1980) << 9 | time.Month << 5 | time.Day));
    }

    private sealed class Writer
    {
        private readonly List<byte> _bytes = [];

        public int Length => _bytes.Count;

        public void U16(int value) => Put(value, 2);

        public void U32(uint value) => Put(value, 4);

        public void U64(long value) => Put(value, 8);

        public void Bytes(ReadOnlySpan<byte> bytes) => _bytes.AddRange(bytes);

        /// <summary>Überschreibt zwei Zahlen kurz vor dem Ende.</summary>
        public void Patch(int from, uint first, uint second)
        {
            var span = CollectionsMarshal.AsSpan(_bytes)[(_bytes.Count + from)..];
            BinaryPrimitives.WriteUInt32LittleEndian(span, first);
            BinaryPrimitives.WriteUInt32LittleEndian(span[4..], second);
        }

        public byte[] ToArray() => [.. _bytes];

        private void Put(long value, int count)
        {
            for (var i = 0; i < count; i++) _bytes.Add((byte)(value >> 8 * i));
        }
    }
}

/// <summary>CRC-32 wie im ZIP, acht Byte auf einmal.</summary>
internal struct PackageCrc
{
    private static readonly uint[][] Tables = CreateTables();
    private uint _state;

    public PackageCrc() => _state = uint.MaxValue;

    public readonly uint Value => ~_state;

    public static uint Of(ReadOnlySpan<byte> data)
    {
        var crc = new PackageCrc();
        crc.Append(data);
        return crc.Value;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        var (crc, t) = (_state, Tables);
        while (data.Length >= 8)
        {
            var word = BinaryPrimitives.ReadUInt64LittleEndian(data) ^ crc;
            crc = t[7][word & 0xFF] ^ t[6][word >> 8 & 0xFF] ^ t[5][word >> 16 & 0xFF] ^ t[4][word >> 24 & 0xFF] ^ t[3][word >> 32 & 0xFF] ^ t[2][word >> 40 & 0xFF] ^ t[1][word >> 48 & 0xFF] ^ t[0][word >> 56];
            data = data[8..];
        }
        foreach (var b in data) crc = t[0][(crc ^ b) & 0xFF] ^ crc >> 8;
        _state = crc;
    }

    private static uint[][] CreateTables()
    {
        var tables = new uint[8][];
        for (var n = 0; n < 8; n++)
        {
            tables[n] = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var c = n == 0 ? i : tables[n - 1][i];
                for (var bit = 0; bit < 8; bit++) c = (c & 1) != 0 ? 0xEDB88320 ^ c >> 1 : c >> 1;
                tables[n][i] = c;
            }
        }
        return tables;
    }
}
