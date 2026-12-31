// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>Regeln, die für jeden Endpunkt gelten, über alle Endpunkte geprüft.</summary>
public sealed class EndpointTests
{
    [Fact]
    public async Task Every_endpoint_refuses_anonymous_callers_and_callers_without_permission()
    {
        await using var server = await WindfangFixture.StartAsync();
        var anonymous = server.Anonymous();
        var nobody = await server.SignInWithAsync();
        var problems = new List<string>();
        var checkedEndpoints = 0;
        foreach (var (method, path, access) in Endpoints(server))
        {
            if (access.AllowAnonymous) continue;
            checkedEndpoints++;
            var one = await anonymous.SendAsync(method, path);
            if (one.Status != HttpStatusCode.Unauthorized || one.Code != SecurityErrors.SignInRequired.Code) problems.Add($"{method} {path} ohne Anmeldung: {(int)one.Status}");
            if (access.AnySignedIn) continue;
            var two = await nobody.SendAsync(method, path);
            if (two.Status != HttpStatusCode.Forbidden || two.Code != CommonErrors.Forbidden.Code) problems.Add($"{method} {path} ohne Recht: {(int)two.Status} {two.Text}");
        }
        Assert.Empty(problems);
        Assert.True(checkedEndpoints > 60, $"nur {checkedEndpoints} Endpunkte gefunden");
    }

    [Fact]
    public async Task Every_writing_endpoint_refuses_requests_from_other_sites()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var problems = new List<string>();
        foreach (var (method, path, _) in Endpoints(server).Where(e => e.Method != HttpMethod.Get))
        {
            admin.SendsMarker = false;
            if ((await admin.SendAsync(method, path)).Code != CommonErrors.CrossSite.Code) problems.Add($"{method} {path} ohne X-Windfang");
            admin.SendsMarker = true;
            if ((await admin.SendAsync(method, path, null, ("Origin", "https://boese.example"))).Code != CommonErrors.CrossSite.Code) problems.Add($"{method} {path} mit fremdem Origin");
        }
        Assert.Empty(problems);
    }

    [Fact]
    public async Task Every_endpoint_waits_for_the_setup()
    {
        await using var server = await WindfangFixture.StartEmptyAsync();
        var client = server.Anonymous();
        var open = new List<string>();
        foreach (var (method, path, _) in Endpoints(server))
        {
            if ((await client.SendAsync(method, path)) is not { Status: HttpStatusCode.ServiceUnavailable, Code: "WFG-1009" }) open.Add($"{method} {path.Split('?')[0]}");
        }
        Assert.Equal(["GET /info", "GET /setup", "POST /setup", "POST /setup/verify"], open.Order());
    }

    [Fact]
    public async Task A_pending_password_change_blocks_everything_else()
    {
        await using var server = await WindfangFixture.StartAsync();
        var user = await server.CreateUserAsync("neu", Permissions.UsersView);
        await server.Get<UserService>().SetPasswordAsync(server.System, user.Id, new PasswordReset { Password = WindfangFixture.Password + "1" });
        var client = await server.SignInAsync("neu", WindfangFixture.Password + "1");
        var open = new List<string>();
        foreach (var (method, path, _) in Endpoints(server).Where(e => !(e.Path == "/session" && e.Method == HttpMethod.Delete)))
        {
            if ((await client.SendAsync(method, path)) is not { Status: HttpStatusCode.Forbidden, Code: "WFG-1012" }) open.Add($"{method} {path}");
        }
        Assert.Equal(["GET /info", "GET /me", "GET /password-policy", "GET /session", "GET /session/external/x", "GET /session/external/x/callback", "POST /session", "PUT /me/password"], open.Order());
    }

    [Fact]
    public async Task Startup_refuses_endpoints_without_side_or_access_rule()
    {
        async Task<string> Refused(Action<IEndpointRouteBuilder> map) =>
            (await Assert.ThrowsAsync<InvalidOperationException>(() => WindfangFixture.StartEmptyAsync(services: s => s.AddSingleton<IApiModule>(new Extra(map))))).Message;

        Assert.Contains("/probe: Seite fehlt", (await Refused(api => api.MapGet("/probe", () => "x").SignedIn())).Replace("HTTP: GET /api/v1", "", StringComparison.Ordinal).Replace("HTTP: GET api/v1", "", StringComparison.Ordinal));
        Assert.Contains("Zugang fehlt", await Refused(api => api.MapGet("/probe", () => "x").On(Side.Office)));
        Assert.Contains("gibt.esNicht", await Refused(api => api.MapGet("/probe", () => "x").On(Side.Management).Require("gibt.esNicht")));
        // Angaben, die niemand je erfüllen könnte, sind ein Versehen.
        Assert.Contains("nur in der Verwaltung", await Refused(api => api.MapGet("/probe", () => "x").OnAllSides().Require(Permissions.UsersView)));
        Assert.Contains("nicht in der Verwaltung", await Refused(api => api.MapGet("/probe", () => "x").OnAllSides().Require(RouteRight.Collect)));
        await using var fine = await WindfangFixture.StartEmptyAsync(services: s => s.AddSingleton<IApiModule>(new Extra(api => api.MapGet("/probe", () => "x").OnAllSides().Require(RouteRight.View, RouteRight.Send))));
    }

    [DbTheory]
    public async Task Unknown_paths_methods_and_types_are_answered_in_the_common_form(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.GetAsync("/gibtesnicht").Fails(CommonErrors.NotFound);
        await admin.PutAsync("/users", new { }).Fails(CommonErrors.NotAllowed);
        await admin.PostAsync("/users/bulk", "{").Fails(CommonErrors.BadRequest);
        await admin.PostAsync("/users/bulk").Fails(CommonErrors.BadRequest);
        await admin.GetAsync($"/users/{Ids.New()}").Fails(CommonErrors.NotFound);
        Assert.NotNull((await admin.GetAsync("/gibtesnicht"))["error"]!["requestId"]);
    }

    /// <summary>Alle Endpunkte der API, die es auf einer Seite gibt, mit ausgefüllten Platzhaltern.</summary>
    internal static IEnumerable<(HttpMethod Method, string Path, EndpointAccess Access)> Endpoints(WindfangFixture server, Side side = Side.Management) => server.Get<SideRouting>().On(side).SelectMany(Requests);

    /// <summary>Anfragen zu einem Endpunkt; leer, wenn er nicht zur API gehört.</summary>
    internal static IEnumerable<(HttpMethod Method, string Path, EndpointAccess Access)> Requests(RouteEndpoint endpoint) => endpoint.RoutePattern.RawText!.TrimStart('/').StartsWith("api/", StringComparison.Ordinal)
        ? endpoint.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Select(m => (HttpMethod.Parse(m), Fill(endpoint.RoutePattern), endpoint.Metadata.GetMetadata<EndpointAccess>()!))
        : [];

    private static string Fill(Microsoft.AspNetCore.Routing.Patterns.RoutePattern pattern) => ("/" + string.Join('/', pattern.PathSegments.Select(s => string.Concat(s.Parts.Select(p => p switch
    {
        Microsoft.AspNetCore.Routing.Patterns.RoutePatternLiteralPart literal => literal.Content,
        Microsoft.AspNetCore.Routing.Patterns.RoutePatternSeparatorPart separator => separator.Content,
        Microsoft.AspNetCore.Routing.Patterns.RoutePatternParameterPart { Name: "number" } => "1",
        _ => "x",
    }))))).Replace("/api/v1", "", StringComparison.Ordinal);

    /// <summary>Weitere Endpunkte für einen Test.</summary>
    internal sealed class Extra(Action<IEndpointRouteBuilder> map) : IApiModule
    {
        public void Map(IEndpointRouteBuilder api) => map(api);
    }
}
