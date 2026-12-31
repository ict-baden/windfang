// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text.Json;
using IctBaden.Inspection.Content;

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
            var report = await Task.Factory.StartNew(() => new FileInspector(folder, () => new RemoteSpace(input, output)).InspectContent(start.FileName, source, start.Policy, start.Unpacked ? new RemoteReceiver(input, output, start.Together) : null, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
            await Frames.WriteAsync(output, FrameKind.Report, JsonSerializer.SerializeToUtf8Bytes(report, FrameJson.Default.InspectionReport), ct).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            // Der Server ist weg oder redet Unsinn; er wertet ein fehlendes Ergebnis als „nicht prüfbar“
            return 1;
        }
    }

    /// <summary>Den Datenträger kennt nur der Server: Er weiß, was andere Prüfungen und Uploads noch brauchen.</summary>
    private sealed class RemoteSpace(Stream input, Stream output) : ITempSpace
    {
        public async ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct)
        {
            await SendAsync(bytes, ct).ConfigureAwait(false);
            return await Frames.ReadHeadAsync(input, ct).ConfigureAwait(false) switch
            {
                (FrameKind.Data, 0) => SpaceAnswer.Granted, (FrameKind.Failed, _) => SpaceAnswer.Busy, (FrameKind.Never, _) => SpaceAnswer.TooLarge, _ => throw new IOException("Der Server antwortet nicht."),
            };
        }

        // Aufgerufen auch beim Aufräumen nach einem Abbruch; dann ist die Leitung vielleicht schon zu, und der Server gibt ohnehin alles frei
        public void Return(long bytes)
        {
            try
            {
                SendAsync(-bytes, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (IOException) { }
        }

        public void Dispose() { }

        private Task SendAsync(long bytes, CancellationToken ct)
        {
            var message = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(message, bytes);
            return Frames.WriteAsync(output, FrameKind.Space, message, ct);
        }
    }

    /// <summary>
    /// Die Virenscanner kennt nur der Server. Er liest das Ausgepackte über die Leitung, und solange er liest, ist hier er der Fragende. Muss dafür die Datei selbst gelesen werden, steckt diese Rückfrage
    /// ganz in seiner Anfrage.
    /// </summary>
    private sealed class RemoteReceiver(Stream input, Stream output, bool together) : IUnpackedReceiver
    {
        public bool Together => together;

        public async Task ReceiveAsync(IInspectionSource content, CancellationToken ct)
        {
            var message = new byte[12];
            BinaryPrimitives.WriteInt64LittleEndian(message, content.Length);
            await Frames.WriteAsync(output, FrameKind.Unpacked, message.AsMemory(0, 8), ct).ConfigureAwait(false);
            var buffer = new byte[64 * 1024];
            while (true)
            {
                switch (await Frames.ReadHeadAsync(input, ct).ConfigureAwait(false))
                {
                    case (FrameKind.Release, _): return;
                    case (FrameKind.ReadUnpacked, 12):
                        await input.ReadExactlyAsync(message, ct).ConfigureAwait(false);
                        var offset = BinaryPrimitives.ReadInt64LittleEndian(message);
                        var count = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(message.AsSpan(8)), buffer.Length);
                        int read;
                        try
                        {
                            read = await content.ReadAsync(offset, buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                        }
                        catch (SourceFailedException)
                        {
                            await Frames.WriteAsync(output, FrameKind.Failed, default, ct).ConfigureAwait(false);
                            break;
                        }
                        await Frames.WriteAsync(output, FrameKind.UnpackedData, buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        break;
                    default: throw new IOException("Der Server antwortet nicht.");
                }
            }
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
