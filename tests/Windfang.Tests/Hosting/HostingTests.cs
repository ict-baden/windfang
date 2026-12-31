// SPDX-License-Identifier: MIT
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>Kopfzeilen, Herkunft, Proxys, Größen, Konfiguration, Protokoll, Beschreibung der API.</summary>
public sealed class HostingTests
{
    [Fact]
    public async Task Every_answer_carries_the_security_headers()
    {
        await using var server = await WindfangFixture.StartAsync();
        var client = server.Anonymous();
        foreach (var path in new[] { "/info", "/users", "/gibtesnicht", "~/i18n/index.json", "~/gibtesnicht", "~/health/live" })
        {
            var answer = await client.GetAsync(path);
            Assert.StartsWith("default-src 'none'", answer.Headers["Content-Security-Policy"]);
            Assert.DoesNotContain("unsafe", answer.Headers["Content-Security-Policy"]);
            Assert.Equal(("nosniff", "no-referrer", "DENY"), (answer.Headers["X-Content-Type-Options"], answer.Headers["Referrer-Policy"], answer.Headers["X-Frame-Options"]));
            Assert.False(answer.Headers.ContainsKey("Server"));
        }
        Assert.Equal("no-store", (await client.GetAsync("/info")).Headers["Cache-Control"]);
    }

    [Fact]
    public async Task The_configured_public_address_counts_as_own_origin()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/groups", new { name = "a" }, ("Origin", "http://localhost")).Ok();
        await admin.PostAsync("/groups", new { name = "b" }, ("Origin", "https://schleuse.example")).Fails(CommonErrors.CrossSite);
        await admin.PostAsync("/groups", new { name = "b" }, ("Origin", "null")).Fails(CommonErrors.CrossSite);
        await admin.PutAsync("/settings/operations.general", new { version = 1, value = new { publicUrl = "https://schleuse.example/" } }).Ok();
        await admin.PostAsync("/groups", new { name = "b" }, ("Origin", "https://schleuse.example")).Ok();
        await admin.PostAsync("/groups", new { name = "c" }, ("Origin", "https://schleuse.example.org")).Fails(CommonErrors.CrossSite);
    }

    [Fact]
    public async Task Proxy_headers_count_only_from_listed_addresses()
    {
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { TrustedProxies = ["10.0.0.1", "10.5.0.0/16"], ProxyHops = 2 });
        (string, string)[] headers = [("X-Forwarded-For", "203.0.113.7"), ("X-Forwarded-Proto", "https")];
        var body = new { userName = "admin", password = WindfangFixture.Password };
        var proxied = await server.Anonymous("10.0.0.1").PostAsync("/session", body, headers).Ok();
        Assert.Contains("secure", proxied.Headers["Set-Cookie"], StringComparison.OrdinalIgnoreCase);
        var liar = await server.Anonymous("10.0.0.2").PostAsync("/session", body, headers).Ok();
        Assert.DoesNotContain("secure", liar.Headers["Set-Cookie"], StringComparison.OrdinalIgnoreCase);
        var chain = await server.Anonymous("10.0.0.1").PostAsync("/session", body, ("X-Forwarded-For", "1.1.1.1, 203.0.113.8, 10.5.3.3")).Ok();
        var admin = await server.SignInAsync();
        var addresses = (await admin.GetAsync("/audit?filter.action=session.created").Ok())["items"]!.AsArray().Select(i => (string)i!["actor"]!["address"]!);
        Assert.Equal(["10.0.0.2", "127.0.0.1", "203.0.113.7", "203.0.113.8"], addresses.Distinct().Order());
        chain.IsOk();
    }

    [Fact]
    public async Task Only_the_entry_of_the_nearest_proxy_counts()
    {
        // Ein Netz als Proxy: Wer selbst darin sitzt, darf sich über den echten Proxy keine andere Adresse geben.
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { TrustedProxies = ["10.0.0.0/8"] });
        var body = new { userName = "admin", password = WindfangFixture.Password };
        await server.Anonymous("10.0.0.1").PostAsync("/session", body, ("X-Forwarded-For", "203.0.113.99, 10.7.7.7")).Ok();
        var admin = await server.SignInAsync();
        var addresses = (await admin.GetAsync("/audit?filter.action=session.created").Ok())["items"]!.AsArray().Select(i => (string)i!["actor"]!["address"]!);
        Assert.Equal(["10.7.7.7", "127.0.0.1"], addresses.Distinct().Order());
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task A_forwarded_loopback_address_never_counts_as_local(string forged)
    {
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { TrustedProxies = ["10.0.0.1"] });
        var local = await server.Anonymous("127.0.0.1").GetAsync("~/metrics");
        Assert.Equal(HttpStatusCode.OK, local.Status);
        var proxied = await server.Anonymous("10.0.0.1").GetAsync("~/metrics", ("X-Forwarded-For", forged));
        Assert.NotEqual(HttpStatusCode.OK, proxied.Status);
        // Auch ein Proxy auf demselben Rechner macht aus seinen Besuchern keine örtlichen.
        await server.RestartAsync(o => o with { TrustedProxies = ["127.0.0.1"] });
        Assert.NotEqual(HttpStatusCode.OK, (await server.Anonymous("127.0.0.1").GetAsync("~/metrics", ("X-Forwarded-For", forged))).Status);
    }

    [Fact]
    public async Task Unknown_host_names_are_refused()
    {
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { AllowedHosts = ["schleuse.intern", "*.werk.example"] });
        var client = server.Anonymous();
        // Eine fremde Seite, deren Name plötzlich auf diesen Server zeigt, wäre für den Browser „dieselbe Herkunft“.
        await client.GetAsync("/info", ("Host", "rebind.example")).Fails(CommonErrors.UnknownHost);
        await client.PostAsync("/session", new { userName = "admin", password = WindfangFixture.Password }, ("Host", "rebind.example"), ("Origin", "http://rebind.example")).Fails(CommonErrors.UnknownHost);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("~/", ("Host", "rebind.example"))).Status);
        foreach (var host in new[] { "localhost", "127.0.0.1:9340", "192.168.7.5", "[::1]:9340", "schleuse.intern:8080", "SCHLEUSE.intern", "halle.werk.example", Environment.MachineName }) await client.GetAsync("/info", ("Host", host)).Ok();
        foreach (var host in new[] { "werk.example", "schleuse.intern.evil.example", "xwerk.example" }) await client.GetAsync("/info", ("Host", host)).Fails(CommonErrors.UnknownHost);

        await client.GetAsync("/info", ("Host", "schleuse.example")).Fails(CommonErrors.UnknownHost);
        var admin = await server.SignInAsync();
        await admin.PutAsync("/settings/operations.general", new { version = 1, value = new { publicUrl = "https://schleuse.example/" } }).Ok();
        await client.GetAsync("/info", ("Host", "schleuse.example")).Ok();
    }

    [Fact]
    public async Task Browsers_are_told_to_stay_on_https_only_over_https()
    {
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { TrustedProxies = ["10.0.0.1"] });
        var proxied = server.Anonymous("10.0.0.1");
        Assert.Equal("max-age=15552000", (await proxied.GetAsync("/info", ("X-Forwarded-Proto", "https"), ("X-Forwarded-For", "10.1.1.1")).Ok()).Headers["Strict-Transport-Security"]);
        Assert.False((await proxied.GetAsync("/info").Ok()).Headers.ContainsKey("Strict-Transport-Security"));
        await server.RestartAsync(o => o with { Https = o.Https with { Hsts = false } });
        Assert.False((await server.Anonymous("10.0.0.1").GetAsync("/info", ("X-Forwarded-Proto", "https"), ("X-Forwarded-For", "10.1.1.1")).Ok()).Headers.ContainsKey("Strict-Transport-Security"));
    }

    [Fact]
    public async Task Large_bodies_are_refused_before_they_are_read()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/groups", new { name = new string('x', 1_100_000) }).Fails(CommonErrors.TooLarge);
    }

    [Fact]
    public async Task Answers_are_compressed_on_request()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var plain = await admin.GetAsync("/permissions").Ok();
        var packed = await admin.GetAsync("/permissions", ("Accept-Encoding", "br")).Ok();
        Assert.Equal("br", packed.Headers["Content-Encoding"]);
        Assert.True(packed.Text.Length < plain.Text.Length / 3);
    }

    [Fact]
    public async Task The_api_description_is_complete_and_english()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.Anonymous().GetAsync("/openapi.json").Fails(SecurityErrors.SignInRequired);
        var document = await (await server.SignInAsync()).GetAsync("/openapi.json").Ok();
        var paths = document["paths"]!.AsObject();
        Assert.True(paths.Count > 40);
        var operations = paths.SelectMany(p => p.Value!.AsObject().Select(o => (Path: p.Key, Method: o.Key, Operation: o.Value!.AsObject()))).ToList();
        Assert.All(operations, o => Assert.True(o.Operation.ContainsKey("summary") && o.Operation["tags"]!.AsArray().Count == 1, $"{o.Method} {o.Path}"));
        Assert.DoesNotMatch("[äöüßÄÖÜ]", document.Text);
        var group = document["components"]!["schemas"]!["GroupInput"]!["properties"]!.AsObject();
        Assert.Contains("string", group["name"]!["type"]!.ToJsonString()); // Optional<T> erscheint als T
        Assert.Equal("string", (string)group["memberIds"]!["items"]!["type"]!);
        Assert.Contains("Error", document["components"]!["schemas"]!.AsObject().Select(s => s.Key));
    }

    [Fact]
    public async Task Text_files_list_themselves()
    {
        await using var server = await WindfangFixture.StartAsync();
        var index = await server.Anonymous().GetAsync("~/i18n/index.json").Ok();
        Assert.IsType<JsonArray>(index["modules"]);
        Assert.NotEmpty(index["modules"]!.AsArray());
        foreach (var module in index["modules"]!.AsArray())
            foreach (var language in ProductInfo.Languages) await server.Anonymous().GetAsync($"~/i18n/{module}.{language}.json").Ok();
        var notices = (await (await server.SignInAsync()).GetAsync("/third-party-notices").Ok()).Text;
        Assert.Contains("Dapper 2.1.100", notices);
    }

    [Fact]
    public async Task Two_servers_never_share_a_data_folder()
    {
        await using var server = await WindfangFixture.StartAsync();
        await using var second = ServerHost.Build(server.Options with { Urls = ["http://127.0.0.1:0"] });
        Assert.Contains("Datenordner", (await Assert.ThrowsAsync<ConfigurationException>(() => second.StartAsync())).Message);
    }

    [Fact]
    public void Configuration_comes_from_file_environment_and_command_line_in_this_order()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(Configuration.FileName), """
            { // Kommentare sind erlaubt
              "urls": ["http://127.0.0.1:1000", "http://127.0.0.1:1001"],
              "database": { "connectionString": "Host=a" },
              "log": { "level": "debug", "retainDays": 5 },
              "trustedProxies": ["10.0.0.0/8"],
            }
            """);
        var environment = new Dictionary<string, string> { ["WINDFANG_LOG_LEVEL"] = "error", ["WINDFANG_URLS"] = "http://127.0.0.1:2000", ["WINDFANG_METRICS"] = "false" };
        var options = Configuration.Load(folder.Path, new Dictionary<string, string> { ["urls"] = "http://127.0.0.1:3000" }, environment.GetValueOrDefault);
        Assert.Equal(["http://127.0.0.1:3000"], options.Urls);
        Assert.Equal((DatabaseKind.PostgreSql, "error", 5, false), (options.Database.Kind, options.Log.Level, options.Log.RetainDays, options.Metrics));
        Assert.Equal(["10.0.0.0/8"], options.TrustedProxies);
        Assert.Equal(folder.Path, Configuration.Load(null, new Dictionary<string, string>(), n => n == "WINDFANG_DATA" ? folder.Path : null).DataFolder);
    }

    [Theory]
    [InlineData("""{ "url": "http://127.0.0.1:1" }""", "url")]
    [InlineData("""{ "log": { "level": "laut" } }""", "log.level")]
    [InlineData("""{ "urls": "127.0.0.1" }""", "urls")]
    [InlineData("""{ "urls": "ftp://127.0.0.1" }""", "urls")]
    [InlineData("""{ "trustedProxies": ["proxy.example"] }""", "trustedProxies")]
    [InlineData("""{ "trustedProxies": ["10.0.0.1"], "proxyHops": 0 }""", "proxyHops")]
    [InlineData("""{ "allowedHosts": ["http://schleuse.example"] }""", "allowedHosts")]
    [InlineData("""{ "maxRequestMegabytes": 0 }""", "maxRequestMegabytes")]
    [InlineData("""{ "masterKey": "x" }""", "masterKey")]
    [InlineData("""{ "urls": """, "JSON")]
    public void Wrong_configuration_names_the_place(string json, string place)
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File(Configuration.FileName), json);
        Assert.Contains(place, Assert.Throws<ConfigurationException>(() => Configuration.Load(folder.Path, new Dictionary<string, string>(), _ => null)).Message);
    }

    [Theory]
    [InlineData("http://127.0.0.1:9340", true)]
    [InlineData("http://localhost:1", true)]
    [InlineData("http://[::1]:1", true)]
    [InlineData("http://*:9340", false)]
    [InlineData("http://0.0.0.0:9340", false)]
    [InlineData("http://192.168.1.4:9340", false)]
    public void Own_machine_only_is_recognised(string url, bool own) => Assert.Equal(own, new WindfangOptions { DataFolder = "x", Urls = [url] }.LoopbackOnly);

    [Fact]
    public void The_log_rotates_cleans_up_and_cannot_be_forged()
    {
        using var folder = new TempFolder();
        File.WriteAllText(folder.File("windfang-2020-01-01.log"), "alt");
        File.WriteAllText(folder.File("fremd.log"), "bleibt");
        var time = new ShiftedTime();
        using (var provider = new FileLogProvider(folder.Path, retainDays: 3, maxBytes: 600, time))
        {
            var log = provider.CreateLogger("Test");
            log.LogInformation("Name: {Name}", "Anna\r\n2026-01-01 00:00:00.000 +00:00 ERR gefälscht");
            for (var i = 0; i < 10; i++) log.LogWarning(new InvalidOperationException("Grund"), "Zeile {Number} {Text}", i, new string('x', 60));
        }
        var files = Directory.GetFiles(folder.Path, "windfang-*.log").Order().ToList();
        Assert.True(files.Count >= 2);
        Assert.All(files, f => Assert.True(new FileInfo(f).Length <= 600));
        Assert.DoesNotContain(files, f => f.Contains("2020"));
        Assert.True(File.Exists(folder.File("fremd.log")));
        var lines = files.SelectMany(f => File.ReadAllLines(f)).ToList();
        Assert.Contains(lines, l => l.StartsWith("    2026-01-01", StringComparison.Ordinal));
        Assert.Equal(11, lines.Count(l => !l.StartsWith(' ')));
    }

    [Fact]
    public void Private_files_are_private()
    {
        using var folder = new TempFolder();
        var path = folder.File("geheim");
        DataFolder.WritePrivateFile(path, Encoding.UTF8.GetBytes("eins und mehr"));
        DataFolder.WritePrivateFile(path, Encoding.UTF8.GetBytes("zwei"));
        Assert.Equal("zwei", File.ReadAllText(path));
        if (OperatingSystem.IsWindows())
        {
            foreach (System.Security.AccessControl.FileSystemAccessRule rule in new FileInfo(path).GetAccessControl().GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)))
            {
                Assert.DoesNotContain(rule.IdentityReference.Value, new[] { "S-1-1-0", "S-1-5-11", "S-1-5-32-545" }); // jeder, angemeldete Benutzer, Benutzer
            }
        }
        else
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }
    }
}
