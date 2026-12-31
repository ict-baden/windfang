// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection.Content;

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
        // Beim Auspacken gilt je nach Programm der Dateiname ohne .gz oder der Name im Kopf; der Inhalt muss unter beiden bestehen
        var name = NameFor(file.Name);
        string[] names = stored is null ? [name] : [name, stored];
        if (stored is not null) new ArchiveNames(findings, inside).Check(stored, false);
        var path = inside.Of(name);

        using var held = Unpack(content, data, file.Examination, out var problem, out var ofFile);
        if (held is null || problem is not null)
        {
            findings.Add(problem ?? FindingIds.ArchiveDamaged, Verdict.Blocked, ofFile ? file.Path : path);
            return;
        }
        file.Examination.CheckEntrySize(held.Length, path);
        file.Examination.ExamineAs(names, held, inside);
    }

    /// <summary>Entpackt einen Teil eines Dokuments, der mit GZ gepackt ist; <c>null</c>, wenn daran etwas nicht stimmt.</summary>
    public static HeldContent? Unpack(FileContent content, Examination examination)
    {
        var data = Header(content, out _);
        if (data < 0 || data + 8 > content.Length) return null;
        var held = Unpack(content, data, examination, out var problem, out _);
        if (problem is null) return held;
        held?.Dispose();
        return null;
    }

    private static HeldContent? Unpack(FileContent content, long data, Examination examination, out string? problem, out bool ofFile)
    {
        (problem, ofFile) = (null, true);
        var source = new ExactStream(content.Slice(data, content.Length - 8 - data));
        HeldContent held;
        uint crc;
        try
        {
            using var inflate = new DeflateStream(source, CompressionMode.Decompress);
            held = examination.Hold(inflate, long.MaxValue, out crc, out _);
        }
        catch (Exception ex) when (Examination.IsBrokenData(ex))
        {
            problem = FindingIds.ArchiveDamaged;
            return null;
        }
        if (!source.ReachedEnd)
        {
            problem = FindingIds.ArchiveAppended;
            return held;
        }
        ofFile = false;
        var trailer = content.Take(content.Length - 8, 8);
        if (BinaryPrimitives.ReadUInt32LittleEndian(trailer) != crc) problem = FindingIds.ArchiveCrc;
        else if (BinaryPrimitives.ReadUInt32LittleEndian(trailer.AsSpan(4)) != (uint)held.Length) problem = FindingIds.ArchiveSize;
        return held;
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

    /// <summary>
    /// So heißt die Datei nach dem Auspacken. <c>gunzip</c> kennt mehr Endungen als <c>.gz</c>, und andere Programme lassen einfach jede weg: Was davor steht, entscheidet also, was herauskommt.
    /// </summary>
    internal static string NameFor(string name)
    {
        var trimmed = name.TrimEnd('.', ' ');
        foreach (var (ending, instead) in Endings)
            if (trimmed.Length > ending.Length && trimmed.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) return trimmed[..^ending.Length] + instead;
        return trimmed.LastIndexOf('.') is > 0 and var dot ? trimmed[..dot] : name + ".entpackt";
    }

    private static readonly (string Ending, string Instead)[] Endings = [(".tgz", ".tar"), (".taz", ".tar"), (".tpz", ".tar"), (".svgz", ".svg"), (".emz", ".emf"), (".wmz", ".wmf"), ("-gz", ""), ("_gz", ""), ("-z", ""), ("_z", "")];
}
