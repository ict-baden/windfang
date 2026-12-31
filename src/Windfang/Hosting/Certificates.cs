// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>
/// Zertifikat für HTTPS aus PFX oder PEM. Wird die Datei erneuert, gilt sie ohne Neustart für neue Verbindungen; ist die neue unbrauchbar,
/// bleibt das bisherige Zertifikat.
/// </summary>
internal sealed class CertificateHolder : IDisposable
{
    /// <summary>Datei von <c>windfang certificate create</c>; gilt, wenn nichts anderes eingetragen ist.</summary>
    public const string DefaultFile = "zertifikat.pfx";

    private readonly HttpsOptions _options;
    private readonly DataFolder _folder;
    private readonly ILogger _log;
    private readonly ITimer _timer;
    private (string Stamp, SslStreamCertificateContext Context) _current;
    private string? _refused;

    public CertificateHolder(HttpsOptions options, DataFolder folder, TimeProvider time, ILogger log)
    {
        _options = options;
        _folder = folder;
        _log = log;
        _current = (Stamp(), Load(options, folder));
        _timer = time.CreateTimer(_ => Refresh(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>Zertifikat samt Zwischenzertifikaten.</summary>
    public SslStreamCertificateContext Context => _current.Context;

    /// <summary>Lädt das Zertifikat, wenn eine <c>https://</c>-Adresse eingetragen ist.</summary>
    public static CertificateHolder? Create(WindfangOptions options, DataFolder folder, TimeProvider time, ILogger log)
    {
        if (!options.Urls.Any(u => u.StartsWith("https:", StringComparison.OrdinalIgnoreCase))) return null;
        var https = options.Https.Certificate is null && File.Exists(folder.Path(DefaultFile)) ? new HttpsOptions { Certificate = DefaultFile } : options.Https;
        if (string.IsNullOrWhiteSpace(https.Certificate)) throw new ConfigurationException("Für https:// fehlt das Zertifikat: https.certificate eintragen oder mit „windfang certificate create“ ein selbst signiertes anlegen.");
        return new CertificateHolder(https, folder, time, log);
    }

    /// <summary>Lädt ein geändertes Zertifikat nach.</summary>
    internal void Refresh()
    {
        string stamp;
        try
        {
            stamp = Stamp();
            if (stamp == _current.Stamp || stamp == _refused) return;
            _current = (stamp, Load(_options, _folder));
            _log.LogInformation("Neues HTTPS-Zertifikat geladen, gültig bis {Until:yyyy-MM-dd}.", _current.Context.TargetCertificate.NotAfter);
        }
        catch (Exception ex) when (ex is ConfigurationException or IOException or UnauthorizedAccessException)
        {
            // Halb geschriebene Dateien während der Erneuerung: beim nächsten Mal wieder versuchen, aber nicht jede Minute melden.
            _log.LogError("Das geänderte HTTPS-Zertifikat ist nicht brauchbar, das bisherige gilt weiter: {Message}", ex.Message);
            _refused = SafeStamp();
        }
    }

    public void Dispose() => _timer.Dispose();

    /// <summary>Erzeugt ein selbst signiertes Zertifikat (ECDSA P-256) für Namen und Adressen als PFX ohne Kennwort.</summary>
    public static byte[] CreateSelfSigned(IReadOnlyList<string> names, DateTimeOffset now, int days)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(names[0]);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address)) alternative.AddIpAddress(address);
            else alternative.AddDnsName(name);
        }
        request.CertificateExtensions.Add(alternative.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(days));
        return certificate.Export(X509ContentType.Pfx);
    }

    private static SslStreamCertificateContext Load(HttpsOptions options, DataFolder folder)
    {
        var path = folder.Path(options.Certificate!);
        if (!File.Exists(path)) throw new ConfigurationException($"Das HTTPS-Zertifikat gibt es nicht: {path}");
        try
        {
            var bytes = File.ReadAllBytes(path);
            var isPem = bytes.AsSpan().IndexOf("-----BEGIN"u8) >= 0;
            var (certificate, chain) = isPem ? LoadPem(path, options, folder) : LoadPfx(bytes, options.Password);
            if (!certificate.HasPrivateKey) throw new ConfigurationException($"Zum HTTPS-Zertifikat {path} fehlt der private Schlüssel.");
            return SslStreamCertificateContext.Create(certificate, chain, offline: true);
        }
        catch (CryptographicException ex)
        {
            throw new ConfigurationException($"Das HTTPS-Zertifikat {path} lässt sich nicht öffnen (falsches Kennwort oder beschädigt): {ex.Message}");
        }
        catch (UnauthorizedAccessException)
        {
            throw new ConfigurationException($"Das HTTPS-Zertifikat {path} ist für das Dienstkonto nicht lesbar.");
        }
    }

    private static (X509Certificate2, X509Certificate2Collection) LoadPfx(byte[] bytes, string? password)
    {
        var all = X509CertificateLoader.LoadPkcs12Collection(bytes, password);
        var own = all.FirstOrDefault(c => c.HasPrivateKey) ?? all[0];
        return (own, [.. all.Where(c => !ReferenceEquals(c, own))]);
    }

    private static (X509Certificate2, X509Certificate2Collection) LoadPem(string path, HttpsOptions options, DataFolder folder)
    {
        var key = string.IsNullOrWhiteSpace(options.Key) ? path : folder.Path(options.Key);
        if (!File.Exists(key)) throw new ConfigurationException($"Die Schlüsseldatei zum HTTPS-Zertifikat gibt es nicht: {key}");
        using var loaded = string.IsNullOrEmpty(options.Password) ? X509Certificate2.CreateFromPemFile(path, key) : X509Certificate2.CreateFromEncryptedPemFile(path, options.Password, key);
        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(path);
        // Windows nimmt für TLS keine flüchtigen Schlüssel an; der Umweg über PFX legt ihn passend ab.
        var certificate = X509CertificateLoader.LoadPkcs12(loaded.Export(X509ContentType.Pfx), null);
        return (certificate, [.. chain.Where(c => c.Thumbprint != certificate.Thumbprint)]);
    }

    private string? SafeStamp()
    {
        try
        {
            return Stamp();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private string Stamp() => string.Join('|', new[] { _options.Certificate, _options.Key }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => File.GetLastWriteTimeUtc(_folder.Path(p!)).Ticks));
}

/// <summary>Zugriff auf das Zertifikat für Dienste; ohne HTTPS leer.</summary>
internal sealed record ServerCertificate(CertificateHolder? Holder);

/// <summary>Hinweise zu den Zertifikaten aller Seiten und auf Seiten, die noch keines haben und deshalb niemanden hereinlassen.</summary>
internal sealed class CertificateNotices(ServerCertificate certificate, SideTls tls, ClientAuthority authority, WindfangOptions options, Clock clock) : INoticeSource
{
    private const int WarnDays = 21;

    /// <summary>Die Zertifizierungsstelle auf allen Rechnern zu tauschen, braucht Vorlauf.</summary>
    private const int WarnAuthorityDays = 365;

    public Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        var notices = new List<Notice>();
        if (!context.Access.Has(Permissions.OperationsSystem)) return Task.FromResult<IReadOnlyList<Notice>>(notices);
        if (certificate.Holder is { } holder) Check(notices, "certificate", holder.Context.TargetCertificate, WarnDays);
        var own = false;
        foreach (var side in new[] { Side.Office, Side.Plant }.Where(s => options.UrlsOf(s).Any(Listeners.IsHttps)))
        {
            own |= tls.IsOwn(side);
            if (!tls.IsOwn(side) && tls.Certificate(side) is { } file) Check(notices, EnumText.Of(side) + "Certificate", file, WarnDays);
        }
        if (own && tls.Certificate(tls.IsOwn(Side.Office) ? Side.Office : Side.Plant) is { } issued) Check(notices, "accessCertificate", issued, WarnDays);
        else if (own) notices.Add(new Notice("certificate.missing", NoticeSeverity.Warning, "operations.notice.certificateMissing") { Link = "#/verwaltung/zugaenge" });
        if (own && authority.Authority() is { } ca)
        {
            using (ca) Check(notices, "authority", ca, WarnAuthorityDays);
        }
        return Task.FromResult<IReadOnlyList<Notice>>(notices);
    }

    private void Check(List<Notice> notices, string kind, X509Certificate2 found, int warnDays)
    {
        var until = new DateTimeOffset(found.NotAfter.ToUniversalTime());
        var days = (int)Math.Floor((until - clock.Now).TotalDays);
        if (days >= warnDays) return;
        var expired = until <= clock.Now;
        notices.Add(new Notice($"{kind}.expiring.{until:yyyyMMdd}", expired ? NoticeSeverity.Critical : NoticeSeverity.Warning, $"operations.notice.{kind}{(expired ? "Expired" : "Expiring")}")
        {
            Args = new Dictionary<string, object?> { ["days"] = Math.Max(0, days), ["date"] = until.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) },
        });
    }
}
