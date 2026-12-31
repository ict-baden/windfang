// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Anmelden, Sitzungen, Kennwörter, Sperren.</summary>
public sealed class SignInTests
{
    private const string Password = WindfangFixture.Password;

    [DbTheory]
    public async Task Signing_in_starts_a_session_and_signing_out_ends_it(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var client = server.Anonymous();
        Assert.False((bool)(await client.GetAsync("/session").Ok())["authenticated"]!);

        var me = await client.PostAsync("/session", new { userName = "ADMIN ", password = Password }).Ok();
        Assert.Equal("Anna Admin", (string)me["displayName"]!);
        Assert.True((bool)me["administrator"]!);
        Assert.Equal(Permissions.All.Count, me["permissions"]!.AsArray().Count);
        Assert.Contains("httponly", me.Headers["Set-Cookie"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", me.Headers["Set-Cookie"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secure", me.Headers["Set-Cookie"], StringComparison.OrdinalIgnoreCase);
        Assert.True((bool)(await client.GetAsync("/session").Ok())["authenticated"]!);

        var key = client.SessionKey!;
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions WHERE key_hash = @key", new { key })));
        await client.DeleteAsync("/session").Ok(HttpStatusCode.NoContent);
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await client.GetAsync("/me", ("Cookie", $"{Windfang.Hosting.SessionCookie.Name(Side.Management)}={key}")).Fails(SecurityErrors.SignInRequired);
    }

    [DbTheory]
    public async Task Every_reason_for_a_refusal_looks_the_same_from_outside(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var locked = await server.CreateUserAsync("gesperrt");
        await server.Get<UserService>().UpdateAsync(server.System, locked.Id, new UserUpdate { Status = "locked" }, locked.Version);
        var client = server.Anonymous();
        var answers = new List<string>();
        foreach (var (userName, password) in new[] { ("niemand", Password), ("admin", "falsch"), ("gesperrt", Password), ("", ""), ("admin", new string('x', 5000)) })
        {
            answers.Add((await client.PostAsync("/session", new { userName, password }).Fails(SecurityErrors.InvalidCredentials))["error"]!["args"]!.ToJsonString());
        }
        Assert.Single(answers.Distinct());
        Assert.Null(client.SessionKey);
        var admin = await server.SignInAsync();
        var failed = (await admin.GetAsync("/audit?filter.action=session.failed").Ok())["items"]!.AsArray();
        Assert.Equal(["unknown", "unknown", "unknown", "locked", "password"], failed.Select(f => (string)f!["details"]!["reason"]!).OrderByDescending(r => r == "unknown").ThenBy(r => r));
        Assert.DoesNotContain("niemand", string.Concat(failed.Select(f => f!.ToJsonString())));
    }

    [DbTheory]
    public async Task The_last_administrator_is_never_locked_for_good_by_wrong_passwords(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<PasswordSettings>(tx, Actor.System(), s => s with { LockAfterFailures = 3, LockMinutes = 0 }));
        await server.CreateUserAsync("lena");
        foreach (var name in new[] { "admin", "lena" })
        {
            for (var i = 0; i < 3; i++) await server.Anonymous("10.0.0.7").PostAsync("/session", new { userName = name, password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        }
        server.Time.Advance(TimeSpan.FromHours(1));
        await server.SignInAsync();
        await server.Anonymous().PostAsync("/session", new { userName = "lena", password = Password }).Fails(SecurityErrors.InvalidCredentials);
    }

    [DbTheory]
    public async Task Sessions_end_after_idle_time_and_after_the_longest_time(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var client = await server.SignInAsync();
        server.Time.Advance(TimeSpan.FromMinutes(59));
        await client.GetAsync("/me").Ok();
        server.Time.Advance(TimeSpan.FromMinutes(59));
        await client.GetAsync("/me").Ok();
        server.Time.Advance(TimeSpan.FromMinutes(61));
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);

        client = await server.SignInAsync();
        for (var i = 0; i < 12; i++)
        {
            server.Time.Advance(TimeSpan.FromMinutes(59));
            await client.GetAsync("/me").Ok();
        }
        server.Time.Advance(TimeSpan.FromMinutes(13));
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
    }

    [Fact]
    public async Task Background_requests_do_not_keep_a_session_alive()
    {
        await using var server = await WindfangFixture.StartAsync();
        var client = await server.SignInAsync();
        for (var i = 0; i < 2; i++)
        {
            server.Time.Advance(TimeSpan.FromMinutes(29));
            await client.GetAsync("/me", ("X-Windfang-Background", "1")).Ok();
        }
        server.Time.Advance(TimeSpan.FromMinutes(3));
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
    }

    [DbTheory]
    public async Task Sessions_can_be_listed_and_ended(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var user = await server.CreateUserAsync("lena");
        var one = await server.SignInAsync("lena");
        var two = await server.SignInAsync("lena");
        var admin = await server.SignInAsync();

        var own = (await one.GetAsync("/me/sessions").Ok())["items"]!.AsArray();
        Assert.Equal(2, own.Count);
        Assert.Single(own, s => (bool)s!["current"]!);
        var foreign = (await admin.GetAsync("/me/sessions").Ok())["items"]![0]!["id"];
        await one.DeleteAsync($"/me/sessions/{foreign}").Fails(CommonErrors.NotFound);
        Assert.Equal(1, (int)(await one.DeleteAsync("/me/sessions").Ok())["ended"]!);
        await two.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await one.GetAsync("/me").Ok();

        Assert.Equal(2, (await admin.GetAsync("/sessions").Ok())["items"]!.AsArray().Count);
        var id = (await admin.GetAsync($"/users/{user.Id}/sessions").Ok())["items"]![0]!["id"];
        await admin.DeleteAsync($"/sessions/{id}").Ok(HttpStatusCode.NoContent);
        await one.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await admin.DeleteAsync($"/sessions/{id}").Fails(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task Changing_the_own_password_ends_the_other_sessions(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.CreateUserAsync("lena");
        var here = await server.SignInAsync("lena");
        var there = await server.SignInAsync("lena");
        Assert.Equal(["security.password.wrong"], (await here.PutAsync("/me/password", new { currentPassword = "falsch", newPassword = "Neues-Kennwort-1" }).Fails(CommonErrors.Invalid)).FieldErrors("currentPassword"));
        Assert.Equal(["security.password.same"], (await here.PutAsync("/me/password", new { currentPassword = Password, newPassword = Password }).Fails(CommonErrors.Invalid)).FieldErrors("newPassword"));
        Assert.NotEmpty((await here.PutAsync("/me/password", new { currentPassword = Password, newPassword = "kurz" }).Fails(CommonErrors.Invalid)).FieldErrors("newPassword"));
        await here.PutAsync("/me/password", new { currentPassword = Password, newPassword = "Neues-Kennwort-1" }).Ok();
        await here.GetAsync("/me").Ok();
        await there.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await server.Anonymous().PostAsync("/session", new { userName = "lena", password = Password }).Fails(SecurityErrors.InvalidCredentials);
        await server.SignInAsync("lena", "Neues-Kennwort-1");
    }

    [DbTheory]
    public async Task Password_rules_apply_everywhere(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<PasswordSettings>(tx, Actor.System(),
            s => s with { MinLength = 10, RequireMixedCase = true, RequireDigit = true, RequireSymbol = true, HistoryCount = 2, MaxAgeDays = 30 }));
        var admin = await server.SignInAsync();
        foreach (var bad in new[] { "Kurz-1", "nur-klein-buchstaben1", "OhneZiffer-Text", "OhneZeichen123", "xx-Lena.Mai-99", "" })
        {
            Assert.NotEmpty((await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "lena.mai", password = bad }).Fails(CommonErrors.Invalid)).FieldErrors("password"));
        }
        var user = await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "lena.mai", password = "Erstes-Wort-1", passwordChangeRequired = false }).Ok(HttpStatusCode.Created);
        var client = await server.SignInAsync("lena.mai", "Erstes-Wort-1");
        await client.PutAsync("/me/password", new { currentPassword = "Erstes-Wort-1", newPassword = "Zweites-Wort-2" }).Ok();
        Assert.NotEmpty((await client.PutAsync("/me/password", new { currentPassword = "Zweites-Wort-2", newPassword = "Erstes-Wort-1" }).Fails(CommonErrors.Invalid)).FieldErrors("newPassword"));
        await client.PutAsync("/me/password", new { currentPassword = "Zweites-Wort-2", newPassword = "Drittes-Wort-3" }).Ok();
        await client.PutAsync("/me/password", new { currentPassword = "Drittes-Wort-3", newPassword = "Viertes-Wort-4" }).Ok();
        await client.PutAsync("/me/password", new { currentPassword = "Viertes-Wort-4", newPassword = "Erstes-Wort-1" }).Ok(); // alt genug

        server.Time.Advance(TimeSpan.FromDays(31));
        client = await server.SignInAsync("lena.mai", "Erstes-Wort-1");
        await client.GetAsync("/me/sessions").Fails(SecurityErrors.PasswordChangeRequired);
        Assert.True((bool)(await client.GetAsync("/me").Ok())["passwordChangeRequired"]!);
        await client.PutAsync("/me/password", new { currentPassword = "Erstes-Wort-1", newPassword = "Fuenftes-Wort-5" }).Ok();
        await client.GetAsync("/me/sessions").Ok();
        Assert.Equal("lena.mai", (string)user["userName"]!);
    }

    [DbTheory]
    public async Task A_disabled_role_or_deleted_account_takes_effect_at_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var user = await server.CreateUserAsync("lena", Permissions.UsersView);
        var client = await server.SignInAsync("lena");
        await client.GetAsync("/users").Ok();
        var roles = server.Get<RoleService>();
        var role = await roles.GetAsync(server.System, user.Roles[0].Id);
        await roles.UpdateAsync(server.System, role.Id, new RoleInput { Status = "disabled" }, role.Version);
        await client.GetAsync("/users").Fails(CommonErrors.Forbidden);
        await server.Get<UserService>().DeleteAsync(server.System, user.Id, user.Version);
        await client.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
    }

    [DbTheory]
    public async Task Own_profile_and_preferences_can_be_changed(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.CreateUserAsync("lena");
        var client = await server.SignInAsync("lena");
        var me = await client.PatchAsync("/me", new { displayName = "Lena Mai", language = "fr", theme = "dark", timeZone = "Europe/Paris", preferences = new { table = new { users = new[] { "name" } } } }).Ok();
        Assert.Equal(("Lena Mai", "fr", "dark", "Europe/Paris"), ((string)me["displayName"]!, (string)me["language"]!, (string)me["theme"]!, (string)me["timeZone"]!));
        Assert.Equal("name", (string)me["preferences"]!["table"]!["users"]![0]!);
        var bad = await client.PatchAsync("/me", new { displayName = "", language = "xx", theme = "bunt", timeZone = "Mond/Krater" }).Fails(CommonErrors.Invalid);
        Assert.Equal(["displayName", "language", "theme", "timeZone"], bad["error"]!["fields"]!.AsObject().Select(f => f.Key).Order());
        await client.PatchAsync("/me", new { preferences = new { text = new string('x', 200_000) } }).Fails(CommonErrors.Invalid);
        await client.PatchAsync("/me", new { version = 1, theme = "light" }).Fails(CommonErrors.Changed);
    }

    [Fact]
    public async Task Password_hashes_are_salted_and_grow_with_the_setting()
    {
        var weak = new PasswordHasher(1000);
        var hash = await weak.HashAsync("Geheim");
        Assert.NotEqual(hash, await weak.HashAsync("Geheim"));
        var strong = new PasswordHasher(2000);
        Assert.True(await strong.VerifyAsync(hash, "Geheim"));
        Assert.False(await strong.VerifyAsync(hash, "geheim"));
        Assert.True(strong.NeedsRehash(hash));
        Assert.False(weak.NeedsRehash(hash));
        foreach (var bad in new[] { null, "", "x", "pbkdf2-sha256$a$b$c" }) Assert.False(await weak.VerifyAsync(bad, "Geheim"));

        await using var server = await WindfangFixture.StartAsync();
        await server.RestartAsync(o => o with { PasswordIterations = 1500 });
        var before = await Hash();
        await server.SignInAsync();
        Assert.NotEqual(before, await Hash());
        await server.SignInAsync();
        Task<string?> Hash() => server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT password_hash FROM security_users"));
    }

    [Fact]
    public async Task Unused_accounts_are_locked_but_not_the_last_administrator()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<PasswordSettings>(tx, Actor.System(), s => s with { InactiveLockDays = 90 }));
        await server.CreateUserAsync("alt");
        await server.CreateUserAsync("neu");
        server.Time.Advance(TimeSpan.FromDays(60));
        await server.SignInAsync("neu");
        server.Time.Advance(TimeSpan.FromDays(40));
        await server.Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == "security.accounts.inactive").RunAsync(default);
        var states = (await server.Get<UserService>().ListAsync(server.System, new ListQuery())).Items.ToDictionary(u => u.UserName, u => (u.Status, u.LockReason));
        Assert.Equal(("locked", "inactive"), states["alt"]);
        Assert.Equal(("active", null), states["neu"]);
        Assert.Equal(("active", null), states["admin"]);
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
    }
}
