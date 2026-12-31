// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>Die drei Anschlüsse über echte Verbindungen, ihre Adressen und Zertifikate.</summary>
public sealed class ListenerTests
{
    [Fact]
    public async Task Three_listeners_know_their_side_and_open_as_soon_as_there_is_a_certificate()
    {
        using var folder = new TempFolder();
        var options = new WindfangOptions
        {
            DataFolder = folder.Path, Urls = ["http://127.0.0.1:0"], OfficeUrls = ["https://127.0.0.1:0"], PlantUrls = ["https://127.0.0.1:0", "http://127.0.0.1:0"], PasswordIterations = 1000, Log = new LogOptions { File = false, Level = "error" },
        };
        await using var app = ServerHost.Build(options);
        await app.StartAsync();
        await SetUpAsync(app);
        var listeners = app.Services.GetRequiredService<Listeners>();
        var management = Assert.Single(listeners.Addresses(Side.Management));
        var office = Assert.Single(listeners.Addresses(Side.Office));
        var plant = listeners.Addresses(Side.Plant);
        Assert.Equal(2, plant.Count);

        using (var early = new HttpClient(new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, _, _, _) => true } }))
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => early.GetAsync(office + "/api/v1/info")); // noch kein Zertifikat: Der Anschluss legt auf
            Assert.Equal("plant", await SideAsync(early, plant.Single(p => !Listeners.IsHttps(p))));
        }

        using var admin = new HttpClient { BaseAddress = new Uri(management) };
        admin.DefaultRequestHeaders.Add("X-Windfang", "1");
        (await admin.PostAsJsonAsync("/api/v1/session", new { userName = "admin", password = WindfangFixture.Password })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync("/api/v1/operations/access/certificate", new { names = new[] { "127.0.0.1" } })).EnsureSuccessStatusCode();

        using var http = Trusting(app.Services.GetRequiredService<ClientAuthority>().Authority()!);
        Assert.Equal("office", await SideAsync(http, office)); // ohne Neustart
        foreach (var address in plant) Assert.Equal("plant", await SideAsync(http, address));
        Assert.Equal("management", await SideAsync(http, management));
        foreach (var address in plant.Append(office))
        {
            // Nichts aus der Anfrage ändert die Seite.
            using var request = new HttpRequestMessage(HttpMethod.Get, address + "/api/v1/users");
            request.Headers.Host = new Uri(management).Authority;
            request.Headers.Add("X-Windfang", "1");
            request.Headers.Add("X-Forwarded-Host", new Uri(management).Authority);
            request.Headers.Add("X-Forwarded-Port", new Uri(management).Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var answer = await http.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(address + "/")).StatusCode); // die Oberfläche gibt es überall
        }
        await app.StopAsync();
    }

    [Fact]
    public void Addresses_follow_the_configuration()
    {
        using var folder = new TempFolder();
        WindfangOptions Load(params (string Key, string Value)[] values) => Configuration.Load(folder.Path, new Dictionary<string, string>(), n => values.FirstOrDefault(v => v.Key == n).Value);
        string Refused(params (string Key, string Value)[] values) => Assert.Throws<ConfigurationException>(() => Load(values)).Message;

        var usual = Load();
        Assert.Equal((WindfangOptions.DefaultUrl, "https://*:9341", "https://*:9342", true), (usual.Urls.Single(), usual.OfficeUrls.Single(), usual.PlantUrls.Single(), usual.IssuesCertificate));
        Assert.Empty(Load(("WINDFANG_OFFICE_URLS", "none")).OfficeUrls);
        Assert.False(Load(("WINDFANG_OFFICE_URLS", "none"), ("WINDFANG_PLANT_URLS", "http://127.0.0.1:9342")).IssuesCertificate);
        Assert.False(Load(("WINDFANG_OFFICE_HTTPS_CERTIFICATE", "a.pfx"), ("WINDFANG_PLANT_HTTPS_CERTIFICATE", "b.pfx")).IssuesCertificate);
        Assert.True(Load(("WINDFANG_OFFICE_HTTPS_CERTIFICATE", "a.pfx")).IssuesCertificate);
        // unverschlüsselt nur auf dem eigenen Rechner
        foreach (var open in new[] { "http://*:9341", "http://0.0.0.0:9341", "http://10.0.0.5:9341", "http://schleuse.example:9341" }) Assert.Contains("officeUrls", Refused(("WINDFANG_OFFICE_URLS", open)));
        Assert.Contains("plantUrls", Refused(("WINDFANG_PLANT_URLS", "https://*:9342;http://*:80")));
        // nie zwei Seiten an einem Port, auch nicht an verschiedenen Adressen
        Assert.Contains("9340", Refused(("WINDFANG_OFFICE_URLS", "https://*:9340")));
        Assert.Contains("9341", Refused(("WINDFANG_PLANT_URLS", "https://10.0.0.5:9341")));
        Assert.Contains("accessNames", Refused(("WINDFANG_ACCESS_NAMES", "a b")));

        File.WriteAllText(Path.Combine(folder.Path, "windfang.json"), $$"""
            { "officeUrls": ["https://10.1.0.5:443"], "plantUrls": ["https://10.2.0.5:8443"], "accessNames": ["buero.example", "anlage.example"], "plantHttps": { "certificate": "anlage.pfx", "hsts": false }, "vaultFolder": "/daten/tresor", "inspectionFolder": "/daten/pruefung",
              "scannerCommands": { "haus": { "program": "{{Scanner}}", "arguments": ["--quiet", "{file}"], "cleanExitCodes": [0], "infectedExitCodes": [1, 2], "versionArguments": ["--version"] } } }
            """);
        var file = Load();
        Assert.Equal(["buero.example", "anlage.example"], file.AccessNames);
        Assert.Equal(("anlage.pfx", false, true, "/daten/tresor", "/daten/pruefung"), (file.PlantHttps.Certificate, file.PlantHttps.Hsts, file.OfficeHttps.Hsts, file.VaultFolder, file.InspectionFolder));
        var (name, command) = Assert.Single(file.ScannerCommands);
        Assert.Equal(("haus", Scanner, "--quiet {file}", "0", "1 2", "--version"), (name, command.Program, string.Join(' ', command.Arguments), string.Join(' ', command.CleanExitCodes), string.Join(' ', command.InfectedExitCodes), string.Join(' ', command.VersionArguments!)));
    }

    /// <summary>Vollständiger Pfad auf diesem System, in JSON ohne Maskierung lesbar.</summary>
    private static string Scanner { get; } = OperatingSystem.IsWindows() ? "C:/scanner/scan.exe" : "/opt/scanner/scan";

    [Theory]
    [InlineData("a", """{ "program": "scan", "arguments": ["{file}"], "cleanExitCodes": [0], "infectedExitCodes": [1] }""", "vollständigen Pfad")]
    [InlineData("a", """{ "program": "PATH.cmd", "arguments": ["{file}"], "cleanExitCodes": [0], "infectedExitCodes": [1] }""", ".cmd")]
    [InlineData("A b", """{ "program": "PATH", "arguments": ["{file}"], "cleanExitCodes": [0], "infectedExitCodes": [1] }""", "Kleinbuchstaben")]
    [InlineData("a", """{ "program": "PATH", "arguments": ["x"], "cleanExitCodes": [0], "infectedExitCodes": [1] }""", "{file}")]
    [InlineData("a", """{ "program": "PATH", "arguments": ["{file}"], "cleanExitCodes": [0], "infectedExitCodes": [] }""", "infectedExitCodes")]
    [InlineData("a", """{ "program": "PATH", "arguments": ["{file}"], "cleanExitCodes": [0, 1], "infectedExitCodes": [1] }""", "in beiden")]
    [InlineData("a", """{ "program": "PATH", "arguments": ["{file}"], "cleanExitCodes": [0], "infectedExitCodes": [1], "threatPattern": "(" }""", "threatPattern")]
    [InlineData("a", """{ "program": "PATH", "arguments": ["{file}"], "cleanExitCodes": [0] }""", "infectedExitCodes")]
    [InlineData("a", """{ "program": "PATH", "arguments": null, "cleanExitCodes": [0], "infectedExitCodes": [1] }""", "arguments")]
    [InlineData("a", """{ "programm": "PATH" }""", "programm")]
    public void Wrong_scanner_commands_stop_the_start(string name, string json, string place)
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Path, "windfang.json"), $$"""{ "scannerCommands": { "{{name}}": {{json.Replace("PATH", Scanner, StringComparison.Ordinal)}} } }""");
        Assert.Contains(place, Assert.Throws<ConfigurationException>(() => Configuration.Load(folder.Path, new Dictionary<string, string>(), _ => null)).Message);
    }

    [Theory]
    [InlineData("SRV-01", "werk.example", "srv-01.werk.example|srv-01")]
    [InlineData("srv-01", "(none)", "srv-01")] // so meldet Linux eine fehlende Domäne
    [InlineData("srv-01.werk.example", "", "srv-01.werk.example|srv-01")]
    [InlineData("localhost", "", "")]
    [InlineData("a b", "", "")]
    public void The_names_of_this_computer_are_suggested_for_the_certificate(string machine, string domain, string expected) => Assert.Equal(expected, string.Join('|', Windfang.Api.OperationsApi.HostNames(machine, domain)));

    [Fact]
    public async Task The_authority_stays_and_the_certificate_renews_itself()
    {
        await using var server = await StartAsync();
        var authority = server.Get<ClientAuthority>();
        Assert.Null(authority.Authority());
        var first = authority.Create(["schleuse.example", "10.0.0.5"]);
        var ca = authority.Authority()!;
        Assert.True(first.Certificate.MatchesHostname("schleuse.example") && first.Certificate.MatchesHostname("10.0.0.5"));
        Assert.True(Trusted(first.Certificate, ca, server.Time.GetUtcNow()));
        var folder = Path.Combine(server.Options.DataFolder, DataFolder.CertificatesName);
        Assert.All(new[] { ClientAuthority.AuthorityKeyFile, ClientAuthority.ServerFile }, f => Assert.StartsWith("v1.", File.ReadAllText(Path.Combine(folder, f)))); // verschlüsselt

        authority.Refresh();
        Assert.Same(first, authority.Current);
        server.Time.Advance(ClientAuthority.ServerLifetime * 0.7);
        authority.Refresh();
        var second = authority.Current!;
        Assert.NotEqual(first.Certificate.Thumbprint, second.Certificate.Thumbprint);
        Assert.Equal(first.Names, second.Names);
        Assert.Equal(ca.Thumbprint, authority.Authority()!.Thumbprint);
        Assert.True(Trusted(second.Certificate, ca, server.Time.GetUtcNow()));

        // Andere Namen in der Konfiguration ergeben ein neues Zertifikat derselben Stelle, solange sie zu ihr gehören.
        await server.RestartAsync(o => o with { AccessNames = ["neu.schleuse.example"] });
        Assert.Equal(["neu.schleuse.example"], server.Get<SideTls>().Certificate(Side.Plant)!.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single().EnumerateDnsNames());
        Assert.Equal(ca.Thumbprint, server.Get<ClientAuthority>().Authority()!.Thumbprint);
    }

    [Fact]
    public async Task A_side_may_bring_its_own_certificate()
    {
        using var folder = new TempFolder();
        File.WriteAllBytes(folder.File("buero.pfx"), CertificateHolder.CreateSelfSigned(["buero.example"], DateTimeOffset.UtcNow, 10));
        await using var server = await StartAsync(o => o with { OfficeHttps = new HttpsOptions { Certificate = folder.File("buero.pfx") } });
        var tls = server.Get<SideTls>();
        Assert.Equal((false, true), (tls.IsOwn(Side.Office), tls.IsOwn(Side.Plant)));
        Assert.Equal("CN=buero.example", tls.Certificate(Side.Office)!.Subject);
        Assert.Null(tls.Certificate(Side.Plant));
        var notices = (await (await server.SignInAsync()).GetAsync("/notices").Ok()).Text;
        Assert.Contains("operations.notice.officeCertificateExpiring", notices);
        Assert.Contains("certificate.missing", notices); // die Anlagenseite hat noch keines
        await server.Anonymous(side: Side.Office).GetAsync("/info", ("Host", "buero.example")).Ok(); // wofür das Zertifikat ausgestellt ist, das meint diesen Server
    }

    [Fact]
    public async Task A_wrong_master_key_never_replaces_the_authority()
    {
        using var folder = new TempFolder();
        var data = new DataFolder(folder.Path);
        var options = new WindfangOptions { DataFolder = folder.Path, AccessNames = ["schleuse.example"] };
        ClientAuthority Open(string? key) => new(options, data, new SecretProtector(MasterKey.Load(options with { MasterKey = key }, data)), new Clock(TimeProvider.System), Microsoft.Extensions.Logging.Abstractions.NullLogger<ClientAuthority>.Instance);
        using (var first = Open(null)) first.Refresh();
        var before = await File.ReadAllBytesAsync(Path.Combine(data.Certificates, ClientAuthority.AuthorityFile));
        using var other = Open(Convert.ToBase64String(new byte[32]));
        Assert.Contains("Hauptschlüssel", Assert.Throws<ConfigurationException>(other.Refresh).Message);
        Assert.Contains("Hauptschlüssel", Assert.Throws<ConfigurationException>(() => other.Create(["x.example"])).Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(data.Certificates, ClientAuthority.AuthorityFile)));
    }

    [Fact]
    public async Task Administrators_issue_and_download_the_certificate()
    {
        await using var server = await StartAsync();
        var admin = await server.SignInAsync();
        var before = await admin.GetAsync("/operations/access").Ok();
        Assert.True((bool)before["editable"]! && before["authority"] is null);
        Assert.Equal(["office", "plant"], before["sides"]!.AsArray().Select(s => (string)s!["side"]!));
        Assert.All(before["sides"]!.AsArray(), s => Assert.True((bool)s!["ownAuthority"]! && s["certificate"] is null));
        Assert.Contains("certificate.missing", (await admin.GetAsync("/notices").Ok()).Text);
        Assert.Equal("open", await StepAsync(admin, "access"));
        await admin.GetAsync("/operations/access/authority").Fails(CommonErrors.NotFound);
        Assert.Contains("security.certificate.nameInvalid", (await admin.PostAsync("/operations/access/certificate", new { names = new[] { "a b" } })).FieldErrors("names"));
        Assert.Contains("common.required", (await admin.PostAsync("/operations/access/certificate", new { names = Array.Empty<string>() })).FieldErrors("names"));
        var after = await admin.PostAsync("/operations/access/certificate", new { names = new[] { "schleuse.example" } }).Ok();
        Assert.All(after["sides"]!.AsArray(), s => Assert.Equal("schleuse.example", (string)s!["certificate"]!["names"]![0]!));
        Assert.DoesNotContain("certificate.missing", (await admin.GetAsync("/notices").Ok()).Text);
        using var ca = X509CertificateLoader.LoadCertificate((await admin.GetAsync("/operations/access/authority").Ok()).Bytes);
        Assert.False(ca.HasPrivateKey);
        Assert.Equal((string)after["authority"]!["sha256"]!, ca.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256));
        Assert.Contains("certificate.created", (await admin.GetAsync("/audit").Ok()).Text);

        // Der Schritt der Einrichtung ist erst fertig, wenn auch die Adressen eingetragen sind; Personen fehlen noch.
        Assert.Equal("open", await StepAsync(admin, "access"));
        await admin.PutAsync("/settings/operations.general", new { version = 1, value = new { officeUrl = "https://schleuse.example:9341", plantUrl = "https://schleuse.example:9342" } }).Ok();
        Assert.Equal("done", await StepAsync(admin, "access"));
        Assert.Equal("open", await StepAsync(admin, "people"));
        await server.CreatePersonAsync("lena", [Side.Office, Side.Plant]);
        Assert.Equal("done", await StepAsync(admin, "people"));

        var reader = await server.SignInWithAsync(Permissions.OperationsSystem);
        await reader.GetAsync("/operations/access").Ok();
        await reader.PostAsync("/operations/access/certificate", new { names = new[] { "x.example" } }).Fails(CommonErrors.Forbidden);
        await admin.PostAsync("/operations/access/certificate", new { names = new[] { "schleuse.example", "x.example" } }).Fails(SecurityErrors.NameNotCovered);

        await server.RestartAsync(o => o with { AccessNames = ["schleuse.example"] });
        await (await server.SignInAsync()).PostAsync("/operations/access/certificate", new { names = new[] { "x.example" } }).Fails(SecurityErrors.CertificateConfigured);
    }

    [Fact]
    public async Task A_backup_brings_the_authority_back()
    {
        await using var server = await StartAsync();
        server.Get<ClientAuthority>().Create(["schleuse.example"]);
        var thumbprint = server.Get<ClientAuthority>().Authority()!.Thumbprint;
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        using var other = new TempFolder();
        var options = server.Options with { DataFolder = other.Path };
        await BackupService.RestoreAsync(file, new DataFolder(other.Path), ServerHost.Modules, options, new Clock(server.Time));
        await using var services = ServerHost.BuildServices(options);
        var restored = services.GetRequiredService<ClientAuthority>();
        restored.Refresh();
        Assert.Equal(thumbprint, restored.Authority()!.Thumbprint);
        Assert.Equal(["schleuse.example"], restored.Current!.Names);
    }

    private static async Task<string> StepAsync(TestClient admin, string id) => (string)(await admin.GetAsync("/setup/steps").Ok())["items"]!.AsArray().Single(s => (string)s!["id"]! == id)!["state"]!;

    /// <summary>Wie ausgeliefert mit https an Büro und Anlage; der Testserver bindet nichts.</summary>
    private static Task<WindfangFixture> StartAsync(Func<WindfangOptions, WindfangOptions>? configure = null) =>
        WindfangFixture.StartAsync(configure: o => (configure ?? (x => x))(o with { OfficeUrls = [WindfangOptions.DefaultOfficeUrl], PlantUrls = [WindfangOptions.DefaultPlantUrl] }));

    private static async Task SetUpAsync(WebApplication app)
    {
        await app.Services.GetRequiredService<SetupService>().CompleteAsync(new SetupInput
        {
            Code = app.Services.GetRequiredService<ServerStart>().SetupCode, InstanceName = "Test", Language = "de", TimeZone = "Europe/Berlin",
            Admin = new SetupAdmin { UserName = "admin", DisplayName = "Anna Admin", Password = WindfangFixture.Password },
        }, new ClientInfo("127.0.0.1", null, Side.Management));
    }

    private static async Task<string> SideAsync(HttpClient client, string address) => (string)(await client.GetFromJsonAsync<JsonObject>(address + "/api/v1/info"))!["side"]!;

    private static HttpClient Trusting(X509Certificate2 authority) => new(new SocketsHttpHandler
    {
        SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, certificate, _, errors) => (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0 && Trusted((X509Certificate2)certificate!, authority, DateTimeOffset.UtcNow) },
    });

    private static bool Trusted(X509Certificate2 certificate, X509Certificate2 authority, DateTimeOffset at)
    {
        using var chain = new X509Chain { ChainPolicy = { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck, VerificationTime = at.UtcDateTime } };
        chain.ChainPolicy.CustomTrustStore.Add(authority);
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(certificate);
    }
}
