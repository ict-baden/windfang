// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Benutzer, Gruppen, Rollen, Rechtekatalog, Sitzungen, API-Zugänge.</summary>
internal sealed class AccountsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        MapPermissions(api);
        MapUsers(api.MapGroup("/users").WithTags("Users").On(Side.Management).Require(Permissions.UsersManage));
        MapGroups(api.MapGroup("/groups").WithTags("Groups").On(Side.Management).Require(Permissions.UsersManage));
        MapRoles(api.MapGroup("/roles").WithTags("Roles").On(Side.Management).Require(Permissions.RolesManage));
        MapSessions(api.MapGroup("/sessions").WithTags("Sessions").On(Side.Management).Require(Permissions.UsersSessions));
        MapRoutes(api.MapGroup("/routes/{id}/roles").WithTags("Routes").On(Side.Management));
        MapClients(api.MapGroup("/api-clients").WithTags("API clients").On(Side.Management).Require(Permissions.ApiClientsManage));
    }

    private static void MapPermissions(IEndpointRouteBuilder api)
    {
        api.MapGet("/permissions", () => PermissionCatalogue.Current).WithTags("Permissions").On(Side.Management).SignedIn().WithSummary("Permission catalogue");
        string[] pickers = [Permissions.UsersView, Permissions.RolesManage, Permissions.OperationsAlerts];
        api.MapGet("/principals", (IAccess access, PrincipalDirectory directory, string? q, string? kind, int? limit, CancellationToken ct) =>
        {
            if (limit is < 1 or > 200) throw ListRequest.BadParameter("limit");
            return directory.SearchAsync(access, q, Kind(kind), limit ?? 50, ct);
        }).WithTags("Users").On(Side.Management).Require(pickers).WithSummary("Search users and groups");
        api.MapPost("/principals/resolve", (PrincipalNames input, IAccess access, PrincipalDirectory directory, CancellationToken ct) =>
            directory.ResolveAsync(access, new IdList { Ids = input.Names }.Checked(), input.Kind, ct)).WithTags("Users").On(Side.Management).Require(pickers).WithSummary("Find users and groups by name");
    }

    private static void MapUsers(RouteGroupBuilder users)
    {
        users.MapGet("", (IAccess access, UserService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.UsersView).WithSummary("List users");
        users.MapGet("/{id}", async (string id, HttpContext context, IAccess access, UserService service, CancellationToken ct) =>
        {
            var user = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, user, user.Version);
        }).Require(Permissions.UsersView).WithSummary("Get a user");
        users.MapPost("", async (UserCreate input, HttpContext context, IAccess access, UserService service, CancellationToken ct) =>
        {
            var user = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/users/{user.Id}", user, user.Version);
        }).WithSummary("Create a user");
        users.MapPatch("/{id}", async (string id, UserUpdate input, HttpContext context, IAccess access, UserService service, CancellationToken ct) =>
        {
            var user = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, user, user.Version);
        }).WithSummary("Change a user");
        users.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, UserService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a user");
        users.MapPut("/{id}/password", async (string id, PasswordReset input, IAccess access, UserService service, CancellationToken ct) =>
        {
            await service.SetPasswordAsync(access, id, input, ct);
            return TypedResults.NoContent();
        }).WithSummary("Set a new password; ends all sessions of the user");
        users.MapPost("/bulk", (BulkRequest input, IAccess access, UserService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Lock, unlock or delete several users");
        users.MapGet("/{id}/access", (string id, IAccess access, UserService service, CancellationToken ct) => service.AccessAsync(access, id, ct))
            .Require(Permissions.UsersView).WithSummary("Effective rights of a user and where they come from");
        users.MapGet("/{id}/sessions", async (string id, IAccess access, RequestIdentity identity, SessionService sessions, CancellationToken ct) =>
            new ItemList<SessionInfo>(await sessions.OfUserAsync(access, id, identity.SessionId, ct))).Require(Permissions.UsersSessions).WithSummary("Sessions of a user");
        users.MapDelete("/{id}/sessions", async (string id, IAccess access, SessionService sessions, CancellationToken ct) =>
            new EndedSessions(await sessions.EndAllAsync(access, id, null, ct))).Require(Permissions.UsersSessions).WithSummary("End all sessions of a user");
        users.MapGet("/report", ReportAsync).Require(Permissions.UsersView).WithSummary("All users with their roles, as JSON, CSV or XLSX");
    }

    private static async Task<IResult> ReportAsync(HttpContext context, IAccess access, UserService service, ISettings settings, ITexts texts, CancellationToken ct, string? format = "json")
    {
        if (format is not ("json" or "csv" or "xlsx")) throw ListRequest.BadParameter("format");
        var items = await service.ReportAsync(access, ct);
        if (format == "json") return TypedResults.Ok(new ItemList<UserReportItem>(items));
        var language = await ExportStream.LanguageAsync(context, settings);
        var titles = new[] { "userName", "displayName", "source", "status", "lastLoginAt", "role", "roleStatus", "via" }.Select(c => texts.Get(language, $"security.report.{c}")).ToList();
        if (format == "xlsx")
        {
            var book = await ExportFile.WorkbookAsync(context, "users.xlsx", texts.Get(language, "security.report.title"), titles);
            foreach (var row in Rows()) await book.RowAsync(row);
            await book.CompleteAsync();
            return Results.Empty;
        }
        var separator = Csv.Separator(language);
        var file = ExportStream.Start(context, "users.csv", "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(separator, titles));
        foreach (var row in Rows()) await file.WriteAsync(Csv.Line(separator, row));
        await file.FlushAsync();
        return Results.Empty;

        IEnumerable<object?[]> Rows()
        {
            foreach (var item in items)
            {
                object?[] user = [item.UserName, item.User.Name, item.Source, texts.Get(language, $"security.status.{item.Status}"), item.LastLoginAt];
                if (item.Roles.Count == 0) yield return [.. user, null, null, null];
                foreach (var role in item.Roles)
                {
                    var via = string.Join(", ", (role.Direct ? [texts.Get(language, "security.report.direct")] : Array.Empty<string>()).Concat(role.ViaGroups.Select(g => g.Name)));
                    yield return [.. user, role.NameKey is null ? role.Name : texts.Get(language, role.NameKey), texts.Get(language, $"security.status.{role.Status}"), via];
                }
            }
        }
    }

    private static void MapGroups(RouteGroupBuilder groups)
    {
        groups.MapGet("", (IAccess access, GroupService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.UsersView).WithSummary("List groups");
        groups.MapGet("/{id}", async (string id, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var group = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, group, group.Version);
        }).Require(Permissions.UsersView).WithSummary("Get a group");
        groups.MapPost("", async (GroupInput input, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var group = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/groups/{group.Id}", group, group.Version);
        }).WithSummary("Create a group");
        groups.MapPatch("/{id}", async (string id, GroupInput input, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var group = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, group, group.Version);
        }).WithSummary("Change a group");
        groups.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a group");
        groups.MapPost("/bulk", (BulkRequest input, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several groups");
        groups.MapPost("/{id}/members", async (string id, IdList input, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var group = await service.AddMembersAsync(access, id, input.Checked(), ct);
            return Versions.Ok(context, group, group.Version);
        }).WithSummary("Add members to a group");
        groups.MapDelete("/{id}/members/{userId}", async (string id, string userId, HttpContext context, IAccess access, GroupService service, CancellationToken ct) =>
        {
            var group = await service.RemoveMemberAsync(access, id, userId, ct);
            return Versions.Ok(context, group, group.Version);
        }).WithSummary("Remove a member from a group");
    }

    private static void MapRoles(RouteGroupBuilder roles)
    {
        string[] readers = [Permissions.UsersView, Permissions.RolesManage];
        roles.MapGet("", (HttpContext context, IAccess access, RoleService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ExportStream.RequestLanguage(context), ct)).Require(readers).WithSummary("List roles");
        roles.MapGet("/{id}", async (string id, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var role = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, role, role.Version);
        }).Require(readers).WithSummary("Get a role");
        roles.MapPost("", async (RoleInput input, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var role = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/roles/{role.Id}", role, role.Version);
        }).WithSummary("Create a role");
        roles.MapPost("/{id}/duplicate", async (string id, NameInput input, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var role = await service.DuplicateAsync(access, id, input.Name, ct);
            return Versions.Created(context, $"/roles/{role.Id}", role, role.Version);
        }).WithSummary("Copy a role without its members");
        roles.MapPatch("/{id}", async (string id, RoleInput input, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var role = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, role, role.Version);
        }).WithSummary("Change a role");
        roles.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a role");
        roles.MapPost("/bulk", (BulkRequest input, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several roles");
        roles.MapPost("/{id}/members", async (string id, RoleMembers input, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            if (input.Members is null or { Count: 0 }) throw new Validation().Add("members", "common.required").ToException();
            var role = await service.AddMembersAsync(access, id, input.Members, ct);
            return Versions.Ok(context, role, role.Version);
        }).WithSummary("Add members to a role");
        roles.MapDelete("/{id}/members/{kind}/{memberId}", async (string id, string kind, string memberId, HttpContext context, IAccess access, RoleService service, CancellationToken ct) =>
        {
            var role = await service.RemoveMemberAsync(access, id, new MemberRef(Kind(kind) ?? throw CommonErrors.NotFound.Error(), memberId), ct);
            return Versions.Ok(context, role, role.Version);
        }).WithSummary("Remove a member from a role");
    }

    private static void MapRoutes(RouteGroupBuilder roles)
    {
        roles.MapGet("", async (string id, IAccess access, IRouteRights rights, CancellationToken ct) => new ItemList<RouteRole>(await rights.GetAsync(access, id, ct)))
            .Require(Permissions.RoutesView).WithSummary("All roles with their rights on a route");
        roles.MapPut("", async (string id, RouteRoles input, IAccess access, IRouteRights rights, CancellationToken ct) =>
            new ItemList<RouteRole>(await rights.SetAsync(access, id, input.Roles ?? throw new Validation().Add("roles", "common.required").ToException(), ct)))
            .Require(Permissions.RoutesManage).WithSummary("Change the rights of the named roles on a route; other roles keep theirs");
    }

    private static void MapSessions(RouteGroupBuilder sessions)
    {
        sessions.MapGet("", (IAccess access, RequestIdentity identity, SessionService service, ListRequest list, CancellationToken ct) =>
            service.ListAsync(access, list.Query, identity.SessionId, ct)).WithSummary("List sessions of all users");
        sessions.MapDelete("/{id}", async (string id, IAccess access, SessionService service, CancellationToken ct) =>
        {
            await service.EndAsync(access, id, ownOnly: false, ct);
            return TypedResults.NoContent();
        }).WithSummary("End a session");
    }

    private static void MapClients(RouteGroupBuilder clients)
    {
        clients.MapGet("", (IAccess access, ApiClientService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List API clients");
        clients.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var client = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, client, client.Version);
        }).WithSummary("Get an API client");
        clients.MapPost("", async (ApiClientInput input, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/api-clients/{created.Client.Id}", created, created.Client.Version);
        }).WithSummary("Create an API client; only this answer contains the key");
        clients.MapPatch("/{id}", async (string id, ApiClientInput input, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var client = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, client, client.Version);
        }).WithSummary("Change an API client");
        clients.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an API client");
        clients.MapPost("/bulk", (BulkRequest input, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return service.BulkAsync(access, action, ids, ct);
        }).WithSummary("Enable, disable or delete several API clients");
        clients.MapPost("/{id}/keys", async (string id, KeyRenewal input, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var renewed = await service.RenewKeyAsync(access, id, input.GraceHours, ct);
            return Versions.Ok(context, renewed, renewed.Client.Version);
        }).WithSummary("Issue a new key; the previous keys expire after the grace period");
        clients.MapDelete("/{id}/keys/{keyId}", async (string id, string keyId, HttpContext context, IAccess access, ApiClientService service, CancellationToken ct) =>
        {
            var client = await service.DeleteKeyAsync(access, id, keyId, ct);
            return Versions.Ok(context, client, client.Version);
        }).WithSummary("Revoke a key");
    }

    private static PrincipalKind? Kind(string? text) =>
        string.IsNullOrEmpty(text) ? null : EnumText.TryParse<PrincipalKind>(text, out var kind) ? kind : throw ListRequest.BadParameter("kind");
}

/// <summary>Name für eine Kopie.</summary>
internal sealed record NameInput(string? Name);

/// <summary>Namen zum Auflösen.</summary>
internal sealed record PrincipalNames(IReadOnlyList<string>? Names, PrincipalKind? Kind = null);

/// <summary>Neue Mitglieder einer Rolle.</summary>
internal sealed record RoleMembers(IReadOnlyList<MemberRef>? Members);

/// <summary>Neue Rechte an einer Strecke.</summary>
internal sealed record RouteRoles(IReadOnlyList<RouteRoleInput>? Roles);

/// <summary>Neuer Schlüssel.</summary>
internal sealed record KeyRenewal
{
    /// <summary>So lange gelten die bisherigen Schlüssel weiter.</summary>
    public int GraceHours { get; init; } = 24;
}

/// <summary>Katalog der Rechte für die Rollenverwaltung.</summary>
internal sealed record PermissionCatalogue(IReadOnlyList<CatalogueArea> Areas, IReadOnlyList<CataloguePermission> Permissions)
{
    public static PermissionCatalogue Current { get; } = new(
        [.. Core.Security.Permissions.All.Select(p => p.Area).Distinct().Select(a => new CatalogueArea(a, $"security.area.{a}"))],
        [.. Core.Security.Permissions.All.Select(p => new CataloguePermission(p.Key, p.Area, p.LabelKey, p.DescriptionKey, p.Requires, p.Elevated))]);
}

/// <summary>Bereich im Katalog.</summary>
internal sealed record CatalogueArea(string Id, string LabelKey);

/// <summary>Allgemeines Recht im Katalog.</summary>
internal sealed record CataloguePermission(string Key, string Area, string LabelKey, string DescriptionKey, IReadOnlyList<string> Requires, bool Elevated);
