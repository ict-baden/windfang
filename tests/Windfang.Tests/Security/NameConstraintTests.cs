// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>
/// Die Zertifizierungsstelle gilt nur für die eingetragenen Namen. Es prüft das Betriebssystem, unter Windows also dieselbe Prüfung, die auch Windows Update benutzt; unter Linux OpenSSL.
/// </summary>
public sealed class NameConstraintTests
{
    private const string V4 = "10.0.0.5", V6 = "2001:db8::5";

    [Theory]
    [InlineData("schleuse.example")]
    [InlineData("schleuse.example|srv-01|prüfstand.example")]
    [InlineData(V4)]
    [InlineData(V6)]
    [InlineData(V4 + "|" + V6)]
    [InlineData("srv-01.werk.example|" + V4)]
    [InlineData("srv-01.werk.example|srv-01|" + V4 + "|" + V6)]
    public void Certificates_are_accepted_for_the_own_names_only(string list)
    {
        var names = list.Split('|');
        using var folder = new TempFolder();
        using var own = Open(folder, new WindfangOptions { DataFolder = folder.Path });
        var issued = own.Create(names);
        using var ca = own.Authority()!;
        Assert.Equal("", Problems(issued.Certificate, ca));
        Assert.All(names, n => Assert.True(issued.Certificate.MatchesHostname(new System.Globalization.IdnMapping().GetAscii(n))));
        Assert.True(ca.Extensions.Single(e => e.Oid!.Value == "2.5.29.30").Critical);
        Assert.Equal(names.Length, CertificateView.Of(ca).Names.Count);

        // Mit dem Schlüssel einer solchen Stelle lässt sich für nichts anderes ein Zertifikat ausstellen, dem jemand glaubt, auch nicht neben einem erlaubten Namen.
        using var key = RSA.Create(2048);
        using var other = Authority(key, names);
        using var fitting = Issue(other, names);
        Assert.Equal("", Problems(fitting, other));
        foreach (var foreign in new[] { "login.example", "xschleuse.example", "example", "10.0.0.6", "192.0.2.1", "2001:db8::6" })
        {
            using var alone = Issue(other, [foreign]);
            using var beside = Issue(other, [names[0], foreign]);
            Assert.NotEqual("", Problems(alone, other));
            Assert.NotEqual("", Problems(beside, other));
        }
    }

    [Fact]
    public void The_encoding_is_the_one_public_authorities_use()
    {
        static string Hex(params string[] names) => Convert.ToHexString(NameConstraints.Create(names).RawData);
        // permitted [0]: DNS "a.example", IP 10.0.0.5/32 – excluded [1]: ::/0
        Assert.Equal("3041" + "A019" + "300B" + "8209612E6578616D706C65" + "300A" + "87080A000005FFFFFFFF" + "A124" + "3022" + "8720" + new string('0', 64), Hex("a.example", V4));
        // ohne Adressen: beide Arten ganz ausgeschlossen; ohne Namen: der leere Name
        Assert.EndsWith("300A8708" + new string('0', 16) + "30228720" + new string('0', 64), Hex("a.example"));
        Assert.Contains("30028200", Hex(V4));
    }

    [Fact]
    public void A_server_known_by_its_address_only_is_trusted()
    {
        using var folder = new TempFolder();
        using var server = Open(folder, new WindfangOptions { DataFolder = folder.Path });
        var certificate = server.Create([V4]).Certificate;
        using var ca = server.Authority()!;
        Assert.DoesNotContain("CN=", certificate.Subject); // Windows hielte ihn für einen Rechnernamen, den die Stelle nicht erlaubt
        Assert.Equal("", Problems(certificate, ca));
    }

    [Fact]
    public void A_name_added_later_is_refused_and_changes_nothing()
    {
        using var folder = new TempFolder();
        string before;
        using (var first = Open(folder, new WindfangOptions { DataFolder = folder.Path }))
        {
            var issued = first.Create(["werk.example", V4]);
            before = issued.Certificate.Thumbprint;
            var refused = Assert.Throws<ApiException>(() => first.Create(["werk.example", "neu.example"]));
            Assert.Equal((SecurityErrors.NameNotCovered.Code, "neu.example", $"werk.example, {V4}"), (refused.Code, refused.Args["names"], refused.Args["permitted"]));
            Assert.Throws<ApiException>(() => first.Create(["10.0.0.6"]));
            Assert.Throws<ApiException>(() => first.Create(["xwerk.example"]));
            Assert.Equal(before, first.Current!.Certificate.Thumbprint);
        }
        // In der Konfiguration: Der Server startet nicht, statt allen Rechnern den Zugang zu nehmen.
        using (var changed = Open(folder, new WindfangOptions { DataFolder = folder.Path, AccessNames = ["werk.example", "neu.example"] }))
        {
            var message = Assert.Throws<ConfigurationException>(changed.Refresh).Message;
            Assert.Contains("neu.example", message);
            Assert.Contains("werk.example, 10.0.0.5", message);
        }
        // Weniger Namen und solche darunter gehen mit derselben Stelle.
        using var fewer = Open(folder, new WindfangOptions { DataFolder = folder.Path, AccessNames = ["Schleuse.Werk.example"] });
        fewer.Refresh();
        using var ca = fewer.Authority()!;
        Assert.NotEqual(before, fewer.Current!.Certificate.Thumbprint);
        Assert.Equal("", Problems(fewer.Current.Certificate, ca));
    }

    private static ClientAuthority Open(TempFolder folder, WindfangOptions options)
    {
        var data = new DataFolder(folder.Path);
        return new ClientAuthority(options, data, new SecretProtector(MasterKey.Load(options, data)), new Clock(TimeProvider.System), NullLogger<ClientAuthority>.Instance);
    }

    private static X509Certificate2 Authority(RSA key, IReadOnlyList<string> names)
    {
        var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(NameConstraints.Create(names));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    private static X509Certificate2 Issue(X509Certificate2 authority, IReadOnlyList<string> names)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test Server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternative = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (IPAddress.TryParse(name, out var address)) alternative.AddIpAddress(address);
            else alternative.AddDnsName(name);
        }
        request.CertificateExtensions.Add(alternative.Build());
        return request.Create(authority, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(8));
    }

    /// <summary>Was das Betriebssystem an der Kette auszusetzen hat; leer, wenn es ihr vertraut.</summary>
    private static string Problems(X509Certificate2 certificate, X509Certificate2 authority)
    {
        using var chain = new X509Chain { ChainPolicy = { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, CustomTrustStore = { authority } } };
        return chain.Build(certificate) ? "" : string.Join(", ", chain.ChainStatus.Select(s => s.Status));
    }
}
