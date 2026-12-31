// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace IctBaden.Inspection.Scanners;

/// <summary>Verbindung zu einem Scanner.</summary>
internal static class ScannerLink
{
    public static async Task<Stream> ConnectAsync(EndPoint target, string? tlsHost, TimeSpan timeout, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var socket = target is UnixDomainSocketEndPoint
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (target is not UnixDomainSocketEndPoint)
            {
                // Merkt beim langen Warten auf die Antwort, wenn der Rechner des Scanners verschwunden ist
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 30);
                socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 10);
            }
            await socket.ConnectAsync(target, limit.Token);
            var stream = new NetworkStream(socket, ownsSocket: true);
            if (tlsHost is null) return stream;
            var tls = new SslStream(stream);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = tlsHost }, limit.Token);
            return tls;
        }
        catch (Exception e)
        {
            socket.Dispose();
            ct.ThrowIfCancellationRequested();
            throw new ScannerException(ScannerReasons.Unreachable, e);
        }
    }
}

/// <summary>Merkt sich, ob der letzte Schreibvorgang begonnen hat: Eine Antwort davor kann sich nicht auf die ganze Datei beziehen.</summary>
internal sealed class SendProgress
{
    private volatile bool _lastWriteStarted;

    public bool LastWriteStarted => _lastWriteStarted;

    public void StartLastWrite() => _lastWriteStarted = true;
}

/// <summary>Ergebnis von <see cref="Exchange.RunAsync"/>.</summary>
/// <param name="Reply">Antwort, wenn eine vollständige kam.</param>
/// <param name="Sent">Alles war gesendet, bevor die Antwort kam.</param>
/// <param name="Error">Erster Fehler.</param>
internal readonly record struct ExchangeResult<T>(T? Reply, bool Sent, Exception? Error) where T : class;

/// <summary>Sendet und liest zugleich: Scanner antworten auch mitten im Senden (Größe überschritten, Fund) und trennen dann.</summary>
internal static class Exchange
{
    private static readonly TimeSpan Drain = TimeSpan.FromSeconds(5);

    public static async Task<ExchangeResult<T>> RunAsync<T>(
        Func<SendProgress, CancellationToken, Task> send, Func<CancellationToken, Task<T>> receive, CancellationToken ct) where T : class
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = new SendProgress();
        var sending = Task.Run(() => send(progress, stop.Token), CancellationToken.None);
        var receiving = Task.Run(() => receive(stop.Token), CancellationToken.None);

        await Task.WhenAny(sending, receiving);
        var early = receiving.IsCompleted && !progress.LastWriteStarted;
        if (early) await stop.CancelAsync();


        var sendError = await ErrorAsync(sending);
        // Hat die Gegenseite getrennt, kann ihre Antwort trotzdem schon unterwegs sein. Liegt der Fehler am eigenen Inhalt, kommt keine Antwort mehr
        if (sendError is ScannerException) await stop.CancelAsync();
        else if (sendError is not null && !receiving.IsCompleted) stop.CancelAfter(Drain);
        var receiveError = await ErrorAsync(receiving);

        var reply = receiveError is null ? await receiving : null;
        // Der Fehler beim Senden sagt mehr; das selbst ausgelöste Ende nach einer frühen Antwort ist keiner
        var error = early ? receiveError : sendError ?? receiveError;
        return new(reply, !early && sendError is null, error);
    }

    /// <summary>Schreibt mit Grenze für den Stillstand.</summary>
    public static async Task WriteAsync(Stream stream, ReadOnlyMemory<byte> data, TimeSpan stall, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(stall);
        try
        {
            await stream.WriteAsync(data, limit.Token);
            await stream.FlushAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private static async Task<Exception?> ErrorAsync(Task task)
    {
        try
        {
            await task;
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }
}
