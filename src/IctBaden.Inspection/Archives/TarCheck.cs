// SPDX-License-Identifier: MIT
using System.Formats.Tar;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Archives;

/// <summary>TAR: nur gewöhnliche Dateien und Ordner, jeder Kopf mit richtiger Prüfsumme, hinter dem Ende nichts als Nullen.</summary>
internal static class TarCheck
{
    private const int BlockBytes = 512;

    public static string? Run(ExaminedFile file) => file.Decide("tar", () => Entries(file));

    private static void Entries(ExaminedFile file)
    {
        var inside = file.Enter();
        var names = new ArchiveNames(file.Findings, inside);
        using var stream = file.Content.OpenStream();
        using var reader = new TarReader(stream, true);
        long end = 0;
        try
        {
            while (reader.GetNextEntry() is { } entry)
            {
                file.Examination.CountEntries(1);
                var path = inside.Of(entry.Name);
                if (entry.EntryType == TarEntryType.GlobalExtendedAttributes) continue;
                var folder = entry.EntryType is TarEntryType.Directory or TarEntryType.DirectoryList;
                var length = entry.Length;
                if (entry.DataOffset >= 0) end = Math.Max(end, entry.DataOffset + (length + BlockBytes - 1) / BlockBytes * BlockBytes);
                var name = names.Check(entry.Name, folder);
                switch (entry.EntryType)
                {
                    case TarEntryType.SymbolicLink or TarEntryType.HardLink:
                        file.Findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
                        break;
                    case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                        // Der Ausschnitt wird direkt gelesen, nicht über den Strom des Eintrags
                        if (length > 0 && (entry.DataOffset < 0 || entry.DataOffset > file.Content.Length - length)) throw new InvalidDataException();
                        file.Examination.CountExpanded(length);
                        file.Examination.CheckEntrySize(length, path);
                        using (var content = length == 0 ? new MemoryContent(default) : file.Content.Slice(entry.DataOffset, length)) file.Examination.Examine(name ?? entry.Name, content, path, inside);
                        break;
                    case TarEntryType.Directory or TarEntryType.DirectoryList:
                        break;
                    default:
                        file.Findings.Add(FindingIds.ArchiveSpecial, Verdict.Blocked, path);
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or OverflowException or ArgumentException or NotSupportedException)
        {
            file.Findings.Add(FindingIds.ArchiveDamaged, Verdict.Blocked, file.Path);
            return;
        }
        CheckEnd(file, end);
    }

    private static void CheckEnd(ExaminedFile file, long end)
    {
        if (end == 0) end = BlockBytes;
        if (end >= file.Content.Length)
        {
            file.Findings.Add(end > file.Content.Length ? FindingIds.ArchiveDamaged : FindingIds.ArchiveNoEnd, end > file.Content.Length ? Verdict.Blocked : Verdict.Notice, file.Path);
            return;
        }
        var buffer = new byte[64 * 1024];
        int read;
        for (var at = end; (read = file.Content.Read(at, buffer)) > 0; at += read)
        {
            file.Examination.Cancelled.ThrowIfCancellationRequested();
            if (buffer.AsSpan(0, read).IndexOfAnyExcept((byte)0) < 0) continue;
            file.Findings.Add(FindingIds.ArchiveAppended, Verdict.Blocked, file.Path);
            return;
        }
    }
}
