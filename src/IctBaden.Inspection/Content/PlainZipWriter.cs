// SPDX-License-Identifier: MIT
using System.Buffers.Binary;

namespace IctBaden.Inspection.Content;

/// <summary>
/// Köpfe und Verzeichnis eines schlichten, ungepackten ZIP. In dieser Form bekommen die Virenscanner die Grenzprobe und alles, was die Prüfung ausgepackt hat: Wer die Probe besteht, liest auch das.
/// </summary>
internal sealed class PlainZipWriter
{
    private const uint LocalHeader = 0x04034B50, DirectoryHeader = 0x02014B50, DirectoryEnd = 0x06054B50, Directory64End = 0x06064B50, Directory64Locator = 0x07064B50;
    private readonly MemoryStream _bytes = new();

    public int Length => (int)_bytes.Length;

    public byte[] ToArray() => _bytes.ToArray();

    public void Bytes(ReadOnlySpan<byte> value) => _bytes.Write(value);

    /// <summary>Kopf vor den Daten.</summary>
    /// <param name="name">Name.</param>
    /// <param name="size">Länge.</param>
    /// <param name="crc">Prüfsumme.</param>
    /// <param name="large">Mit Feldern für mehr als 4 GB.</param>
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

    /// <summary>Eintrag im Verzeichnis.</summary>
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

    /// <summary>Schluss hinter dem Verzeichnis.</summary>
    /// <param name="count">Zahl der Einträge.</param>
    /// <param name="size">Länge des Verzeichnisses.</param>
    /// <param name="directory">Sein Anfang.</param>
    /// <param name="large">Mit Feldern für mehr als 4 GB.</param>
    public void End(int count, long size, long directory, bool large)
    {
        if (large)
        {
            U32(Directory64End);
            U64(44);
            U16(45);
            U16(45);
            U32(0);
            U32(0);
            U64(count);
            U64(count);
            U64(size);
            U64(directory);
            U32(Directory64Locator);
            U32(0);
            U64(directory + size);
            U32(1);
        }
        U32(DirectoryEnd);
        U16(0);
        U16(0);
        U16(count);
        U16(count);
        U32((uint)size);
        U32(large ? uint.MaxValue : (uint)directory);
        U16(0);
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

    private void U16(int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
        Bytes(bytes);
    }

    private void U32(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        Bytes(bytes);
    }

    private void U64(long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        Bytes(bytes);
    }
}
