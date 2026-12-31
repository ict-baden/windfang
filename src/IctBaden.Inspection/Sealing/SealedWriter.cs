// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace IctBaden.Inspection.Sealing;

/// <summary>Ergebnis des Versiegelns.</summary>
/// <param name="Length">Länge des Inhalts.</param>
/// <param name="Sha256">Prüfsumme des Inhalts.</param>
public sealed record SealResult(long Length, byte[] Sha256);

/// <summary>
/// Schreibt eine verschlüsselte Datei Stück für Stück. Abbrechen ist jederzeit erlaubt: <see cref="Resume"/> setzt an jeder Stelle fort, die
/// schon geschrieben war. Erst <see cref="Complete"/> setzt die Endmarke; ohne sie lässt sich die Datei nicht öffnen. Nicht für
/// mehrere Aufrufer zugleich.
/// </summary>
public sealed class SealedWriter : IDisposable
{
    private readonly SafeFileHandle _file;
    private readonly AesGcm _cipher;
    private readonly byte[] _context;
    private readonly byte[] _tail = new byte[SealedFormat.BlockBytes];
    private readonly byte[] _stored = new byte[SealedFormat.StoredBlockBytes];
    private IncrementalHash? _hash;
    private long _blocks;
    private int _tailBytes;
    private bool _tailDirty;
    private bool _done;

    private SealedWriter(SafeFileHandle file, AesGcm cipher, byte[] context)
    {
        _file = file;
        _cipher = cipher;
        _context = context;
    }

    /// <summary>Neuer Schlüssel für genau eine Datei.</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(SealedFormat.KeyBytes);

    /// <summary>So viel wurde angenommen. Nach <see cref="Resume"/> die Stelle, an der es weitergeht.</summary>
    public long Length => _blocks * SealedFormat.BlockBytes + _tailBytes;

    /// <summary>Beginnt eine neue Datei; sie darf noch nicht da sein.</summary>
    /// <param name="path">Ort auf der Platte.</param>
    /// <param name="key">Schlüssel, 32 Byte, nur für diese Datei.</param>
    /// <param name="id">Kennung der Datei; sie wird mitgesichert, damit niemand zwei Dateien vertauscht.</param>
    public static SealedWriter Create(string path, ReadOnlySpan<byte> key, string id)
    {
        var context = SealedFormat.ContextOf(id);
        var cipher = SealedFormat.Cipher(key);
        SafeFileHandle? file = null;
        try
        {
            file = OpenFile(path, FileMode.CreateNew);
            RandomAccess.Write(file, SealedFormat.Header, 0);
            return new SealedWriter(file, cipher, context) { _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256) };
        }
        catch
        {
            file?.Dispose();
            cipher.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Setzt eine angefangene (oder schon versiegelte) Datei fort. Ein nur halb geschriebener letzter Block fällt weg, deshalb gilt danach
    /// <see cref="Length"/> und nicht, was sich der Aufrufer gemerkt hat.
    /// </summary>
    /// <param name="path">Ort auf der Platte.</param>
    /// <param name="key">Schlüssel dieser Datei.</param>
    /// <param name="id">Kennung dieser Datei.</param>
    /// <param name="position">Hier weiterschreiben, alles dahinter verwerfen; <c>null</c>: am Ende des Vorhandenen.</param>
    /// <exception cref="SealBrokenException">Das Vorhandene ist nicht lesbar oder kürzer als <paramref name="position"/>.</exception>
    public static SealedWriter Resume(string path, ReadOnlySpan<byte> key, string id, long? position = null)
    {
        if (position < 0) throw new ArgumentOutOfRangeException(nameof(position));
        var context = SealedFormat.ContextOf(id);
        var cipher = SealedFormat.Cipher(key);
        SafeFileHandle? file = null;
        try
        {
            file = OpenFile(path, FileMode.Open);
            var writer = new SealedWriter(file, cipher, context);
            writer.FindEnd(position);
            return writer;
        }
        catch
        {
            file?.Dispose();
            cipher.Dispose();
            throw;
        }
    }

    /// <summary>Hängt an.</summary>
    public void Append(ReadOnlySpan<byte> content)
    {
        ObjectDisposedException.ThrowIf(_file.IsClosed, this);
        if (_done) throw new InvalidOperationException("Die Datei ist schon versiegelt.");
        _hash?.AppendData(content);
        while (content.Length > 0)
        {
            if (_tailBytes == 0 && content.Length >= SealedFormat.BlockBytes)
            {
                WriteBlock(content[..SealedFormat.BlockBytes]);
                _blocks++;
                content = content[SealedFormat.BlockBytes..];
                continue;
            }
            var take = Math.Min(content.Length, SealedFormat.BlockBytes - _tailBytes);
            content[..take].CopyTo(_tail.AsSpan(_tailBytes));
            _tailBytes += take;
            _tailDirty = true;
            content = content[take..];
            if (_tailBytes < SealedFormat.BlockBytes) continue;
            WriteBlock(_tail);
            _blocks++;
            _tailBytes = 0;
            _tailDirty = false;
        }
    }

    /// <summary>Schreibt auch den angefangenen Block und wartet, bis alles auf der Platte ist.</summary>
    public void Flush()
    {
        WriteTail();
        RandomAccess.FlushToDisk(_file);
    }

    /// <summary>
    /// Setzt die Endmarke. Danach ist die Datei fertig und unveränderlich. Wurde sie fortgesetzt, liest dies alles noch einmal, prüft dabei jeden
    /// Block und rechnet die Prüfsumme über das, was wirklich auf der Platte liegt.
    /// </summary>
    /// <exception cref="SealBrokenException">Ein früher geschriebener Block ist beschädigt.</exception>
    public SealResult Complete(CancellationToken ct = default)
    {
        if (_done) throw new InvalidOperationException("Die Datei ist schon versiegelt.");
        WriteTail();
        var hash = _hash?.GetHashAndReset() ?? Rehash(ct);
        Span<byte> end = stackalloc byte[SealedFormat.EndBytes];
        SealedFormat.SealEnd(_cipher, _context, SealedFormat.BlockCount(Length), Length, end);
        var at = _tailBytes == 0 ? SealedFormat.BlockOffset(_blocks) : SealedFormat.BlockOffset(_blocks) + _tailBytes + SealedFormat.Overhead;
        RandomAccess.Write(_file, end, at);
        RandomAccess.SetLength(_file, at + end.Length);
        RandomAccess.FlushToDisk(_file);
        _done = true;
        return new SealResult(Length, hash);
    }

    /// <summary>Schließt die Datei. Was seit dem letzten vollen Block oder <see cref="Flush"/> kam, geht verloren.</summary>
    public void Dispose()
    {
        _hash?.Dispose();
        _cipher.Dispose();
        _file.Dispose();
        CryptographicOperations.ZeroMemory(_tail);
    }

    private static SafeFileHandle OpenFile(string path, FileMode mode)
    {
        if (mode != FileMode.CreateNew || OperatingSystem.IsWindows()) return File.OpenHandle(path, mode, FileAccess.ReadWrite, FileShare.Read);
        // Nur für das eigene Konto, auch wenn der Ordner einmal offener ist
        using var stream = new FileStream(path, new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.Read, BufferSize = 0, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        stream.Dispose();
        return File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
    }

    private void WriteTail()
    {
        if (!_tailDirty || _tailBytes == 0) return;
        WriteBlock(_tail.AsSpan(0, _tailBytes));
        _tailDirty = false;
    }

    private void WriteBlock(ReadOnlySpan<byte> plain)
    {
        var stored = _stored.AsSpan(0, plain.Length + SealedFormat.Overhead);
        SealedFormat.Seal(_cipher, _context, _blocks, plain, stored);
        RandomAccess.Write(_file, stored, SealedFormat.BlockOffset(_blocks));
    }

    private void FindEnd(long? position)
    {
        Span<byte> header = stackalloc byte[SealedFormat.HeaderBytes];
        var stored = RandomAccess.GetLength(_file);
        // Abbruch, bevor überhaupt der Kopf stand: von vorn
        if (stored < SealedFormat.HeaderBytes && position is null or 0)
        {
            RandomAccess.Write(_file, SealedFormat.Header, 0);
            stored = SealedFormat.HeaderBytes;
        }
        if (!SealedFormat.ReadFully(_file, 0, header) || !header.SequenceEqual(SealedFormat.Header)) throw new SealBrokenException("Das ist keine versiegelte Datei.");

        var available = SealedLength(stored);
        if (available < 0) available = FindLastBlock(stored);
        if (position > available) throw new SealBrokenException($"Vorhanden sind {available} Byte, fortgesetzt werden soll bei {position}.");
        var at = position ?? available;
        _blocks = at / SealedFormat.BlockBytes;
        _tailBytes = (int)(at % SealedFormat.BlockBytes);
        if (_tailBytes > 0)
        {
            var length = (int)Math.Min(SealedFormat.BlockBytes, available - _blocks * SealedFormat.BlockBytes);
            var block = _stored.AsSpan(0, length + SealedFormat.Overhead);
            if (!SealedFormat.ReadFully(_file, SealedFormat.BlockOffset(_blocks), block) || !SealedFormat.TryOpen(_cipher, _context, _blocks, block, _tail))
                throw new SealBrokenException($"Block {_blocks} ist beschädigt.");
        }
        _tailDirty = _tailBytes > 0;
        RandomAccess.SetLength(_file, SealedFormat.BlockOffset(_blocks));
        WriteTail();
        if (Length == 0) _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    }

    /// <summary>Länge, wenn die Datei schon versiegelt war; sonst -1.</summary>
    private long SealedLength(long stored)
    {
        var length = SealedFormat.PlainLength(stored);
        if (length < 0) return -1;
        Span<byte> end = stackalloc byte[SealedFormat.EndBytes];
        return SealedFormat.ReadFully(_file, stored - end.Length, end) && SealedFormat.IsEnd(_cipher, _context, SealedFormat.BlockCount(length), length, end) ? length : -1;
    }

    /// <summary>Geht vom Ende rückwärts bis zum ersten Block, der noch stimmt. Lücken weiter vorn findet <see cref="Complete"/>.</summary>
    private long FindLastBlock(long stored)
    {
        for (var block = (stored - SealedFormat.HeaderBytes) / SealedFormat.StoredBlockBytes; block >= 0; block--)
        {
            var bytes = (int)Math.Min(SealedFormat.StoredBlockBytes, stored - SealedFormat.BlockOffset(block));
            if (bytes <= SealedFormat.Overhead) continue;
            var buffer = _stored.AsSpan(0, bytes);
            if (SealedFormat.ReadFully(_file, SealedFormat.BlockOffset(block), buffer) && SealedFormat.TryOpen(_cipher, _context, block, buffer, _tail))
                return block * SealedFormat.BlockBytes + bytes - SealedFormat.Overhead;
        }
        return 0;
    }

    private byte[] Rehash(CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var plain = new byte[SealedFormat.BlockBytes];
        var length = Length;
        for (long block = 0, done = 0; done < length; block++)
        {
            ct.ThrowIfCancellationRequested();
            var bytes = (int)Math.Min(SealedFormat.BlockBytes, length - done);
            var stored = _stored.AsSpan(0, bytes + SealedFormat.Overhead);
            if (!SealedFormat.ReadFully(_file, SealedFormat.BlockOffset(block), stored) || !SealedFormat.TryOpen(_cipher, _context, block, stored, plain))
                throw new SealBrokenException($"Block {block} ist beschädigt.");
            hash.AppendData(plain, 0, bytes);
            done += bytes;
        }
        return hash.GetHashAndReset();
    }
}
