// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Content;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace IctBaden.Inspection.Archives;

/// <summary>
/// 7z mit SharpCompress, nur als Strom. Ob das Archiv genau die Datei füllt, wird vorher selbst geprüft, Längen und Prüfsummen der Einträge danach.
/// </summary>
internal static class SevenZipCheck
{
    public static string? Run(ExaminedFile file) => file.Decide("7z", () => Entries(file));

    private static void Entries(ExaminedFile file)
    {
        var findings = file.Findings;
        var head = file.Content.Take(0, 32);
        var problem = Frame(head, file.Content.Length);
        if (problem is not null)
        {
            findings.Add(problem, Verdict.Blocked, file.Path);
            return;
        }

        var inside = file.Enter();
        try
        {
            using var archive = SevenZipArchive.Open(file.Content.OpenStream(), new ReaderOptions { LookForHeader = false });
            file.Examination.CountEntries(archive.Entries.Count);
            var names = new ArchiveNames(findings, inside);
            var readable = new HashSet<string>(StringComparer.Ordinal);
            var encrypted = false;
            foreach (var entry in archive.Entries)
            {
                var path = inside.Of(entry.Key ?? "");
                names.Check(entry.Key ?? "", entry.IsDirectory);
                file.Examination.CheckEntrySize(entry.Size, path);
                // Leere Dateien haben keinen Datenblock; SharpCompress hält sie deshalb für verschlüsselt
                if (entry.IsEncrypted && entry.Size > 0)
                {
                    encrypted = true;
                    findings.Add(FindingIds.ArchiveEncrypted, Verdict.Unchecked, path);
                }
                // 7-Zip legt unter Linux die Dateiart in den oberen 16 Bit ab (Kennbit 0x8000)
                else if (IsLink(entry)) findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
                else if (entry.IsAnti) findings.Add(FindingIds.ArchiveSpecial, Verdict.Blocked, path);
                else if (!entry.IsDirectory) readable.Add(entry.Key ?? "");
            }
            // Ein Block kann verschlüsselte und offene Einträge mischen; ohne Kennwort endet das Lesen dort
            if (encrypted) return;

            // Der Reihe nach: Bei gemeinsam gepackten Blöcken begänne sonst jeder Eintrag wieder von vorn
            using var reader = archive.ExtractAllEntries();
            while (reader.MoveToNextEntry())
            {
                var entry = reader.Entry;
                var key = entry.Key ?? "";
                if (entry.IsDirectory || !readable.Remove(key)) continue;
                var path = inside.Of(key);
                using var stream = reader.OpenEntryStream();
                using var content = file.Examination.Hold(stream, entry.Size, out var crc, out var tooLong);
                if (tooLong || content.Length != entry.Size) findings.Add(FindingIds.ArchiveSize, Verdict.Blocked, path);
                else if (entry.Size > 0 && (uint)entry.Crc != crc) findings.Add(FindingIds.ArchiveCrc, Verdict.Blocked, path);
                else file.Examination.Examine(key[(key.LastIndexOf('/') + 1)..], content, path, inside);
            }
            // Doppelte Namen sind schon gesperrt; alles andere muss gelesen worden sein
            if (readable.Count > 0) findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, file.Path);
        }
        catch (CryptographicException)
        {
            findings.Add(FindingIds.ArchiveEncrypted, Verdict.Unchecked, file.Path);
        }
        catch (Exception ex) when (ex is not (LimitReachedException or OperationCanceledException or SourceFailedException or OutOfMemoryException))
        {
            // Unbekanntes Verfahren und kaputte Daten meldet SharpCompress mit denselben Ausnahmen
            findings.Add(FindingIds.ArchiveUnreadable, Verdict.Unchecked, file.Path);
        }
    }

    private static bool IsLink(SevenZipArchiveEntry entry)
    {
        var attributes = (uint)(entry.ExtendedAttrib ?? entry.Attrib ?? 0);
        return (attributes & 0x8000) != 0 && attributes >> 28 == 0xA || (attributes & 0x400) != 0 || entry.LinkTarget is not null;
    }

    /// <summary>Der Kopf nennt Ort, Länge und Prüfsumme des Verzeichnisses; es muss genau am Dateiende enden.</summary>
    private static string? Frame(byte[] head, long length)
    {
        if (head.Length < 32) return FindingIds.ArchiveDamaged;
        var sum = new Crc32();
        sum.Append(head.AsSpan(12, 20));
        if (sum.Value != BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(8))) return FindingIds.ArchiveCrc;
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(12));
        var size = BinaryPrimitives.ReadUInt64LittleEndian(head.AsSpan(20));
        if (offset > (ulong)length || size > (ulong)length || 32 + offset + size > (ulong)length) return FindingIds.ArchiveDamaged;
        return 32 + offset + size < (ulong)length ? FindingIds.ArchiveAppended : null;
    }
}
