// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace IctBaden.Inspection.Content;

/// <summary>CRC-32 wie in ZIP, GZ und 7z, acht Byte auf einmal.</summary>
internal struct Crc32
{
    private static readonly uint[][] Tables = CreateTables();
    private uint _state;

    public Crc32() => _state = uint.MaxValue;

    public readonly uint Value => ~_state;

    public void Append(ReadOnlySpan<byte> data)
    {
        var crc = _state;
        var t = Tables;
        foreach (var raw in MemoryMarshal.Cast<byte, ulong>(data))
        {
            var word = (BitConverter.IsLittleEndian ? raw : BinaryPrimitives.ReverseEndianness(raw)) ^ crc;
            crc = t[7][word & 0xFF] ^ t[6][word >> 8 & 0xFF] ^ t[5][word >> 16 & 0xFF] ^ t[4][word >> 24 & 0xFF]
                ^ t[3][word >> 32 & 0xFF] ^ t[2][word >> 40 & 0xFF] ^ t[1][word >> 48 & 0xFF] ^ t[0][word >> 56];
        }
        foreach (var b in data[(data.Length & ~7)..]) crc = t[0][(crc ^ b) & 0xFF] ^ crc >> 8;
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
