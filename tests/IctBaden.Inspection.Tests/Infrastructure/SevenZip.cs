// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Baut ein 7z mit einer einzigen, ungepackt abgelegten Datei (nach <c>7zFormat.txt</c>).</summary>
internal static class SevenZip
{
    public static byte[] Of(string name, byte[] data)
    {
        byte[] head =
        [
            1, // Kopf
            4, // Datenströme
            6, .. Number(0), 1, 9, .. Number(data.Length), 0, // ein Strom ab Anfang
            7, 11, 1, 0, 1, 1, 0, // ein Block mit einem Verfahren: Kopieren
            12, .. Number(data.Length), 0,
            8, 10, 1, .. UInt32(Zip.Crc(data)), 0, // Prüfsumme der Datei
            0,
            5, 1, 17, .. Number(1 + 2 * (name.Length + 1)), 0, .. Encoding.Unicode.GetBytes(name + "\0"), 0, // Name
            0,
        ];
        byte[] start = [.. Int64(data.Length), .. Int64(head.Length), .. UInt32(Zip.Crc(head))];
        return [(byte)'7', (byte)'z', 0xBC, 0xAF, 0x27, 0x1C, 0, 4, .. UInt32(Zip.Crc(start)), .. start, .. data, .. head];
    }

    /// <summary>Zahl in der langen Form: Kennbyte und acht Byte.</summary>
    private static byte[] Number(long value) => [0xFF, .. Int64(value)];

    private static byte[] Int64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        return bytes;
    }

    private static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }
}
