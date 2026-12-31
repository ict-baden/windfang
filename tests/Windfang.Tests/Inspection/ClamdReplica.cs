// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Windfang.Tests.Inspection;

/// <summary>Wie sich der Nachbau verhält.</summary>
public enum ClamdMood
{
    /// <summary>Prüft gewissenhaft.</summary>
    Careful,

    /// <summary>Nimmt keine Verbindung an.</summary>
    Off,

    /// <summary>Nimmt die Datei an und antwortet nie.</summary>
    Hanging,

    /// <summary>Trennt mitten im Senden.</summary>
    Cut,

    /// <summary>Signaturen von vor zehn Tagen.</summary>
    Stale,

    /// <summary>Antwortet etwas, das es nicht gibt.</summary>
    Nonsense,

    /// <summary>Sagt zu allem „OK“, auch zur Testdatei.</summary>
    Blind,
}

/// <summary>
/// Nachbau von <c>clamd</c> auf 127.0.0.1 für den ganzen Ablauf. Die Feinheiten des Protokolls prüft der strengere in den Tests der Prüf-Engine. Als Fund gelten die EICAR-Testdatei, die erst hier
/// zur Laufzeit entsteht, und <see cref="Marks"/>.
/// </summary>
internal sealed class ClamdReplica : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<DateTimeOffset> _now;
    private readonly int _port;
    private readonly Task _loop;
    private TcpListener? _listener;
    private int _scans;

    public ClamdReplica(Func<DateTimeOffset> now)
    {
        _now = now;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptAsync);
    }

    /// <summary>Adresse für die Einstellungen.</summary>
    public string Address => $"tcp://127.0.0.1:{_port}";

    public volatile ClamdMood Mood = ClamdMood.Careful;

    /// <summary>Nummer der Signaturen; eine höhere steht für neue.</summary>
    public volatile int Signatures = 28_000;

    /// <summary>Texte, die als Fund gelten.</summary>
    public volatile string[] Marks = [];

    /// <summary>Geprüfte Inhalte, auch Proben.</summary>
    public int Scans => Volatile.Read(ref _scans);

    /// <summary>Die EICAR-Testdatei. Sie steht nirgends, auch nicht in Teilen: Jedes Byte ist mit einem laufenden Wert verknüpft.</summary>
    public static byte[] Eicar()
    {
        var bytes = Convert.FromHexString("FFF1AEDF4B1D1533DFF7FDBA537A656F43BCE190C23F6601764BE49296B94E6B1549D2CAFA96B1537D0844C7ED9494AC5E66043DA6FC80B1AB317F1F3FD58CEEAF2F6914");
        for (var i = 0; i < bytes.Length; i++) bytes[i] ^= (byte)(0xA7 + i * 29);
        return bytes;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Stop();
        await _loop;
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (Mood == ClamdMood.Off)
                {
                    _listener?.Stop();
                    _listener = null;
                    await Task.Delay(20, _stop.Token);
                    continue;
                }
                if (_listener is null) (_listener = new TcpListener(IPAddress.Loopback, _port)).Start();
                if (!_listener.Pending())
                {
                    await Task.Delay(10, _stop.Token);
                    continue;
                }
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = ServeAsync(client);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // beendet, oder der Port ist noch einen Augenblick belegt
                await Task.Delay(20).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var command = new StringBuilder();
            var one = new byte[1];
            while (true)
            {
                await stream.ReadExactlyAsync(one, _stop.Token);
                if (one[0] == 0) break;
                command.Append((char)one[0]);
            }
            var date = _now() - (Mood == ClamdMood.Stale ? TimeSpan.FromDays(10) : TimeSpan.FromHours(2));
            if (command.ToString() == "zVERSION")
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"ClamAV 1.4.7/{Signatures}/{date.UtcDateTime.ToString("ddd MMM dd HH:mm:ss yyyy", CultureInfo.InvariantCulture)}\0"), _stop.Token);
                return;
            }
            using var content = new MemoryStream();
            var head = new byte[4];
            while (true)
            {
                await stream.ReadExactlyAsync(head, _stop.Token);
                var length = BinaryPrimitives.ReadInt32BigEndian(head);
                if (length == 0) break;
                var block = new byte[length];
                await stream.ReadExactlyAsync(block, _stop.Token);
                content.Write(block);
                if (Mood != ClamdMood.Cut) continue;
                client.LingerState = new LingerOption(true, 0);
                return;
            }
            Interlocked.Increment(ref _scans);
            if (Mood == ClamdMood.Hanging) await Task.Delay(Timeout.Infinite, _stop.Token);
            var reply = Mood switch { ClamdMood.Nonsense => "stream: vielleicht", ClamdMood.Blind => "stream: OK", _ => Judge(content.ToArray()) };
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\0"), _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Der Server hat aufgelegt
        }
    }

    private string Judge(byte[] content)
    {
        if (Contains(content, Eicar())) return "stream: Eicar-Test-Signature FOUND";
        if (Marks.FirstOrDefault(m => Contains(content, Encoding.UTF8.GetBytes(m))) is not null) return "stream: Test.Late.Signature FOUND";
        // Wer tiefer verpackt ist, als er sieht, bekommt „Grenze erreicht“ statt „OK“
        for (var depth = 0; content.AsSpan().StartsWith("PK\x03\x04"u8); depth++)
        {
            if (depth == 17) return "stream: Heuristics.Limits.Exceeded.MaxRecursion FOUND";
            using var zip = new ZipArchive(new MemoryStream(content));
            using var unpacked = new MemoryStream();
            using (var entry = zip.Entries[^1].Open()) entry.CopyTo(unpacked);
            content = unpacked.ToArray();
            if (Contains(content, Eicar())) return "stream: Eicar-Test-Signature FOUND";
        }
        return "stream: OK";
    }

    private static bool Contains(byte[] content, byte[] mark) => content.AsSpan().IndexOf(mark) >= 0;
}
