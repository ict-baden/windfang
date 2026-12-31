// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Types;

/// <summary>
/// Erkennt Binärformate an Kennbytes und einer Strukturprobe. Sagt nur, was die Datei nach ihrem Aufbau ist; ob ihr Behälter (ZIP, OLE) ein Dokument
/// ist, entscheiden die Zerleger danach.
/// </summary>
internal static class TypeDetector
{
    /// <summary>Kennung aus <see cref="FileTypes"/> oder <c>null</c>.</summary>
    public static string? Detect(FileContent content)
    {
        Span<byte> buffer = stackalloc byte[512];
        var head = buffer[..content.ReadUpTo(0, buffer)];
        if (head.Length < 2) return null;

        if (head.StartsWith("PK\x03\x04"u8) || head.StartsWith("PK\x05\x06"u8)) return "zip";
        // Mehrteiliges ZIP beginnt mit einer eigenen Kennung
        if (head.StartsWith("PK\x07\x08"u8)) return "zip";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1])) return "ole";
        if (IsPortableExecutable(head, content)) return "pe";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x7F, (byte)'E', (byte)'L', (byte)'F'])) return "elf";
        if (IsMachO(head)) return "macho";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xCA, 0xFE, 0xBA, 0xBE]) && head.Length >= 8) return BinaryPrimitives.ReadUInt32BigEndian(head[4..]) < 40 ? "macho" : "java";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x4C, 0, 0, 0, 0x01, 0x14, 0x02, 0, 0, 0, 0, 0, 0xC0, 0, 0, 0, 0, 0, 0, 0x46])) return "link";
        if (head.StartsWith("!<arch>\ndebian"u8) || head.StartsWith((ReadOnlySpan<byte>)[0xED, 0xAB, 0xEE, 0xDB]) || head.StartsWith("xar!"u8)) return "package";

        if (head.StartsWith("%PDF-"u8)) return "pdf";
        if (head.StartsWith("{\\rt"u8)) return "rtf";
        if (head.StartsWith((ReadOnlySpan<byte>)[(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C])) return "7z";
        if (head.StartsWith("Rar!\x1A\x07"u8)) return "rar";
        if (head.StartsWith("MSCF\0\0\0\0"u8)) return "cab";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x1F, 0x8B, 0x08])) return "gzip";
        if (head.Length > 10 && head.StartsWith("BZh"u8) && head[3] is >= (byte)'1' and <= (byte)'9' && head[4..10].SequenceEqual((ReadOnlySpan<byte>)[0x31, 0x41, 0x59, 0x26, 0x53, 0x59])) return "bzip2";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFD, (byte)'7', (byte)'z', (byte)'X', (byte)'Z', 0])) return "xz";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x28, 0xB5, 0x2F, 0xFD])) return "zstd";
        if (head.StartsWith("vhdxfile"u8)) return "vhdx";
        if (IsTar(head)) return "tar";

        if (head.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A])) return "png";
        if (head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF])) return "jpeg";
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8)) return "gif";
        if (IsBitmap(head, content.Length)) return "bmp";
        if (IsTiff(head, content.Length)) return "tiff";
        if (head.Length >= 12 && head.StartsWith("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8)) return "webp";
        if (IsIcon(head, content.Length)) return "ico";
        if (head.Length >= 6 && head.StartsWith("AC10"u8) && char.IsAsciiDigit((char)head[4]) && char.IsAsciiDigit((char)head[5]) && head.Contains((byte)0)) return "dwg";
        if (head.StartsWith("SQLite format 3\0"u8)) return "sqlite";
        if (head.StartsWith("\0\x01\0\0Standard "u8)) return "access";

        Span<byte> probe = stackalloc byte[8];
        if (content.TryRead(0x8001, probe[..5]) && probe[..5].SequenceEqual("CD001"u8)) return "iso";
        if (content.Length >= 1024 && content.TryRead(content.Length - 512, probe) && probe.SequenceEqual("conectix"u8)) return "vhd";
        return null;
    }

    private static bool IsPortableExecutable(ReadOnlySpan<byte> head, FileContent content)
    {
        if (!head.StartsWith("MZ"u8) || head.Length < 64) return false;
        Span<byte> signature = stackalloc byte[4];
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(head[0x3C..]);
        if (content.TryRead(offset, signature) && signature.SequenceEqual("PE\0\0"u8)) return true;
        // Alte DOS- und 16-Bit-Programme laufen auch ohne PE-Kopf. Text, der zufällig mit MZ beginnt, enthält keine Nullbytes
        return head.Contains((byte)0);
    }

    private static bool IsMachO(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && BinaryPrimitives.ReadUInt32BigEndian(head) is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE;

    /// <summary>Die Prüfsumme des Kopfes stimmt; die Kennung „ustar“ fehlt alten Archiven.</summary>
    internal static bool IsTar(ReadOnlySpan<byte> head)
    {
        if (head.Length < 512 || head[0] == 0) return false;
        long expected = 0;
        var digits = 0;
        foreach (var b in head[148..156])
        {
            if (b is >= (byte)'0' and <= (byte)'7')
            {
                expected = expected * 8 + b - '0';
                digits++;
            }
            else if (b is not ((byte)' ' or 0)) return false;
        }
        if (digits == 0) return false;
        var sum = 8 * ' ';
        for (var i = 0; i < 512; i++) if (i is < 148 or >= 156) sum += head[i];
        return sum == expected;
    }

    private static bool IsBitmap(ReadOnlySpan<byte> head, long length)
    {
        if (!head.StartsWith("BM"u8) || head.Length < 30) return false;
        var pixels = BinaryPrimitives.ReadUInt32LittleEndian(head[10..]);
        var info = BinaryPrimitives.ReadUInt32LittleEndian(head[14..]);
        return BinaryPrimitives.ReadUInt32LittleEndian(head[6..]) == 0 && info is 12 or 40 or 52 or 56 or 64 or 108 or 124 && pixels >= 14 + info && pixels <= length;
    }

    private static bool IsTiff(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 8) return false;
        if (head.StartsWith("II*\0"u8)) return BinaryPrimitives.ReadUInt32LittleEndian(head[4..]) is >= 8 and var little && little < length;
        if (head.StartsWith("MM\0*"u8)) return BinaryPrimitives.ReadUInt32BigEndian(head[4..]) is >= 8 and var big && big < length;
        return head.StartsWith("II+\0"u8) || head.StartsWith("MM\0+"u8);
    }

    private static bool IsIcon(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 22 || head[0] != 0 || head[1] != 0 || head[2] is not (1 or 2) || head[3] != 0) return false;
        var count = BinaryPrimitives.ReadUInt16LittleEndian(head[4..]);
        if (count is 0 or > 1000 || 6 + 16L * count > length) return false;
        for (var i = 0; i < count && 6 + 16 * (i + 1) <= head.Length; i++)
        {
            var entry = head[(6 + 16 * i)..];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            if (entry[3] != 0 || size == 0 || offset < 6 + 16 * count || (long)offset + size > length) return false;
        }
        return true;
    }
}
