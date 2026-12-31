// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text.Json;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Worker;

/// <summary>
/// Gespräch des Servers mit einem Hilfsprozess: beantwortet Leseanfragen und Bitten um Platz und gibt Ausgepacktes an die Virenscanner, bis das Ergebnis kommt. Alles, was der Hilfsprozess schickt, gilt als feindlich.
/// </summary>
internal sealed class Conversation(Stream input, Stream output, StartMessage start, IInspectionSource content, ITempSpace space, IUnpackedReceiver? unpacked, Allowance allowance, CancellationToken ct) : IDisposable
{
    // Nicht aus dem gemeinsamen Vorrat: Nach einem Abbruch kann eine Anfrage noch hineinschreiben
    private readonly byte[] _buffer = new byte[Frames.LargestRead];
    private readonly SemaphoreSlim _turn = new(1);
    private bool _readFailed;
    private long _taken;
    private long _handed;
    private Exception? _failure;

    /// <summary>Führt es bis zum Ergebnis; <c>null</c>, wenn der Prozess vorher endet.</summary>
    public async Task<InspectionReport?> RunAsync()
    {
        await Frames.WriteAsync(input, FrameKind.Start, JsonSerializer.SerializeToUtf8Bytes(start, FrameJson.Default.StartMessage), ct).ConfigureAwait(false);
        while (true)
        {
            if (await Frames.ReadHeadAsync(output, ct).ConfigureAwait(false) is not var (kind, length)) return null;
            switch (kind)
            {
                case FrameKind.Unpacked when length == 8 && unpacked is not null:
                    await HandOverAsync(unpacked).ConfigureAwait(false);
                    break;
                case FrameKind.Report:
                    var message = new byte[length];
                    await output.ReadExactlyAsync(message, ct).ConfigureAwait(false);
                    var report = JsonSerializer.Deserialize(message, FrameJson.Default.InspectionReport);
                    if (report is null || !IsPlausible(report)) throw new InvalidDataException("Unzulässiges Ergebnis.");
                    return _readFailed && report.Complete ? IsolatedInspector.Failed(FindingIds.InspectionReadFailed) : report;
                default:
                    await AnswerAsync(kind, length).ConfigureAwait(false);
                    break;
            }
        }
    }

    /// <summary>Der Puffer hatte Klartext.</summary>
    public void Dispose() => Array.Clear(_buffer);

    /// <summary>Beantwortet eine Frage nach der Datei oder nach Platz. Beides kommt auch, während der Server etwas Ausgepacktes liest.</summary>
    private async Task AnswerAsync(FrameKind kind, int length)
    {
        switch (kind)
        {
            case FrameKind.Read when length == 12:
                await output.ReadExactlyAsync(_buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
                var offset = BinaryPrimitives.ReadInt64LittleEndian(_buffer);
                var count = BinaryPrimitives.ReadInt32LittleEndian(_buffer.AsSpan(8));
                if (offset < 0 || offset > start.Length || count is <= 0 or > Frames.LargestRead) throw new InvalidDataException("Unzulässige Leseanfrage.");
                var read = -1;
                try
                {
                    read = await content.ReadAsync(offset, _buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    _readFailed = true;
                }
                await (read < 0 ? Frames.WriteAsync(input, FrameKind.Failed, default, ct) : Frames.WriteAsync(input, FrameKind.Data, _buffer.AsMemory(0, read), ct)).ConfigureAwait(false);
                break;
            case FrameKind.Space when length == 8:
                await output.ReadExactlyAsync(_buffer.AsMemory(0, 8), ct).ConfigureAwait(false);
                var bytes = BinaryPrimitives.ReadInt64LittleEndian(_buffer);
                // Mehr als das Doppelte des Erlaubten braucht keine Prüfung, und zurückgeben lässt sich nur, was genehmigt war
                if (bytes is 0 or > HeldMemory.Step || bytes < -_taken || _taken > 2 * Math.Max(start.Policy.MaxExpandedBytes, HeldMemory.Step)) throw new InvalidDataException("Unzulässige Bitte um Platz.");
                if (bytes < 0) space.Return(-bytes);
                else
                {
                    var answer = await space.TakeAsync(bytes, ct).ConfigureAwait(false);
                    await Frames.WriteAsync(input, answer switch { SpaceAnswer.Granted => FrameKind.Data, SpaceAnswer.TooLarge => FrameKind.Never, _ => FrameKind.Failed }, default, ct).ConfigureAwait(false);
                    if (answer != SpaceAnswer.Granted) break;
                }
                _taken += bytes;
                break;
            default:
                throw new InvalidDataException("Unerwartete Nachricht.");
        }
    }

    private async Task HandOverAsync(IUnpackedReceiver receiver)
    {
        await output.ReadExactlyAsync(_buffer.AsMemory(0, 8), ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt64LittleEndian(_buffer);
        // Mehrere Lesarten desselben Inhalts zählen mit, deshalb reichlich; ohne Grenze hielte ein übernommener Hilfsprozess die Scanner für immer beschäftigt
        var most = 4 * Math.Min(long.MaxValue / 8, Math.Max(start.Policy.MaxExpandedBytes, start.Length) + UnpackedBundle.Most);
        if (length <= 0 || length > most - _handed) throw new InvalidDataException("Unzulässige Länge.");
        _handed += length;
        allowance.Pause();
        try
        {
            await receiver.ReceiveAsync(new RemoteContent(this, length), ct).ConfigureAwait(false);
        }
        finally
        {
            allowance.Resume();
        }
        // Eine abgebrochene Leseanfrage läuft vielleicht noch
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        _turn.Release();
        if (_failure is { } failure) throw new IOException("Der Hilfsprozess antwortet nicht.", failure);
        await Frames.WriteAsync(input, FrameKind.Release, default, ct).ConfigureAwait(false);
    }

    /// <summary>Etwas Ausgepacktes, das beim Hilfsprozess liegt. Mehrere Scanner dürfen zugleich lesen, gefragt wird nacheinander.</summary>
    private sealed class RemoteContent(Conversation talk, long length) : IInspectionSource
    {
        public long Length => length;

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            if (offset >= length || buffer.Length == 0) return 0;
            await talk._turn.WaitAsync(ct).ConfigureAwait(false);
            // Bricht der Scanner ab, läuft die Anfrage trotzdem zu Ende. Sonst bliebe die Antwort in der Leitung, und die nächste Frage bekäme sie
            var bytes = await talk.FetchAsync(offset, (int)Math.Min(Math.Min(buffer.Length, Frames.LargestRead), length - offset)).WaitAsync(ct).ConfigureAwait(false);
            bytes.CopyTo(buffer);
            return bytes.Length;
        }
    }

    /// <summary>Liest ein Stück beim Hilfsprozess und gibt danach die Leitung frei; sie gehört dem Aufrufer schon.</summary>
    private async Task<byte[]> FetchAsync(long offset, int count)
    {
        try
        {
            if (_failure is not null) throw new IOException("Der Hilfsprozess antwortet nicht.");
            var ask = new byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(ask, offset);
            BinaryPrimitives.WriteInt32LittleEndian(ask.AsSpan(8), count);
            await Frames.WriteAsync(input, FrameKind.ReadUnpacked, ask, ct).ConfigureAwait(false);
            while (true)
            {
                if (await Frames.ReadHeadAsync(output, ct).ConfigureAwait(false) is not var (kind, size)) throw new EndOfStreamException();
                if (kind == FrameKind.Failed)
                {
                    _readFailed = true;
                    return [];
                }
                if (kind != FrameKind.UnpackedData)
                {
                    await AnswerAsync(kind, size).ConfigureAwait(false);
                    continue;
                }
                if (size == 0 || size > count) throw new InvalidDataException("Unzulässige Antwort.");
                var bytes = new byte[size];
                await output.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
                return bytes;
            }
        }
        catch (Exception ex)
        {
            _failure ??= ex;
            throw;
        }
        finally
        {
            _turn.Release();
        }
    }

    private static bool IsPlausible(InspectionReport report) =>
        Enum.IsDefined(report.Verdict) && report.Findings is not null && report.Findings.Count <= 5000 && report.TypeId is null or { Length: <= 200 }
        && report.Findings.All(f => f is { Id: not null, Path: not null, Values: not null } && Enum.IsDefined(f.Verdict) && FindingIds.All.ContainsKey(f.Id));
}
