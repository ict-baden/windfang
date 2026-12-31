// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>
/// Kleine eigene Zertifizierungsstelle für Büro- und Anlagenseite. Ihr öffentlicher Teil kommt per Richtlinie oder von Hand auf die Rechner beider Seiten; der private Schlüssel
/// und das Serverzertifikat liegen mit dem Hauptschlüssel verschlüsselt im Datenordner. Ein Zertifikat gilt für alle Namen beider Seiten und erneuert sich von selbst; die
/// Rechner merken davon nichts, weil sie der Stelle vertrauen und nicht dem einzelnen Zertifikat.
/// Die Stelle gilt nur für die Namen, mit denen sie entstand (<see cref="NameConstraints"/>). Ein anderer Name braucht eine neue Stelle auf allen Rechnern.
/// </summary>
/// <remarks>RSA statt elliptischer Kurven: In abgeschotteten Netzen erlauben Richtlinien oft nur RSA.</remarks>
internal sealed class ClientAuthority(WindfangOptions options, DataFolder folder, ISecretProtector secrets, Clock clock, ILogger<ClientAuthority> log) : IDisposable
{
    /// <summary>Öffentliches Zertifikat der Stelle (PEM).</summary>
    public const string AuthorityFile = "ca.crt";

    /// <summary>Privater Schlüssel der Stelle, verschlüsselt.</summary>
    public const string AuthorityKeyFile = "ca.schluessel";

    /// <summary>Serverzertifikat samt Schlüssel, verschlüsselt.</summary>
    public const string ServerFile = "server.zertifikat";

    /// <summary>So lange gilt ein Serverzertifikat; im letzten Drittel wird es erneuert.</summary>
    public static readonly TimeSpan ServerLifetime = TimeSpan.FromDays(397);

    private const int AuthorityYears = 15;
    private const int MaxNames = 50;
    private const string AuthorityPurpose = "certificates.authority";
    private const string ServerPurpose = "certificates.server";
    private readonly Lock _lock = new();
    private Issued? _current;

    /// <summary>Zurzeit gültiges Serverzertifikat; <c>null</c>, wenn keins ausgestellt ist.</summary>
    public Issued? Current
    {
        get
        {
            lock (_lock) return _current;
        }
    }

    /// <summary>
    /// Lädt das Zertifikat und erneuert es, wenn es bald abläuft oder die eingetragenen Namen andere sind. Mit eingetragenen Namen entsteht es
    /// beim ersten Mal von selbst.
    /// </summary>
    public void Refresh()
    {
        lock (_lock)
        {
            var stored = _current ?? Load();
            var names = options.AccessNames.Count > 0 ? options.AccessNames : stored?.Names ?? [];
            if (names.Count == 0) return;
            try
            {
                _current = stored is not null && !IsDue(stored, names) ? stored : Issue(names);
            }
            catch (ApiException ex) when (ex.Code == SecurityErrors.NameNotCovered.Code)
            {
                throw new ConfigurationException($"accessNames: Die Zertifizierungsstelle dieses Servers gilt nur für {ex.Args["permitted"]}, nicht für {ex.Args["names"]}; kein Browser nähme ein solches Zertifikat an. "
                    + $"Entweder nur die bisherigen Namen eintragen oder den Ordner {folder.Certificates} entfernen: Dann entsteht eine neue Stelle für alle eingetragenen Namen, und jeder Rechner auf beiden Seiten braucht sie.");
            }
        }
    }

    /// <summary>Stellt ein neues Serverzertifikat aus; beim ersten Mal entsteht dabei die Stelle. Namen, für die es sie schon gibt und die sie nicht deckt, ergeben WFG-1043.</summary>
    public Issued Create(IReadOnlyList<string> names)
    {
        lock (_lock) return _current = Issue(Check(names));
    }

    /// <summary>Öffentliches Zertifikat der Stelle, wie Windows es einliest (DER); <c>null</c>, wenn es keine gibt.</summary>
    public X509Certificate2? Authority() => File.Exists(Place(AuthorityFile)) ? X509Certificate2.CreateFromPem(File.ReadAllText(Place(AuthorityFile))) : null;

    public void Dispose()
    {
        lock (_lock) _current?.Certificate.Dispose();
    }

    /// <summary>Prüft die Namen: Rechnernamen oder IP-Adressen, ohne Doppelte.</summary>
    public static IReadOnlyList<string> Check(IReadOnlyList<string>? names)
    {
        var validation = new Validation();
        var clean = (names ?? []).Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (clean.Count == 0) validation.Add("names", "common.required");
        if (clean.Count > MaxNames) validation.Add("names", "common.tooMany", ("max", MaxNames));
        foreach (var name in clean.Where(n => !IsName(n))) validation.Add("names", "security.certificate.nameInvalid", ("name", name.Length > 100 ? name[..100] : name));
        validation.ThrowIfInvalid();
        return clean;
    }

    /// <summary>Taugt als Name in einem Zertifikat.</summary>
    public static bool IsName(string name) => Uri.CheckHostName(name) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6;

    private bool IsDue(Issued issued, IReadOnlyList<string> names)
    {
        if (issued.NotAfter - clock.Now < (issued.NotAfter - issued.NotBefore) / 3) return true;
        return !issued.Names.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(names);
    }

    private Issued? Load()
    {
        var path = Place(ServerFile);
        if (!File.Exists(path)) return null;
        try
        {
            return Open(Convert.FromBase64String(secrets.Unprotect(ServerPurpose, File.ReadAllText(path))));
        }
        catch (Exception ex) when (ex is ApiException or FormatException or CryptographicException)
        {
            throw new ConfigurationException($"Das Zertifikat für Büro und Anlage lässt sich nicht öffnen: {path}. Der Hauptschlüssel ist ein anderer, oder die Datei ist beschädigt. "
                + $"Den passenden Hauptschlüssel zurücklegen oder den Ordner {folder.Certificates} aus einer Sicherung holen („windfang restore“ bringt ihn mit). Nur wenn es beides nicht mehr gibt: "
                + "den Ordner entfernen und die Zertifizierungsstelle neu anlegen; dann braucht jeder Rechner die neue.");
        }
    }

    private Issued Issue(IReadOnlyList<string> names)
    {
        folder.CreateFolder(folder.Certificates);
        using var authority = OpenAuthority() ?? CreateAuthority(names);
        // Windows wiese ein solches Zertifikat ganz ab, auch unter den bisherigen Namen: Dann käme niemand mehr auf Büro- und Anlagenseite.
        if (NameConstraints.Read(authority) is { } permitted && names.Where(n => !NameConstraints.Covers(permitted, n)).ToList() is { Count: > 0 } outside)
        {
            throw SecurityErrors.NameNotCovered.With(("names", string.Join(", ", outside)), ("permitted", string.Join(", ", permitted)));
        }
        var now = clock.Now;
        using var key = RSA.Create(2048);
        var subject = new X500DistinguishedNameBuilder();
        // Nur ein Rechnername kommt als Common Name hinein: Gibt es keinen, liest Windows jeden anderen Text dort als Namen, findet ihn in der Stelle ausgeschlossen
        // und weist das Zertifikat ab (HasExcludedNameConstraint). OpenSSL sieht darüber hinweg.
        if (names.FirstOrDefault(n => NameConstraints.AddressOf(n) is null) is { } common) subject.AddCommonName(common.Length > 64 ? common[..64] : common);
        else subject.AddOrganizationName(ProductInfo.Name);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name.Trim('[', ']'), out var address)) alternative.AddIpAddress(address);
            else alternative.AddDnsName(name);
        }
        request.CertificateExtensions.Add(alternative.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(ServerUsage());
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        var until = now + ServerLifetime;
        var end = new DateTimeOffset(authority.NotAfter.ToUniversalTime());
        using var signed = request.Create(authority, now.AddDays(-1), until < end ? until : end, Serial());
        using var complete = signed.CopyWithPrivateKey(key);
        var pfx = complete.Export(X509ContentType.Pfx);
        DataFolder.WritePrivateFile(Place(ServerFile), System.Text.Encoding.ASCII.GetBytes(secrets.Protect(ServerPurpose, Convert.ToBase64String(pfx))));
        var issued = Open(pfx);
        log.LogInformation("Zertifikat für Büro und Anlage ausgestellt: {Names}, gültig bis {Until:yyyy-MM-dd}.", string.Join(", ", issued.Names), issued.NotAfter);
        return issued;
    }

    private X509Certificate2? OpenAuthority()
    {
        if (Authority() is not { } known) return null;
        using var certificate = known;
        try
        {
            using var key = RSA.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(secrets.Unprotect(AuthorityPurpose, File.ReadAllText(Place(AuthorityKeyFile)))), out _);
            return certificate.CopyWithPrivateKey(key);
        }
        catch (Exception ex) when (ex is ApiException or FormatException or CryptographicException or ArgumentException or FileNotFoundException)
        {
            // Stillschweigend eine neue anzulegen, nähme allen Rechnern den Zugang: Sie vertrauen nur der bisherigen.
            throw new ConfigurationException($"Der Schlüssel der Zertifizierungsstelle lässt sich nicht öffnen: {Place(AuthorityKeyFile)}. Den passenden Hauptschlüssel zurücklegen oder den Ordner {folder.Certificates} aus einer Sicherung holen.");
        }
    }

    private X509Certificate2 CreateAuthority(IReadOnlyList<string> names)
    {
        var now = clock.Now;
        using var key = RSA.Create(3072);
        var subject = new X500DistinguishedNameBuilder();
        var name = $"{ProductInfo.Name} {Environment.MachineName}";
        subject.AddCommonName(name.Length > 64 ? name[..64] : name);
        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(ServerUsage()); // Windows nimmt von ihr nur Serverzertifikate an, keine für Programme oder Anmeldungen
        request.CertificateExtensions.Add(NameConstraints.Create(names));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(AuthorityYears));
        DataFolder.WritePrivateFile(Place(AuthorityKeyFile), System.Text.Encoding.ASCII.GetBytes(secrets.Protect(AuthorityPurpose, Convert.ToBase64String(key.ExportPkcs8PrivateKey()))));
        DataFolder.WritePrivateFile(Place(AuthorityFile), System.Text.Encoding.ASCII.GetBytes(certificate.ExportCertificatePem() + "\n"));
        log.LogInformation("Zertifizierungsstelle für Büro und Anlage angelegt: {Subject}, SHA-256 {Fingerprint}. Sie gilt nur für {Names}.", certificate.Subject, certificate.GetCertHashString(HashAlgorithmName.SHA256), string.Join(", ", names));
        return certificate;
    }

    private static Issued Open(byte[] pfx)
    {
        var certificate = X509CertificateLoader.LoadPkcs12(pfx, null);
        var alternative = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        return new Issued(certificate, alternative is null ? [] : [.. alternative.EnumerateDnsNames(), .. alternative.EnumerateIPAddresses().Select(a => a.ToString())],
            new DateTimeOffset(certificate.NotBefore.ToUniversalTime()), new DateTimeOffset(certificate.NotAfter.ToUniversalTime()));
    }

    private string Place(string file) => Path.Combine(folder.Certificates, file);

    private static X509EnhancedKeyUsageExtension ServerUsage() => new([new Oid("1.3.6.1.5.5.7.3.1")], false);

    private static byte[] Serial()
    {
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] = (byte)(serial[0] & 0x7F | 0x40); // positiv und ohne führende Null
        return serial;
    }

    /// <summary>Ausgestelltes Serverzertifikat.</summary>
    internal sealed record Issued(X509Certificate2 Certificate, IReadOnlyList<string> Names, DateTimeOffset NotBefore, DateTimeOffset NotAfter);
}

/// <summary>Namen, unter denen Büro und Anlage den Server erreichen.</summary>
public sealed record AccessCertificateInput(IReadOnlyList<string>? Names);

/// <summary>Zertifikat für die Anzeige.</summary>
/// <param name="Subject">Inhaber.</param>
/// <param name="Names">Namen und Adressen, für die es gilt; bei der Stelle die, für die sie Zertifikate ausstellen darf.</param>
/// <param name="NotBefore">Gültig ab.</param>
/// <param name="NotAfter">Gültig bis.</param>
/// <param name="Sha256">Fingerabdruck.</param>
public sealed record CertificateView(string Subject, IReadOnlyList<string> Names, DateTimeOffset NotBefore, DateTimeOffset NotAfter, string Sha256)
{
    internal static CertificateView Of(X509Certificate2 certificate) => new(
        certificate.GetNameInfo(X509NameType.SimpleName, false),
        certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault() is { } names ? [.. names.EnumerateDnsNames(), .. names.EnumerateIPAddresses().Select(a => a.ToString())] : NameConstraints.Read(certificate) ?? [],
        new DateTimeOffset(certificate.NotBefore.ToUniversalTime()), new DateTimeOffset(certificate.NotAfter.ToUniversalTime()), certificate.GetCertHashString(HashAlgorithmName.SHA256));
}

/// <summary>Ausstellen und Herunterladen für Administratoren.</summary>
internal sealed class ClientAuthorityService(Db db, ClientAuthority authority, WindfangOptions options, IAuditLog audit)
{
    /// <summary>Stellt ein Zertifikat für diese Namen aus; es gilt sofort, ohne Neustart.</summary>
    public async Task CreateAsync(IAccess access, AccessCertificateInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSettings);
        if (options.AccessNames.Count > 0 || !options.IssuesCertificate) throw SecurityErrors.CertificateConfigured.Error();
        var before = authority.Current?.Names ?? [];
        var issued = await Task.Run(() => authority.Create(ClientAuthority.Check(input.Names)), ct);
        await db.WriteAsync(tx => audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "certificate.created")
        {
            Target = new AuditTarget("certificate", null, issued.Names[0]), Changes = new AuditChanges().Add("names", before, issued.Names).Items, Details = new { until = issued.NotAfter },
        }), CancellationToken.None);
    }

    /// <summary>Öffentliches Zertifikat der Stelle zum Verteilen auf die Rechner.</summary>
    public byte[] Download(IAccess access)
    {
        access.Require(Permissions.OperationsSystem);
        using var certificate = authority.Authority() ?? throw CommonErrors.NotFound.Error();
        return certificate.Export(X509ContentType.Cert);
    }
}
