// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;

namespace IctBaden.Inspection.Scanners;

/// <summary>Die Dateien der Proben. Sie entstehen im Speicher und während des Lesens, nie auf der Platte.</summary>
internal static class ProbeFiles
{
    // Die EICAR-Testdatei (eicar.org), jedes Byte mit einem laufenden Wert verknüpft: So steht sie weder im Quelltext noch im fertigen Programm,
    // und kein Virenschutz räumt das Programm weg.
    private static ReadOnlySpan<byte> Encoded =>
    [
        0xFF, 0xF1, 0xAE, 0xDF, 0x4B, 0x1D, 0x15, 0x33, 0xDF, 0xF7, 0xFD, 0xBA, 0x53, 0x7A, 0x65, 0x6F, 0x43,
        0xBC, 0xE1, 0x90, 0xC2, 0x3F, 0x66, 0x01, 0x76, 0x4B, 0xE4, 0x92, 0x96, 0xB9, 0x4E, 0x6B, 0x15, 0x49,
        0xD2, 0xCA, 0xFA, 0x96, 0xB1, 0x53, 0x7D, 0x08, 0x44, 0xC7, 0xED, 0x94, 0x94, 0xAC, 0x5E, 0x66, 0x04,
        0x3D, 0xA6, 0xFC, 0x80, 0xB1, 0xAB, 0x31, 0x7F, 0x1F, 0x3F, 0xD5, 0x8C, 0xEE, 0xAF, 0x2F, 0x69, 0x14,
    ];

    /// <summary>Mehr Ebenen, als ein Scanner öffnet; ClamAV lässt sich höchstens auf 100 stellen.</summary>
    private const int OverrunDepth = 120;

    /// <summary>Die EICAR-Testdatei, 68 Byte.</summary>
    public static byte[] Eicar()
    {
        var bytes = Encoded.ToArray();
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= (byte)(0xA7 + i * 29);
        return bytes;
    }

    /// <summary>Selbsttest.</summary>
    public static IInspectionSource SelfTest() => new MemorySource(Eicar());

    /// <summary>Text ohne jede Auffälligkeit.</summary>
    public static IInspectionSource Harmless() => new MemorySource("Dieser Text ist harmlos und prueft nur, ob der Scanner gewoehnliche Dateien durchlaesst.\r\n"u8.ToArray());

    /// <summary>EICAR in 120 ineinander gepackten ZIP-Dateien, rund 15 KB.</summary>
    public static IInspectionSource Overrun()
    {
        var content = Eicar();
        for (var level = 0; level < OverrunDepth; level++)
        {
            using var packed = new MemoryStream();
            using (var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry(level == 0 ? "eicar.com" : "inner.zip", CompressionLevel.Optimal);
                entry.LastWriteTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var stream = entry.Open();
                stream.Write(content);
            }
            content = packed.ToArray();
        }
        return new MemorySource(content);
    }

    /// <summary>Ungepacktes ZIP mit genau <paramref name="length"/> Byte: ein Füller, dahinter EICAR als letzter Eintrag.</summary>
    public static IInspectionSource Limit(long length) => new LimitProbe(length);
}

/// <summary>
/// Datei der Grenzprobe, beim Lesen erzeugt. Der Füller ist ein wiederholter Block aus Zufallswerten: Mit Nullen brauchte ClamAV im Versuch dreimal so lange.
/// </summary>
internal sealed class LimitProbe : IInspectionSource
{
    private const uint LocalHeader = 0x04034B50, DirectoryHeader = 0x02014B50, DirectoryEnd = 0x06054B50, Directory64End = 0x06064B50, Directory64Locator = 0x07064B50;
    private static readonly byte[] FillerName = "filler.bin"u8.ToArray(), LastName = "eicar.com"u8.ToArray();
    private static readonly byte[] Block = CreateBlock();

    private readonly byte[] _head, _tail;
    private readonly long _filler;

    public LimitProbe(long length)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(length, 1024);
        var large = length >= uint.MaxValue;
        // Kopf und Schluss sind unabhängig von den eingetragenen Werten gleich lang
        _filler = length - Head(0, 0, large).Length - Tail(0, 0, 0, large).Length;
        var crc = Crc32.Repeat(Block, _filler);
        _head = Head(_filler, crc, large);
        _tail = Tail(_filler, crc, _head.Length + _filler, large);
        Length = length;
    }

    public long Length { get; }

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var filled = 0;
        while (filled < buffer.Length && offset < Length)
        {
            ReadOnlySpan<byte> part;
            if (offset < _head.Length) part = _head.AsSpan((int)offset);
            else if (offset < _head.Length + _filler)
            {
                var position = offset - _head.Length;
                part = Block.AsSpan((int)(position % Block.Length));
                if (part.Length > _filler - position) part = part[..(int)(_filler - position)];
            }
            else part = _tail.AsSpan((int)(offset - _head.Length - _filler));
            if (part.Length > buffer.Length - filled) part = part[..(buffer.Length - filled)];
            part.CopyTo(buffer.Span[filled..]);
            filled += part.Length;
            offset += part.Length;
        }
        return new(filled);
    }

    private static byte[] Head(long filler, uint crc, bool large)
    {
        var writer = new Writer();
        writer.Local(FillerName, filler, crc, large);
        return writer.ToArray();
    }

    private static byte[] Tail(long filler, uint crc, long lastOffset, bool large)
    {
        var eicar = ProbeFiles.Eicar();
        var eicarCrc = Crc32.Of(eicar);
        var writer = new Writer();
        writer.Local(LastName, eicar.Length, eicarCrc, false);
        writer.Bytes(eicar);
        var directory = lastOffset + writer.Length;
        var before = writer.Length;
        writer.Entry(FillerName, filler, crc, 0, large);
        writer.Entry(LastName, eicar.Length, eicarCrc, lastOffset, large);
        var size = writer.Length - before;
        if (large)
        {
            var end = directory + size;
            writer.U32(Directory64End);
            writer.U64(44);
            writer.U16(45);
            writer.U16(45);
            writer.U32(0);
            writer.U32(0);
            writer.U64(2);
            writer.U64(2);
            writer.U64(size);
            writer.U64(directory);
            writer.U32(Directory64Locator);
            writer.U32(0);
            writer.U64(end);
            writer.U32(1);
        }
        writer.U32(DirectoryEnd);
        writer.U16(0);
        writer.U16(0);
        writer.U16(2);
        writer.U16(2);
        writer.U32((uint)size);
        writer.U32(large ? uint.MaxValue : (uint)directory);
        writer.U16(0);
        return writer.ToArray();
    }

    private static byte[] CreateBlock()
    {
        var block = new byte[SourceReader.BlockSize];
        var state = 0x9E3779B97F4A7C15UL;
        for (var i = 0; i < block.Length; i += 8)
        {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            BinaryPrimitives.WriteUInt64LittleEndian(block.AsSpan(i), state);
        }
        return block;
    }

    private sealed class Writer
    {
        private readonly MemoryStream _bytes = new();

        public int Length => (int)_bytes.Length;

        public byte[] ToArray() => _bytes.ToArray();

        public void Bytes(ReadOnlySpan<byte> value) => _bytes.Write(value);

        public void U16(int value)
        {
            Span<byte> bytes = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
            Bytes(bytes);
        }

        public void U32(uint value)
        {
            Span<byte> bytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
            Bytes(bytes);
        }

        public void U64(long value)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
            Bytes(bytes);
        }

        public void Local(byte[] name, long size, uint crc, bool large)
        {
            U32(LocalHeader);
            Common(name, size, crc, large, large ? 20 : 0);
            Bytes(name);
            if (!large) return;
            U16(1);
            U16(16);
            U64(size);
            U64(size);
        }

        public void Entry(byte[] name, long size, uint crc, long offset, bool large)
        {
            U32(DirectoryHeader);
            U16(large ? 45 : 20);
            Common(name, size, crc, large, large ? 28 : 0);
            U16(0); // Kommentar
            U16(0); // Datenträger
            U16(0); // interne Angaben
            U32(0); // externe Angaben
            U32(large ? uint.MaxValue : (uint)offset);
            Bytes(name);
            if (!large) return;
            U16(1);
            U16(24);
            U64(size);
            U64(size);
            U64(offset);
        }

        private void Common(byte[] name, long size, uint crc, bool large, int extra)
        {
            U16(large ? 45 : 20);
            U16(0); // keine Schalter
            U16(0); // ungepackt
            U16(0); // Uhrzeit
            U16(0x5C21); // 1. Januar 2026
            U32(crc);
            U32(large ? uint.MaxValue : (uint)size);
            U32(large ? uint.MaxValue : (uint)size);
            U16(name.Length);
            U16(extra);
        }
    }
}

/// <summary>CRC-32 wie in ZIP. Für den Füller aus der Prüfsumme eines Blocks hochgerechnet, statt Gigabytes zu lesen.</summary>
internal static class Crc32
{
    private const uint Polynomial = 0xEDB88320, One = 1u << 31, X = 1u << 30;

    public static uint Of(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ Polynomial : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>Prüfsumme über <paramref name="length"/> Byte aus dem immer wieder wiederholten Block.</summary>
    public static uint Repeat(ReadOnlySpan<byte> block, long length)
    {
        uint result = 0, power = Of(block);
        long powerLength = block.Length;
        for (var count = length / block.Length; count > 0; count >>= 1)
        {
            if ((count & 1) != 0) result = Join(result, power, powerLength);
            power = Join(power, power, powerLength);
            powerLength *= 2;
        }
        var rest = (int)(length % block.Length);
        return Join(result, Of(block[..rest]), rest);
    }

    /// <summary>Prüfsumme zweier aneinandergehängter Teile.</summary>
    private static uint Join(uint first, uint second, long secondLength)
    {
        // first · x^(8·secondLength) + second, gerechnet im Körper des Polynoms
        uint shift = One, square = X;
        for (var bits = secondLength * 8; bits > 0; bits >>= 1)
        {
            if ((bits & 1) != 0) shift = Multiply(shift, square);
            square = Multiply(square, square);
        }
        return Multiply(shift, first) ^ second;
    }

    private static uint Multiply(uint a, uint b)
    {
        uint product = 0;
        for (var mask = One; mask != 0; mask >>= 1)
        {
            if ((a & mask) != 0) product ^= b;
            b = (b & 1) != 0 ? (b >> 1) ^ Polynomial : b >> 1;
        }
        return product;
    }
}
