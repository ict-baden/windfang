// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Types;
using Microsoft.AspNetCore.Routing.Patterns;
using Windfang.Core.Routes;
using Windfang.Core.Security;

namespace Windfang.Api;

/// <summary>Strecken und eigene Dateitypen. Die Rechte der Rollen an einer Strecke stehen in <see cref="AccountsApi"/>.</summary>
internal sealed class RoutesApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/routes/mine", async (IAccess access, RouteService service, CancellationToken ct) => new ItemList<MyRoute>(await service.MineAsync(access, ct)))
            .WithTags("Routes").On(Side.Office, Side.Plant).SignedIn().WithSummary("Routes on this side with your rights and what is allowed there");
        MapRoutes(api.MapGroup("/routes").WithTags("Routes").On(Side.Management).Require(Permissions.RoutesManage));
        MapFileTypes(api.MapGroup("/file-types").WithTags("File types").On(Side.Management).Require(Permissions.RoutesManage));
    }

    private static void MapRoutes(RouteGroupBuilder routes)
    {
        var one = routes.MapGroup(RoutePatternFactory.Parse("/{id}", null, new { id = new NotMine() }));
        routes.MapGet("", async (IAccess access, RouteService service, CancellationToken ct) => new ItemList<RouteItem>(await service.ListAsync(access, ct))).Require(Permissions.RoutesView).WithSummary("List routes");
        routes.MapGet("/template", (IAccess access, RouteService service, CancellationToken ct) => service.TemplateAsync(access, ct)).WithSummary("Usual rights of the roles, for a new route");
        one.MapGet("", async (string id, HttpContext context, IAccess access, RouteService service, CancellationToken ct) =>
        {
            var route = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, route, route.Version);
        }).Require(Permissions.RoutesView).WithSummary("Get a route");
        routes.MapPost("", async (RouteInput input, HttpContext context, IAccess access, RouteService service, CancellationToken ct) =>
        {
            var route = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/routes/{route.Id}", route, route.Version);
        }).WithSummary("Create a route, as a draft or already active");
        one.MapPatch("", async (string id, RouteInput input, HttpContext context, IAccess access, RouteService service, CancellationToken ct) =>
        {
            var route = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, route, route.Version);
        }).WithSummary("Change a route: rules, or its state (active, paused, archived)");
        one.MapDelete("", async (string id, HttpContext context, IAccess access, RouteService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a route that has never carried a shipment");
    }

    private static void MapFileTypes(RouteGroupBuilder types)
    {
        types.MapGet("", async (IAccess access, FileTypeService service, CancellationToken ct) => new ItemList<FileTypeItem>(await service.ListAsync(access, ct))).Require(Permissions.RoutesView).WithSummary("List your own file types");
        types.MapGet("/known", () => new KnownFileTypes(FileTypes.All, FileTypeService.Containers)).Require(Permissions.RoutesView).WithSummary("File types the inspection knows, and the containers of your own types");
        types.MapPost("/suggest", (FileSamples input, IAccess access, FileTypeSuggester suggester, CancellationToken ct) => suggester.SuggestAsync(access, input, ct)).WithSummary("Suggest a file type from the first bytes of sample files; nothing is stored");
        types.MapGet("/{id}", async (string id, HttpContext context, IAccess access, FileTypeService service, CancellationToken ct) =>
        {
            var type = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, type, type.Version);
        }).Require(Permissions.RoutesView).WithSummary("Get a file type");
        types.MapPost("", async (FileTypeInput input, HttpContext context, IAccess access, FileTypeService service, CancellationToken ct) =>
        {
            var type = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/file-types/{type.Id}", type, type.Version);
        }).WithSummary("Create a file type");
        types.MapPatch("/{id}", async (string id, FileTypeInput input, HttpContext context, IAccess access, FileTypeService service, CancellationToken ct) =>
        {
            var type = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, type, type.Version);
        }).WithSummary("Change a file type");
        types.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, FileTypeService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a file type no route allows");
    }

    /// <summary>„mine“ gibt es nur auf Büro- und Anlagenseite; in der Verwaltung ist es keine Kennung, sondern eine unbekannte Adresse.</summary>
    private sealed class NotMine : IRouteConstraint
    {
        public bool Match(HttpContext? httpContext, IRouter? route, string routeKey, RouteValueDictionary values, RouteDirection routeDirection) => values[routeKey] as string != "mine";
    }

    /// <summary>Eingebaute Dateitypen.</summary>
    /// <param name="Items">Alle Typen, nach Gruppe geordnet.</param>
    /// <param name="Containers">Behälter, die ein eigener Typ verlangen kann.</param>
    public sealed record KnownFileTypes(IReadOnlyList<FileTypeInfo> Items, IReadOnlyList<string> Containers);
}
