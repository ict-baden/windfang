// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MimeKit;

namespace Windfang.Tests;

/// <summary>Kleiner Mailserver auf 127.0.0.1; nimmt an, lehnt ab oder verlangt eine Anmeldung.</summary>
internal sealed class FakeSmtp : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeSmtp()
    {
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public ConcurrentQueue<(string To, MimeMessage Message)> Received { get; } = new();

    /// <summary>Erwartetes Kennwort; <c>null</c> = ohne Anmeldung.</summary>
    public string? Password { get; set; }

    /// <summary>Antwort auf einen Empfänger, z. B. <c>550 unknown</c>; <c>null</c> = angenommen.</summary>
    public Func<string, string?> Recipient { get; set; } = _ => null;

    /// <summary>Antwort auf den Absender; <c>null</c> = angenommen.</summary>
    public string? Sender { get; set; }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await _loop;
        _stop.Dispose();
    }

    private async Task LoopAsync()
    {
        try
        {
            while (true) _ = TalkAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException) // auch „Not listening“, wenn das Ende zwischen zwei Verbindungen fällt
        {
            // beendet
        }
    }

    private async Task TalkAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.Latin1);
                await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
                await writer.WriteLineAsync("220 test");
                var to = "";
                while (await reader.ReadLineAsync(_stop.Token) is { } line)
                {
                    var command = line.Split(' ')[0].ToUpperInvariant();
                    if (command is "EHLO") await writer.WriteAsync($"250-test\r\n{(Password is null ? "" : "250-AUTH PLAIN\r\n")}250 8BITMIME\r\n");
                    else if (command is "AUTH")
                    {
                        var text = Encoding.UTF8.GetString(Convert.FromBase64String(line.Split(' ') is [_, _, var token] ? token : ""));
                        await writer.WriteLineAsync(text.Split('\0')[^1] == Password ? "235 ok" : "535 5.7.8 wrong password");
                    }
                    else if (command is "MAIL") await writer.WriteLineAsync(Sender ?? "250 ok");
                    else if (command is "RCPT")
                    {
                        to = line.Split('<', '>')[1];
                        await writer.WriteLineAsync(Recipient(to) ?? "250 ok");
                    }
                    else if (command is "DATA")
                    {
                        await writer.WriteLineAsync("354 go");
                        var data = new StringBuilder();
                        while (await reader.ReadLineAsync(_stop.Token) is { } row && row != ".") data.Append(row.StartsWith('.') ? row[1..] : row).Append("\r\n");
                        using var bytes = new MemoryStream(Encoding.Latin1.GetBytes(data.ToString()));
                        Received.Enqueue((to, await MimeMessage.LoadAsync(bytes)));
                        await writer.WriteLineAsync("250 queued");
                    }
                    else if (command is "QUIT")
                    {
                        await writer.WriteLineAsync("221 bye");
                        return;
                    }
                    else await writer.WriteLineAsync("250 ok");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            // Gegenstelle weg oder beendet
        }
    }
}
