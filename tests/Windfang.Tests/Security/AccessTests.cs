// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Einrichtung, API-Zugänge, fremde Anmeldeanbieter, Geheimnisse.</summary>
public sealed class AccessTests
{
    [DbTheory]
    public async Task The_assistant_sets_up_the_server_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartEmptyAsync(kind);
        var client = server.Anonymous();
        var file = Path.Combine(server.Options.DataFolder, SetupService.CodeFile);
        Assert.Equal(server.SetupCode, File.ReadAllText(file).Trim());
        Assert.True((bool)(await client.GetAsync("/info").Ok())["setupRequired"]!);
        var info = await client.GetAsync("/setup", ("Accept-Language", "fr-CA,fr;q=0.9")).Ok();
        Assert.Equal("fr", (string)info["suggested"]!["language"]!);
        Assert.Contains("Europe/Berlin", info["timeZones"]!.AsArray().Select(z => (string)z!));
        Assert.Contains((string)info["suggested"]!["timeZone"]!, info["timeZones"]!.AsArray().Select(z => (string)z!));

        await client.PostAsync("/setup/verify", new { code = "FALSCH" }).Fails(SecurityErrors.SetupCodeWrong);
        await client.PostAsync("/setup/verify", new { code = server.SetupCode!.ToLowerInvariant().Replace("-", " ") }).Ok(HttpStatusCode.NoContent);
        var admin = new { userName = "chef", displayName = "Chefin", password = WindfangFixture.Password };
        await client.PostAsync("/setup", new { code = "FALSCH", instanceName = "Werk", language = "de", timeZone = "Europe/Berlin", admin }).Fails(SecurityErrors.SetupCodeWrong);
        var bad = await client.PostAsync("/setup", new { code = server.SetupCode, instanceName = "", language = "xx", timeZone = "?", publicUrl = "kein link", admin = new { userName = "a/b", password = "kurz" } }).Fails(CommonErrors.Invalid);
        Assert.Equal(["admin.password", "admin.userName", "instanceName", "language", "timeZone"], bad["error"]!["fields"]!.AsObject().Select(f => f.Key).Order());

        var me = await client.PostAsync("/setup", new { code = server.SetupCode, instanceName = "Werk", language = "de", timeZone = "Europe/Berlin", environment = new { kind = "test", name = "Abnahme", color = "#aa3300" }, admin }).Ok();
        Assert.True((bool)me["administrator"]!);
        await client.GetAsync("/users").Ok();
        Assert.False(File.Exists(file));
        await client.PostAsync("/setup", new { code = server.SetupCode, instanceName = "Werk", language = "de", timeZone = "Europe/Berlin", admin }).Fails(SecurityErrors.SetupDone);
        Assert.False((bool)(await client.GetAsync("/setup").Ok())["required"]!);
        Assert.Equal("Abnahme", (string)(await client.GetAsync("/info").Ok())["environment"]!["name"]!);
    }

    [DbTheory]
    public async Task Only_one_of_two_setups_at_once_succeeds(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartEmptyAsync(kind);
        var code = server.SetupCode;
        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() => server.Anonymous().PostAsync("/setup", new
        {
            code, instanceName = "Werk", language = "de", timeZone = "UTC", admin = new { userName = $"chef{i}", password = WindfangFixture.Password },
        }))));
        Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.Status != HttpStatusCode.OK), a => a.Is(SecurityErrors.SetupDone));
    }

    [Fact]
    public async Task Guessing_the_setup_code_is_limited()
    {
        await using var server = await WindfangFixture.StartEmptyAsync();
        var client = server.Anonymous("10.0.0.9");
        for (var i = 0; i < 10; i++) await client.PostAsync("/setup/verify", new { code = $"AAAA-AAAA-{i:0000}" }).Fails(SecurityErrors.SetupCodeWrong);
        await client.PostAsync("/setup/verify", new { code = server.SetupCode }).Fails(CommonErrors.TooManyRequests);
    }

    [Fact]
    public async Task The_server_can_be_set_up_unattended()
    {
        await using var server = await WindfangFixture.StartEmptyAsync(configure: o => o with { Setup = new SetupOptions { AdminUser = "chef", AdminPassword = WindfangFixture.Password, InstanceName = "Werk Nord" } });
        Assert.Null(server.SetupCode);
        var client = await server.SignInAsync("chef");
        Assert.True((bool)(await client.GetAsync("/me").Ok())["passwordChangeRequired"]!);
        Assert.Equal("Werk Nord", (string)(await client.GetAsync("/info").Ok())["instanceName"]!);
        var error = await Assert.ThrowsAsync<ConfigurationException>(() => WindfangFixture.StartEmptyAsync(configure: o => o with { Setup = new SetupOptions { AdminUser = "chef", AdminPassword = "kurz" } }));
        Assert.Contains("admin.password", error.Message);
        Assert.DoesNotContain("kurz", error.Message.Replace("Kurz", "", StringComparison.Ordinal));
    }

    [DbTheory]
    public async Task Api_clients_use_a_key_with_their_roles_only(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var role = await admin.PostAsync("/roles", new { name = "Leser", permissions = new[] { "users.view" } }).Ok();
        var created = await admin.PostAsync("/api-clients", new { side = "management", name = "ERP", roleIds = new[] { (string)role["id"]! }, allowedNetworks = new[] { "10.1.0.0/16", "::1" } }).Ok(HttpStatusCode.Created);
        var key = (string)created["key"]!;
        var id = (string)created["client"]!["id"]!;
        Assert.StartsWith("wfg_", key);
        Assert.DoesNotContain(key, (await admin.GetAsync($"/api-clients/{id}").Ok()).Text);

        var erp = server.Anonymous("10.1.2.3");
        erp.Bearer = key;
        await erp.GetAsync("/users").Ok();
        await erp.PostAsync("/users", new { userName = "x" }).Fails(CommonErrors.Forbidden); // braucht keinen Kopf X-Windfang, aber das Recht
        var me = await erp.GetAsync("/me").Ok();
        Assert.Equal(("apiClient", "ERP"), ((string)me["kind"]!, (string)me["displayName"]!));
        await erp.GetAsync("/me/sessions").Fails(SecurityErrors.BrowserOnly);
        await erp.PostAsync("/session", new { userName = "admin", password = WindfangFixture.Password }).Fails(SecurityErrors.BrowserOnly);

        var elsewhere = server.Anonymous("10.2.0.1");
        elsewhere.Bearer = key;
        await elsewhere.GetAsync("/users").Fails(SecurityErrors.ApiKeyInvalid);
        elsewhere.Bearer = key[..^1] + (key[^1] == 'A' ? 'B' : 'A');
        await elsewhere.GetAsync("/users").Fails(SecurityErrors.ApiKeyInvalid);
        await elsewhere.GetAsync("/info").Fails(SecurityErrors.ApiKeyInvalid); // ein falscher Schlüssel wird nie stillschweigend übergangen
        Assert.Equal(["address", "unknown"], (await admin.GetAsync("/audit?filter.action=session.denied").Ok())["items"]!.AsArray().Select(a => (string)a!["details"]!["reason"]!).Distinct().Order());

        var renewed = await admin.PostAsync($"/api-clients/{id}/keys", new { graceHours = 1 }).Ok();
        await erp.GetAsync("/users").Ok();
        server.Time.Advance(TimeSpan.FromMinutes(50));
        admin = await server.SignInAsync();
        server.Time.Advance(TimeSpan.FromMinutes(11));
        await erp.GetAsync("/users").Fails(SecurityErrors.ApiKeyInvalid);
        erp.Bearer = (string)renewed["key"]!;
        await erp.GetAsync("/users").Ok();
        Assert.NotNull((string?)(await admin.GetAsync($"/api-clients/{id}").Ok())["lastUsedAt"]);

        var client = await admin.GetAsync($"/api-clients/{id}").Ok();
        var soon = Times.Format(server.Time.GetUtcNow().AddMinutes(5));
        var changed = await admin.PatchAsync($"/api-clients/{id}", new { version = (int)client["version"]!, expiresAt = soon }).Ok();
        server.Time.Advance(TimeSpan.FromMinutes(6));
        await erp.GetAsync("/users").Fails(SecurityErrors.ApiKeyInvalid);
        await admin.PatchAsync($"/api-clients/{id}", new { version = (int)changed["version"]!, description = "abgelaufen", expiresAt = soon }).Ok(); // unverändert bleibt es bearbeitbar
        var past = Times.Format(server.Time.GetUtcNow().AddDays(-1));
        Assert.Equal(["common.notInFuture"], (await admin.PostAsync("/api-clients", new { side = "management", name = "Y", expiresAt = past }).Fails(CommonErrors.Invalid)).FieldErrors("expiresAt"));
        await admin.PostAsync("/api-clients", new { side = "management", name = "X", allowedNetworks = new[] { "10.0.0.0/99" }, requestsPerMinute = -1 }).Fails(CommonErrors.Invalid);
    }

    /// <summary>Eine Sitzung aus einer Zeit, als die Uhr vorging, gälte sonst bis zu diesem Datum, weit über ihre Höchstdauer hinaus.</summary>
    [Fact]
    public async Task A_session_with_a_later_date_ends_when_the_clock_is_set_right()
    {
        await using var server = await WindfangFixture.StartAsync();
        server.Time.Advance(TimeSpan.FromDays(40));
        var admin = await server.SignInAsync();
        await admin.GetAsync("/users").Ok();
        server.Time.Advance(TimeSpan.FromDays(-40));
        await admin.GetAsync("/users").Fails(SecurityErrors.SignInRequired);
    }

    [Fact]
    public async Task Api_clients_have_a_request_limit()
    {
        await using var server = await WindfangFixture.StartAsync();
        var created = await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = "ERP", Side = Side.Management, RequestsPerMinute = 5 });
        var client = server.Anonymous();
        client.Bearer = created.Key;
        for (var i = 0; i < 5; i++) await client.GetAsync("/me").Ok();
        var refused = await client.GetAsync("/me").Fails(CommonErrors.TooManyRequests);
        Assert.InRange(int.Parse(refused.Headers["Retry-After"]), 1, 60);
        server.Time.Advance(TimeSpan.FromMinutes(1.1));
        await client.GetAsync("/me").Ok();
    }

    [Theory]
    [InlineData("10.0.0.0/8", "10.9.8.7", true)]
    [InlineData("10.0.0.0/8", "::ffff:10.9.8.7", true)]
    [InlineData("192.168.1.5", "192.168.1.5", true)]
    [InlineData("192.168.1.5", "192.168.1.6", false)]
    [InlineData("2001:db8::/32", "2001:db8:1::1", true)]
    [InlineData("10.0.0.0/8", "2001:db8::1", false)]
    [InlineData("10.0.0.0/8", null, false)]
    [InlineData("0.0.0.0/0", "8.8.8.8", true)]
    public void Networks_compare_addresses(string network, string? address, bool allowed)
    {
        Assert.Equal(allowed, Networks.Allows([network], address));
        Assert.True(Networks.Allows([], address));
        foreach (var bad in new[] { null, "", "10.0.0.0/33", "abc", "10.0.0.0/x" }) Assert.False(Networks.IsValid(bad));
    }

    [DbTheory]
    public async Task A_password_provider_signs_in_and_synchronises(DatabaseKind kind)
    {
        var provider = new TestPasswordProvider();
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.RemoveAll<ILoginProviderSource>().AddSingleton<ILoginProviderSource>(new TestProviders(provider)).AddSingleton<ILoginProviderSource>(new BrokenProviders()));
        await RegisterAsync(server, "test");
        await server.Db.WriteAsync(tx => tx.ExecuteAsync(
            "INSERT INTO security_groups (id, name, name_key, source, external_id, status, created_at, created_by, updated_at, updated_by, version) VALUES ('g1', 'Verzeichnis', 'verzeichnis', 'test', 'cn=lager', 'active', 1, 'system||Test', 1, 'system||Test', 1)"));
        var client = server.Anonymous();
        Assert.Equal("test", (string)(await client.GetAsync("/info").Ok())["login"]!["providers"]![0]!["id"]!);
        await client.PostAsync("/session", new { userName = "erika", password = "falsch", provider = "test" }).Fails(SecurityErrors.InvalidCredentials);
        var me = await client.PostAsync("/session", new { userName = "erika", password = "richtig", provider = "test" }).Ok();
        Assert.Equal(("Erika M", "test", false), ((string)me["displayName"]!, (string)me["source"]!, (bool)me["canChangePassword"]!));
        Assert.Equal("Verzeichnis", (string)me["groups"]![0]!["name"]!);
        await client.PostAsync("/session", new { userName = "erika", password = "richtig" }).Fails(SecurityErrors.InvalidCredentials); // nicht als eigenes Konto

        var id = (string)me["id"]!;
        var users = server.Get<UserService>();
        await users.SetPasswordAsync(server.System, id, new PasswordReset { Password = WindfangFixture.Password }).Throws(SecurityErrors.ExternalAccount);
        var user = await users.GetAsync(server.System, id);
        await users.UpdateAsync(server.System, id, new UserUpdate { DisplayName = "Anders" }, user.Version).Throws(SecurityErrors.ExternalAccount);
        await users.UpdateAsync(server.System, id, new UserUpdate { GroupIds = new Optional<IReadOnlyList<string>>([], true) }, user.Version).Throws(SecurityErrors.ExternalGroup);

        provider.Person = provider.Person with { DisplayName = "Erika Neu", Groups = [] };
        me = await client.PostAsync("/session", new { userName = "erika", password = "richtig", provider = "test" }).Ok();
        Assert.Equal("Erika Neu", (string)me["displayName"]!);
        Assert.Empty(me["groups"]!.AsArray());

        provider.Person = provider.Person with { Subject = "andere", UserName = "admin" };
        await client.PostAsync("/session", new { userName = "admin", password = "richtig", provider = "test" }).Fails(SecurityErrors.AccountConflict); // übernimmt kein eigenes Konto
        provider.Person = provider.Person with { UserName = "neu", CreateUser = false };
        await client.PostAsync("/session", new { userName = "neu", password = "richtig", provider = "test" }).Fails(SecurityErrors.NoAccount);
    }

    [Fact]
    public async Task A_redirect_provider_returns_with_its_state_once()
    {
        await using var server = await WindfangFixture.StartAsync(services: s => s.RemoveAll<ILoginProviderSource>().AddSingleton<ILoginProviderSource>(new TestProviders(new TestRedirectProvider())));
        await RegisterAsync(server, "sso");
        var client = server.Anonymous();
        var start = await client.GetAsync("/session/external/sso");
        Assert.Equal(HttpStatusCode.Redirect, start.Status);
        Assert.Equal("https://login.example/?back=http%3A%2F%2Flocalhost%2Fapi%2Fv1%2Fsession%2Fexternal%2Fsso%2Fcallback", start.Headers["Location"]);
        Assert.DoesNotContain("geheimer-stand", start.Headers["Set-Cookie"]);

        var stranger = await server.Anonymous().GetAsync("/session/external/sso/callback?code=ok").Ok(); // ohne den eigenen Stand
        Assert.Contains("signInError=security.externalSignInFailed", stranger.Text);
        var wrong = await client.GetAsync("/session/external/sso/callback?code=nein").Ok();
        Assert.Contains("signInError=", wrong.Text);
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);

        await client.GetAsync("/session/external/sso");
        var back = await client.GetAsync("/session/external/sso/callback?code=ok", ("Sec-Fetch-Site", "cross-site")).Ok();
        Assert.Contains("url=/\"", back.Text);
        Assert.Equal("Otto", (string)(await client.GetAsync("/me").Ok())["displayName"]!);
        await client.GetAsync("/session/external/gibtesnicht").Fails(CommonErrors.NotFound);
    }

    [Fact]
    public void Secrets_open_only_with_key_and_purpose()
    {
        using var folder = new TempFolder();
        var options = new WindfangOptions { DataFolder = folder.Path };
        var key = MasterKey.Load(options, new DataFolder(folder.Path));
        Assert.True(key.Created);
        var protector = new SecretProtector(key);
        var cipher = protector.Protect("mail", "Größe 1");
        Assert.NotEqual(cipher, protector.Protect("mail", "Größe 1"));
        Assert.Equal("Größe 1", protector.Unprotect("mail", cipher));
        Assert.ThrowsAny<Exception>(() => protector.Unprotect("andere", cipher));
        Assert.ThrowsAny<Exception>(() => protector.Unprotect("mail", cipher[..^4] + "AAAA"));
        Assert.ThrowsAny<Exception>(() => protector.Unprotect("mail", "unsinn"));

        var same = new SecretProtector(MasterKey.Load(options, new DataFolder(folder.Path)));
        Assert.Equal("Größe 1", same.Unprotect("mail", cipher));
        var other = new SecretProtector(MasterKey.Load(options with { MasterKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) }, new DataFolder(folder.Path)));
        Assert.False(other.IsCurrent(cipher));
        Assert.Equal("WFG-7020", Assert.Throws<ApiException>(() => other.Unprotect("mail", cipher)).Code);
        Assert.Throws<ConfigurationException>(() => MasterKey.Load(options with { MasterKey = "kurz" }, new DataFolder(folder.Path)));
    }

    /// <summary>Auf welchen Seiten Konten eines Dienstes gelten, steht immer in der Datenbank.</summary>
    private static Task RegisterAsync(WindfangFixture server, string id) => server.Db.WriteAsync(tx => tx.ExecuteAsync(
        """
        INSERT INTO security_providers (id, name, name_key, kind, enabled, position, create_users, role_ids, sides, settings, created_at, created_by, updated_at, updated_by, version)
        VALUES (@id, @id, @id, 'oidc', 1, 1, 1, '[]', '["management"]', '{}', 1, '', 1, '', 1)
        """, new { id }));

    private sealed class TestProviders(params ILoginProvider[] providers) : ILoginProviderSource
    {
        public Task<IReadOnlyList<ILoginProvider>> GetAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ILoginProvider>>(providers);
    }

    private sealed class BrokenProviders : ILoginProviderSource
    {
        public Task<IReadOnlyList<ILoginProvider>> GetAsync(CancellationToken ct) => throw new InvalidOperationException("Verzeichnis nicht erreichbar");
    }

    private sealed class TestPasswordProvider : IPasswordLoginProvider
    {
        public ExternalIdentity Person { get; set; } = new() { ProviderId = "test", Subject = "s-1", UserName = "erika", DisplayName = "Erika M", Email = "erika@example.com", Groups = ["cn=lager"], CreateUser = true };

        public string Id => "test";

        public string Name => "Verzeichnis";

        public LoginProviderKind Kind => LoginProviderKind.Password;

        public IReadOnlyList<Side> Sides => [Side.Management];

        public Task<ExternalIdentity?> AuthenticateAsync(string userName, string password, CancellationToken ct) => Task.FromResult(password == "richtig" ? Person : null);
    }

    private sealed class TestRedirectProvider : IRedirectLoginProvider
    {
        public string Id => "sso";

        public string Name => "Firmenkonto";

        public LoginProviderKind Kind => LoginProviderKind.Redirect;

        public IReadOnlyList<Side> Sides => [Side.Management];

        public Task<RedirectStart> StartAsync(Uri callback, bool again, CancellationToken ct) => Task.FromResult(new RedirectStart(new Uri($"https://login.example/?back={Uri.EscapeDataString(callback.AbsoluteUri)}"), "geheimer-stand"));

        public Task<ExternalIdentity> CompleteAsync(Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct) =>
            query["code"] == "ok" && state == "geheimer-stand"
                ? Task.FromResult(new ExternalIdentity { ProviderId = "sso", Subject = "o", UserName = "otto", DisplayName = "Otto", CreateUser = true })
                : throw SecurityErrors.ExternalSignInFailed.Error();
    }
}
