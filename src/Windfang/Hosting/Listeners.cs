// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Seite einer Verbindung. Sie hängt an der Verbindung, seit der Anschluss sie angenommen hat, und lässt sich von außen nicht setzen.</summary>
internal sealed class ListenerSide
{
    private static readonly IReadOnlyDictionary<Side, ListenerSide> Marks = Sides.All.ToDictionary(s => s, s => new ListenerSide(s));

    private ListenerSide(Side side) => Side = side;

    /// <summary>Seite.</summary>
    public Side Side { get; }

    /// <summary>Kennzeichen einer Seite.</summary>
    public static ListenerSide Mark(Side side) => Marks[side];

    /// <summary>Seite, über deren Anschluss die Anfrage kam. Ohne Kennzeichen gibt es keine Antwort: Eine zu raten, öffnete im Zweifel die falsche.</summary>
    public static Side Of(HttpContext context) => context.Features.Get<ListenerSide>()?.Side ?? throw new InvalidOperationException("Die Anfrage kam über keinen der drei Anschlüsse.");
}

/// <summary>
/// Bindet Büro, Anlage und Verwaltung an ihre Adressen. Zu welcher Seite eine Anfrage gehört, entscheidet der Anschluss, an dem sie ankam, nie etwas aus der Anfrage selbst.
/// </summary>
internal sealed class Listeners(WindfangOptions options, ServerCertificate certificate, SideTls tls)
{
    private readonly List<(Side Side, string Url, ListenOptions Listen)> _bound = [];

    /// <summary>Meldet alle Adressen an Kestrel an.</summary>
    public void Bind(KestrelServerOptions kestrel)
    {
        foreach (var side in Sides.All)
        {
            foreach (var url in options.UrlsOf(side)) Bind(kestrel, side, url);
        }
    }

    /// <summary>Adressen einer Seite, nach dem Start mit den wirklich vergebenen Ports.</summary>
    public IReadOnlyList<string> Addresses(Side side) => _bound.Count == 0
        ? options.UrlsOf(side)
        : [.. _bound.Where(b => b.Side == side).Select(b => b.Listen.EndPoint is IPEndPoint { Port: > 0 } point && BindingAddress.Parse(b.Url) is { Port: 0 } address ? $"{address.Scheme}://{address.Host}:{point.Port}" : b.Url)];

    /// <summary>Beginnt mit <c>https:</c>.</summary>
    public static bool IsHttps(string url) => url.StartsWith("https:", StringComparison.OrdinalIgnoreCase);

    private void Bind(KestrelServerOptions kestrel, Side side, string url)
    {
        var address = BindingAddress.Parse(url);
        if (address.IsUnixPipe) kestrel.ListenUnixSocket(address.UnixPipePath, Configure);
        else if (address.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) kestrel.ListenLocalhost(address.Port, Configure);
        else if (IPAddress.TryParse(address.Host.Trim('[', ']'), out var ip)) kestrel.Listen(ip, address.Port, Configure);
        else kestrel.ListenAnyIP(address.Port, Configure);

        void Configure(ListenOptions listen)
        {
            listen.Use(next => connection =>
            {
                connection.Features.Set(ListenerSide.Mark(side));
                return next(connection);
            });
            if (IsHttps(url))
            {
                if (side == Side.Management) UseHttps(listen, () => certificate.Holder!.Context);
                else
                {
                    // Der Anschluss ist von Anfang an offen, damit nach dem Ausstellen des Zertifikats kein Neustart nötig ist. Bis dahin legt er gleich wieder auf.
                    listen.Use(next => connection => tls.Context(side) is null ? Task.CompletedTask : next(connection));
                    UseHttps(listen, () => tls.Context(side) ?? throw new InvalidOperationException("Es gibt noch kein Zertifikat."));
                }
            }
            _bound.Add((side, url, listen));
        }
    }

    private static void UseHttps(ListenOptions listen, Func<SslStreamCertificateContext> current) => listen.UseHttps(https =>
    {
        https.ServerCertificateSelector = (_, _) => current().TargetCertificate;
        https.OnAuthenticate = (_, tls) =>
        {
            tls.ServerCertificateSelectionCallback = null;
            tls.ServerCertificateContext = current(); // mit Zwischenzertifikaten, die der Auswahl allein fehlen
        };
    });
}

/// <summary>Zertifikate für Büro und Anlage: je Seite aus einer Datei oder von der eigenen Zertifizierungsstelle, die sie von selbst erneuert.</summary>
internal sealed class SideTls : IDisposable
{
    private readonly ClientAuthority _authority;
    private readonly ILogger<SideTls> _log;
    private readonly Dictionary<Side, CertificateHolder> _files = [];
    private readonly ITimer? _timer;
    private (ClientAuthority.Issued Issued, SslStreamCertificateContext Context)? _own;

    public SideTls(WindfangOptions options, DataFolder folder, ClientAuthority authority, TimeProvider time, ILogger<SideTls> log)
    {
        _authority = authority;
        _log = log;
        foreach (var side in new[] { Side.Office, Side.Plant })
        {
            if (!string.IsNullOrWhiteSpace(options.HttpsOf(side).Certificate) && options.UrlsOf(side).Any(Listeners.IsHttps)) _files[side] = new CertificateHolder(options.HttpsOf(side), folder, time, log);
        }
        if (!options.IssuesCertificate) return;
        authority.Refresh();
        _timer = time.CreateTimer(_ => Refresh(), null, TimeSpan.FromHours(1), TimeSpan.FromHours(1));
    }

    /// <summary>Das Zertifikat dieser Seite stellt der Server selbst aus.</summary>
    public bool IsOwn(Side side) => !_files.ContainsKey(side);

    /// <summary>Zertifikat; <c>null</c>, wenn es noch keins gibt.</summary>
    public X509Certificate2? Certificate(Side side) => _files.TryGetValue(side, out var file) ? file.Context.TargetCertificate : _authority.Current?.Certificate;

    /// <summary>Zertifikat für neue Verbindungen; <c>null</c>, solange keines ausgestellt ist.</summary>
    public SslStreamCertificateContext? Context(Side side)
    {
        if (_files.TryGetValue(side, out var file)) return file.Context;
        if (_authority.Current is not { } issued) return null;
        if (_own is { } own && ReferenceEquals(own.Issued, issued)) return own.Context;
        var context = SslStreamCertificateContext.Create(issued.Certificate, null, offline: true); // die Stelle selbst haben die Rechner schon
        _own = (issued, context);
        return context;
    }

    internal void Refresh()
    {
        try
        {
            _authority.Refresh();
        }
        catch (Exception ex) when (ex is ConfigurationException or IOException or UnauthorizedAccessException)
        {
            _log.LogError("Das Zertifikat für Büro und Anlage ließ sich nicht erneuern, das bisherige gilt weiter: {Message}", ex.Message);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        foreach (var file in _files.Values) file.Dispose();
    }
}
