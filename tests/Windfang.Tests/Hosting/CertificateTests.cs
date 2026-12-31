// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>HTTPS mit PFX und PEM, Wechsel im Betrieb, Hinweise.</summary>
public sealed class CertificateTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Https_works_and_a_renewed_certificate_is_used(bool pem)
    {
        using var folder = new TempFolder();
        var now = DateTimeOffset.UtcNow;
        var https = Store(folder, pem, "eins.example", now);
        var options = new WindfangOptions { DataFolder = folder.Path, Urls = ["https://127.0.0.1:0"], OfficeUrls = [], PlantUrls = [], Https = https, PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" } };
        await using var app = ServerHost.Build(options);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<Listeners>().Addresses(Side.Management).Single();
        Assert.Equal("CN=eins.example", await SubjectAsync(address));

        Store(folder, pem, "zwei.example", now);
        File.SetLastWriteTimeUtc(folder.File(https.Certificate!), DateTime.UtcNow.AddMinutes(1));
        var holder = app.Services.GetRequiredService<ServerCertificate>().Holder!;
        holder.Refresh();
        Assert.Equal("CN=zwei.example", await SubjectAsync(address));

        File.WriteAllText(folder.File(https.Certificate!), "unsinn");
        holder.Refresh();
        Assert.Equal("CN=zwei.example", await SubjectAsync(address)); // das bisherige bleibt
        await app.StopAsync();
    }

    [Fact]
    public void Missing_or_unusable_certificates_stop_the_start()
    {
        using var folder = new TempFolder();
        var data = new DataFolder(folder.Path);
        CertificateHolder? Create(HttpsOptions https) => CertificateHolder.Create(new WindfangOptions { DataFolder = folder.Path, Urls = ["https://127.0.0.1:0"], Https = https }, data, TimeProvider.System, NullLogger.Instance);

        Assert.Contains("certificate create", Assert.Throws<ConfigurationException>(() => Create(new HttpsOptions())).Message);
        Assert.Throws<ConfigurationException>(() => Create(new HttpsOptions { Certificate = "fehlt.pfx" }));
        using var key = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=x", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(folder.File("k.pfx"), certificate.Export(X509ContentType.Pfx, "richtig"));
        Assert.Throws<ConfigurationException>(() => Create(new HttpsOptions { Certificate = "k.pfx", Password = "falsch" }));
        using (var ok = Create(new HttpsOptions { Certificate = "k.pfx", Password = "richtig" })) Assert.NotNull(ok);
        File.WriteAllBytes(folder.File(CertificateHolder.DefaultFile), CertificateHolder.CreateSelfSigned(["localhost"], DateTimeOffset.UtcNow, 10));
        using (var found = Create(new HttpsOptions())) Assert.Equal("CN=localhost", found!.Context.TargetCertificate.Subject);
        Assert.Null(CertificateHolder.Create(new WindfangOptions { DataFolder = folder.Path }, data, TimeProvider.System, NullLogger.Instance));
    }

    [Fact]
    public async Task An_expiring_certificate_is_announced()
    {
        using var folder = new TempFolder();
        var now = DateTimeOffset.UtcNow;
        File.WriteAllBytes(folder.File(CertificateHolder.DefaultFile), CertificateHolder.CreateSelfSigned(["server.example", "127.0.0.1"], now, 30));
        using var holder = CertificateHolder.Create(new WindfangOptions { DataFolder = folder.Path, Urls = ["https://127.0.0.1:0"] }, new DataFolder(folder.Path), TimeProvider.System, NullLogger.Instance);
        Assert.True(holder!.Context.TargetCertificate.MatchesHostname("server.example"));
        Assert.True(holder.Context.TargetCertificate.MatchesHostname("127.0.0.1"));
        var time = new ShiftedTime();
        await using var server = await WindfangFixture.StartAsync();
        var source = new CertificateNotices(new ServerCertificate(holder), server.Get<SideTls>(), server.Get<ClientAuthority>(), server.Options, new Clock(time));
        var context = new NoticeContext(new Access(Actor.System(), EffectiveRights.None, null, time.GetUtcNow(), system: true), false);
        Assert.Empty(await source.GetAsync(context, default));
        time.Advance(TimeSpan.FromDays(12));
        Assert.Equal(NoticeSeverity.Warning, Assert.Single(await source.GetAsync(context, default)).Severity);
        time.Advance(TimeSpan.FromDays(20));
        Assert.Equal(NoticeSeverity.Critical, Assert.Single(await source.GetAsync(context, default)).Severity);
    }

    private static HttpsOptions Store(TempFolder folder, bool pem, string name, DateTimeOffset now)
    {
        var pfx = CertificateHolder.CreateSelfSigned([name], now, 30);
        if (!pem)
        {
            File.WriteAllBytes(folder.File("server.pfx"), pfx);
            return new HttpsOptions { Certificate = "server.pfx" };
        }
        using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable);
        using var key = certificate.GetECDsaPrivateKey()!;
        using var copy = ECDsa.Create(); // der geladene Schlüssel gibt sich unter Windows nur verschlüsselt heraus
        copy.ImportEncryptedPkcs8PrivateKey("x", key.ExportEncryptedPkcs8PrivateKey("x", new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)), out _);
        File.WriteAllText(folder.File("server.pem"), certificate.ExportCertificatePem());
        File.WriteAllText(folder.File("server.key"), copy.ExportPkcs8PrivateKeyPem());
        return new HttpsOptions { Certificate = "server.pem", Key = "server.key" };
    }

    private static async Task<string> SubjectAsync(string address)
    {
        string? subject = null;
        using var handler = new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, _) => { subject = certificate?.Subject; return true; } } };
        using var client = new HttpClient(handler);
        using var response = await client.GetAsync(address + "/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return subject!;
    }
}
