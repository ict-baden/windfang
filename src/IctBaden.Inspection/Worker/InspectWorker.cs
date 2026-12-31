// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text.Json;

namespace IctBaden.Inspection.Worker;

/// <summary>
/// Der Hilfsprozess: bekommt einen Auftrag über <c>input</c>, liest die Datei über Rückfragen und antwortet mit genau einem Ergebnis über <c>output</c>. Das Programm darf
/// sonst nichts auf seine Standardausgabe schreiben.
/// </summary>
public static class InspectWorker
{
    /// <summary>Bearbeitet einen Auftrag. Rückgabewert für den Prozess: 0 mit Ergebnis, 1 ohne.</summary>
    /// <param name="input">Standardeingabe.</param>
    /// <param name="output">Standardausgabe.</param>
    /// <param name="ct">Abbruch.</param>
    public static async Task<int> RunAsync(Stream input, Stream output, CancellationToken ct)
    {
        try
        {
            if (await Frames.ReadHeadAsync(input, ct).ConfigureAwait(false) is not (FrameKind.Start, var length)) return 1;
            var message = new byte[length];
            await input.ReadExactlyAsync(message, ct).ConfigureAwait(false);
            if (JsonSerializer.Deserialize(message, FrameJson.Default.StartMessage) is not { } start) return 1;

            // Der Ordner, den der Server angelegt hat und wieder löscht. Path.GetTempPath übergeht ihn, wenn der Dienst unter Windows als SYSTEM läuft
            var folder = Environment.GetEnvironmentVariable("TMPDIR") is { Length: > 0 } given ? given : null;
            var source = new RemoteSource(input, output, start.Length);
            var report = await Task.Factory.StartNew(() => new FileInspector(folder).InspectContent(start.FileName, source, start.Policy, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            await Frames.WriteAsync(output, FrameKind.Report, JsonSerializer.SerializeToUtf8Bytes(report, FrameJson.Default.InspectionReport), ct).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            // Der Server ist weg oder redet Unsinn; er wertet ein fehlendes Ergebnis als „nicht prüfbar“
            return 1;
        }
    }

    /// <summary>Die Datei auf der anderen Seite der Leitung. Nur eine Anfrage zugleich.</summary>
    private sealed class RemoteSource(Stream input, Stream output, long length) : IInspectionSource
    {
        public long Length => length;

        public async ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            var ask = new byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(ask, offset);
            BinaryPrimitives.WriteInt32LittleEndian(ask.AsSpan(8), Math.Min(buffer.Length, Frames.LargestRead));
            await Frames.WriteAsync(output, FrameKind.Read, ask, ct).ConfigureAwait(false);
            if (await Frames.ReadHeadAsync(input, ct).ConfigureAwait(false) is not (FrameKind.Data, var read) || read > buffer.Length) throw new IOException("Die Quelle ließ sich nicht lesen.");
            await input.ReadExactlyAsync(buffer[..read], ct).ConfigureAwait(false);
            return read;
        }
    }
}
