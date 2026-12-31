// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Wo ein ZIP seine Längen in der langen Form nennt.</summary>
[Flags]
internal enum Zip64
{
    None = 0,

    /// <summary>Vor den Daten: 0xFFFFFFFF und ein Zusatzfeld.</summary>
    Local = 1,

    /// <summary>Dasselbe im Verzeichnis.</summary>
    Central = 2,

    /// <summary>Auch die Stelle steht nur im Zusatzfeld des Verzeichnisses.</summary>
    Offset = 4,

    /// <summary>Ende in der langen Form, das kurze verweist nur darauf.</summary>
    End = 8,

    /// <summary>Vor den Daten steht das Zusatzfeld, die kurzen Längen stimmen aber.</summary>
    LocalSpare = 16,

    /// <summary>Langes Ende, und das kurze nennt dieselben Zahlen.</summary>
    EndSpare = 32,
}

/// <summary>Angaben hinter den Daten.</summary>
internal enum Trailer
{
    None, Signed, Unsigned, SignedWide, UnsignedWide,
}

/// <summary>Ein Eintrag für <see cref="ZipForge"/>.</summary>
internal sealed record ForgedEntry(byte[] Name, byte[] Data)
{
    public ForgedEntry(string name, byte[] data) : this(Encoding.UTF8.GetBytes(name), data) { }

    public ushort Method { get; init; }

    /// <summary>Gepackte Daten; ohne Angabe die Daten selbst.</summary>
    public byte[]? Packed { get; init; }

    public Zip64 Large { get; init; }
    public Trailer Trailer { get; init; }

    /// <summary>Trotz Angaben hinter den Daten stehen sie auch davor.</summary>
    public bool Announced { get; init; }

    public ushort Flags { get; init; }
    public byte[] LocalExtra { get; init; } = [];
    public byte[] CentralExtra { get; init; } = [];
    public byte[] Comment { get; init; } = [];
    public byte Version { get; init; } = 20;
}

/// <summary>Baut richtige, aber ungewöhnliche ZIP-Dateien: Jedes Programm, das sich an die Beschreibung hält, liest sie gleich.</summary>
internal static class ZipForge
{
    public static byte[] Of(params ForgedEntry[] entries) => Of(entries, Zip64.None);

    public static byte[] Of(IReadOnlyList<ForgedEntry> entries, Zip64 end, byte[]? comment = null, bool reversed = false)
    {
        comment ??= [];
        var output = new MemoryStream();
        var directory = new List<byte[]>();
        foreach (var e in entries)
        {
            var packed = e.Packed ?? e.Data;
            var (crc, offset) = (Zip.Crc(e.Data), output.Length);
            var flags = (ushort)(e.Flags | (e.Trailer == Trailer.None ? 0 : 8));
            var silent = e.Trailer != Trailer.None && !e.Announced;
            var (size, length) = silent ? (0L, 0L) : (packed.LongLength, e.Data.LongLength);
            byte[] extra = (e.Large & (Zip64.Local | Zip64.LocalSpare)) == 0 ? e.LocalExtra : [.. U16(1), .. U16(16), .. U64(length), .. U64(size), .. e.LocalExtra];
            var marked = (e.Large & Zip64.Local) != 0;
            output.Write([.. U32(0x04034B50), .. U16(e.Version), .. U16(flags), .. U16(e.Method), .. U16(0), .. U16(0x5C21), .. U32(silent ? 0 : crc), .. U32(marked ? uint.MaxValue : size), .. U32(marked ? uint.MaxValue : length), .. U16(e.Name.Length), .. U16(extra.Length)]);
            output.Write([.. e.Name, .. extra, .. packed]);
            if (e.Trailer is Trailer.Signed or Trailer.SignedWide) output.Write(U32(0x08074B50));
            if (e.Trailer != Trailer.None) output.Write(U32(crc));
            if (e.Trailer is Trailer.Signed or Trailer.Unsigned) output.Write([.. U32(packed.Length), .. U32(e.Data.Length)]);
            if (e.Trailer is Trailer.SignedWide or Trailer.UnsignedWide) output.Write([.. U64(packed.Length), .. U64(e.Data.Length)]);

            byte[] large = [.. (e.Large & Zip64.Central) != 0 ? [.. U64(e.Data.Length), .. U64(packed.Length)] : Array.Empty<byte>(), .. (e.Large & Zip64.Offset) != 0 ? U64(offset) : []];
            byte[] more = large.Length == 0 ? e.CentralExtra : [.. U16(1), .. U16(large.Length), .. large, .. e.CentralExtra];
            var wide = (e.Large & Zip64.Central) != 0;
            directory.Add([
                .. U32(0x02014B50), .. U16(e.Version), .. U16(e.Version), .. U16(flags), .. U16(e.Method), .. U16(0), .. U16(0x5C21), .. U32(crc), .. U32(wide ? uint.MaxValue : packed.Length), .. U32(wide ? uint.MaxValue : e.Data.Length),
                .. U16(e.Name.Length), .. U16(more.Length), .. U16(e.Comment.Length), .. U16(0), .. U16(0), .. U32(0), .. U32((e.Large & Zip64.Offset) != 0 ? uint.MaxValue : offset), .. e.Name, .. more, .. e.Comment,
            ]);
        }
        var start = output.Length;
        if (reversed) directory.Reverse();
        foreach (var part in directory) output.Write(part);
        var bytes = output.Length - start;
        if ((end & (Zip64.End | Zip64.EndSpare)) != 0)
        {
            var at = output.Length;
            output.Write([.. U32(0x06064B50), .. U64(44), .. U16(45), .. U16(45), .. U32(0), .. U32(0), .. U64(entries.Count), .. U64(entries.Count), .. U64(bytes), .. U64(start), .. U32(0x07064B50), .. U32(0), .. U64(at), .. U32(1)]);
        }
        var only = (end & Zip64.End) != 0;
        var count = only ? 0xFFFF : entries.Count;
        output.Write([.. U32(0x06054B50), .. U16(0), .. U16(0), .. U16(count), .. U16(count), .. U32(only ? uint.MaxValue : bytes), .. U32(only ? uint.MaxValue : start), .. U16(comment.Length), .. comment]);
        return output.ToArray();
    }

    /// <summary>Zusatzfeld.</summary>
    public static byte[] Extra(int id, params byte[] data) => [.. U16(id), .. U16(data.Length), .. data];

    /// <summary>Name in Unicode neben dem alten, wie ihn Info-ZIP schreibt.</summary>
    public static byte[] UnicodeName(byte[] old, string name) => Extra(0x7075, [1, .. U32(Zip.Crc(old)), .. Encoding.UTF8.GetBytes(name)]);

    private static byte[] U16(int value)
    {
        var bytes = new byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
        return bytes;
    }

    private static byte[] U32(long value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)value);
        return bytes;
    }

    private static byte[] U64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }
}
