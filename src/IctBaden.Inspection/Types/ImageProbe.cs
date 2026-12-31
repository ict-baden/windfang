// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Types;

/// <summary>Geht den Aufbau von Bildern durch und sagt, wo das Bild endet. Bilddaten werden nicht dekodiert.</summary>
internal static class ImageProbe
{
    /// <summary>Ende des Bildes; -1, wenn der Aufbau nicht stimmt; <c>null</c>, wenn das Format kein eigenes Ende kennt.</summary>
    public static long? End(string type, FileContent content) => type switch
    {
        "png" => Png(content),
        "jpeg" => Jpeg(content),
        "gif" => Gif(content),
        "bmp" => Bitmap(content),
        "webp" => Riff(content),
        _ => null,
    };

    private static long Png(FileContent content)
    {
        Span<byte> chunk = stackalloc byte[8];
        for (long at = 8; content.TryRead(at, chunk);)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(chunk);
            var kind = chunk[4..];
            if (at == 8 && !kind.SequenceEqual("IHDR"u8) || size > int.MaxValue) return -1;
            foreach (var letter in kind) if (!char.IsAsciiLetter((char)letter)) return -1;
            at += 12L + size;
            if (at > content.Length) return -1;
            if (kind.SequenceEqual("IEND"u8)) return at;
        }
        return -1;
    }

    private static long Jpeg(FileContent content)
    {
        Span<byte> marker = stackalloc byte[4];
        Span<byte> next = stackalloc byte[2];
        for (long at = 2; content.TryRead(at, marker);)
        {
            if (marker[0] != 0xFF) return -1;
            if (marker[1] == 0xFF)
            {
                at++;
                continue;
            }
            if (marker[1] is 0xD8 or 0x00) return -1;
            var size = BinaryPrimitives.ReadUInt16BigEndian(marker[2..]);
            if (size < 2) return -1;
            var scan = marker[1] == 0xDA;
            at += 2 + size;
            if (!scan) continue;
            at = NextMarker(content, at);
            if (at < 0) return -1;
            if (content.TryRead(at, next) && next[1] == 0xD9) return at + 2;
        }
        return -1;
    }

    /// <summary>Überspringt die Bilddaten bis zum nächsten echten Kennzeichen.</summary>
    private static long NextMarker(FileContent content, long at)
    {
        var buffer = new byte[64 * 1024];
        var previous = false;
        while (true)
        {
            var read = content.ReadUpTo(at, buffer);
            if (read == 0) return -1;
            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];
                if (previous && b is not (0 or 0xFF or (>= 0xD0 and <= 0xD7))) return at + i - 1;
                previous = b == 0xFF;
            }
            at += read;
        }
    }

    private static long Gif(FileContent content)
    {
        Span<byte> head = stackalloc byte[13];
        if (!content.TryRead(0, head)) return -1;
        long at = 13;
        if ((head[10] & 0x80) != 0) at += 3 << ((head[10] & 7) + 1);
        Span<byte> block = stackalloc byte[10];
        while (content.TryRead(at, block[..1]))
        {
            switch (block[0])
            {
                case 0x3B: return at + 1;
                case 0x21: at += 2; break;
                case 0x2C:
                    if (!content.TryRead(at, block)) return -1;
                    at += 11;
                    if ((block[9] & 0x80) != 0) at += 3 << ((block[9] & 7) + 1);
                    break;
                default: return -1;
            }
            while (true)
            {
                if (!content.TryRead(at, block[..1])) return -1;
                at += 1 + block[0];
                if (block[0] == 0) break;
            }
        }
        return -1;
    }

    private static long? Bitmap(FileContent content)
    {
        Span<byte> size = stackalloc byte[4];
        if (!content.TryRead(2, size)) return -1;
        var end = BinaryPrimitives.ReadUInt32LittleEndian(size);
        // Manche Programme lassen das Feld leer
        return end == 0 ? null : end <= content.Length ? end : -1;
    }

    private static long Riff(FileContent content)
    {
        Span<byte> size = stackalloc byte[4];
        if (!content.TryRead(4, size)) return -1;
        var end = 8L + BinaryPrimitives.ReadUInt32LittleEndian(size);
        end += end % 2;
        return end <= content.Length ? end : -1;
    }
}
