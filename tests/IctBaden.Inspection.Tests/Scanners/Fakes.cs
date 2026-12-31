// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Uhr zum Stellen.</summary>
internal sealed class ManualTime : TimeProvider
{
    public static readonly DateTimeOffset Start = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private DateTimeOffset _now = Start;

    public void Advance(TimeSpan by) => _now += by;

    public override DateTimeOffset GetUtcNow() => _now;

    public override long GetTimestamp() => _now.UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
}

/// <summary>Inhalt, der sich in kleinen Stücken liest, auf Wunsch mittendrin versagt.</summary>
internal sealed class TestSource(byte[] content, int piece = int.MaxValue, long announced = -1, Exception? failure = null) : IInspectionSource
{
    public long Length => announced < 0 ? content.Length : announced;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        if (failure is not null) throw failure;
        var count = (int)Math.Max(0, Math.Min(Math.Min(buffer.Length, piece), content.Length - offset));
        content.AsSpan((int)Math.Min(offset, content.Length), count).CopyTo(buffer.Span);
        return new(count);
    }
}

/// <summary>Seekbarer Strom über einem Inhalt, damit fremde Leser ihn prüfen können.</summary>
internal sealed class SourceStream(IInspectionSource source) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => source.Length;

    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = source.ReadAsync(Position, buffer.AsMemory(offset, count), default).AsTask().GetAwaiter().GetResult();
        Position += read;
        return read;
    }

    public override long Seek(long offset, SeekOrigin origin) =>
        Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };

    public override void Flush() => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Was ein gewissenhafter Scanner zu den Proben sagt: findet die Testdatei auch in ZIP-Dateien und meldet zu tiefe Verschachtelung.</summary>
internal static class Detection
{
    /// <summary>Harmlose Marke, die im Nachbau als Fund gilt.</summary>
    public const string Marker = "HARMLOSE-MARKE-GILT-ALS-FUND";

    private const int MaxDepth = 17;

    public static bool Found(byte[] content) => content.AsSpan().IndexOf(ProbeFiles.Eicar()) >= 0 || content.AsSpan().IndexOf(Encoding.ASCII.GetBytes(Marker)) >= 0;

    public static bool TooDeep(byte[] content)
    {
        for (var depth = 0; content.AsSpan().StartsWith("PK\x03\x04"u8); depth++)
        {
            if (depth == MaxDepth) return true;
            using var zip = new ZipArchive(new MemoryStream(content));
            using var unpacked = new MemoryStream();
            using var entry = zip.Entries[^1].Open();
            entry.CopyTo(unpacked);
            content = unpacked.ToArray();
        }
        return false;
    }
}

/// <summary>Dienst auf 127.0.0.1 oder einem Unix-Socket; je Verbindung ein Aufruf.</summary>
internal abstract class FakeService : IAsyncDisposable
{
    private readonly Socket _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _running;

    protected FakeService(string? unixPath = null)
    {
        _listener = unixPath is null ? new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) : new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        _listener.Bind(unixPath is null ? new IPEndPoint(IPAddress.Loopback, 0) : new UnixDomainSocketEndPoint(unixPath));
        _listener.Listen();
        Port = (_listener.LocalEndPoint as IPEndPoint)?.Port ?? 0;
        _running = Task.Run(AcceptAsync);
    }

    public int Port { get; }

    /// <summary>Verstöße des Clients gegen das Protokoll. Muss leer bleiben.</summary>
    public List<string> Violations { get; } = [];

    /// <summary>Anzahl der Verbindungen.</summary>
    public int Connections;

    protected CancellationToken Stopping => _stop.Token;

    protected abstract Task ServeAsync(Socket socket, NetworkStream stream);

    /// <summary>Trennt hart, der Client sieht einen Abbruch.</summary>
    protected static void Reset(Socket socket)
    {
        socket.LingerState = new LingerOption(true, 0);
        socket.Close();
    }

    protected Task HangAsync() => Task.Delay(Timeout.Infinite, Stopping);

    private async Task AcceptAsync()
    {
        var open = new List<Task>();
        try
        {
            while (true)
            {
                var socket = await _listener.AcceptAsync(Stopping);
                Interlocked.Increment(ref Connections);
                open.Add(Task.Run(async () =>
                {
                    using (socket)
                    {
                        try
                        {
                            await using var stream = new NetworkStream(socket);
                            await ServeAsync(socket, stream);
                        }
                        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
                        {
                            // Der Client hat getrennt oder der Test ist zu Ende
                        }
                        catch (InvalidDataException e)
                        {
                            lock (Violations) Violations.Add(e.Message);
                        }
                    }
                }));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            await Task.WhenAll(open);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Dispose();
        await _running;
        _stop.Dispose();
        GC.SuppressFinalize(this);
    }

    protected static async Task<byte[]> LineAsync(Stream stream, byte end, CancellationToken ct)
    {
        var line = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            await stream.ReadExactlyAsync(one, ct);
            if (one[0] == end) return [.. line];
            line.Add(one[0]);
            if (line.Count > 8192) throw new InvalidDataException("Zeile zu lang");
        }
    }
}

/// <summary>Nachbau von <c>clamd</c>, der die Rahmung streng prüft.</summary>
internal sealed class FakeClamd(string? unixPath = null) : FakeService(unixPath)
{
    public string Version = "ClamAV 1.4.7/28210/Mon Jun 15 06:26:32 2026\0";

    /// <summary>Antwort auf den vollständigen Inhalt, samt Endezeichen.</summary>
    public Func<byte[], string> Reply = Careful;

    /// <summary>Antwort, sobald so viele Bytes da sind; danach trennt der Dienst.</summary>
    public (int After, string? Reply)? Early;

    /// <summary>Wie <c>StreamMaxLength</c>.</summary>
    public int StreamMaxLength = int.MaxValue;

    public bool HangOnScan, HangOnConnect, OneByteAtATime;

    public List<string> Received { get; } = [];

    /// <summary>Verhalten mit <c>AlertExceedsMax yes</c>.</summary>
    public static string Careful(byte[] content) =>
        Detection.Found(content) ? "stream: Eicar-Test-Signature FOUND\0" : Detection.TooDeep(content) ? "stream: Heuristics.Limits.Exceeded.MaxRecursion FOUND\0" : "stream: OK\0";

    /// <summary>Verhalten in der Grundeinstellung.</summary>
    public static string Silent(byte[] content) => Detection.Found(content) ? "stream: Eicar-Test-Signature FOUND\0" : "stream: OK\0";

    protected override async Task ServeAsync(Socket socket, NetworkStream stream)
    {
        if (HangOnConnect) await HangAsync();
        var command = Encoding.ASCII.GetString(await LineAsync(stream, 0, Stopping));
        if (command == "zVERSION")
        {
            await AnswerAsync(stream, Version);
            return;
        }
        if (command != "zINSTREAM") throw new InvalidDataException("unbekannter Befehl " + command);

        using var content = new MemoryStream();
        var prefix = new byte[4];
        while (true)
        {
            await stream.ReadExactlyAsync(prefix, Stopping);
            var length = BinaryPrimitives.ReadUInt32BigEndian(prefix);
            if (length == 0) break;
            if (length > 1 << 20) throw new InvalidDataException("Block zu lang: " + length);
            if (content.Length + length > StreamMaxLength)
            {
                await AnswerAsync(stream, "INSTREAM size limit exceeded. ERROR\0");
                // Den Rest noch annehmen: Trennen mit ungelesenen Daten verwirft unter Umständen die Antwort, und der Test hinge vom Zufall ab
                socket.Shutdown(SocketShutdown.Send);
                while (await stream.ReadAsync(new byte[65536], Stopping) > 0) { }
                return;
            }
            var block = new byte[length];
            await stream.ReadExactlyAsync(block, Stopping);
            content.Write(block);
            if (Early is not { } early || content.Length < early.After) continue;
            if (early.Reply is null) Reset(socket);
            else await AnswerAsync(stream, early.Reply);
            return;
        }
        lock (Received) Received.Add(Convert.ToHexStringLower(SHA256.HashData(content.ToArray())));
        if (HangOnScan) await HangAsync();
        await AnswerAsync(stream, Reply(content.ToArray()));
    }

    private async Task AnswerAsync(NetworkStream stream, string text)
    {
        var bytes = Encoding.Latin1.GetBytes(text);
        for (var i = 0; OneByteAtATime && i < bytes.Length; i++) await stream.WriteAsync(bytes.AsMemory(i, 1), Stopping);
        if (!OneByteAtATime) await stream.WriteAsync(bytes, Stopping);
    }
}

/// <summary>Nachbau eines ICAP-Servers, der Abstände und Blöcke streng prüft.</summary>
internal sealed class FakeIcap : FakeService
{
    public string Options = "ICAP/1.0 200 OK\r\nMethods: RESPMOD\r\nService: Nachbau 1.0\r\nISTag: \"stand-1\"\r\nEncapsulated: null-body=0\r\n\r\n";

    /// <summary>Antwort auf den Inhalt; <c>null</c> trennt.</summary>
    public Func<byte[], byte[]?> Reply = c => Careful(c);

    /// <summary>Antwort unmittelbar nach den Köpfen.</summary>
    public string? Early;

    public bool HangOnScan;

    public List<string> Received { get; } = [];

    public const string Clean = "ICAP/1.0 204 No Content\r\nISTag: \"stand-1\"\r\n\r\n";

    public static byte[] Careful(byte[] content) => Encoding.ASCII.GetBytes(
        Detection.Found(content) ? "ICAP/1.0 200 OK\r\nISTag: \"stand-1\"\r\nX-Infection-Found: Type=0; Resolution=2; Threat=Test.Fund;\r\nEncapsulated: res-hdr=0, null-body=26\r\n\r\nHTTP/1.1 403 Forbidden\r\n\r\n"
        : Detection.TooDeep(content) ? "ICAP/1.0 500 Limit\r\nISTag: \"stand-1\"\r\nX-Virus-ID: Heuristics.Limits.Exceeded.MaxRecursion\r\n\r\n" : Clean);

    /// <summary>200 mit Rumpf; <paramref name="offset"/> verfälscht den Abstand.</summary>
    public static byte[] Ok(byte[] body, string http = "HTTP/1.1 200 OK", string extra = "", int offset = 0, string? size = null, string end = "0\r\n\r\n")
    {
        var head = http + "\r\nContent-Type: application/octet-stream\r\n\r\n";
        var icap = $"ICAP/1.0 200 OK\r\nISTag: \"stand-1\"\r\n{extra}Encapsulated: res-hdr=0, res-body={head.Length + offset}\r\n\r\n";
        // In zwei Blöcken, mit Blockerweiterung
        var half = body.Length / 2;
        return
        [
            .. Encoding.ASCII.GetBytes(icap + head), .. half == 0 ? [] : Encoding.ASCII.GetBytes($"{half:X};x=y\r\n"), .. body[..half], .. half == 0 ? [] : "\r\n"u8.ToArray(),
            .. Encoding.ASCII.GetBytes($"{size ?? (body.Length - half).ToString("x")}\r\n"), .. body[half..], .. "\r\n"u8, .. Encoding.ASCII.GetBytes(end),
        ];
    }

    protected override async Task ServeAsync(Socket socket, NetworkStream stream)
    {
        var (request, headers) = await HeadAsync(stream);
        if (request[0] == "OPTIONS")
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Options), Stopping);
            return;
        }
        if (request[0] != "RESPMOD" || request[2] != "ICAP/1.0") throw new InvalidDataException("Anfrage: " + string.Join(' ', request));
        if (headers.ContainsKey("Preview")) throw new InvalidDataException("Preview ist nicht erlaubt");
        if (headers.GetValueOrDefault("Allow") != "204" || !headers.ContainsKey("Host")) throw new InvalidDataException("Allow oder Host fehlt");
        var offsets = headers["Encapsulated"].Split(", ").Select(p => p.Split('=')).ToDictionary(p => p[0], p => int.Parse(p[1]));

        var first = await HeadAsync(stream);
        if (first.Bytes != offsets["res-hdr"]) throw new InvalidDataException("res-hdr stimmt nicht");
        var second = await HeadAsync(stream);
        if (first.Bytes + second.Bytes != offsets["res-body"]) throw new InvalidDataException("res-body stimmt nicht");
        if (Early is not null)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(Early), Stopping);
            return;
        }

        using var content = new MemoryStream();
        while (true)
        {
            var size = Convert.ToInt32(Encoding.ASCII.GetString(await LineAsync(stream, (byte)'\n', Stopping)).TrimEnd('\r'), 16);
            var block = new byte[size + 2];
            await stream.ReadExactlyAsync(block, Stopping);
            if (block[size] != '\r' || block[size + 1] != '\n') throw new InvalidDataException("Blockende fehlt");
            if (size == 0) break;
            content.Write(block, 0, size);
        }
        if (long.Parse(second.Headers["Content-Length"]) != content.Length) throw new InvalidDataException("Content-Length stimmt nicht");
        lock (Received) Received.Add(Convert.ToHexStringLower(SHA256.HashData(content.ToArray())));
        if (HangOnScan) await HangAsync();
        if (Reply(content.ToArray()) is { } reply) await stream.WriteAsync(reply, Stopping);
        else Reset(socket);
    }

    private async Task<Head> HeadAsync(NetworkStream stream)
    {
        var bytes = 0;
        string[]? first = null;
        var headers = new Dictionary<string, string>();
        while (true)
        {
            var raw = await LineAsync(stream, (byte)'\n', Stopping);
            bytes += raw.Length + 1;
            if (raw.Length == 0 || raw[^1] != '\r') throw new InvalidDataException("Zeilenende ohne CR");
            var line = Encoding.ASCII.GetString(raw, 0, raw.Length - 1);
            if (line.Length == 0) return new(first ?? throw new InvalidDataException("leerer Kopf"), headers) { Bytes = bytes };
            if (first is null) first = line.Split(' ');
            else headers.Add(line[..line.IndexOf(':')], line[(line.IndexOf(':') + 2)..]);
        }
    }

    private sealed record Head(string[] First, Dictionary<string, string> Headers)
    {
        public int Bytes { get; init; }
    }
}

/// <summary>Nachgestellte Programme.</summary>
internal sealed class FakePrograms(Func<string, IReadOnlyList<string>, ProgramResult> run) : IProgramRunner
{
    public List<string[]> Calls { get; } = [];

    public Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, string workFolder, CancellationToken ct)
    {
        lock (Calls) Calls.Add([program, .. arguments]);
        return Task.FromResult(run(program, arguments));
    }
}

/// <summary>Eigener Ordner je Test.</summary>
internal sealed class TestFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("wf-scan-").FullName;

    public string File(string name, string content = "")
    {
        var path = System.IO.Path.Combine(Path, name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public void Dispose() => Directory.Delete(Path, recursive: true);
}

/// <summary>Nur unter Linux und macOS.</summary>
internal sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "braucht /bin/sh";
    }
}
