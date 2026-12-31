// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Office;

/// <summary>Eintrag im Verzeichnis eines OLE-Behälters.</summary>
/// <param name="name">Name.</param>
/// <param name="isStream">Datenstrom, sonst Ordner.</param>
/// <param name="start">Erster Sektor.</param>
/// <param name="length">Länge.</param>
internal sealed class CompoundEntry(string name, bool isStream, uint start, long length)
{
    public string Name => name;
    public bool IsStream => isStream;
    public uint Start => start;
    public long Length => length;

    /// <summary>Direkt unter der Wurzel; nur dort suchen Programme nach dem eigentlichen Dokument.</summary>
    public bool AtRoot { get; init; }

    /// <summary>Ordner, in dem der Eintrag liegt; <c>null</c> an der Wurzel oder wenn er nirgends hängt.</summary>
    public CompoundEntry? Folder { get; set; }

    /// <summary>Alle Ordner darüber, von innen nach außen.</summary>
    public IEnumerable<CompoundEntry> Folders()
    {
        for (var folder = Folder; folder is not null; folder = folder.Folder) yield return folder;
    }
}

/// <summary>
/// Liest den OLE-Behälter (alte Office-Dateien, MSI, eingebettete Objekte). Gesucht wird in allen Einträgen, auch in solchen, die im Baum nicht hängen: Ein Prüfer darf nicht weniger sehen als
/// ein nachsichtiges Programm. Was die Datei ist, sagen dagegen nur die Einträge direkt unter der Wurzel. Verkettungen sind durch die Dateigröße begrenzt, Kreise fallen dadurch auf.
/// </summary>
internal sealed class CompoundFile
{
    private const uint EndOfChain = 0xFFFFFFFE;
    private const uint LastSector = 0xFFFFFFFA;
    private const uint NoEntry = 0xFFFFFFFF;
    private const int MiniSectorBytes = 64;
    private const int SmallStream = 4096;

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

    /// <summary>
    /// Der Baum ist nicht eindeutig: Zwei Einträge eines Ordners heißen gleich, einer hängt nirgends oder an zwei Stellen. Welchen ein Programm öffnet, lässt sich dann nicht sagen.
    /// </summary>
    public bool Ambiguous { get; private set; }

    /// <summary>Klassenkennung der Wurzel; sie unterscheidet zum Beispiel MSI.</summary>
    public Guid RootClass { get; private set; }

    /// <summary>Öffnet den Behälter; <c>null</c>, wenn sein Aufbau nicht stimmt.</summary>
    public static CompoundFile? Open(FileContent content, Examination examination)
    {
        var head = content.Take(0, 512).AsSpan();
        if (head.Length < 512) return null;
        var shift = BinaryPrimitives.ReadUInt16LittleEndian(head[30..]);
        if (shift is not (9 or 12) || BinaryPrimitives.ReadUInt16LittleEndian(head[32..]) != 6) return null;
        // Die Grenze zwischen großen und kleinen Strömen ist vorgeschrieben; eine andere läse nicht jedes Programm
        if (BinaryPrimitives.ReadUInt32LittleEndian(head[56..]) != SmallStream) return null;
        var sectorBytes = 1 << shift;
        var sectors = (content.Length + sectorBytes - 1) / sectorBytes;
        var perSector = sectorBytes / 4;
        // Die Tabelle braucht vier Byte je Sektor, bei 4 GB rund 32 MB
        if (sectors > int.MaxValue / 8) return null;

        // Sektoren der Belegungstabelle: 109 stehen im Kopf, weitere in einer eigenen Kette
        var tableSectors = new List<uint>();
        var (ended, gap) = (false, false);
        for (var i = 0; i < 109; i++) Add(BinaryPrimitives.ReadUInt32LittleEndian(head[(76 + 4 * i)..]));
        var more = BinaryPrimitives.ReadUInt32LittleEndian(head[68..]);
        var buffer = new byte[sectorBytes];
        for (long steps = 0; more < LastSector; steps++)
        {
            if (steps > sectors || !content.TryRead(Offset(more, sectorBytes), buffer)) return null;
            for (var i = 0; i < perSector - 1; i++) Add(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4 * i)));
            more = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(sectorBytes - 4));
        }
        // Mit einer Lücke in der Liste zählt das eine Programm die folgenden Sektoren anders als das andere
        if (gap || tableSectors.Count > sectors) return null;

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
            gap |= ended && sector < LastSector;
            if (sector < LastSector) tableSectors.Add(sector);
            else ended = true;
        }
    }

    /// <summary>Datenstrom, höchstens <paramref name="limit"/> Byte; <c>null</c>, wenn die Kette nicht stimmt.</summary>
    public byte[]? Read(CompoundEntry entry, int limit) => Open(entry)?.Take(0, limit);

    /// <summary>Datenstrom, ohne ihn zu kopieren; er gilt, solange der Behälter offen ist. <c>null</c>, wenn die Kette nicht stimmt.</summary>
    public FileContent? Open(CompoundEntry entry)
    {
        if (entry.Length == 0) return new MemoryContent(default);
        if (entry.Length >= SmallStream) return Sectors(entry.Start, entry.Length) is { } sectors ? new StreamContent(_content, sectors, _sectorBytes, entry.Length) : null;
        var small = new byte[entry.Length];
        var sector = entry.Start;
        for (long done = 0; done < small.Length; done += MiniSectorBytes)
        {
            var from = (long)sector * MiniSectorBytes;
            var take = (int)Math.Min(MiniSectorBytes, small.Length - done);
            if (sector >= _miniTable.Length || from + take > _miniStream.Length) return null;
            _miniStream.AsSpan((int)from, take).CopyTo(small.AsSpan((int)done));
            sector = _miniTable[sector];
        }
        return new MemoryContent(small);
    }

    /// <summary>Sektoren eines Stroms dieser Länge; <c>null</c>, wenn die Kette vorher endet oder über die Datei hinausreicht.</summary>
    private uint[]? Sectors(uint sector, long length)
    {
        var count = (length + _sectorBytes - 1) / _sectorBytes;
        if (count > _table.Length) return null;
        var sectors = new uint[count];
        for (var i = 0; i < sectors.Length; i++)
        {
            var bytes = Math.Min(_sectorBytes, length - (long)i * _sectorBytes);
            if (sector >= _table.Length || Offset(sector, _sectorBytes) + bytes > _content.Length) return null;
            sectors[i] = sector;
            sector = _table[sector];
        }
        return sectors;
    }

    /// <summary>Alle Ströme dieses Namens, in jedem Ordner.</summary>
    public IEnumerable<CompoundEntry> Streams(params string[] names) => Entries.Where(e => e.IsStream && names.Contains(e.Name, StringComparer.OrdinalIgnoreCase));

    /// <summary>Gibt es direkt unter der Wurzel einen Strom dieses Namens?</summary>
    public bool HasAtRoot(string name) => Entries.Any(e => e is { IsStream: true, AtRoot: true } && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    public bool Has(string name) => Entries.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    private bool ReadDirectory(ReadOnlySpan<byte> head, Examination examination)
    {
        var start = BinaryPrimitives.ReadUInt32LittleEndian(head[48..]);
        // 128 Byte je Eintrag; die Grenze der Strecke für Einträge gilt auch hier
        var directory = Chain(start, Math.Min(_content.Length, (examination.Policy.MaxEntries + 1L) * 128), true);
        if (directory is null || directory.Length < 128) return false;
        var parents = Tree(directory);
        var entries = new List<CompoundEntry>();
        var places = new CompoundEntry?[parents.Length];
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
            var entry = new CompoundEntry(Encoding.Unicode.GetString(record[..nameBytes]), kind == 2, BinaryPrimitives.ReadUInt32LittleEndian(record[116..]), length) { AtRoot = parents[at / 128] == 0 };
            places[at / 128] = entry;
            if (kind == 5)
            {
                root ??= entry;
                if (root == entry) RootClass = new Guid(record.Slice(80, 16));
            }
            else entries.Add(entry);
        }
        if (root is null) return false;
        for (var i = 1; i < places.Length; i++) if (places[i] is { } placed && parents[i] > 0) placed.Folder = places[parents[i]];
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

    /// <summary>
    /// Geht den Baum ab, wie es Programme tun: Jeder Eintrag nennt seine Nachbarn links und rechts und ein Ordner sein erstes Kind. Liefert zu jedem Eintrag den Ordner, in dem er
    /// liegt: 0 für die Wurzel, -1, wenn er nirgends hängt.
    /// </summary>
    private int[] Tree(byte[] directory)
    {
        var count = directory.Length / 128;
        var parents = new int[count];
        Array.Fill(parents, -1);
        var seen = new HashSet<int> { 0 };
        var folders = new Queue<int>([0]);
        var open = new Stack<uint>();
        while (folders.TryDequeue(out var folder))
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            open.Push(Field(folder, 76));
            while (open.TryPop(out var next))
            {
                if (next == NoEntry) continue;
                if (next >= count || !seen.Add((int)next) || directory[(int)next * 128 + 66] is not (1 or 2))
                {
                    Ambiguous = true;
                    continue;
                }
                var at = (int)next;
                var nameBytes = Math.Clamp(BinaryPrimitives.ReadUInt16LittleEndian(directory.AsSpan(at * 128 + 64)) - 2, 0, 62);
                var name = Encoding.Unicode.GetString(directory, at * 128, nameBytes);
                // Ein Nullzeichen beendet den Namen in manchem Programm früher
                if (!names.Add(name) || name.Contains('\0')) Ambiguous = true;
                parents[at] = folder;
                if (directory[at * 128 + 66] == 1) folders.Enqueue(at);
                open.Push(Field(at, 68));
                open.Push(Field(at, 72));
            }
        }
        for (var i = 1; i < count; i++) if (directory[i * 128 + 66] is 1 or 2 or 5 && !seen.Contains(i)) Ambiguous = true;
        return parents;

        uint Field(int entry, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(directory.AsSpan(entry * 128 + offset));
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

    /// <summary>Ein Strom aus Sektoren, die irgendwo in der Datei liegen.</summary>
    private sealed class StreamContent(FileContent file, uint[] sectors, int sectorBytes, long length) : FileContent
    {
        public override long Length => length;

        public override int Read(long offset, Span<byte> buffer)
        {
            if (offset >= length || buffer.Length == 0) return 0;
            var within = (int)(offset % sectorBytes);
            var bytes = (int)Math.Min(Math.Min(buffer.Length, sectorBytes - within), length - offset);
            return file.Read(Offset(sectors[offset / sectorBytes], sectorBytes) + within, buffer[..bytes]);
        }
    }
}
