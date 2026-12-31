// SPDX-License-Identifier: MIT
using System.IO.Compression;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Office;
using SharpCompress.Compressors.BZip2;

namespace IctBaden.Inspection.Archives;

/// <summary>Ein geöffnetes, eindeutiges ZIP. Einträge kommen nur mit nachgerechneter Länge und Prüfsumme heraus.</summary>
internal sealed class ZipFile(ExaminedFile file, List<ZipEntry> entries)
{
    public ExaminedFile File => file;
    public IReadOnlyList<ZipEntry> Entries => entries;

    /// <summary>Eintrag mit genau diesem Namen.</summary>
    public ZipEntry? Find(string name) => entries.FirstOrDefault(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Ein Ordner hat keinen Inhalt. Trägt er doch Daten, sähe sie sonst niemand an.</summary>
    public void CheckFolder(ZipEntry entry, string path)
    {
        if (entry.Length != 0) file.Findings.Add(FindingIds.ArchiveMismatch, Verdict.Blocked, path);
        // Manche Programme packen auch „nichts“; dann stehen hier zwei Byte, die leer herauskommen müssen
        else if (entry.PackedLength != 0) Open(entry, path)?.Dispose();
    }

    /// <summary>
    /// Entpackt einen Eintrag. <c>null</c>: nicht möglich oder nicht wie angekündigt, der Befund ist gemeldet. Der Aufrufer gibt das Ergebnis frei.
    /// </summary>
    /// <param name="entry">Eintrag.</param>
    /// <param name="path">Sein Ort für die Befunde.</param>
    /// <param name="report"><c>false</c>, wenn er später noch einmal geöffnet und dann gemeldet wird.</param>
    public FileContent? Open(ZipEntry entry, string path, bool report = true)
    {
        var findings = file.Findings;
        if (entry.Encrypted)
        {
            if (report) findings.Add(FindingIds.ArchiveEncrypted, Verdict.Unchecked, path);
            return null;
        }
        // Nur diese Verfahren öffnet auch ClamAV zuverlässig; zu allen anderen sagt es „OK“, ohne hineinzusehen
        if (entry.Method is not (0 or 8 or 9 or 12))
        {
            if (report) findings.Add(FindingIds.ArchiveMethod, Verdict.Unchecked, path, ("method", entry.Method));
            return null;
        }

        var packed = file.Content.Slice(entry.DataOffset, entry.PackedLength);
        if (entry.Method == 0)
        {
            if (entry.PackedLength != entry.Length) return Reject(FindingIds.ArchiveSize);
            return Sum(packed) == entry.Crc ? packed : Reject(FindingIds.ArchiveCrc);
        }

        HeldContent? held = null;
        try
        {
            bool tooLong;
            uint crc;
            var complete = true;
            if (entry.Method != 9)
            {
                var source = new ExactStream(packed);
                using Stream unpack = entry.Method == 8 ? new DeflateStream(source, CompressionMode.Decompress) : new BZip2Stream(source, SharpCompress.Compressors.CompressionMode.Decompress, false);
                held = file.Examination.Hold(unpack, entry.Length, out crc, out tooLong);
                complete = source.ReachedEnd;
            }
            else
            {
                // Deflate64 (große Dateien aus dem Windows-Explorer) kann nur ZipArchive; die Struktur ist hier schon geprüft
                using var archive = new ZipArchive(file.Content.OpenStream(), ZipArchiveMode.Read);
                using var stream = archive.Entries[entry.Index].Open();
                held = file.Examination.Hold(stream, entry.Length, out crc, out tooLong);
            }
            var problem = tooLong || held.Length != entry.Length ? FindingIds.ArchiveSize : crc != entry.Crc ? FindingIds.ArchiveCrc : complete ? null : FindingIds.ArchiveGap;
            if (problem is null) return held;
            held.Dispose();
            return Reject(problem);
        }
        catch (Exception ex) when (Examination.IsBrokenData(ex) || entry.Method == 12 && ex is not (LimitReachedException or OperationCanceledException or SourceFailedException or OutOfMemoryException))
        {
            // Bei kaputten Daten wirft SharpCompress, was gerade kommt
            held?.Dispose();
            return Reject(FindingIds.ArchiveDamaged);
        }

        FileContent? Reject(string id)
        {
            if (report) findings.Add(id, Verdict.Blocked, path);
            return null;
        }
    }

    private uint Sum(FileContent content)
    {
        var sum = new Crc32();
        var buffer = new byte[64 * 1024];
        for (long at = 0; at < content.Length;)
        {
            var read = content.Read(at, buffer);
            file.Examination.CountExpanded(read);
            sum.Append(buffer.AsSpan(0, read));
            at += read;
        }
        return sum.Value;
    }
}

/// <summary>
/// Gibt das letzte Byte einzeln heraus. So ist erkennbar, ob die gepackten Daten genau hier enden oder ob dahinter noch etwas steckt, das der Entpacker nie ansieht.
/// </summary>
internal sealed class ExactStream(FileContent content) : Stream
{
    private long _position;

    /// <summary>Auch das letzte Byte wurde gebraucht.</summary>
    public bool ReachedEnd => _position >= content.Length;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(Span<byte> buffer)
    {
        var rest = content.Length - _position;
        if (rest == 0 || buffer.Length == 0) return 0;
        var read = content.Read(_position, buffer[..(int)Math.Min(buffer.Length, rest == 1 ? 1 : rest - 1)]);
        _position += read;
        return read;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>ZIP und alles, was darauf aufbaut.</summary>
internal static class ZipCheck
{
    public static string? Run(ExaminedFile file)
    {
        var entries = ZipDirectory.Read(file.Content, file.Path, file.Examination);
        if (entries is null) return file.Decide(OfficePackage.TypeByExtension(file.Claimed) ?? Default(file));

        var zip = new ZipFile(file, entries);
        var office = OfficePackage.Classify(zip);
        if (office is not null) return file.Decide(office.Type, () => office.Inspect());
        return file.Decide(Default(file), () => Entries(zip));
    }

    /// <summary>JAR, APPX und Verwandte unterscheiden sich im Aufbau kaum von einem ZIP; gesperrt sind sie über die Endung.</summary>
    private static string Default(ExaminedFile file) => file.Claimed?.Id is "java" or "package" ? file.Claimed.Id : "zip";

    private static void Entries(ZipFile zip)
    {
        var file = zip.File;
        var inside = file.Enter();
        var names = new ArchiveNames(file.Findings, inside);
        foreach (var entry in zip.Entries)
        {
            var path = inside.Of(entry.Name);
            var name = names.Check(entry.Name, entry.IsFolder);
            if (entry.Link)
            {
                file.Findings.Add(FindingIds.ArchiveLink, Verdict.Blocked, path);
                continue;
            }
            if (entry.IsFolder)
            {
                zip.CheckFolder(entry, path);
                continue;
            }
            file.Examination.CheckEntrySize(entry.Length, path);
            using var content = zip.Open(entry, path);
            if (content is not null) file.Examination.Examine(name ?? entry.Name, content, path, inside);
        }
    }
}
