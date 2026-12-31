// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Rechte je Strecke: wo sie gelten, wer sie vergibt, Vertretung, API-Zugänge.</summary>
public sealed class RouteRightsTests
{
    [DbTheory]
    public async Task A_right_counts_only_where_the_route_wants_it(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var role = await RoleAsync(server, "Alles");
        var person = await server.CreatePersonAsync("lena", Sides.All, role);
        var strict = await server.CreateRouteAsync("Streng");
        var open = await server.CreateRouteAsync("Offen", Side.Plant, officeDecides: true);
        foreach (var route in new[] { strict, open }) await server.GrantAsync(route, role, Enum.GetValues<RouteRight>());

        var expected = new Dictionary<(Side, string), RouteRight[]>
        {
            [(Side.Office, strict)] = [RouteRight.Send, RouteRight.View],
            [(Side.Plant, strict)] = [RouteRight.Approve, RouteRight.Inspect, RouteRight.Collect, RouteRight.View, RouteRight.Emergency],
            [(Side.Management, strict)] = [RouteRight.View],
            [(Side.Office, open)] = [RouteRight.Approve, RouteRight.Inspect, RouteRight.Collect, RouteRight.View, RouteRight.Emergency],
            [(Side.Plant, open)] = [RouteRight.Send, RouteRight.Approve, RouteRight.Inspect, RouteRight.View, RouteRight.Emergency],
            [(Side.Management, open)] = [RouteRight.View],
        };
        foreach (var ((side, route), rights) in expected)
        {
            var access = (await server.Get<IAccessFactory>().ForUserAsync(person.Id, side))!;
            Assert.Equal(rights, Enum.GetValues<RouteRight>().Where(r => access.HasOnRoute(route, r)));
            Assert.All(rights, r => Assert.Contains(route, access.RoutesWith(r)));
            Assert.False(access.HasOnRoute("fehlt", RouteRight.View));
        }
        // Der Server selbst liest, gibt aber nichts ab, frei oder heraus.
        Assert.Equal([RouteRight.View], Enum.GetValues<RouteRight>().Where(r => server.System.HasOnRoute(strict, r)));
        Assert.Equal(["collect", "view"], (await (await server.SignInAsync("lena", side: Side.Office)).GetAsync("/me").Ok())["routeRights"]!.AsArray().Select(r => (string)r!).Where(r => r is "collect" or "view"));
    }

    [DbTheory]
    public async Task Api_clients_send_and_collect_but_never_decide(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var role = await RoleAsync(server, "Alles");
        var route = await server.CreateRouteAsync(officeDecides: true);
        await server.GrantAsync(route, role, Enum.GetValues<RouteRight>());
        foreach (var (side, rights) in new[] { (Side.Office, new[] { RouteRight.Send, RouteRight.View }), (Side.Plant, [RouteRight.Collect, RouteRight.View]) })
        {
            var client = (await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = $"Programm {side}", Side = side, RoleIds = new Optional<IReadOnlyList<string>>([role], true) })).Client;
            var access = (await server.Get<IAccessFactory>().ForApiClientAsync(client.Id))!;
            Assert.Equal(rights, Enum.GetValues<RouteRight>().Where(r => access.HasOnRoute(route, r)));
        }
    }

    [DbTheory]
    public async Task Administrators_grant_rights_but_do_not_have_them(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var route = await server.CreateRouteAsync();
        Assert.Empty((await admin.GetAsync("/me").Ok())["routeRights"]!.AsArray());
        var sender = await server.BuiltInRoleAsync(BuiltInRoles.Sender);
        var answer = await admin.PutAsync($"/routes/{route}/roles", new { roles = new[] { new { roleId = sender, rights = new[] { "send", "send" } } } }).Ok();
        Assert.Equal(["send"], answer["items"]!.AsArray().Single(r => (string)r!["roleId"]! == sender)!["rights"]!.AsArray().Select(r => (string)r!));
        Assert.Equal(BuiltInRoles.All.Count, answer["items"]!.AsArray().Count);
        var entry = (await admin.GetAsync("/audit?filter.action=route.rightsChanged").Ok())["items"]![0]!;
        Assert.Equal(("route", route, "Sender"), ((string)entry["target"]!["type"]!, (string)entry["target"]!["id"]!, (string)entry["details"]!["role"]!));
        Assert.Equal(route, (string)(await admin.GetAsync($"/roles/{sender}").Ok())["routes"]![0]!["routeId"]!);

        await admin.GetAsync("/routes/fehlt/roles").Fails(CommonErrors.NotFound);
        await admin.PutAsync($"/routes/{route}/roles", new { roles = new[] { new { roleId = "fehlt", rights = new[] { "send" } } } }).Fails(CommonErrors.Invalid);
        await admin.PutAsync($"/routes/{route}/roles", new { }).Fails(CommonErrors.Invalid);
        await admin.PutAsync($"/routes/{route}/roles", new { roles = new[] { new { roleId = sender, rights = Array.Empty<string>() } } }).Ok();
        Assert.Empty((await admin.GetAsync($"/roles/{sender}").Ok())["routes"]!.AsArray());
    }

    [DbTheory]
    public async Task Others_grant_only_what_they_have_themselves(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var route = await server.CreateRouteAsync();
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        await server.GrantAsync(route, approver, RouteRight.Approve);
        // Die Liste der Rollen zählt beide Arten von Rechten; „0“ allein sähe aus, als dürfe ein Freigeber nichts
        var listed = (await (await server.SignInAsync()).GetAsync("/roles").Ok())["items"]!.AsArray().Single(r => (string)r!["id"]! == approver)!;
        Assert.Equal((0, 1), ((int)listed["permissionCount"]!, (int)listed["routeCount"]!));
        var keeper = await server.SignInWithAsync(Permissions.RoutesManage, Permissions.UsersManage);
        var refused = await keeper.PutAsync($"/routes/{route}/roles", new { roles = new[] { new { roleId = approver, rights = new[] { "approve", "collect" } } } }).Fails(SecurityErrors.CannotGrant);
        Assert.Equal(["route.collect"], refused["error"]!["args"]!["permissions"]!.AsArray().Select(p => (string)p!));
        await keeper.PutAsync($"/routes/{route}/roles", new { roles = new[] { new { roleId = approver, rights = Array.Empty<string>() } } }).Ok(); // nehmen darf er
        await server.GrantAsync(route, approver, RouteRight.Approve);
        // Auch nicht auf dem Umweg über die Rolle eines Kontos.
        await keeper.PostAsync("/users", new { userName = "neu", password = WindfangFixture.Password, sides = new[] { "management" }, roleIds = new[] { approver } }).Fails(SecurityErrors.CannotGrant);
    }

    [DbTheory]
    public async Task Changes_and_deputies_take_effect_at_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var (route, other) = (await server.CreateRouteAsync(), await server.CreateRouteAsync("Andere"));
        var frank = await server.CreatePersonAsync("frank", [Side.Plant], approver);
        var petra = await server.CreatePersonAsync("petra", [Side.Office, Side.Plant]);
        var browser = await server.SignInAsync("petra", side: Side.Plant);
        async Task<IReadOnlyList<string>> RightsAsync() => [.. (await browser.GetAsync("/me").Ok())["routeRights"]!.AsArray().Select(r => (string)r!)];
        Assert.Empty(await RightsAsync());
        await server.GrantAsync(route, approver, RouteRight.Approve, RouteRight.View);

        var now = server.Time.GetUtcNow();
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO approval_deputies (id, person_id, deputy_id, starts_at, ends_at, created_at, created_by) VALUES ('d1', @person, @deputy, @from, @until, @now, '')",
                new { person = frank.Id, deputy = petra.Id, from = now.AddHours(1), until = now.AddHours(3), now });
            await server.Get<IRouteRights>().ChangedAsync(tx);
        });
        Assert.Empty(await RightsAsync()); // beginnt erst
        server.Time.Advance(TimeSpan.FromMinutes(61));
        await browser.PostAsync("/session", new { userName = "petra", password = WindfangFixture.Password }).Ok();
        Assert.Equal(["approve"], await RightsAsync()); // nur das Freigeben, nicht das Lesen
        var access = (await server.Get<IAccessFactory>().ForUserAsync(petra.Id, Side.Plant))!;
        Assert.Equal((true, false), (access.HasOnRoute(route, RouteRight.Approve), access.HasOnRoute(other, RouteRight.Approve)));
        Assert.Equal([frank.Id], access.DeputyFor(route).Select(p => p.Id));
        Assert.False((await server.Get<IAccessFactory>().ForUserAsync(petra.Id, Side.Office))!.HasOnRoute(route, RouteRight.Approve));
        await server.GrantAsync(route, approver); // verliert der Vertretene das Recht, verliert es die Vertretung mit
        Assert.Empty(await RightsAsync());
        await server.GrantAsync(route, approver, RouteRight.Approve);
        Assert.Equal(["approve"], await RightsAsync());
        server.Time.Advance(TimeSpan.FromHours(2));
        Assert.False((await server.Get<IAccessFactory>().ForUserAsync(petra.Id, Side.Plant))!.HasOnRoute(route, RouteRight.Approve)); // vorbei
    }

    [DbTheory]
    public async Task Holders_are_those_who_can_really_use_the_right(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var route = await server.CreateRouteAsync();
        await server.GrantAsync(route, approver, RouteRight.Approve);
        await server.CreatePersonAsync("anlage", [Side.Plant], approver);
        await server.CreatePersonAsync("buero", [Side.Office], approver); // dort lässt die Strecke nicht entscheiden
        var locked = await server.CreatePersonAsync("gesperrt", [Side.Plant], approver);
        await server.Get<UserService>().BulkAsync(server.System, "lock", [locked.Id]);
        var member = await server.CreatePersonAsync("gruppe", [Side.Plant]);
        await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Schicht", MemberIds = new Optional<IReadOnlyList<string>>([member.Id], true), RoleIds = new Optional<IReadOnlyList<string>>([approver], true) });
        Task<IReadOnlyList<PrincipalInfo>> Holders(RouteRight right) => server.Db.ReadAsync(r => server.Get<IRouteRights>().HoldersAsync(r, route, right));
        Assert.Equal(["anlage", "gruppe"], (await Holders(RouteRight.Approve)).Select(p => p.Detail));
        Assert.Empty(await Holders(RouteRight.Send));
        var officeRoute = await server.CreateRouteAsync("Offen", officeDecides: true);
        await server.GrantAsync(officeRoute, approver, RouteRight.Approve);
        Assert.Equal(3, (await server.Db.ReadAsync(r => server.Get<IRouteRights>().HoldersAsync(r, officeRoute, RouteRight.Approve))).Count);
    }

    /// <summary>Wer Konten verwaltet, übernimmt auch über eine Vertretung kein Recht, das er selbst nicht hat; ob sie läuft oder erst beginnt, ist gleich.</summary>
    [DbTheory]
    public async Task Whoever_manages_accounts_does_not_take_over_a_deputy(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var route = await server.CreateRouteAsync();
        await server.GrantAsync(route, approver, RouteRight.Approve, RouteRight.View);
        var frank = await server.CreatePersonAsync("frank", [Side.Plant], approver);
        string[] rights = [Permissions.UsersManage, Permissions.UsersSessions, Permissions.UsersAuthentication];
        var helga = await OpenAsync(server, await server.CreateUserAsync("helga", rights), Side.Management, Side.Plant);
        var program = (await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = "Programm", Side = Side.Management, RoleIds = new Optional<IReadOnlyList<string>>([helga.Roles[0].Id], true) })).Client;
        var (users, sessions, providers, factory) = (server.Get<UserService>(), server.Get<SessionService>(), server.Get<ProviderService>(), server.Get<IAccessFactory>());
        var access = (await factory.ForUserAsync(helga.Id, Side.Management))!;
        var password = new PasswordReset { Password = "Ein-anderes-Kennwort-7", PasswordChangeRequired = false };
        var now = server.Time.GetUtcNow();

        foreach (var (name, from) in new[] { ("dora", now), ("doris", now.AddDays(3)) })
        {
            var deputy = await server.CreatePersonAsync(name, [Side.Management, Side.Plant]);
            await users.SetPasswordAsync(access, deputy.Id, password); // noch ein Konto wie jedes andere
            await DeputyAsync(server, name, frank.Id, deputy.Id, from, now.AddDays(5));
            var version = (await users.GetAsync(server.System, deputy.Id)).Version;
            var error = await users.SetPasswordAsync(access, deputy.Id, password).Throws(SecurityErrors.CannotGrant);
            Assert.Equal(["route.approve"], (IReadOnlyList<string>)error.Args["permissions"]!); // nur das Freigeben, mehr gibt eine Vertretung nicht
            await users.SetPasswordAsync((await factory.ForApiClientAsync(program.Id))!, deputy.Id, password).Throws(SecurityErrors.CannotGrant);
            await users.UpdateAsync(access, deputy.Id, new UserUpdate { Email = "helga@werk.example" }, version).Throws(SecurityErrors.CannotGrant);
            await users.UpdateAsync(access, deputy.Id, new UserUpdate { Sides = new Optional<IReadOnlyList<Side>>([Side.Plant], true) }, version).Throws(SecurityErrors.CannotGrant);
            await users.DeleteAsync(access, deputy.Id, version).Throws(SecurityErrors.CannotGrant);
            await sessions.EndAllAsync(access, deputy.Id, null).Throws(SecurityErrors.CannotGrant);

            // Dasselbe über den Anmeldedienst: Wer ihn ändert, bestimmt, wer sich als wer anmeldet.
            await server.Db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync(
                    """
                    INSERT INTO security_providers (id, name, name_key, kind, enabled, position, create_users, role_ids, sides, settings, created_at, created_by, updated_at, updated_by, version)
                    VALUES (@name, @name, @name, 'oidc', 1, 1, 1, '[]', '["plant"]', '{}', 1, '', 1, '', 1)
                    """, new { name });
                await tx.ExecuteAsync("UPDATE security_users SET source = @name WHERE id = @Id", new { name, deputy.Id });
            });
            await providers.UpdateAsync(access, name, new ProviderInput { Position = 2 }, 1).Throws(SecurityErrors.CannotGrant);
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET source = 'local' WHERE id = @Id", new { deputy.Id }));
        }

        // Wer selbst freigeben darf, darf es weiterhin, und nach dem Ende jeder.
        var dora = (await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM security_users WHERE user_name = 'dora'")))!;
        var greta = await OpenAsync(server, await server.CreateUserAsync("greta", rights), Side.Management, Side.Plant);
        await users.UpdateAsync(server.System, greta.Id, new UserUpdate { RoleIds = new Optional<IReadOnlyList<string>>([.. greta.Roles.Select(r => r.Id), approver], true) }, greta.Version);
        await users.SetPasswordAsync((await factory.ForUserAsync(greta.Id, Side.Management))!, dora, password);
        server.Time.Advance(TimeSpan.FromDays(6));
        await users.SetPasswordAsync((await factory.ForUserAsync(helga.Id, Side.Management))!, dora, password);
    }

    /// <summary>
    /// Rechte gelten dort, wo man sich anmeldet. Wer dieselben Rollen hat, aber nicht auf die Anlagenseite darf, übernimmt deshalb kein Konto, das dort gilt, und gibt niemandem dort ein Recht.
    /// </summary>
    [DbTheory]
    public async Task Whoever_manages_accounts_needs_their_sides_too(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var route = await server.CreateRouteAsync();
        await server.GrantAsync(route, approver, RouteRight.Approve);
        var (users, clients, groups, roles, providers, sessions) =
            (server.Get<UserService>(), server.Get<ApiClientService>(), server.Get<GroupService>(), server.Get<RoleService>(), server.Get<ProviderService>(), server.Get<SessionService>());
        var helga = await server.CreateUserAsync("helga", Permissions.UsersManage, Permissions.UsersSessions, Permissions.UsersAuthentication, Permissions.ApiClientsManage, Permissions.RolesManage, Permissions.RoutesManage);
        helga = await users.UpdateAsync(server.System, helga.Id, new UserUpdate { RoleIds = List([.. helga.Roles.Select(r => r.Id), approver]) }, helga.Version);
        helga = await OpenAsync(server, helga, Side.Management, Side.Office);

        var frank = await server.CreatePersonAsync("frank", [Side.Office, Side.Plant], approver);
        var locked = await server.CreatePersonAsync("gesperrt", [Side.Plant]);
        await users.BulkAsync(server.System, "lock", [locked.Id]);
        var office = await server.CreatePersonAsync("lena", [Side.Office], approver);
        var program = (await clients.CreateAsync(server.System, new ApiClientInput { Name = "Abholer", Side = Side.Plant, RoleIds = List(approver) })).Client;
        var shift = await groups.CreateAsync(server.System, new GroupInput { Name = "Schicht", MemberIds = List(frank.Id) });
        var empty = await groups.CreateAsync(server.System, new GroupInput { Name = "Leer" });
        var idle = await roles.CreateAsync(server.System, new RoleInput { Name = "Ruht", Status = "disabled", Members = List(new MemberRef(PrincipalKind.User, frank.Id)) });
        // Ein ausgeschalteter Anmeldedienst für die Anlage, mit einem Konto: Beides könnte jederzeit wieder gelten.
        var outside = await server.CreatePersonAsync("aussen", [Side.Office]);
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO security_providers (id, name, name_key, kind, enabled, position, create_users, role_ids, sides, settings, created_at, created_by, updated_at, updated_by, version)
                VALUES ('werk', 'werk', 'werk', 'oidc', 0, 1, 1, '[]', '["plant"]', '{}', 1, '', 1, '', 1)
                """);
            await tx.ExecuteAsync("UPDATE security_users SET source = 'werk' WHERE id = @Id", new { outside.Id });
        });

        var access = await HelgaAsync();
        var password = new PasswordReset { Password = "Ein-anderes-Kennwort-7", PasswordChangeRequired = false };
        Task AddAsync(string group, string user) => groups.AddMembersAsync(access, group, [user]);
        foreach (var refused in new Func<Task>[]
        {
            () => users.SetPasswordAsync(access, frank.Id, password),
            () => users.SetPasswordAsync(access, locked.Id, password),
            () => users.UpdateAsync(access, frank.Id, new UserUpdate { Email = "helga@werk.example" }, frank.Version),
            () => users.UpdateAsync(access, frank.Id, new UserUpdate { Sides = List(Side.Office) }, frank.Version),
            () => users.UpdateAsync(access, outside.Id, new UserUpdate { RoleIds = List(approver) }, outside.Version),
            () => users.DeleteAsync(access, frank.Id, frank.Version),
            () => sessions.EndAllAsync(access, frank.Id, null),
            () => clients.RenewKeyAsync(access, program.Id, 0),
            () => clients.UpdateAsync(access, program.Id, new ApiClientInput { Contact = "helga" }, program.Version),
            () => providers.UpdateAsync(access, "werk", new ProviderInput { Position = 2 }, 1),
            () => providers.LinkAsync(access, "werk", new GroupLink { ExternalId = "g1", Name = "Freigeber im Werk", RoleIds = [approver] }),
            () => groups.UpdateAsync(access, shift.Id, new GroupInput { RoleIds = List(approver) }, shift.Version),
            () => AddAsync(empty.Id, frank.Id),
            () => AddAsync(empty.Id, outside.Id),
            () => roles.AddMembersAsync(access, approver, [new MemberRef(PrincipalKind.User, locked.Id)]),
            () => roles.AddMembersAsync(access, approver, [new MemberRef(PrincipalKind.Group, shift.Id)]),
            () => roles.UpdateAsync(access, idle.Id, new RoleInput { Status = "active" }, idle.Version),
            () => server.Get<IRouteRights>().SetAsync(access, route, [new RouteRoleInput(idle.Id, [RouteRight.Approve])]),
        })
        {
            var error = await refused().Throws(SecurityErrors.CannotGrant);
            Assert.Equal(["side.plant"], (IReadOnlyList<string>)error.Args["permissions"]!);
        }

        // Im Büro ändert sich für sie nichts, und mit der Seite geht auch das andere.
        await users.SetPasswordAsync(access, office.Id, password);
        await AddAsync(empty.Id, office.Id);
        await OpenAsync(server, helga, Side.Management, Side.Office, Side.Plant);
        access = await HelgaAsync();
        await users.SetPasswordAsync(access, frank.Id, password);
        await clients.RenewKeyAsync(access, program.Id, 0);
        await AddAsync(empty.Id, frank.Id);
        await roles.AddMembersAsync(access, approver, [new MemberRef(PrincipalKind.Group, shift.Id)]);

        async Task<IAccess> HelgaAsync() => (await server.Get<IAccessFactory>().ForUserAsync(helga.Id, Side.Management))!;
    }

    /// <summary>Wer jemanden vertritt, bearbeitet das eigene Konto weiter, gibt sich dabei aber nichts, was er nicht selbst hat.</summary>
    [DbTheory]
    public async Task A_deputy_still_edits_the_own_account(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var route = await server.CreateRouteAsync();
        await server.GrantAsync(route, approver, RouteRight.Approve);
        var frank = await server.CreatePersonAsync("frank", [Side.Plant], approver);
        var helga = await server.CreateUserAsync("helga", Permissions.UsersManage);
        var strong = await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Freigeber", RoleIds = List(approver) });
        var weak = await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Verteiler" });
        await DeputyAsync(server, "d1", frank.Id, helga.Id, server.Time.GetUtcNow(), server.Time.GetUtcNow().AddDays(5));
        var users = server.Get<UserService>();
        var access = (await server.Get<IAccessFactory>().ForUserAsync(helga.Id, Side.Management))!;

        helga = await users.UpdateAsync(access, helga.Id, new UserUpdate { Email = "helga@werk.example", GroupIds = List(weak.Id) }, helga.Version);
        Assert.Equal(("helga@werk.example", "Verteiler"), (helga.Email, helga.Groups.Single().Name));
        foreach (var more in new UserUpdate[] { new() { RoleIds = List([.. helga.Roles.Select(r => r.Id), approver]) }, new() { GroupIds = List(weak.Id, strong.Id) }, new() { Sides = List(Side.Management, Side.Plant) } })
        {
            await users.UpdateAsync(access, helga.Id, more, helga.Version).Throws(SecurityErrors.CannotGrant);
        }
    }

    /// <summary>Was jemand auf einer Seite nicht mehr darf, darf dort auch seine Vertretung nicht mehr.</summary>
    [DbTheory]
    public async Task A_deputy_loses_a_side_together_with_the_person(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var route = await server.CreateRouteAsync(officeDecides: true);
        await server.GrantAsync(route, approver, RouteRight.Approve);
        var frank = await server.CreatePersonAsync("frank", [Side.Office, Side.Plant], approver);
        var dora = await server.CreatePersonAsync("dora", [Side.Office, Side.Plant]);
        await DeputyAsync(server, "d1", frank.Id, dora.Id, server.Time.GetUtcNow(), server.Time.GetUtcNow().AddDays(5));
        async Task<(bool Office, bool Plant)> MayAsync() => (await OnAsync(Side.Office), await OnAsync(Side.Plant));
        async Task<bool> OnAsync(Side side) => (await server.Get<IAccessFactory>().ForUserAsync(dora.Id, side))!.HasOnRoute(route, RouteRight.Approve);
        Assert.Equal((true, true), await MayAsync());

        await server.Get<UserService>().UpdateAsync(server.System, frank.Id, new UserUpdate { Sides = new Optional<IReadOnlyList<Side>>([Side.Office], true) }, frank.Version);
        Assert.Equal((true, false), await MayAsync());

        // Ebenso, wenn sein Anmeldedienst ausgeschaltet ist: Dann hat er keine Seite mehr.
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO security_providers (id, name, name_key, kind, enabled, position, create_users, role_ids, sides, settings, created_at, created_by, updated_at, updated_by, version)
                VALUES ('werk', 'werk', 'werk', 'oidc', 0, 1, 1, '[]', '["office","plant"]', '{}', 1, '', 1, '', 1)
                """);
            await tx.ExecuteAsync("UPDATE security_users SET source = 'werk' WHERE id = @Id", new { frank.Id });
            await server.Get<IRouteRights>().ChangedAsync(tx);
        });
        Assert.Equal((false, false), await MayAsync());
    }

    private static Task DeputyAsync(WindfangFixture server, string id, string person, string deputy, DateTimeOffset from, DateTimeOffset until) => server.Db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("INSERT INTO approval_deputies (id, person_id, deputy_id, starts_at, ends_at, created_at, created_by) VALUES (@id, @person, @deputy, @from, @until, @from, '')", new { id, person, deputy, from, until });
        await server.Get<IRouteRights>().ChangedAsync(tx);
    });

    private static Task<UserDetail> OpenAsync(WindfangFixture server, UserDetail user, params Side[] sides) =>
        server.Get<UserService>().UpdateAsync(server.System, user.Id, new UserUpdate { Sides = List(sides) }, user.Version);

    private static Optional<IReadOnlyList<T>> List<T>(params T[] items) => new(items, true);

    private static async Task<string> RoleAsync(WindfangFixture server, string name) => (await server.Get<RoleService>().CreateAsync(server.System, new RoleInput { Name = name })).Id;
}
