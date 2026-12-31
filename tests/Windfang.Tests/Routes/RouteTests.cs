// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Tests.Fakes;
using Windfang.Tests.Inspection;

namespace Windfang.Tests.Routes;

/// <summary>Strecken einrichten und nachschlagen.</summary>
public sealed class RouteTests
{
    private static Task<WindfangFixture> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite) => WindfangFixture.StartAsync(kind, services: s => s.AddFakeInspections().AddFakeShipments());

    [DbTheory]
    public async Task A_route_is_created_changed_paused_and_deleted(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var admin = await server.SignInAsync();
        var sender = await server.BuiltInRoleAsync(BuiltInRoles.Sender);
        await server.CreatePersonAsync("lena", [Side.Office], sender);
        var route = (await admin.PostAsync("/routes", new
        {
            name = " Rezepte → Linie 2 ", description = "Für die Abfüllung", from = "office", maxMegabytes = 500, state = "active", policy = new { allowedTypes = new[] { "csv", "pdf" }, maxDepth = 3 },
            roles = new[] { new { roleId = sender, rights = new[] { "send" } } },
        }).Ok(System.Net.HttpStatusCode.Created)).Json;
        var path = $"/routes/{route["id"]}";
        Assert.Equal(("Rezepte → Linie 2", "office", "plant", "active", "always", 14, 500, false), ((string)route["name"]!, (string)route["from"]!, (string)route["to"]!, (string)route["state"]!, (string)route["approval"]!, (int)route["availableDays"]!,
            (int)route["maxMegabytes"]!, (bool)route["hasShipments"]!));
        Assert.Equal((3, 10_000, 4096, 10), ((int)route["policy"]!["maxDepth"]!, (int)route["policy"]!["maxEntries"]!, (int)route["policy"]!["maxExpandedMegabytes"]!, (int)route["policy"]!["timeoutMinutes"]!));
        Assert.Equal(["approve", "collect"], route["missing"]!.AsArray().Select(r => (string)r!)); // freigeben und abholen kann noch niemand

        var changed = (await admin.PatchAsync(path, new { description = (string?)null, approval = "whenNotice", from = "plant", version = 1 }).Ok()).Json;
        Assert.Equal((null, "whenNotice", "office", 2), ((string?)changed["description"], (string)changed["approval"]!, (string)changed["to"]!, (int)changed["version"]!));
        await admin.PatchAsync(path, new { name = "x", version = 1 }).Fails(CommonErrors.Changed);
        await admin.PatchAsync(path, new { name = "x" }).Fails(CommonErrors.VersionRequired);
        await admin.PostAsync("/routes", new { name = "rezepte  → linie 2" }).Fails(CommonErrors.NameTaken);
        Assert.Equal("paused", (string)(await admin.PatchAsync(path, new { state = "paused", version = 2 }).Ok()).Json["state"]!);
        await admin.PatchAsync(path, new { state = "draft", version = 3 }).Fails(CommonErrors.Invalid);

        var audit = (await admin.GetAsync("/audit?filter.area=routes").Ok()).Json["items"]!.AsArray();
        Assert.Equal(["route.updated", "route.updated", "route.created"], audit.Select(a => (string)a!["action"]!));
        await admin.DeleteAsync(path + "?version=3").Ok(System.Net.HttpStatusCode.NoContent);
        await admin.GetAsync(path).Fails(CommonErrors.NotFound);
    }

    [Fact]
    public async Task Without_a_ready_scanner_a_route_stays_a_draft()
    {
        await using var server = await StartAsync();
        server.Get<FakeInspections>().ScannerMissing = true;
        var admin = await server.SignInAsync();
        await admin.PostAsync("/routes", new { name = "a", state = "active" }).Fails(RoutesErrors.NoScanner);
        var draft = (await admin.PostAsync("/routes", new { name = "a" }).Ok()).Json;
        Assert.Equal("draft", (string)draft["state"]!);
        var path = $"/routes/{draft["id"]}";
        await admin.PatchAsync(path, new { state = "active", version = 1 }).Fails(RoutesErrors.NoScanner);
        server.Get<FakeInspections>().ScannerMissing = false;
        await admin.PatchAsync(path, new { state = "active", version = 1 }).Ok();
    }

    [Fact]
    public async Task What_has_carried_shipments_stays_and_what_carries_some_cannot_be_retired()
    {
        await using var server = await StartAsync();
        var admin = await server.SignInAsync();
        var route = (await admin.PostAsync("/routes", new { name = "a", state = "active" }).Ok()).Json;
        var (id, path) = ((string)route["id"]!, $"/routes/{route["id"]}");
        Task ShipmentAsync(string state) => server.Db.WriteAsync(tx => tx.ExecuteAsync(
            "INSERT INTO shipments (id, number, route_id, sender_id, sender, subject, purpose, state, state_since, created_at, version) VALUES (@key, 1, @id, '', '', '', '', @state, 0, 0, 1) ON CONFLICT (id) DO UPDATE SET state = @state", new { key = "s1", id, state }));

        await ShipmentAsync("checking");
        await admin.DeleteAsync(path + "?version=1").Fails(RoutesErrors.HasShipments);
        await admin.PatchAsync(path, new { from = "plant", version = 1 }).Fails(RoutesErrors.HasShipments);
        await admin.PatchAsync(path, new { state = "archived", version = 1 }).Fails(RoutesErrors.OpenShipments);
        await ShipmentAsync("collected");
        var archived = (await admin.PatchAsync(path, new { state = "archived", version = 1 }).Ok()).Json;
        Assert.Equal(("archived", true, 0), ((string)archived["state"]!, (bool)archived["hasShipments"]!, (int)archived["openShipments"]!));
        await admin.PatchAsync(path, new { state = "active", version = 2 }).Ok(); // eine stillgelegte lässt sich wieder in Betrieb nehmen
    }

    [Fact]
    public async Task Wrong_input_names_its_field()
    {
        await using var server = await StartAsync();
        var admin = await server.SignInAsync();
        async Task<Answer> TryAsync(object input) => await admin.PostAsync("/routes", input);
        Assert.NotEmpty((await TryAsync(new { })).Is(CommonErrors.Invalid).FieldErrors("name"));
        Assert.NotEmpty((await TryAsync(new { name = "a", from = "management" })).Is(CommonErrors.Invalid).FieldErrors("from"));
        Assert.NotEmpty((await TryAsync(new { name = "a", availableDays = 0 })).Is(CommonErrors.Invalid).FieldErrors("availableDays"));
        Assert.NotEmpty((await TryAsync(new { name = "a", policy = new { allowedTypes = new[] { "gibtesnicht" } } })).Is(CommonErrors.Invalid).FieldErrors("policy.allowedTypes"));
        Assert.Equal(["routes.certificateInvalid"], (await TryAsync(new { name = "a", policy = new { trustedCertificates = new[] { "abc" } } })).Is(CommonErrors.Invalid).FieldErrors("policy.trustedCertificates"));
        Assert.NotEmpty((await TryAsync(new { name = "a", policy = new { maxDepth = 99 } })).Is(CommonErrors.Invalid).FieldErrors("policy.maxDepth"));
        var spaced = string.Join(':', Enumerable.Repeat("AB", 32));
        Assert.Equal(string.Concat(Enumerable.Repeat("ab", 32)), (string)(await TryAsync(new { name = "a", policy = new { trustedCertificates = new[] { spaced } } })).IsOk().Json["policy"]!["trustedCertificates"]![0]!);
    }

    [DbTheory]
    public async Task People_see_their_routes_with_what_is_allowed_there(DatabaseKind kind)
    {
        await using var server = await StartAsync(kind);
        var service = server.Get<RouteService>();
        var own = await server.Get<FileTypeService>().CreateAsync(server.System, new FileTypeInput { Name = "Projekt", Extensions = new Optional<IReadOnlyList<string>>(["acd"], true) });
        var roles = await InspectionServer.SuggestedAsync(server);
        async Task<RouteItem> AddAsync(string name, Side from, RouteState state) => await service.CreateAsync(server.System, new RouteInput { Name = name, From = from, State = state, Roles = roles, Policy = new RoutePolicy { AllowedTypes = [own.Id, "pdf"] } });
        var (there, back, draft) = (await AddAsync("Hin", Side.Office, RouteState.Active), await AddAsync("Zurück", Side.Plant, RouteState.Active), await AddAsync("Entwurf", Side.Office, RouteState.Draft));
        await server.CreatePersonAsync("lena", [Side.Office, Side.Plant], await server.BuiltInRoleAsync(BuiltInRoles.Sender));
        await server.CreatePersonAsync("frank", [Side.Office, Side.Plant], await server.BuiltInRoleAsync(BuiltInRoles.Approver));
        var (office, plant) = (await server.SignInAsync("lena", side: Side.Office), await server.SignInAsync("lena", side: Side.Plant));

        async Task<string> NamesAsync(TestClient client) => string.Join(' ', (await client.GetAsync("/routes/mine").Ok()).Json["items"]!.AsArray().Select(r => (string)r!["name"]!));
        Assert.Equal("Hin", await NamesAsync(office)); // abgeben nur dort, wo die Strecke beginnt; Entwürfe sieht niemand
        Assert.Equal("Zurück", await NamesAsync(plant));
        var mine = (await office.GetAsync("/routes/mine").Ok()).Json["items"]![0]!;
        Assert.Equal(["send"], mine["rights"]!.AsArray().Select(r => (string)r!));
        Assert.Equal([("Projekt", "acd"), (null, "pdf")], mine["allowedTypes"]!.AsArray().Select(t => ((string?)t!["name"], (string)t["extensions"]![0]!)));

        // Der Vertrag für andere Module: ohne jedes Recht unbekannt, mit einem anderen verboten
        var access = (await server.Get<IAccessFactory>().ForUserAsync((await server.CreatePersonAsync("otto", [Side.Office])).Id, Side.Office))!;
        var approver = (await server.Get<IAccessFactory>().ForUserAsync((await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM security_users WHERE user_name = 'frank'")))!, Side.Plant))!;
        var routes = server.Get<IRoutes>();
        await server.Db.ReadAsync(r => routes.RequireAsync(r, access, there.Id, RouteRight.Send)).Throws(CommonErrors.NotFound);
        await server.Db.ReadAsync(r => routes.RequireAsync(r, approver, there.Id, RouteRight.Send)).Throws(CommonErrors.Forbidden);
        Assert.Equal(there.Id, (await server.Db.ReadAsync(r => routes.RequireAsync(r, approver, there.Id, RouteRight.Approve))).Id);
        Assert.Equal(["Hin", "Zurück"], (await routes.ForAsync(approver, RouteRight.Approve)).Select(r => r.Name));

        // Umdrehen wirkt sofort auf die Rechte der Angemeldeten
        await service.UpdateAsync(server.System, back.Id, new RouteInput { From = Side.Office }, back.Version);
        Assert.Equal("Hin Zurück", await NamesAsync(office));
        Assert.Equal("", await NamesAsync(plant));
        await service.UpdateAsync(server.System, draft.Id, new RouteInput { State = RouteState.Archived }, draft.Version);
        Assert.Equal("Hin Zurück", await NamesAsync(office));
    }

    [Fact]
    public async Task Roles_can_only_pass_on_rights_they_have()
    {
        await using var server = await StartAsync();
        var manager = await server.SignInWithAsync(Permissions.RoutesManage);
        var sender = await server.BuiltInRoleAsync(BuiltInRoles.Sender);
        await manager.PostAsync("/routes", new { name = "a", roles = new[] { new { roleId = sender, rights = new[] { "send" } } } }).Fails(SecurityErrors.CannotGrant);
        await manager.PostAsync("/routes", new { name = "a" }).Ok(); // der gescheiterte Versuch hat nichts hinterlassen
        var viewer = await server.SignInWithAsync(Permissions.RoutesView);
        Assert.Single((await viewer.GetAsync("/routes").Ok()).Json["items"]!.AsArray());
        await viewer.PostAsync("/routes", new { name = "b" }).Fails(CommonErrors.Forbidden);
    }
}
