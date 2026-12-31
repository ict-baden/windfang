// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Durchprobieren wird gebremst, ohne dass ein Angreifer andere aussperren kann.</summary>
public sealed class GuessingTests
{
    private const string Password = WindfangFixture.Password;

    [DbTheory]
    public async Task Too_many_wrong_passwords_block_the_address_and_not_the_account(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var user = await server.CreateUserAsync("lena");
        var attacker = server.Anonymous("10.0.0.7");
        for (var i = 0; i < 10; i++) await attacker.PostAsync("/session", new { userName = "lena", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        await attacker.PostAsync("/session", new { userName = "lena", password = Password }).Fails(SecurityErrors.InvalidCredentials); // sieht aus wie jeder andere Fehlversuch
        await server.SignInAsync("lena", address: "10.0.0.8"); // die echte Lena sitzt woanders
        var admin = await server.SignInAsync();
        var shown = await admin.GetAsync($"/users/{user.Id}").Ok();
        Assert.Equal("active", (string)shown["status"]!);
        Assert.Equal("10.0.0.7", (string)shown["blockedAddresses"]!.AsArray().Single()!["address"]!);
        Assert.Empty((await admin.GetAsync("/users?filter.status=locked").Ok())["items"]!.AsArray());
        Assert.Contains("10.0.0.7", (await admin.GetAsync("/audit?filter.action=user.locked").Ok()).Text);

        await admin.PostAsync("/users/bulk", new { action = "unlock", ids = new[] { user.Id } }).Ok();
        await attacker.PostAsync("/session", new { userName = "lena", password = Password }).Ok();

        for (var i = 0; i < 10; i++) await attacker.PostAsync("/session", new { userName = "lena", password = "falsch" });
        server.Time.Advance(TimeSpan.FromMinutes(16));
        await attacker.PostAsync("/session", new { userName = "lena", password = Password }).Ok();
    }

    [Fact]
    public async Task Wrong_api_keys_do_not_stop_anyone_from_signing_in()
    {
        await using var server = await WindfangFixture.StartAsync();
        var program = server.Anonymous("10.0.0.5");
        program.Bearer = "wfg_falsch";
        for (var i = 0; i < 20; i++) await program.GetAsync("/me").Fails(SecurityErrors.ApiKeyInvalid);
        await program.GetAsync("/me").Fails(CommonErrors.TooManyRequests);
        await server.SignInAsync(address: "10.0.0.5"); // derselbe Rechner

        var guesser = server.Anonymous("10.0.0.6");
        for (var i = 0; i < 25; i++) await guesser.PostAsync("/session", new { userName = "admin", password = "falsch" });
        var key = (await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = "ERP", Side = Side.Management })).Key;
        var other = server.Anonymous("10.0.0.6");
        other.Bearer = key;
        await other.GetAsync("/me").Ok();
    }

    [Fact]
    public async Task Attempts_are_limited_per_account_and_with_more_room_per_address()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.CreateUserAsync("lena");
        var desk = server.Anonymous("10.0.0.66");
        for (var i = 0; i < 20; i++) await desk.PostAsync("/session", new { userName = "niemand", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        var refused = await desk.PostAsync("/session", new { userName = "NIEMAND ", password = "falsch" }).Fails(CommonErrors.TooManyRequests);
        Assert.InRange(int.Parse(refused.Headers["Retry-After"]), 1, 60);
        await desk.PostAsync("/session", new { userName = "lena", password = Password }).Ok(); // Kollegin am selben Terminal
        for (var i = 0; i < 80; i++) await desk.PostAsync("/session", new { userName = $"name{i}", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        await desk.PostAsync("/session", new { userName = "lena", password = Password }).Fails(CommonErrors.TooManyRequests);
        await server.SignInAsync(address: "10.0.0.67");
        server.Time.Advance(TimeSpan.FromMinutes(1.1));
        for (var i = 0; i < 40; i++) await desk.PostAsync("/session", new { userName = "admin", password = Password }).Ok(); // richtige zählen nicht
    }

    [Fact]
    public async Task One_ipv6_network_counts_as_one_address()
    {
        await using var server = await WindfangFixture.StartAsync();
        for (var i = 1; i <= 20; i++) await server.Anonymous($"2001:db8:1:2::{i:x}").PostAsync("/session", new { userName = "niemand", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        await server.Anonymous("2001:db8:1:2:ffff::1").PostAsync("/session", new { userName = "niemand", password = "falsch" }).Fails(CommonErrors.TooManyRequests);
        await server.Anonymous("2001:db8:1:3::1").PostAsync("/session", new { userName = "niemand", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
    }

    [DbTheory]
    public async Task An_open_session_is_no_way_to_try_passwords(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var user = await server.CreateUserAsync("lena", Permissions.UsersManage);
        var client = await server.SignInAsync("lena");
        for (var i = 0; i < 10; i++) await client.PutAsync("/me/password", new { currentPassword = $"falsch{i}", newPassword = "Neues-Kennwort-1" }).Fails(CommonErrors.Invalid);
        await client.PutAsync("/me/password", new { currentPassword = Password, newPassword = "Neues-Kennwort-1" }).Fails(CommonErrors.TooManyRequests);
        // Der Weg über die Benutzerverwaltung käme ganz ohne das alte Kennwort aus.
        await client.PutAsync($"/users/{user.Id}/password", new { password = "Neues-Kennwort-1" }).Fails(SecurityErrors.NotYourself);
        await server.SignInAsync("lena", address: "10.0.0.1");
    }

    [Theory]
    [InlineData("----")]
    [InlineData("ABCD-1234")]
    [InlineData("------------")]
    public async Task A_setup_code_that_protects_nothing_is_refused_at_the_start(string code)
    {
        var error = await Assert.ThrowsAsync<ConfigurationException>(() => WindfangFixture.StartEmptyAsync(configure: o => o with { Setup = new SetupOptions { Code = code } }));
        Assert.Contains("setup.code", error.Message);
    }

    [Fact]
    public async Task An_empty_setup_code_is_never_right()
    {
        await using var server = await WindfangFixture.StartEmptyAsync(configure: o => o with { Setup = new SetupOptions { Code = "ABCD-EFGH-2345" } });
        var client = server.Anonymous();
        foreach (var code in new[] { null, "", "----", "    " }) await client.PostAsync("/setup/verify", new { code }).Fails(SecurityErrors.SetupCodeWrong);
        await client.PostAsync("/setup/verify", new { code = "abcd efgh 2345" }).Ok();
    }

    [DbTheory]
    public async Task Signing_in_again_ends_the_former_session_of_this_browser(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.CreateUserAsync("lena");
        var client = await server.SignInAsync("lena");
        var stolen = client.SessionKey!;
        await client.PostAsync("/session", new { userName = "admin", password = Password }).Ok();
        await server.Anonymous().GetAsync("/me", ("Cookie", $"{Windfang.Hosting.SessionCookie.Name(Side.Management)}={stolen}")).Fails(SecurityErrors.SignInRequired);
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions")));
    }

    [Fact]
    public async Task Passwords_with_broken_characters_are_an_input_error()
    {
        await using var server = await WindfangFixture.StartAsync();
        const string broken = """{"userName":"NAME","password":"Kennwort-\ufffe-123456"}""";
        await server.Anonymous().PostAsync("/session", broken.Replace("NAME", "admin", StringComparison.Ordinal)).Fails(SecurityErrors.InvalidCredentials);
        await server.Anonymous().PostAsync("/session", broken.Replace("NAME", "niemand", StringComparison.Ordinal)).Fails(SecurityErrors.InvalidCredentials);
        await server.Anonymous().PostAsync("/session", """{"userName":"admin","password":"\ud800"}""").Fails(CommonErrors.BadRequest); // schon kein gültiges JSON
        var admin = await server.SignInAsync();
        Assert.Equal(["security.password.unreadable"], (await admin.PostAsync("/users", broken.Replace("NAME", "neu\",\"sides\":[\"management\"],\"displayName\":\"x", StringComparison.Ordinal)).Fails(CommonErrors.Invalid)).FieldErrors("password"));
    }

    [Fact]
    public async Task Ending_sessions_of_stronger_accounts_needs_their_rights()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var keeper = await server.SignInWithAsync(Permissions.UsersSessions, Permissions.UsersView);
        await keeper.DeleteAsync($"/users/{server.AdminId}/sessions").Fails(SecurityErrors.CannotGrant);
        await admin.GetAsync("/me").Ok();
    }

    [DbTheory]
    public async Task An_event_stream_does_not_use_up_the_requests_of_its_client(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var role = await server.Get<RoleService>().CreateAsync(server.System, new RoleInput { Name = "Leser", Permissions = new Optional<IReadOnlyList<string>>([Permissions.UsersView], true) });
        var created = await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = "Tafel", Side = Side.Management, RequestsPerMinute = 1, RoleIds = new Optional<IReadOnlyList<string>>([role.Id], true) });
        var client = server.Anonymous();
        client.Bearer = created.Key;
        using var stream = await client.EventsAsync("users");
        Assert.Equal(["users"], (await stream.NextAsync("ready"))["topics"]!.AsArray().Select(t => (string)t!));
        await client.GetAsync("/me").Fails(CommonErrors.TooManyRequests);
        for (var i = 0; i < 3; i++)
        {
            await server.CreateUserAsync($"neu{i}"); // ändert Rechte: Die Verbindung prüft sich jedes Mal neu
            Assert.Equal("created", (string)(await stream.NextAsync("users"))["change"]!);
        }
        await server.Get<ApiClientService>().DeleteAsync(server.System, created.Client.Id, created.Client.Version);
        await stream.NextAsync("end");
    }
}
