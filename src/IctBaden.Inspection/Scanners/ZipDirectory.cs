// SPDX-License-Identifier: MIT
using System.Buffers.Binary;

namespace IctBaden.Inspection.Scanners;

/// <summary>
/// Sucht in ZIP-Dateien nach Einträgen, die ein Scanner stillschweigend übergeht. Mit ClamAV 1.4.7 gemessen: Ist ein Eintrag ausgepackt größer als
/// <c>MaxFileSize</c>, unbekannt gepackt oder das Verzeichnis abgeschnitten, antwortet clamd auch mit <c>AlertExceedsMax yes</c> „OK“.
/// Sieht nur die äußere Ebene. In jeder inneren hält die Dateiprüfung dieselben Einträge an, die zu großen mit der Grenze aus <see cref="ScannerLimits"/>.
/// </summary>
internal static class ZipDirectory
{
    private const int EndSize = 22, EntrySize = 46, LocatorSize = 20, End64Size = 56;
    private const long MaxDirectory = 256L << 20;

    /// <summary>Grund, warum das ZIP nicht vollständig prüfbar ist, sonst <c>null</c>; auch für alles, was kein ZIP ist.</summary>
    public static async Task<string?> ProblemAsync(IInspectionSource content, long maxEntry, CancellationToken ct)
    {
        if (content.Length < 4) return null;
        var start = await ReadAsync(content, 0, 4, ct);
        if (BinaryPrimitives.ReadUInt32LittleEndian(start) != 0x04034B50) return null;

        var tailSize = (int)Math.Min(content.Length, EndSize + ushort.MaxValue);
        var tailStart = content.Length - tailSize;
        var tail = await ReadAsync(content, tailStart, tailSize, ct);
        var end = FindEnd(tail);
        if (end < 0) return ScannerReasons.ArchiveUnreadable;
        long size = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 12)), offset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        if (size == uint.MaxValue || offset == uint.MaxValue || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10)) == ushort.MaxValue)
        {
            var locatorAt = tailStart + end - LocatorSize;
            if (locatorAt < 0) return ScannerReasons.ArchiveUnreadable;
            var locator = await ReadAsync(content, locatorAt, LocatorSize, ct);
            // Genau 65.535 Einträge gehen auch ohne ZIP64
            if (BinaryPrimitives.ReadUInt32LittleEndian(locator) == 0x07064B50)
            {
                var end64At = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8));
                if (end64At < 0 || end64At > locatorAt - End64Size) return ScannerReasons.ArchiveUnreadable;
                var end64 = await ReadAsync(content, end64At, End64Size, ct);
                if (BinaryPrimitives.ReadUInt32LittleEndian(end64) != 0x06064B50) return ScannerReasons.ArchiveUnreadable;
                size = BinaryPrimitives.ReadInt64LittleEndian(end64.AsSpan(40));
                offset = BinaryPrimitives.ReadInt64LittleEndian(end64.AsSpan(48));
            }
        }
        if (size < 0 || size > MaxDirectory || offset < 0 || offset > tailStart + end - size) return ScannerReasons.ArchiveUnreadable;

        while (size > 0)
        {
            if (size < EntrySize) return ScannerReasons.ArchiveUnreadable;
            var window = await ReadAsync(content, offset, (int)Math.Min(size, 256 * 1024), ct);
            var used = 0;
            while (window.Length - used >= EntrySize)
            {
                var entry = window.AsMemory(used);
                var length = EntrySize + U16(entry, 28) + U16(entry, 30) + U16(entry, 32);
                if (BinaryPrimitives.ReadUInt32LittleEndian(entry.Span) != 0x02014B50 || length > size - used) return ScannerReasons.ArchiveUnreadable;
                if (length > entry.Length) break;
                if (Problem(entry.Span[..length], maxEntry) is { } problem) return problem;
                used += length;
            }
            if (used == 0) return ScannerReasons.ArchiveUnreadable;
            offset += used;
            size -= used;
        }
        return null;
    }

    private static string? Problem(ReadOnlySpan<byte> entry, long maxEntry)
    {
        var encrypted = (BinaryPrimitives.ReadUInt16LittleEndian(entry[8..]) & 1) != 0;
        if (encrypted) return ScannerReasons.Encrypted;
        // Ungepackt, Deflate, Deflate64 und BZip2 öffnet ClamAV; LZMA nur je nach Packer, PPMd gar nicht
        if (BinaryPrimitives.ReadUInt16LittleEndian(entry[10..]) is not (0 or 8 or 9 or 12)) return ScannerReasons.ArchiveUnreadable;
        long size = BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]);
        if (size == uint.MaxValue)
        {
            var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(entry[28..]);
            var extra = entry.Slice(EntrySize + nameLength, BinaryPrimitives.ReadUInt16LittleEndian(entry[30..]));
            while (extra.Length >= 4)
            {
                var length = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
                if (length > extra.Length - 4) break;
                if (BinaryPrimitives.ReadUInt16LittleEndian(extra) == 1 && length >= 8) size = BinaryPrimitives.ReadInt64LittleEndian(extra[4..]);
                extra = extra[(4 + length)..];
            }
        }
        return size < 0 || size > maxEntry ? ScannerReasons.EntryTooLarge : null;
    }

    private static int FindEnd(ReadOnlySpan<byte> tail)
    {
        for (var at = tail.Length - EndSize; at >= 0; at--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail[at..]) == 0x06054B50 && at + EndSize + BinaryPrimitives.ReadUInt16LittleEndian(tail[(at + 20)..]) == tail.Length) return at;
        }
        return -1;
    }

    private static int U16(ReadOnlyMemory<byte> data, int at) => BinaryPrimitives.ReadUInt16LittleEndian(data.Span[at..]);

    private static async Task<byte[]> ReadAsync(IInspectionSource content, long offset, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var filled = 0;
        while (filled < count)
        {
            var read = await content.ReadAsync(offset + filled, buffer.AsMemory(filled), ct);
            if (read <= 0) throw new ScannerException(ScannerReasons.SourceFailed);
            filled += read;
        }
        return buffer;
    }
}
