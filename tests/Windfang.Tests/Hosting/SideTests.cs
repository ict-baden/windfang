// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>
/// Büro, Anlage und Verwaltung über alle Endpunkte und alle Rollen. Ein neuer Endpunkt ist hier ohne eine neue Zeile abgedeckt; was erlaubt sein soll, folgt aus seinen Angaben, der Rolle
/// und der Seite, nicht aus dem Programm, das geprüft wird.
/// </summary>
public sealed class SideTests
{
    /// <summary>Endpunkte mit jedem Recht an Strecken, damit der Test auch ohne die fachlichen Module etwas zu prüfen hat.</summary>
    private static void Probes(IEndpointRouteBuilder api)
    {
        foreach (var right in Enum.GetValues<RouteRight>())
        {
            var path = "/probe/" + EnumText.Of(right);
            if (right == RouteRight.View) api.MapGet(path, () => "x").WithTags("Probe").WithSummary("x").OnAllSides().Require(right);
            else api.MapPost(path, () => "x").WithTags("Probe").WithSummary("x").On(Side.Office, Side.Plant).Require(right);
        }
    }

    [DbTheory]
    public async Task Every_endpoint_answers_only_on_its_sides_and_only_to_roles_that_may(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton<IApiModule>(new EndpointTests.Extra(Probes)));
        // Eine Strecke in jede Richtung; die mitgelieferten Rollen haben daran, was ihnen üblicherweise zusteht. Der Prüfer hat dazu das Recht zur Notfreigabe.
        var routes = new[] { await server.CreateRouteAsync("Hin"), await server.CreateRouteAsync("Zurück", Side.Plant) };
        var rights = RouteRights.Suggested.ToDictionary(r => r.Key, r => r.Value.ToHashSet());
        rights[BuiltInRoles.Inspector].Add(RouteRight.Emergency);
        foreach (var route in routes)
        {
            foreach (var (role, granted) in rights) await server.GrantAsync(route, await server.BuiltInRoleAsync(role), [.. granted]);
        }
        foreach (var role in BuiltInRoles.All) await server.CreatePersonAsync(role + "-konto", Sides.All, await server.BuiltInRoleAsync(role));
        await server.CreatePersonAsync("ohne-konto", Sides.All);

        var viewer = new[] { Permissions.RoutesView, Permissions.ScannersView, Permissions.ReportsView, Permissions.AuditView };
        bool May(string role, Side side, EndpointAccess access)
        {
            if (access.AllowAnonymous || access.AnySignedIn) return true;
            if (side == Side.Management && (role == BuiltInRoles.Administrator ? access.AnyOf.Count > 0 : role == BuiltInRoles.Viewer && access.AnyOf.Any(viewer.Contains))) return true;
            var own = rights.GetValueOrDefault(role) ?? [];
            return access.OnRoute.Any(r => own.Contains(r) && r switch
            {
                RouteRight.Send or RouteRight.Collect => side != Side.Management, // je eine Strecke beginnt und endet auf jeder der beiden Seiten
                RouteRight.View => true,
                _ => side == Side.Plant, // die Strecken lassen im Büro nicht entscheiden
            });
        }

        var all = server.Get<SideRouting>().Endpoints;
        var problems = new List<string>();
        var (elsewhere, refused, allowed) = (0, 0, 0);
        foreach (var side in Sides.All)
        {
            foreach (var role in BuiltInRoles.All.Append("ohne").Append(""))
            {
                var client = role == "" ? server.Anonymous(side: side) : await server.SignInAsync(role + "-konto", side: side);
                var unknown = Shape(await client.SendAsync(HttpMethod.Get, "/gibtesnicht"));
                foreach (var endpoint in all)
                {
                    var here = endpoint.Metadata.GetMetadata<EndpointSides>()!.Sides.Contains(side);
                    foreach (var (method, path, access) in EndpointTests.Requests(endpoint))
                    {
                        if (method == HttpMethod.Delete && path is "/session" or "/me/sessions") continue; // danach wäre niemand mehr angemeldet
                        if (!here)
                        {
                            elsewhere++;
                            // Genau wie eine erfundene Adresse, für jede Methode, die es anderswo gibt. Gibt es denselben Weg hier mit anderer Methode, darf die Antwort das sagen.
                            var sameWay = server.Get<SideRouting>().On(side).SelectMany(EndpointTests.Requests).Any(r => r.Path == path);
                            var missing = await client.SendAsync(method, path);
                            if (Shape(missing) != unknown && !(sameWay && missing.Code == CommonErrors.NotAllowed.Code)) problems.Add($"{side} {role}: {method} {path} verrät sich mit {(int)missing.Status}");
                            continue;
                        }
                        if (path is "/events") continue; // bliebe offen; Rechte an Themen prüft EventTests
                        var answer = await client.SendAsync(method, path);
                        if (role == "" && !access.AllowAnonymous)
                        {
                            refused++;
                            if (answer.Status != HttpStatusCode.Unauthorized || answer.Code != SecurityErrors.SignInRequired.Code) problems.Add($"{side} ohne Anmeldung: {method} {path}: {(int)answer.Status}");
                        }
                        else if (May(role, side, access))
                        {
                            allowed++;
                            if (answer.Status is HttpStatusCode.Unauthorized && !path.StartsWith("/session", StringComparison.Ordinal) || (int)answer.Status >= 500 || IsGateRefusal(answer, access)) problems.Add($"{side} {role}: {method} {path}: {(int)answer.Status} {answer.Text}");
                        }
                        else
                        {
                            refused++;
                            if (!IsGateRefusal(answer, access)) problems.Add($"{side} {role}: {method} {path} ist nicht verboten: {(int)answer.Status}");
                        }
                    }
                }
            }
        }
        Assert.True(problems.Count == 0, $"{problems.Count} Mängel:\n{string.Join('\n', problems.Take(40))}");
        Assert.True(elsewhere > 1000 && refused > 200 && allowed > 200, $"{elsewhere} anderswo, {refused} verboten, {allowed} erlaubt");

        static (HttpStatusCode, string?) Shape(Answer answer) => (answer.Status, answer.Code);
        static bool IsGateRefusal(Answer answer, EndpointAccess access) => answer.Status == HttpStatusCode.Forbidden && answer.Code == CommonErrors.Forbidden.Code
            && (string?)answer["error"]!["args"]!["permission"] == (access.AnyOf.Count > 0 ? access.AnyOf[0] : access.OnRoute.Count > 0 ? "route." + EnumText.Of(access.OnRoute[0]) : null);
    }

    [Fact]
    public async Task Wrong_sides_are_silent_before_the_setup_and_the_assistant_lives_in_the_management()
    {
        await using var server = await WindfangFixture.StartEmptyAsync();
        foreach (var side in new[] { Side.Office, Side.Plant })
        {
            var client = server.Anonymous(side: side);
            foreach (var path in new[] { "/setup", "/users", "/gibtesnicht" }) await client.GetAsync(path).Fails(CommonErrors.SetupRequired);
            await client.PostAsync("/setup", new { code = server.SetupCode }).Fails(CommonErrors.SetupRequired);
            Assert.Equal((EnumText.Of(side), true), ((string)(await client.GetAsync("/info").Ok())["side"]!, (bool)(await client.GetAsync("/info").Ok())["setupRequired"]!));
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("~/metrics")).Status);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("~/health/live")).Status);
        }
        Assert.True((bool)(await server.Anonymous().GetAsync("/setup").Ok())["required"]!);
    }

    [DbTheory]
    public async Task A_session_is_worth_nothing_on_another_side(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.CreatePersonAsync("lena", Sides.All);
        var office = await server.SignInAsync("lena", side: Side.Office);
        var plant = office.At(Side.Plant); // derselbe Browser: Er schickt alle Cookies an jeden Port
        Assert.Equal("office", (string)(await office.GetAsync("/me").Ok())["side"]!);
        await plant.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        Assert.False((bool)(await plant.GetAsync("/session").Ok())["authenticated"]!);
        // Auch wer den Wert unter den Namen der anderen Seite schreibt, kommt nicht hinein: Die Seite steht an der Sitzung in der Datenbank.
        foreach (var side in new[] { Side.Plant, Side.Management })
        {
            await server.Anonymous(side: side).GetAsync("/me", ("Cookie", $"{SessionCookie.Name(side)}={office.SessionKey}")).Fails(SecurityErrors.SignInRequired);
        }
        await server.Anonymous(side: Side.Office).GetAsync("/me", ("Cookie", $"{SessionCookie.Name(Side.Office)}={office.SessionKey}")).Ok();

        // Beide Anmeldungen bestehen nebeneinander und enden einzeln.
        await plant.PostAsync("/session", new { userName = "lena", password = WindfangFixture.Password }).Ok();
        await office.GetAsync("/me").Ok();
        Assert.Equal(["office", "plant"], (await office.GetAsync("/me/sessions").Ok())["items"]!.AsArray().Select(s => (string)s!["side"]!).Order());
        await plant.DeleteAsync("/session").Ok();
        await office.GetAsync("/me").Ok();
        await plant.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
    }

    [Fact]
    public async Task One_side_cannot_write_in_the_name_of_another()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.ChangeAsync<GeneralSettings>(s => s with { PublicUrl = "https://verwaltung.example:9340", OfficeUrl = "https://schleuse.example:9341", PlantUrl = "https://schleuse.example:9342" });
        await server.CreatePersonAsync("lena", Sides.All);
        var body = new { theme = "dark" };
        var office = await server.SignInAsync("lena", side: Side.Office);
        await office.PatchAsync("/me", body, ("Origin", "https://schleuse.example:9341")).Ok();
        await office.PatchAsync("/me", body, ("Origin", "https://schleuse.example:9342")).Fails(CommonErrors.CrossSite); // dieselbe „Site“ für den Browser, aber eine andere Seite
        await office.PatchAsync("/me", body, ("Origin", "https://verwaltung.example:9340")).Fails(CommonErrors.CrossSite);
        // Alle drei Namen gehören zu diesem Server.
        foreach (var host in new[] { "schleuse.example", "verwaltung.example" }) await office.GetAsync("/info", ("Host", host)).Ok();
    }

    [DbTheory]
    public async Task An_account_signs_in_only_where_it_may_and_loses_a_side_at_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/users", new { userName = "ohne", password = WindfangFixture.Password }).ContinueWith(t => Assert.Equal(["security.sidesRequired"], t.Result.FieldErrors("sides")));
        var user = await admin.PostAsync("/users", new { userName = "petra", password = WindfangFixture.Password, passwordChangeRequired = false, sides = new[] { "plant", "office", "plant" } }).Ok();
        Assert.Equal(["office", "plant"], user["sides"]!.AsArray().Select(s => (string)s!));
        var refused = await server.Anonymous().PostAsync("/session", new { userName = "petra", password = WindfangFixture.Password }).Fails(SecurityErrors.InvalidCredentials);
        var wrong = await server.Anonymous().PostAsync("/session", new { userName = "petra", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        Assert.Equal(WithoutId(refused), WithoutId(wrong)); // das richtige Kennwort verrät sich nicht
        Assert.Equal("side", (string)(await admin.GetAsync("/audit?filter.action=session.failed").Ok())["items"]!.AsArray()[1]!["details"]!["reason"]!);

        var office = await server.SignInAsync("petra", side: Side.Office);
        var plant = await server.SignInAsync("petra", side: Side.Plant);
        using var events = await plant.EventsAsync("me");
        Assert.Equal("ready", (await events.NextAsync())!.Value.Name);
        await admin.PatchAsync($"/users/{(string)user["id"]!}", new { version = (int)user["version"]!, sides = new[] { "office" } }).Ok();
        await plant.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await office.GetAsync("/me").Ok();
        Assert.Equal("session", (string)(await events.NextAsync("end"))["reason"]!); // auch die offene Verbindung
        Assert.Null(await server.Get<IAccessFactory>().ForUserAsync((string)user["id"]!, Side.Plant));
        Assert.NotNull(await server.Get<IAccessFactory>().ForUserAsync((string)user["id"]!, Side.Office));

        static string WithoutId(Answer answer)
        {
            var error = answer.Json["error"]!.AsObject();
            error.Remove("requestId");
            return error.ToJsonString();
        }
    }

    [Fact]
    public async Task The_last_administrator_keeps_the_management()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var me = await admin.GetAsync($"/users/{server.AdminId}").Ok();
        await admin.PatchAsync($"/users/{server.AdminId}", new { version = (int)me["version"]!, sides = new[] { "office" } }).Fails(SecurityErrors.NotYourself);
        await server.Get<UserService>().UpdateAsync(server.System, server.AdminId, new UserUpdate { Sides = new Optional<IReadOnlyList<Side>>([Side.Plant], true) }, (int)me["version"]!).Throws(SecurityErrors.LastAdministrator);
        // Auf den anderen Seiten ist auch ein Administrator jemand ohne besondere Rechte.
        await admin.PatchAsync($"/users/{server.AdminId}", new { version = (int)me["version"]!, sides = new[] { "office", "management" } }).Ok();
        var office = await (await server.SignInAsync(side: Side.Office)).GetAsync("/me").Ok();
        Assert.False((bool)office["administrator"]!);
        Assert.Empty(office["permissions"]!.AsArray());
        Assert.Empty(office["routeRights"]!.AsArray());
    }

    [DbTheory]
    public async Task An_api_key_belongs_to_one_side(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        Assert.Equal(["common.required"], (await admin.PostAsync("/api-clients", new { name = "Leitstand" }).Fails(CommonErrors.Invalid)).FieldErrors("side"));
        var created = await admin.PostAsync("/api-clients", new { name = "Leitstand", side = "plant" }).Ok();
        foreach (var side in Sides.All)
        {
            var client = server.Anonymous(side: side);
            client.Bearer = (string)created["key"]!;
            if (side == Side.Plant) Assert.Equal("plant", (string)(await client.GetAsync("/me").Ok())["side"]!);
            else await client.GetAsync("/me").Fails(SecurityErrors.ApiKeyInvalid);
        }
        Assert.Equal("side", (string)(await admin.GetAsync("/audit?filter.action=session.denied").Ok())["items"]![0]!["details"]!["reason"]!);
        var id = (string)created["client"]!["id"]!;
        Assert.Equal(["security.sideFixed"], (await admin.PatchAsync($"/api-clients/{id}", new { version = 1, side = "office" }).Fails(CommonErrors.Invalid)).FieldErrors("side"));
    }

    [Fact]
    public async Task Whoever_manages_users_cannot_open_sides_that_are_closed_to_them()
    {
        await using var server = await WindfangFixture.StartAsync();
        var keeper = await server.SignInWithAsync(Permissions.UsersManage, Permissions.ApiClientsManage);
        var refused = await keeper.PostAsync("/users", new { userName = "neu", password = WindfangFixture.Password, sides = new[] { "plant" } }).Fails(SecurityErrors.CannotGrant);
        Assert.Equal("side.plant", (string)refused["error"]!["args"]!["permissions"]![0]!);
        Assert.Contains("Anlagenseite", (string)refused["error"]!["message"]!, StringComparison.Ordinal); // „Rechte, die Sie nicht haben“ hülfe hier nicht
        await keeper.PostAsync("/api-clients", new { name = "neu", side = "plant" }).Fails(SecurityErrors.CannotGrant);
        await keeper.PostAsync("/users", new { userName = "neu", password = WindfangFixture.Password, sides = new[] { "management" } }).Ok();
    }
}
