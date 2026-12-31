// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Security.Cryptography;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Signatures;

/// <summary>Was die Signaturprüfung aus dem Kopf eines Windows-Programms braucht.</summary>
/// <param name="ChecksumOffset">Prüfsummenfeld; es zählt nicht mit.</param>
/// <param name="DirectoryOffset">Verweis auf den Signaturbereich; er zählt nicht mit.</param>
/// <param name="TableOffset">Anfang des Signaturbereichs, 0 ohne Signatur.</param>
/// <param name="TableLength">Länge des Signaturbereichs.</param>
/// <param name="ImageEnd">Ende des letzten Abschnitts.</param>
internal sealed record PeImage(long ChecksumOffset, long DirectoryOffset, long TableOffset, long TableLength, long ImageEnd)
{
    /// <summary>Liest den Kopf; <c>null</c> für alte DOS-Programme und Unlesbares.</summary>
    public static PeImage? Read(FileContent content)
    {
        var dos = content.Take(0, 64);
        if (dos.Length < 64) return null;
        long header = BinaryPrimitives.ReadUInt32LittleEndian(dos.AsSpan(0x3C));
        var head = content.Take(header, 24 + 240);
        if (head.Length < 24 + 2 || !head.AsSpan(0, 4).SequenceEqual("PE\0\0"u8)) return null;
        var optional = header + 24;
        var optionalBytes = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(20));
        var magic = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(24));
        if (magic is not (0x10B or 0x20B)) return null;
        var directories = magic == 0x20B ? 112 : 96;
        // Der fünfte Verweis zeigt auf den Signaturbereich
        var directory = directories + 4 * 8;
        if (optionalBytes < directories || head.Length < 24 + directories) return null;
        var count = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24 + directories - 4));

        long end = 0;
        var sections = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(6));
        var table = content.Take(optional + optionalBytes, sections * 40);
        if (table.Length < sections * 40) return null;
        for (var i = 0; i < sections; i++)
        {
            long size = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 40 + 16));
            long start = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(i * 40 + 20));
            if (size > 0) end = Math.Max(end, start + size);
        }
        end = Math.Max(end, optional + optionalBytes + sections * 40);

        var signed = count > 4 && optionalBytes >= directory + 8 && head.Length >= 24 + directory + 8;
        return new PeImage(optional + 64, signed ? optional + directory : 0,
            signed ? BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24 + directory)) : 0, signed ? BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(24 + directory + 4)) : 0, end);
    }

    /// <summary>Rechnet die Prüfsumme nach der Vorschrift für Authenticode: alles außer Prüfsummenfeld, Verweis und Signaturbereich.</summary>
    public byte[] Hash(FileContent content, HashAlgorithmName algorithm, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(algorithm);
        Add(0, ChecksumOffset);
        Add(ChecksumOffset + 4, DirectoryOffset);
        Add(DirectoryOffset + 8, TableOffset);
        Add(TableOffset + TableLength, content.Length);
        return hash.GetHashAndReset();

        void Add(long from, long to)
        {
            var buffer = new byte[64 * 1024];
            while (from < to)
            {
                ct.ThrowIfCancellationRequested();
                var read = content.Read(from, buffer.AsSpan(0, (int)Math.Min(buffer.Length, to - from)));
                if (read == 0) return;
                hash.AppendData(buffer, 0, read);
                from += read;
            }
        }
    }
}
