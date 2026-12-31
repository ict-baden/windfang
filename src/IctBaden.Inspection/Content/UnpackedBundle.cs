// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace IctBaden.Inspection.Content;

/// <summary>Zeitgrenze einer Prüfung. Sie steht still, solange die Virenscanner arbeiten: Deren Zeit hat eigene Grenzen und sagt nichts über die Datei.</summary>
internal sealed class Allowance
{
    private readonly CancellationTokenSource _source;
    private TimeSpan _left;
    private long _since = Stopwatch.GetTimestamp();

    public Allowance(CancellationTokenSource source, TimeSpan time)
    {
        (_source, _left) = (source, time);
        source.CancelAfter(time);
    }

    public void Pause()
    {
        _left -= Stopwatch.GetElapsedTime(_since);
        _source.CancelAfter(Timeout.InfiniteTimeSpan);
    }

    public void Resume()
    {
        _since = Stopwatch.GetTimestamp();
        _source.CancelAfter(_left > TimeSpan.Zero ? _left : TimeSpan.Zero);
    }
}

/// <summary>
/// Reicht Ausgepacktes an die Virenscanner weiter, möglichst einzeln: So hängt nichts mehr von einer Verpackung ab, und clamd ist damit auch schneller (gemessen: 5 MB einzeln 0,3 s, im ungepackten
/// ZIP 2,5 s). Nur wo ein Scanner für jede Datei ein Programm startet, sammelt es Kleines in einem ZIP; sonst lüde er für ein Archiv mit zehntausend Dateien zehntausendmal seine Signaturen.
/// </summary>
/// <param name="receiver">Empfänger; <c>null</c>, wenn niemand etwas haben will.</param>
/// <param name="largest">Größeres prüfen die Scanner nicht; dass es so ist, meldet <see cref="Examination.CheckEntrySize"/>.</param>
/// <param name="allowance">Zeitgrenze der Prüfung.</param>
/// <param name="ct">Abbruch.</param>
internal sealed class UnpackedBundle(IUnpackedReceiver? receiver, long? largest, Allowance allowance, CancellationToken ct) : IDisposable
{
    /// <summary>Ab dieser Länge geht ein Stück immer einzeln.</summary>
    public const long Alone = 16L << 20;

    /// <summary>So viel wird höchstens im Speicher gesammelt.</summary>
    public const long Most = 64L << 20;

    /// <summary>So viele Dateien stecken höchstens in einem ZIP. Scanner haben auch dafür Grenzen, und nicht jeder gibt es zu, wenn er eine erreicht.</summary>
    public const int MostFiles = 1000;

    private readonly List<(byte[] Name, long Start, long Length, uint Crc)> _files = [];
    private readonly HeldMemory _memory = new("", new NoSpace(), ct, Most + (1 << 20));
    private HeldContent? _held;
    private FileContent? _last;

    /// <summary>Gibt einen Inhalt weiter. Er wird sofort gelesen; danach darf der Aufrufer ihn freigeben.</summary>
    /// <param name="content">Inhalt. Derselbe zweimal hintereinander zählt einmal.</param>
    /// <param name="extension">Endung ohne Punkt; manche Scanner richten sich danach.</param>
    public void Add(FileContent content, string extension)
    {
        if (receiver is null || content.Length == 0 || content.Length > largest || ReferenceEquals(content, _last)) return;
        _last = content;
        if (!receiver.Together || content.Length >= Alone)
        {
            Send(content);
            return;
        }
        if (_files.Count == MostFiles || (_held?.Length ?? 0) + content.Length > Most) Flush();
        var held = _held ??= new HeldContent(_memory);
        var start = held.Length;
        var sum = new Crc32();
        var buffer = new byte[(int)Math.Min(64 * 1024, content.Length)];
        for (long at = 0; at < content.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var read = content.Read(at, buffer);
            if (read == 0) throw new EndOfStreamException();
            sum.Append(buffer.AsSpan(0, read));
            held.Append(buffer.AsSpan(0, read));
            at += read;
        }
        _files.Add((Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{_files.Count + 1:D4}.{Plain(extension)}")), start, content.Length, sum.Value));
    }

    /// <summary>Gibt das Gesammelte ab.</summary>
    public void Flush()
    {
        if (_held is null) return;
        using var held = _held.Finish();
        _held = null;
        Send(_files.Count == 1 ? held : Zip(held));
        _files.Clear();
    }

    public void Dispose() => _held?.Dispose();

    private void Send(FileContent content)
    {
        allowance.Pause();
        try
        {
            receiver!.ReceiveAsync(new ContentSource(content), ct).GetAwaiter().GetResult();
        }
        finally
        {
            allowance.Resume();
        }
        ct.ThrowIfCancellationRequested();
    }

    private ChainContent Zip(FileContent held)
    {
        var parts = new List<FileContent>(2 * _files.Count + 1);
        var directory = new PlainZipWriter();
        long at = 0;
        foreach (var (name, start, length, crc) in _files)
        {
            var head = new PlainZipWriter();
            head.Local(name, length, crc, false);
            directory.Entry(name, length, crc, at, false);
            parts.Add(new MemoryContent(head.ToArray()));
            parts.Add(held.Slice(start, length));
            at += head.Length + length;
        }
        directory.End(_files.Count, directory.Length, at, false);
        parts.Add(new MemoryContent(directory.ToArray()));
        return new ChainContent(parts);
    }

    private static string Plain(string extension) => extension.Length is > 0 and <= 10 && extension.All(char.IsAsciiLetterOrDigit) ? extension : "bin";

    /// <summary>Gesammelt wird nur im Speicher.</summary>
    private sealed class NoSpace : ITempSpace
    {
        public ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct) => throw new InvalidOperationException();
        public void Return(long bytes) { }
        public void Dispose() { }
    }

    /// <summary>Mehrere Inhalte hintereinander.</summary>
    private sealed class ChainContent : FileContent
    {
        private readonly List<FileContent> _parts;
        private readonly long[] _starts;

        public ChainContent(List<FileContent> parts)
        {
            _parts = parts;
            _starts = new long[parts.Count];
            for (var i = 0; i < parts.Count; i++)
            {
                _starts[i] = Length;
                Length += parts[i].Length;
            }
        }

        public override long Length { get; }

        public override int Read(long offset, Span<byte> buffer)
        {
            // Ganz füllen: Ein Kopf hat nur ein paar Byte, und jede Anfrage geht durch eine Leitung
            var filled = 0;
            while (filled < buffer.Length && offset < Length)
            {
                var i = Array.BinarySearch(_starts, offset);
                if (i < 0) i = ~i - 1;
                var read = _parts[i].Read(offset - _starts[i], buffer[filled..]);
                if (read == 0) throw new EndOfStreamException();
                filled += read;
                offset += read;
            }
            return filled;
        }
    }

    /// <summary>Macht einen Inhalt für mehrere Scanner zugleich lesbar.</summary>
    private sealed class ContentSource(FileContent content) : IInspectionSource
    {
        private readonly SemaphoreSlim _turn = new(1);

        public long Length => content.Length;

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            await _turn.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return content.Read(offset, buffer.Span);
            }
            finally
            {
                _turn.Release();
            }
        }
    }
}
