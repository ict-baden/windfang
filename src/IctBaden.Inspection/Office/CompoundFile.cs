// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Office;

/// <summary>Eintrag im Verzeichnis eines OLE-Behälters.</summary>
/// <param name="Name">Name.</param>
/// <param name="IsStream">Datenstrom, sonst Ordner.</param>
/// <param name="Start">Erster Sektor.</param>
/// <param name="Length">Länge.</param>
internal sealed record CompoundEntry(string Name, bool IsStream, uint Start, long Length);

/// <summary>
/// Liest den OLE-Behälter (alte Office-Dateien, MSI, eingebettete Objekte). Alle Einträge werden flach betrachtet, auch solche, die im Baum nicht hängen: Ein
/// Prüfer darf nicht weniger sehen als ein nachsichtiges Programm. Verkettungen sind durch die Dateigröße begrenzt, Kreise fallen dadurch auf.
/// </summary>
internal sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint LastSector = 0xFFFFFFFA;
    private const int MiniSectorBytes = 64;

    private readonly FileContent _content;
    private readonly int _sectorBytes;
    private readonly uint[] _table;
    private uint[] _miniTable = [];
    private byte[] _miniStream = [];

    private CompoundFile(FileContent content, int sectorBytes, uint[] table)
    {
        _content = content;
        _sectorBytes = sectorBytes;
        _table = table;
    }

    /// <summary>Alle Einträge außer der Wurzel.</summary>
    public IReadOnlyList<CompoundEntry> Entries { get; private set; } = [];

    /// <summary>Klassenkennung der Wurzel; sie unterscheidet zum Beispiel MSI.</summary>
    public Guid RootClass { get; private set; }

    /// <summary>Öffnet den Behälter; <c>null</c>, wenn sein Aufbau nicht stimmt.</summary>
    public static CompoundFile? Open(FileContent content, Examination examination)
    {
        var head = content.Take(0, 512).AsSpan();
        if (head.Length < 512) return null;
        var shift = BinaryPrimitives.ReadUInt16LittleEndian(head[30..]);
        if (shift is not (9 or 12) || BinaryPrimitives.ReadUInt16LittleEndian(head[32..]) != 6) return null;
        var sectorBytes = 1 << shift;
        var sectors = (content.Length + sectorBytes - 1) / sectorBytes;
        var perSector = sectorBytes / 4;
        // Die Tabelle braucht vier Byte je Sektor, bei 4 GB rund 32 MB
        if (sectors > int.MaxValue / 8) return null;

        // Sektoren der Belegungstabelle: 109 stehen im Kopf, weitere in einer eigenen Kette
        var tableSectors = new List<uint>();
        for (var i = 0; i < 109; i++) Add(BinaryPrimitives.ReadUInt32LittleEndian(head[(76 + 4 * i)..]));
        var more = BinaryPrimitives.ReadUInt32LittleEndian(head[68..]);
        var buffer = new byte[sectorBytes];
        for (long steps = 0; more < LastSector; steps++)
        {
            if (steps > sectors || !content.TryRead(Offset(more, sectorBytes), buffer)) return null;
            for (var i = 0; i < perSector - 1; i++) Add(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4 * i)));
            more = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(sectorBytes - 4));
        }
        if (tableSectors.Count > sectors) return null;

        var table = new uint[(long)tableSectors.Count * perSector];
        for (var i = 0; i < tableSectors.Count; i++)
        {
            examination.Cancelled.ThrowIfCancellationRequested();
            if (!content.TryRead(Offset(tableSectors[i], sectorBytes), buffer)) return null;
            for (var k = 0; k < perSector; k++) table[i * perSector + k] = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4 * k));
        }

        var file = new CompoundFile(content, sectorBytes, table);
        return file.ReadDirectory(head, examination) ? file : null;

        void Add(uint sector)
        {
            if (sector < LastSector) tableSectors.Add(sector);
        }
    }

    /// <summary>Datenstrom, höchstens <paramref name="limit"/> Byte; <c>null</c>, wenn die Kette nicht stimmt.</summary>
    public byte[]? Read(CompoundEntry entry, long limit)
    {
        var length = Math.Min(entry.Length, limit);
        if (length == 0) return [];
        if (entry.Length < 4096)
        {
            var small = new byte[length];
            var sector = entry.Start;
            for (long done = 0; done < length; done += MiniSectorBytes)
            {
                var from = (long)sector * MiniSectorBytes;
                var take = (int)Math.Min(MiniSectorBytes, length - done);
                if (sector >= _miniTable.Length || from + take > _miniStream.Length) return null;
                _miniStream.AsSpan((int)from, take).CopyTo(small.AsSpan((int)done));
                sector = _miniTable[sector];
            }
            return small;
        }
        return Chain(entry.Start, length);
    }

    public CompoundEntry? Stream(string name) => Entries.FirstOrDefault(e => e.IsStream && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    public bool Has(string name) => Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    private bool ReadDirectory(ReadOnlySpan<byte> head, Examination examination)
    {
        var start = BinaryPrimitives.ReadUInt32LittleEndian(head[48..]);
        // 128 Byte je Eintrag; die Grenze der Strecke für Einträge gilt auch hier
        var directory = Chain(start, Math.Min(_content.Length, (examination.Policy.MaxEntries + 1L) * 128), true);
        if (directory is null || directory.Length < 128) return false;
        var entries = new List<CompoundEntry>();
        CompoundEntry? root = null;
        for (var at = 0; at + 128 <= directory.Length; at += 128)
        {
            var record = directory.AsSpan(at, 128);
            var kind = record[66];
            if (kind is not (1 or 2 or 5)) continue;
            var nameBytes = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(record[64..]) - 2, 0, 62);
            var length = BinaryPrimitives.ReadInt64LittleEndian(record[120..]);
            // Fassung 3 nutzt nur die unteren 32 Bit, oben steht manchmal Unsinn
            if (_sectorBytes == 512) length &= uint.MaxValue;
            if (length < 0 || kind == 2 && length > _content.Length) return false;
            var entry = new CompoundEntry(Encoding.Unicode.GetString(record[..nameBytes]), kind == 2, BinaryPrimitives.ReadUInt32LittleEndian(record[116..]), length);
            if (kind == 5)
            {
                root ??= entry;
                if (root == entry) RootClass = new Guid(record.Slice(80, 16));
            }
            else entries.Add(entry);
        }
        if (root is null) return false;
        examination.CountEntries(entries.Count);
        Entries = entries;

        var miniStart = BinaryPrimitives.ReadUInt32LittleEndian(head[60..]);
        if (miniStart >= LastSector || root.Length == 0) return true;
        // Kleine Ströme zusammen sind selten groß; darüber lohnt keine Sonderbehandlung
        const long LargestMiniStream = 256L << 20;
        if (root.Length > LargestMiniStream) return false;
        if (Chain(root.Start, root.Length) is not { } mini || Chain(miniStart, _content.Length, true) is not { } table) return false;
        _miniStream = mini;
        _miniTable = new uint[table.Length / 4];
        for (var i = 0; i < _miniTable.Length; i++) _miniTable[i] = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(4 * i));
        return true;
    }

    /// <summary>Folgt einer Kette. <paramref name="toEnd"/>: bis zu ihrem Ende, höchstens <paramref name="length"/>; sonst genau so viel.</summary>
    private byte[]? Chain(uint sector, long length, bool toEnd = false)
    {
        var parts = new MemoryStream();
        var buffer = new byte[_sectorBytes];
        long steps = 0;
        while (parts.Length < length)
        {
            if (sector == EndOfChain && toEnd) break;
            if (sector >= _table.Length || ++steps > _table.Length) return null;
            var take = (int)Math.Min(_sectorBytes, length - parts.Length);
            var read = _content.ReadUpTo(Offset(sector, _sectorBytes), buffer.AsSpan(0, take));
            // Der letzte Sektor darf in der Datei kürzer sein
            if (read < take && !toEnd) return null;
            parts.Write(buffer, 0, read);
            if (read < take) break;
            sector = _table[sector];
        }
        return parts.ToArray();
    }

    private static long Offset(uint sector, int sectorBytes) => (sector + 1L) * sectorBytes;
}
