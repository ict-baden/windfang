// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Benutzer, Gruppen, Rollen und die Regeln, wer wem was geben darf.</summary>
public sealed class AccountTests
{
    [DbTheory]
    public async Task Users_groups_and_roles_through_the_api(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var role = await admin.PostAsync("/roles", new { name = "Leitstand", permissions = new[] { "routes.manage" } }).Ok(HttpStatusCode.Created);
        Assert.Equal($"/api/v1/roles/{role["id"]}", role.Headers["Location"]);
        Assert.Equal("\"1\"", role.Headers["ETag"]);
        Assert.Equal(["routes.view", "routes.manage"], role["permissions"]!.AsArray().Select(r => (string)r!)); // setzt „sehen“ voraus
        var group = await admin.PostAsync("/groups", new { name = "Schicht 1", roleIds = new[] { (string)role["id"]! } }).Ok(HttpStatusCode.Created);
        var user = await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "lena", displayName = "Lena Mai", email = "lena@example.com", password = WindfangFixture.Password, groupIds = new[] { (string)group["id"]! } }).Ok(HttpStatusCode.Created);
        var path = $"/users/{user["id"]}";

        await admin.PatchAsync(path, new { displayName = "x" }).Fails(CommonErrors.VersionRequired);
        await admin.PatchAsync(path, new { displayName = "x" }, ("If-Match", "\"7\"")).Fails(CommonErrors.Changed);
        var changed = await admin.PatchAsync(path, new { displayName = "Lena Maier", description = "Frühschicht" }, ("If-Match", "\"1\"")).Ok();
        Assert.Equal(2, (int)changed["version"]!);
        Assert.Equal("Anna Admin", (string)changed["updatedBy"]!["name"]!);
        Assert.Equal(2, (int)(await admin.PatchAsync(path, new { version = 2, displayName = "Lena Maier" }).Ok())["version"]!); // nichts geändert

        await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "LENA", password = WindfangFixture.Password }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/groups", new { name = " schicht  1" }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/roles", new { name = "LEITSTAND" }).Fails(CommonErrors.NameTaken);
        await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "x", password = WindfangFixture.Password, roleIds = new[] { "fehlt" } }).Fails(CommonErrors.Invalid);

        var access = await admin.GetAsync($"{path}/access").Ok();
        var origin = access["roles"]!.AsArray().Single()!;
        Assert.False((bool)origin["direct"]!);
        Assert.Equal("Schicht 1", (string)origin["viaGroups"]![0]!["name"]!);
        Assert.Contains("routes.manage", access["permissions"]!.AsArray().Select(p => (string)p!["key"]!));

        Assert.Equal("lena", (string)(await admin.GetAsync($"/users?filter.role={role["id"]}").Ok())["items"]![0]!["userName"]!);
        Assert.Equal("lena", (string)(await admin.GetAsync($"/users?filter.group={group["id"]}&q=maier früh").Ok())["items"]![0]!["userName"]!);
        var report = await admin.GetAsync("/users/report?format=csv&language=en").Ok();
        Assert.Contains("lena,Lena Maier,local", report.Text);
        Assert.Contains("Schicht 1", report.Text);
        Assert.Contains("Lena Maier", Common.XlsxTests.SheetOf((await admin.GetAsync("/users/report?format=xlsx&language=en").Ok()).Bytes));

        await admin.PostAsync("/users/bulk", new { action = "zaubern", ids = new[] { (string)user["id"]! } }).Fails(CommonErrors.Invalid);
        var bulk = (await admin.PostAsync("/users/bulk", new { action = "lock", ids = new[] { (string)user["id"]!, "fehlt", server.AdminId } }).Ok())["results"]!.AsArray();
        Assert.Equal([null, "WFG-1004", "WFG-1031"], bulk.Select(b => (string?)b!["error"]?["code"]));

        await admin.DeleteAsync($"/groups/{group["id"]}", ("If-Match", "\"1\"")).Ok(HttpStatusCode.NoContent);
        await admin.DeleteAsync($"/roles/{role["id"]}", ("If-Match", "\"1\"")).Ok(HttpStatusCode.NoContent);
        await admin.DeleteAsync(path, ("If-Match", "\"3\"")).Ok(HttpStatusCode.NoContent);
        await admin.GetAsync(path).Fails(CommonErrors.NotFound);
        Assert.Contains("lena", (await admin.GetAsync("/audit?filter.action=user.deleted").Ok()).Text);
    }

    [DbTheory]
    public async Task There_is_always_an_administrator(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var (users, roles, groups) = (server.Get<UserService>(), server.Get<RoleService>(), server.Get<GroupService>());
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        var admin = await users.GetAsync(server.System, server.AdminId);
        Assert.True(admin.LastAdministrator);
        var none = new Optional<IReadOnlyList<string>>([], true);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { RoleIds = none }, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { Status = "locked" }, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await users.DeleteAsync(server.System, admin.Id, admin.Version).Throws(SecurityErrors.LastAdministrator);
        await roles.RemoveMemberAsync(server.System, role, new MemberRef(PrincipalKind.User, admin.Id)).Throws(SecurityErrors.LastAdministrator);
        await roles.UpdateAsync(server.System, role, new RoleInput { Status = "disabled" }, 1).Throws(SecurityErrors.AdministratorFixed);
        await roles.DeleteAsync(server.System, role, 1).Throws(SecurityErrors.RoleBuiltIn);

        // Administrator nur noch über eine Gruppe: Auch deren Änderungen sind geschützt.
        var group = await groups.CreateAsync(server.System, new GroupInput { Name = "IT", MemberIds = new Optional<IReadOnlyList<string>>([admin.Id], true), RoleIds = new Optional<IReadOnlyList<string>>([role], true) });
        admin = await users.GetAsync(server.System, admin.Id);
        await users.UpdateAsync(server.System, admin.Id, new UserUpdate { RoleIds = none }, admin.Version);
        await groups.UpdateAsync(server.System, group.Id, new GroupInput { Status = "disabled" }, group.Version).Throws(SecurityErrors.LastAdministrator);
        await groups.RemoveMemberAsync(server.System, group.Id, admin.Id).Throws(SecurityErrors.LastAdministrator);
        await groups.DeleteAsync(server.System, group.Id, group.Version).Throws(SecurityErrors.LastAdministrator);
        Assert.True((await server.Get<IAccessFactory>().ForUserAsync(admin.Id, Side.Management))!.IsAdministrator);
    }

    [DbTheory]
    public async Task Two_administrators_cannot_remove_each_other_at_the_same_time(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var users = server.Get<UserService>();
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        for (var round = 0; round < 5; round++)
        {
            var one = await users.GetAsync(server.System, server.AdminId);
            var two = await users.CreateAsync(server.System, new UserCreate { Sides = [Side.Management], UserName = $"zwei{round}", Password = WindfangFixture.Password, RoleIds = [role] });
            var results = await Task.WhenAll(new[] { one, two }.Select(u => Task.Run(async () =>
            {
                try
                {
                    await users.UpdateAsync(server.System, u.Id, new UserUpdate { RoleIds = new Optional<IReadOnlyList<string>>([], true) }, u.Version);
                    return null;
                }
                catch (ApiException ex)
                {
                    return ex.Code;
                }
            })));
            Assert.Equal([null, SecurityErrors.LastAdministrator.Code], results.Order());
            one = await users.GetAsync(server.System, one.Id);
            if (one.Roles.Count == 0) await users.UpdateAsync(server.System, one.Id, new UserUpdate { RoleIds = new Optional<IReadOnlyList<string>>([role], true) }, one.Version);
            two = await users.GetAsync(server.System, two.Id);
            await users.DeleteAsync(server.System, two.Id, two.Version);
        }
    }

    [DbTheory]
    public async Task Nobody_gives_or_takes_more_than_he_has(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var keeper = await server.SignInWithAsync(Permissions.UsersManage, Permissions.RolesManage, Permissions.ApiClientsManage, Permissions.RoutesView);
        var administrator = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        var self = (string)(await keeper.GetAsync("/me").Ok())["id"]!;

        await keeper.PostAsync("/users", new { sides = new[] { "management" }, userName = "x1", password = WindfangFixture.Password, roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/groups", new { name = "x2", roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/api-clients", new { side = "management", name = "x3", roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/roles", new { name = "x4", permissions = new[] { "operations.system" } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync($"/roles/{administrator}/members", new { members = new[] { new { kind = "user", id = self } } }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync($"/roles/{administrator}/duplicate", new { name = "Kopie" }).Fails(SecurityErrors.CannotGrant);
        await keeper.PutAsync($"/users/{server.AdminId}/password", new { password = "Uebernahme-1234" }).Fails(SecurityErrors.CannotGrant);
        await keeper.DeleteAsync($"/users/{server.AdminId}", ("If-Match", "\"1\"")).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/roles", new { name = "x6", permissions = new[] { "routes.view", "users.view" } }).Ok();

        // Über eine Gruppe mit mehr Rechten geht es auch nicht.
        var group = await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "IT", RoleIds = new Optional<IReadOnlyList<string>>([administrator], true) });
        await keeper.PostAsync($"/groups/{group.Id}/members", new { ids = new[] { self } }).Fails(SecurityErrors.CannotGrant);
        Assert.False((bool)(await keeper.GetAsync("/me").Ok())["administrator"]!);
    }

    [DbTheory]
    public async Task Built_in_roles_exist_can_be_changed_and_keep_their_state(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var list = (await admin.GetAsync("/roles").Ok())["items"]!.AsArray();
        Assert.Equal(BuiltInRoles.All.Order(), list.Select(r => (string)r!["builtIn"]!).Order());
        var id = await server.BuiltInRoleAsync(BuiltInRoles.Viewer);
        var role = await admin.PatchAsync($"/roles/{id}", new { version = 1, name = "Gast", permissions = new[] { "routes.view" } }).Ok();
        Assert.Null((string?)role["nameKey"]);
        await admin.DeleteAsync($"/roles/{id}", ("If-Match", "\"2\"")).Fails(SecurityErrors.RoleBuiltIn);
        await server.RestartAsync();
        var again = await (await server.SignInAsync()).GetAsync($"/roles/{id}").Ok();
        Assert.Equal("Gast", (string)again["name"]!);
        Assert.Equal(["routes.view"], again["permissions"]!.AsArray().Select(p => (string)p!));
    }

    [DbTheory]
    public async Task Roles_are_searched_and_sorted_by_the_name_in_the_language_of_the_reader(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/roles", new { name = "Buchhaltung" }).Ok();
        foreach (var language in ProductInfo.Languages)
        {
            var texts = server.Get<ITexts>();
            string Shown(System.Text.Json.Nodes.JsonNode role) => (string?)role["nameKey"] is { } key ? texts.Get(language, key) : (string)role["name"]!;
            var all = (await admin.GetAsync("/roles?limit=2", ("Accept-Language", language)).Ok());
            var names = all["items"]!.AsArray().Select(r => Shown(r!)).ToList();
            while ((string?)all["next"] is { } next)
            {
                all = await admin.GetAsync($"/roles?limit=2&cursor={Uri.EscapeDataString(next)}", ("Accept-Language", language)).Ok();
                names.AddRange(all["items"]!.AsArray().Select(r => Shown(r!)));
            }
            Assert.Equal(BuiltInRoles.All.Count + 1, names.Count);
            Assert.Equal(names.OrderBy(NameKey.Of, StringComparer.Ordinal), names);
            var viewer = texts.Get(language, "security.role.viewer");
            var found = (await admin.GetAsync($"/roles?q={Uri.EscapeDataString(viewer)}", ("Accept-Language", language)).Ok())["items"]!.AsArray();
            Assert.Contains(found, r => (string?)r!["builtIn"] == "viewer");
            Assert.All(found, r => Assert.Contains(viewer, Shown(r!), StringComparison.OrdinalIgnoreCase));
        }
    }

    [DbTheory]
    public async Task Only_one_of_two_changes_to_the_same_state_wins(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var groups = server.Get<GroupService>();
        var group = await groups.CreateAsync(server.System, new GroupInput { Name = "Lager" });
        var codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() => CodeOf(() => groups.UpdateAsync(server.System, group.Id, new GroupInput { Description = $"Stand {i}" }, group.Version)))));
        Assert.Equal(1, codes.Count(c => c is null));
        Assert.All(codes.OfType<string>(), c => Assert.Equal(CommonErrors.Changed.Code, c));

        codes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CodeOf(() => groups.CreateAsync(server.System, new GroupInput { Name = "Versand" })))));
        Assert.Equal(1, codes.Count(c => c is null));
        Assert.All(codes.OfType<string>(), c => Assert.Equal(CommonErrors.NameTaken.Code, c));
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
    }

    [DbTheory]
    public async Task Pickers_find_and_resolve_people_and_groups(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var lena = await server.CreateUserAsync("lena");
        await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Lenas Team" });
        var admin = await server.SignInAsync();
        var found = (await admin.GetAsync("/principals?q=lena").Ok())["items"]!.AsArray();
        Assert.Equal(["group", "user"], found.Select(f => (string)f!["kind"]!).Order());
        Assert.Single((await admin.GetAsync("/principals?q=lena&kind=user").Ok())["items"]!.AsArray());
        await admin.GetAsync("/principals?kind=tier").Fails(CommonErrors.BadRequest);
        var resolved = await admin.PostAsync("/principals/resolve", new { names = new[] { "LENA", "lenas team", "niemand" } }).Ok();
        Assert.Equal(2, resolved["found"]!.AsArray().Count);
        Assert.Equal(["niemand"], resolved["missing"]!.AsArray().Select(m => (string)m!));

        var directory = server.Get<IPrincipalDirectory>();
        Assert.Equal("Name lena", (await directory.GetAsync([lena.Id, "fehlt"]))[lena.Id].Name);
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        Assert.Equal([server.AdminId], (await directory.UsersInRolesAsync([role])).Select(u => u.Id));
    }

    [Fact]
    public async Task An_account_can_be_rescued_from_the_console()
    {
        await using var server = await WindfangFixture.StartAsync();
        var users = server.Get<UserService>();
        var user = await server.CreateUserAsync("lena");
        await users.UpdateAsync(server.System, user.Id, new UserUpdate { Status = "locked" }, user.Version);
        await users.ResetFromConsoleAsync("Lena", "Gerettet-Wort-1", makeAdministrator: true);
        var client = await server.SignInAsync("lena", "Gerettet-Wort-1");
        await client.GetAsync("/users").Fails(SecurityErrors.PasswordChangeRequired);
        Assert.Equal(["admin", "lena"], await users.AdministratorNamesAsync());
        await users.ResetFromConsoleAsync("niemand", "Gerettet-Wort-1", false).Throws(CommonErrors.NotFound);
    }

    private static async Task<string?> CodeOf(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (ApiException ex)
        {
            return ex.Code;
        }
    }
}
