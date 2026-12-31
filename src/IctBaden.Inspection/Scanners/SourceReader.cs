// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Scanners;

/// <summary>Liest den Inhalt der Reihe nach und besteht auf der angekündigten Länge.</summary>
internal sealed class SourceReader(IInspectionSource source)
{
    public const int BlockSize = 64 * 1024;

    private readonly long _length = source.Length;
    private long _position;

    public bool AtEnd => _position >= _length;

    /// <summary>Füllt den Puffer, soweit Inhalt da ist; 0 nur am Ende. Ein vorzeitiges Ende oder ein Lesefehler heißt <see cref="ScannerReasons.SourceFailed"/>.</summary>
    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var wanted = (int)Math.Min(buffer.Length, _length - _position);
        var filled = 0;
        while (filled < wanted)
        {
            int read;
            try
            {
                read = await source.ReadAsync(_position, buffer[filled..wanted], ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                throw new ScannerException(ScannerReasons.SourceFailed, e);
            }
            if (read <= 0 || read > wanted - filled) throw new ScannerException(ScannerReasons.SourceFailed);
            filled += read;
            _position += read;
        }
        return filled;
    }
}

/// <summary>Kleiner Inhalt im Speicher.</summary>
internal sealed class MemorySource(ReadOnlyMemory<byte> content) : IInspectionSource
{
    public long Length => content.Length;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (offset >= content.Length) return new(0);
        var part = content.Slice((int)offset, Math.Min(buffer.Length, content.Length - (int)offset));
        part.CopyTo(buffer);
        return new(part.Length);
    }
}
