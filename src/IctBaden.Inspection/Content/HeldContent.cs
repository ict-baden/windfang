// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using IctBaden.Inspection.Sealing;

namespace IctBaden.Inspection.Content;

/// <summary>
/// Entpackter Inhalt. Alles zusammen bleibt bis zur Grenze im Speicher, danach geht der jeweilige Rest in eine Zwischendatei mit Wegwerfschlüssel.
/// </summary>
internal sealed class HeldContent : FileContent
{
    private const int PartBytes = 64 * 1024;
    private readonly HeldMemory _memory;
    private readonly List<byte[]> _parts = [];
    private long _length;
    private long _reserved;
    private long _onDisk;
    private SpillFile? _spill;
    private bool _finished;

    public HeldContent(HeldMemory memory) => _memory = memory;

    public override long Length => _length;

    /// <summary>Hängt an, solange noch entpackt wird.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (_finished) throw new InvalidOperationException();
        while (data.Length > 0)
        {
            if (_spill is not null)
            {
                Take(data.Length);
                _spill.Writer.Append(data);
                _length += data.Length;
                return;
            }
            var used = (int)(_length % PartBytes);
            if (used == 0)
            {
                if (!_memory.TryReserve(PartBytes))
                {
                    Spill();
                    continue;
                }
                _reserved += PartBytes;
                _parts.Add(GC.AllocateUninitializedArray<byte>(PartBytes));
            }
            var take = Math.Min(data.Length, PartBytes - used);
            data[..take].CopyTo(_parts[^1].AsSpan(used));
            _length += take;
            data = data[take..];
        }
    }

    /// <summary>Ab hier nur noch lesen.</summary>
    public HeldContent Finish()
    {
        if (_finished) return this;
        _finished = true;
        _spill?.Finish();
        return this;
    }

    public override int Read(long offset, Span<byte> buffer)
    {
        if (!_finished) throw new InvalidOperationException();
        if (offset >= _length) return 0;
        if (_spill is not null) return _spill.Reader!.Read(offset, buffer);
        var skip = (int)(offset % PartBytes);
        var part = _parts[(int)(offset / PartBytes)].AsSpan(skip, (int)Math.Min(PartBytes - skip, _length - offset));
        if (part.Length > buffer.Length) part = part[..buffer.Length];
        part.CopyTo(buffer);
        return part.Length;
    }

    public override void Dispose()
    {
        _spill?.Dispose();
        _spill = null;
        _memory.ReturnDisk(_onDisk);
        _onDisk = 0;
        _parts.Clear();
        _memory.Release(_reserved);
        _reserved = 0;
    }

    private void Take(long bytes)
    {
        _memory.TakeDisk(bytes);
        _onDisk += bytes;
    }

    private void Spill()
    {
        Take(_length);
        var spill = new SpillFile(_memory.Folder);
        _spill = spill;
        var rest = _length;
        foreach (var part in _parts)
        {
            spill.Writer.Append(part.AsSpan(0, (int)Math.Min(rest, PartBytes)));
            rest -= Math.Min(rest, PartBytes);
        }
        _parts.Clear();
        _memory.Release(_reserved);
        _reserved = 0;
    }

    private sealed class SpillFile : IDisposable
    {
        private readonly string _path;
        private readonly byte[] _key = SealedWriter.NewKey();
        private readonly string _id = Guid.NewGuid().ToString("N");

        public SpillFile(string folder)
        {
            _path = Path.Combine(folder, "windfang-" + _id + ".tmp");
            Writer = SealedWriter.Create(_path, _key, _id);
        }

        public SealedWriter Writer { get; }

        public SealedReader? Reader { get; private set; }

        public void Finish()
        {
            Writer.Complete();
            Writer.Dispose();
            Reader = SealedReader.Open(_path, _key, _id);
            // Unter Linux darf die offene Datei schon gelöscht sein, dann bleibt auch nach einem Abbruch nichts liegen
            if (!OperatingSystem.IsWindows()) File.Delete(_path);
        }

        public void Dispose()
        {
            Writer.Dispose();
            Reader?.Dispose();
            CryptographicOperations.ZeroMemory(_key);
            try
            {
                File.Delete(_path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Der Inhalt ist ohne Schlüssel wertlos; aufgeräumt wird beim nächsten Start des Hilfsprozesses
            }
        }
    }
}

/// <summary>Gemeinsame Grenze für alles, was gerade entpackt im Speicher liegt, und der Ort für den Rest.</summary>
/// <param name="folder">Ordner für Zwischendateien.</param>
/// <param name="space">Genehmigt den Platz dort.</param>
/// <param name="ct">Abbruch.</param>
/// <param name="limit">So viel bleibt im Speicher.</param>
internal sealed class HeldMemory(string folder, ITempSpace space, CancellationToken ct, long limit = 64L << 20)
{
    /// <summary>In solchen Stücken wird Platz erbeten; mehr ist nie genehmigt und noch nicht geschrieben.</summary>
    public const long Step = 64L << 20;

    private long _used;
    private long _granted;
    private long _written;

    public string Folder => folder;

    public bool TryReserve(int bytes)
    {
        if (_used + bytes > limit) return false;
        _used += bytes;
        return true;
    }

    public void Release(long bytes) => _used -= bytes;

    /// <summary>Vor jedem Schreiben auf den Datenträger.</summary>
    /// <exception cref="SpaceRefusedException">Es ist kein Platz.</exception>
    public void TakeDisk(long bytes)
    {
        while (_written + bytes > _granted)
        {
            var pending = space.TakeAsync(Step, ct);
            var answer = pending.IsCompleted ? pending.Result : pending.AsTask().GetAwaiter().GetResult();
            if (answer != SpaceAnswer.Granted) throw new SpaceRefusedException(answer == SpaceAnswer.TooLarge);
            _granted += Step;
        }
        _written += bytes;
    }

    public void ReturnDisk(long bytes)
    {
        _written -= bytes;
        var unused = (_granted - _written) / Step * Step;
        if (unused == 0) return;
        _granted -= unused;
        space.Return(unused);
    }
}
