// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;

namespace IctBaden.Inspection.Archives;

/// <summary>GZ mit genau einem Teil. Weitere Teile oder Daten dahinter übergeht mancher Entpacker, deshalb sind sie gesperrt.</summary>
internal static class GzipCheck
{
    public static string? Run(ExaminedFile file) => file.Decide("gzip", () => Entry(file));

    private static void Entry(ExaminedFile file)
    {
        var findings = file.Findings;
        var content = file.Content;
        var data = Header(content, out var stored);
        if (data < 0 || data + 8 > content.Length)
        {
            findings.Add(FindingIds.ArchiveDamaged, Verdict.Blocked, file.Path);
            return;
        }
        var inside = file.Enter();
        file.Examination.CountEntries(1);
        // Beim Auspacken gilt je nach Programm der Name im Kopf oder der Dateiname ohne .gz
        var name = NameFor(file.Name);
        if (stored is not null)
        {
            new ArchiveNames(findings, inside).Check(stored, false);
            if (NameRules.Extension(stored) != NameRules.Extension(name)) name = stored;
        }
        var path = inside.Of(name);

        var source = new ExactStream(content.Slice(data, content.Length - 8 - data));
        HeldContent held;
        uint crc;
        try
        {
            using var inflate = new DeflateStream(source, CompressionMode.Decompress);
            held = file.Examination.Hold(inflate, long.MaxValue, out crc, out _);
        }
        catch (Exception ex) when (Examination.IsBrokenData(ex))
        {
            findings.Add(FindingIds.ArchiveDamaged, Verdict.Blocked, file.Path);
            return;
        }
        using (held)
        {
            if (!source.ReachedEnd)
            {
                findings.Add(FindingIds.ArchiveAppended, Verdict.Blocked, file.Path);
                return;
            }
            var trailer = content.Take(content.Length - 8, 8);
            if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != crc) findings.Add(FindingIds.ArchiveCrc, Verdict.Blocked, path);
            else if (BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(4)) != (uint)held.Length) findings.Add(FindingIds.ArchiveSize, Verdict.Blocked, path);
            else
            {
                file.Examination.CheckEntrySize(held.Length, path);
                file.Examination.Examine(name, held, path, inside);
            }
        }
    }

    /// <summary>Anfang der gepackten Daten oder -1.</summary>
    private static long Header(FileContent content, out string? name)
    {
        name = null;
        var head = content.Take(0, 10);
        if (head.Length < 10 || head[2] != 8 || (head[3] & 0xE0) != 0) return -1;
        var flags = head[3];
        long at = 10;
        if ((flags & 4) != 0)
        {
            var size = content.Take(at, 2);
            if (size.Length < 2) return -1;
            at += 2 + BinaryPrimitives.ReadUInt16LittleEndian(size);
        }
        if ((flags & 8) != 0)
        {
            var text = Text(content, ref at);
            if (text is null) return -1;
            name = text;
        }
        if ((flags & 16) != 0 && Text(content, ref at) is null) return -1;
        if ((flags & 2) != 0) at += 2;
        return at;
    }

    private static string? Text(FileContent content, ref long at)
    {
        var bytes = content.Take(at, 4096);
        var end = Array.IndexOf(bytes, (byte)0);
        if (end < 0) return null;
        at += end + 1;
        // Vorgeschrieben ist Latin-1, unter Linux steht dort UTF-8
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes, 0, end);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes, 0, end);
        }
    }

    private static string NameFor(string name) =>
        name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? name[..^4] + ".tar"
        : name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? name[..^3]
        : name.EndsWith(".gzip", StringComparison.OrdinalIgnoreCase) ? name[..^5]
        : name + ".entpackt";
}
