// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Baut ZIP-Dateien, auch solche, die ein ordentliches Programm nie schreiben würde.</summary>
internal static class Zip
{
    public static byte[] Of(params (string Name, byte[] Data)[] entries)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            foreach (var (name, data) in entries)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(data);
            }
        }
        return stream.ToArray();
    }

    public static byte[] Of(string name, string text) => Of((name, Encoding.UTF8.GetBytes(text)));

    /// <summary>Ungepackt abgelegt, jedes Feld einzeln verstellbar.</summary>
    public static byte[] Raw(params RawEntry[] entries) => Raw(entries, []);

    public static byte[] Raw(RawEntry[] entries, byte[] comment)
    {
        var output = new MemoryStream();
        var offsets = new List<long>();
        foreach (var e in entries)
        {
            offsets.Add(e.Offset ?? output.Length);
            if (e.Offset is not null) continue;
            var name = Encoding.UTF8.GetBytes(e.LocalName ?? e.Name);
            var head = new byte[30];
            BinaryPrimitives.WriteUInt32LittleEndian(head, 0x04034B50);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(4), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(6), (ushort)(e.Flags | 0x800));
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), e.Method);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(14), e.Crc ?? Crc(e.Data));
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(18), (uint)e.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(22), e.Length ?? (uint)e.Data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(26), (ushort)name.Length);
            output.Write(head);
            output.Write(name);
            output.Write(e.Data);
            output.Write(e.GapAfter);
        }
        var start = output.Length;
        for (var i = 0; i < entries.Length; i++)
        {
            var e = entries[i];
            var name = Encoding.UTF8.GetBytes(e.Name);
            var head = new byte[46];
            BinaryPrimitives.WriteUInt32LittleEndian(head, 0x02014B50);
            head[4] = 20;
            head[5] = 3;
            head[6] = 20;
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(8), (ushort)(e.Flags | 0x800));
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), e.Method);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(16), e.Crc ?? Crc(e.Data));
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(20), (uint)e.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(24), e.CentralLength ?? e.Length ?? (uint)e.Data.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(28), (ushort)name.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(38), e.Mode << 16);
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(42), (uint)offsets[i]);
            output.Write(head);
            output.Write(name);
        }
        var end = new byte[22];
        BinaryPrimitives.WriteUInt32LittleEndian(end, 0x06054B50);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), (ushort)entries.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), (ushort)entries.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(12), (uint)(output.Length - start));
        BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)start);
        BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(20), (ushort)comment.Length);
        output.Write(end);
        output.Write(comment);
        return output.ToArray();
    }

    public static uint Crc(ReadOnlySpan<byte> data)
    {
        // Bewusst anders gerechnet als im Produkt
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 1) != 0 ? crc >> 1 ^ 0xEDB88320 : crc >> 1;
        }
        return ~crc;
    }

    public static byte[] Deflate(byte[] data)
    {
        var output = new MemoryStream();
        using (var stream = new DeflateStream(output, CompressionLevel.Optimal, true)) stream.Write(data);
        return output.ToArray();
    }
}

/// <summary>Ein Eintrag mit allen Lügen, die man ihm mitgeben kann.</summary>
internal sealed record RawEntry(string Name, byte[] Data)
{
    public RawEntry(string name, string text) : this(name, Encoding.UTF8.GetBytes(text)) { }

    public string? LocalName { get; init; }
    public ushort Method { get; init; }
    public ushort Flags { get; init; }
    public uint? Crc { get; init; }
    public uint? Length { get; init; }
    public uint? CentralLength { get; init; }
    public uint Mode { get; init; }
    public long? Offset { get; init; }
    public byte[] GapAfter { get; init; } = [];
}
