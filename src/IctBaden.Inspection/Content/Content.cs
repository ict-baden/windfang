// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Content;

/// <summary>
/// Inhalt während der Prüfung: lesbar an jeder Stelle, ohne <c>await</c>, denn die Zerleger laufen auf einem eigenen Thread. Nicht für mehrere Threads.
/// </summary>
internal abstract class FileContent : IDisposable
{
    /// <summary>Länge in Byte.</summary>
    public abstract long Length { get; }

    /// <summary>Liest ab <paramref name="offset"/>; 0 nur am Ende.</summary>
    public abstract int Read(long offset, Span<byte> buffer);

    /// <summary>Gibt Speicher oder Zwischendatei frei.</summary>
    public virtual void Dispose() { }

    /// <summary>Füllt den Puffer, soweit der Inhalt reicht.</summary>
    public int ReadUpTo(long offset, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = Read(offset + total, buffer[total..]);
            if (read == 0) break;
            total += read;
        }
        return total;
    }

    /// <summary>Füllt den Puffer ganz oder liefert <c>false</c>.</summary>
    public bool TryRead(long offset, Span<byte> buffer) => offset >= 0 && offset <= Length - buffer.Length && ReadUpTo(offset, buffer) == buffer.Length;

    /// <summary>Höchstens so viele Bytes ab einer Stelle.</summary>
    public byte[] Take(long offset, int count)
    {
        if (offset < 0 || offset >= Length || count <= 0) return [];
        var buffer = new byte[(int)Math.Min(count, Length - offset)];
        var read = ReadUpTo(offset, buffer);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>Ein Ausschnitt ohne Kopie; er gilt, solange dieser Inhalt offen ist.</summary>
    public FileContent Slice(long offset, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, Length - offset);
        return new SliceContent(this, offset, length);
    }

    /// <summary>Der Inhalt als Strom.</summary>
    public Stream OpenStream() => new ContentStream(this);

    private sealed class SliceContent(FileContent parent, long start, long length) : FileContent
    {
        public override long Length => length;

        public override int Read(long offset, Span<byte> buffer) =>
            offset >= length ? 0 : parent.Read(start + offset, buffer[..(int)Math.Min(buffer.Length, length - offset)]);
    }

    private sealed class ContentStream(FileContent content) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => content.Length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0) return 0;
            var read = content.Read(_position, buffer);
            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int ReadByte()
        {
            Span<byte> one = stackalloc byte[1];
            return Read(one) == 0 ? -1 : one[0];
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => content.Length + offset };
            if (target < 0) throw new IOException("Position vor dem Anfang.");
            return _position = target;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>Inhalt im Speicher.</summary>
internal sealed class MemoryContent(ReadOnlyMemory<byte> data) : FileContent
{
    public override long Length => data.Length;

    public override int Read(long offset, Span<byte> buffer)
    {
        if (offset >= data.Length) return 0;
        var part = data.Span[(int)offset..];
        if (part.Length > buffer.Length) part = part[..buffer.Length];
        part.CopyTo(buffer);
        return part.Length;
    }
}

/// <summary>Fehler beim Lesen der Quelle; kein Fehler der Datei.</summary>
internal sealed class SourceFailedException(Exception inner) : IOException("Die Quelle ließ sich nicht lesen.", inner);

/// <summary>Die Datei des Aufrufers, mit zwei gemerkten Fenstern: Zerleger springen gern zwischen Verzeichnis und Daten.</summary>
internal sealed class SourceContent(IInspectionSource source, CancellationToken ct) : FileContent
{
    private const int WindowBytes = 256 * 1024;
    private readonly Window[] _windows = [new(), new()];
    private int _recent;

    public override long Length { get; } = Math.Max(0, source.Length);

    public override int Read(long offset, Span<byte> buffer)
    {
        ct.ThrowIfCancellationRequested();
        if (offset >= Length || buffer.Length == 0) return 0;
        var start = offset - offset % WindowBytes;
        if (_windows[_recent].Start != start) _recent ^= 1;
        var window = _windows[_recent];
        if (window.Start != start) Fill(window, start);
        var part = window.Data.AsSpan(0, window.Bytes)[(int)(offset - start)..];
        if (part.Length > buffer.Length) part = part[..buffer.Length];
        part.CopyTo(buffer);
        return part.Length;
    }

    private void Fill(Window window, long start)
    {
        window.Start = -1;
        var bytes = (int)Math.Min(WindowBytes, Length - start);
        var total = 0;
        while (total < bytes)
        {
            int read;
            try
            {
                var pending = source.ReadAsync(start + total, window.Data.AsMemory(total, bytes - total), ct);
                read = pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                throw new SourceFailedException(ex);
            }
            // Kürzer als angekündigt: Dann ist nicht die ganze Datei geprüft
            if (read <= 0 || read > bytes - total) throw new SourceFailedException(new EndOfStreamException());
            total += read;
        }
        window.Bytes = bytes;
        window.Start = start;
    }

    private sealed class Window
    {
        public readonly byte[] Data = GC.AllocateUninitializedArray<byte>(WindowBytes);
        public long Start = -1;
        public int Bytes;
    }
}
