// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace IctBaden.Inspection.Sealing;

/// <summary>
/// Liest eine versiegelte Datei an jeder Stelle. Was herauskommt, ist immer geprüft; eine Veränderung wirft
/// <see cref="SealBrokenException"/>, nie kommen falsche Bytes. Mehrere Aufrufer dürfen zugleich lesen.
/// </summary>
public sealed class SealedReader : IInspectionSource, IDisposable
{
    private readonly SafeFileHandle _file;
    private readonly AesGcm _cipher;
    private readonly byte[] _context;
    private readonly Lock _gate = new();
    private readonly byte[] _last = new byte[SealedFormat.BlockBytes];
    private long _lastBlock = -1;

    private SealedReader(SafeFileHandle file, AesGcm cipher, byte[] context, long length)
    {
        _file = file;
        _cipher = cipher;
        _context = context;
        Length = length;
    }

    /// <summary>Länge des Inhalts, durch die Endmarke gesichert.</summary>
    public long Length { get; }

    /// <summary>Öffnet eine fertige Datei und prüft Kopf und Endmarke.</summary>
    /// <param name="path">Ort auf der Platte.</param>
    /// <param name="key">Schlüssel dieser Datei.</param>
    /// <param name="id">Kennung dieser Datei.</param>
    /// <exception cref="SealBrokenException">Nicht fertig, verändert, abgeschnitten, verlängert oder falscher Schlüssel.</exception>
    public static SealedReader Open(string path, ReadOnlySpan<byte> key, string id)
    {
        var context = SealedFormat.ContextOf(id);
        var cipher = SealedFormat.Cipher(key);
        SafeFileHandle? file = null;
        try
        {
            file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Open(file, cipher, context);
        }
        catch
        {
            file?.Dispose();
            cipher.Dispose();
            throw;
        }
    }

    internal static SealedReader Open(SafeFileHandle file, AesGcm cipher, byte[] context)
    {
        Span<byte> buffer = stackalloc byte[SealedFormat.EndBytes];
        var stored = RandomAccess.GetLength(file);
        var length = SealedFormat.PlainLength(stored);
        var header = buffer[..SealedFormat.HeaderBytes];
        if (length < 0 || !SealedFormat.ReadFully(file, 0, header) || !header.SequenceEqual(SealedFormat.Header)) throw new SealBrokenException("Die Datei ist nicht vollständig versiegelt.");
        if (!SealedFormat.ReadFully(file, stored - buffer.Length, buffer) || !SealedFormat.IsEnd(cipher, context, SealedFormat.BlockCount(length), length, buffer))
            throw new SealBrokenException("Die Endmarke fehlt oder stimmt nicht.");
        return new SealedReader(file, cipher, context, length);
    }

    /// <summary>Liest ab <paramref name="offset"/>; 0 nur am Ende.</summary>
    /// <exception cref="SealBrokenException">Ein Block ist verändert.</exception>
    public int Read(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length || buffer.Length == 0) return 0;
        buffer = buffer[..(int)Math.Min(buffer.Length, Length - offset)];
        var stored = ArrayPool<byte>.Shared.Rent(SealedFormat.StoredBlockBytes);
        try
        {
            var total = 0;
            while (total < buffer.Length)
            {
                var block = (offset + total) / SealedFormat.BlockBytes;
                var skip = (int)((offset + total) % SealedFormat.BlockBytes);
                var size = (int)Math.Min(SealedFormat.BlockBytes, Length - block * SealedFormat.BlockBytes);
                var rest = buffer[total..];
                if (skip == 0 && rest.Length >= size)
                {
                    ReadBlock(block, stored.AsSpan(0, size + SealedFormat.Overhead), rest[..size]);
                    total += size;
                    continue;
                }
                var take = Math.Min(size - skip, rest.Length);
                lock (_gate)
                {
                    if (_lastBlock != block)
                    {
                        _lastBlock = -1;
                        ReadBlock(block, stored.AsSpan(0, size + SealedFormat.Overhead), _last.AsSpan(0, size));
                        _lastBlock = block;
                    }
                    _last.AsSpan(skip, take).CopyTo(rest);
                }
                total += take;
            }
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(stored);
        }
    }

    /// <inheritdoc/>
    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return ValueTask.FromCanceled<int>(ct);
        try
        {
            return ValueTask.FromResult(Read(offset, buffer.Span));
        }
        catch (Exception ex)
        {
            return ValueTask.FromException<int>(ex);
        }
    }

    /// <summary>Der Inhalt als Strom, mit Position. Mehrere Ströme stören sich nicht; der Leser muss offen bleiben.</summary>
    public Stream OpenStream() => new ReaderStream(this);

    /// <summary>Liest alles, prüft dabei jeden Block und liefert die Prüfsumme.</summary>
    public byte[] ComputeSha256(CancellationToken ct = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[SealedFormat.BlockBytes];
        for (long offset = 0; offset < Length;)
        {
            ct.ThrowIfCancellationRequested();
            var read = Read(offset, buffer);
            hash.AppendData(buffer, 0, read);
            offset += read;
        }
        return hash.GetHashAndReset();
    }

    /// <summary>Schließt die Datei.</summary>
    public void Dispose()
    {
        _cipher.Dispose();
        _file.Dispose();
        CryptographicOperations.ZeroMemory(_last);
    }

    private void ReadBlock(long block, Span<byte> stored, Span<byte> plain)
    {
        var ok = SealedFormat.ReadFully(_file, SealedFormat.BlockOffset(block), stored);
        // AesGcm verträgt keine zwei Aufrufer zugleich. Bei falschem Siegel löscht es das Ziel, es bleibt also kein ungeprüfter Klartext stehen
        if (ok) lock (_gate) ok = SealedFormat.TryOpen(_cipher, _context, block, stored, plain);
        if (!ok) throw new SealBrokenException($"Block {block} ist beschädigt.");
    }

    private sealed class ReaderStream(SealedReader reader) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => reader.Length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(Span<byte> buffer)
        {
            var read = reader.Read(_position, buffer);
            _position += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return ValueTask.FromCanceled<int>(cancellationToken);
            try
            {
                return ValueTask.FromResult(Read(buffer.Span));
            }
            catch (Exception ex)
            {
                return ValueTask.FromException<int>(ex);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => reader.Length + offset };
            ArgumentOutOfRangeException.ThrowIfNegative(target, nameof(offset));
            return _position = target;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
