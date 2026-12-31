// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;

namespace Windfang.Tests;

/// <summary>Ziel für Webhooks auf 127.0.0.1.</summary>
internal sealed class FakeTarget : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public FakeTarget()
    {
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/hook/";
        }
        _listener.Prefixes.Add(Address);
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var context = await _listener.GetContextAsync();
                    using var reader = new StreamReader(context.Request.InputStream);
                    Received.Enqueue((context.Request.Headers["X-Windfang-Signature"]!, await reader.ReadToEndAsync()));
                    context.Response.StatusCode = Status;
                    if (Status == 302) context.Response.RedirectLocation = Address;
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException || !_listener.IsListening)
            {
                // beendet
            }
        });
    }

    public string Address { get; }

    public volatile int Status = 200;

    public ConcurrentQueue<(string Signature, string Body)> Received { get; } = new();

    public async ValueTask DisposeAsync()
    {
        _listener.Close();
        await _loop;
    }
}
