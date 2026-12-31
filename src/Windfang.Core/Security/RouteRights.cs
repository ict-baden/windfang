// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>Recht an einer Strecke. Auf welcher Seite es gilt, folgt aus der Strecke (<see cref="IAccess.HasOnRoute"/>).</summary>
public enum RouteRight
{
    /// <summary>Abgeben, eigene Sendungen sehen und zurückziehen.</summary>
    Send,

    /// <summary>Freigeben, ablehnen, Bereitliegendes zurückziehen, Vertretung eintragen.</summary>
    Approve,

    /// <summary>Über inhaltlich angehaltene Sendungen entscheiden, erneut prüfen lassen.</summary>
    Inspect,

    /// <summary>Freigegebenes abholen.</summary>
    Collect,

    /// <summary>Sendungen und ihren Verlauf lesen, keine Inhalte.</summary>
    View,

    /// <summary>Notfreigabe, wenn die Strecke sie erlaubt.</summary>
    Emergency,
}

/// <summary>Feste Angaben zu den Rechten an Strecken.</summary>
public static class RouteRights
{
    /// <summary>Rechte, mit denen über Sendungen entschieden wird. Das tut immer ein Mensch: API-Zugänge haben sie nie, auch wenn ihre Rolle sie gibt.</summary>
    public static IReadOnlySet<RouteRight> Deciding { get; } = new HashSet<RouteRight> { RouteRight.Approve, RouteRight.Inspect, RouteRight.Emergency };

    /// <summary>Rechte, die eine mitgelieferte Rolle an einer neuen Strecke üblicherweise bekommt. Der Administrator bekommt keine: Rechte an Dateien sind immer ausdrücklich vergeben.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<RouteRight>> Suggested { get; } = new Dictionary<string, IReadOnlyList<RouteRight>>(StringComparer.Ordinal)
    {
        [BuiltInRoles.Sender] = [RouteRight.Send], [BuiltInRoles.Approver] = [RouteRight.Approve, RouteRight.View], [BuiltInRoles.Inspector] = [RouteRight.Inspect, RouteRight.View],
        [BuiltInRoles.Collector] = [RouteRight.Collect], [BuiltInRoles.Viewer] = [RouteRight.View],
    };
}

/// <summary>Rechte einer Rolle an einer Strecke.</summary>
public sealed record RouteRole
{
    /// <summary>Rolle.</summary>
    public required string RoleId { get; init; }

    /// <summary>Name der Rolle.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel des Namens einer unveränderten mitgelieferten Rolle.</summary>
    public string? NameKey { get; init; }

    /// <summary>Kennzeichen einer mitgelieferten Rolle.</summary>
    public string? BuiltIn { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Zahl der direkten Mitglieder.</summary>
    public required int MemberCount { get; init; }

    /// <summary>Rechte an dieser Strecke.</summary>
    public required IReadOnlyList<RouteRight> Rights { get; init; }
}

/// <summary>Neue Rechte einer Rolle an einer Strecke; eine leere Liste nimmt ihr alle.</summary>
public sealed record RouteRoleInput(string? RoleId, IReadOnlyList<RouteRight>? Rights);

/// <summary>Rechte an einer Strecke, von einer Rolle aus gesehen.</summary>
public sealed record RoleRoute(string RouteId, string Name, IReadOnlyList<RouteRight> Rights);

/// <summary>Rechte der Rollen an Strecken: ansehen, vergeben, Personen dazu finden.</summary>
public interface IRouteRights
{
    /// <summary>Alle Rollen mit ihren Rechten an einer Strecke (Recht <c>routes.view</c>).</summary>
    Task<IReadOnlyList<RouteRole>> GetAsync(IAccess access, string routeId, CancellationToken ct = default);

    /// <summary>Ändert die Rechte der genannten Rollen (Recht <c>routes.manage</c>); andere Rollen bleiben. Vergeben kann nur, wer das Recht selbst hat, oder ein Administrator.</summary>
    Task<IReadOnlyList<RouteRole>> SetAsync(IAccess access, string routeId, IReadOnlyList<RouteRoleInput> roles, CancellationToken ct = default);

    /// <summary>Wie <see cref="SetAsync(IAccess, string, IReadOnlyList{RouteRoleInput}, CancellationToken)"/>, in der Transaktion, die die Strecke anlegt.</summary>
    Task SetAsync(DbTx tx, IAccess access, string routeId, IReadOnlyList<RouteRoleInput> roles);

    /// <summary>
    /// Muss aufrufen, wer in seiner Transaktion etwas ändert, woraus Rechte an Strecken folgen: Seiten einer Strecke, <c>office_decides</c>, Vertretungen, Löschen einer Strecke.
    /// Angemeldete sehen die Änderung sofort.
    /// </summary>
    Task ChangedAsync(DbTx tx);

    /// <summary>Aktive Personen, die dieses Recht an der Strecke auf irgendeiner ihrer Seiten wirklich ausüben können, z. B. für Benachrichtigungen. Vertretungen zählen nicht.</summary>
    Task<IReadOnlyList<PrincipalInfo>> HoldersAsync(DbSession session, string routeId, RouteRight right);
}

/// <summary>Umsetzung von <see cref="IRouteRights"/>. Sie pflegt als Einzige die Tabelle <c>route_rights</c>.</summary>
internal sealed class RouteRightsService(Db db, RightsGuard guard, IAuditLog audit) : IRouteRights
{
    private const int MaxRoles = 500;

    public async Task<IReadOnlyList<RouteRole>> GetAsync(IAccess access, string routeId, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesView);
        return await db.ReadAsync(r => ListAsync(r, routeId), ct);
    }

    public async Task<IReadOnlyList<RouteRole>> SetAsync(IAccess access, string routeId, IReadOnlyList<RouteRoleInput> roles, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        return await db.WriteAsync(async tx =>
        {
            await SetAsync(tx, access, routeId, roles);
            return await ListAsync(tx, routeId);
        }, ct);
    }

    public async Task SetAsync(DbTx tx, IAccess access, string routeId, IReadOnlyList<RouteRoleInput> roles)
    {
        access.Require(Permissions.RoutesManage);
        await guard.BeginAsync(tx);
        var route = await RouteNameAsync(tx, routeId);
        var validation = new Validation();
        if (roles.Count > MaxRoles) validation.Add("roles", "common.tooMany", ("max", MaxRoles));
        if (roles.Any(r => string.IsNullOrEmpty(r.RoleId) || r.Rights is null || r.Rights.Any(x => !Enum.IsDefined(x)))) validation.Add("roles", "common.unknownValue");
        if (roles.Select(r => r.RoleId).Distinct(StringComparer.Ordinal).Count() != roles.Count) validation.Add("roles", "common.unknownValue");
        validation.ThrowIfInvalid();
        await AccountStore.ExistingAsync(tx, "security_roles", roles.Select(r => r.RoleId!), "roles");
        var names = (await AccountStore.RoleRefsAsync(tx, [.. roles.Select(r => r.RoleId!)])).ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);
        foreach (var role in roles)
        {
            var before = (await tx.QueryAsync<string>("SELECT granted FROM route_rights WHERE route_id = @routeId AND role_id = @RoleId", new { routeId, role.RoleId })).Select(EnumText.Parse<RouteRight>).ToHashSet();
            var after = role.Rights!.ToHashSet();
            var (added, removed) = (after.Except(before).Order().ToList(), before.Except(after).Order().ToList());
            if (added.Count + removed.Count == 0) continue;
            if (!access.IsAdministrator)
            {
                var own = ((Access)access).Rights.Routes.GetValueOrDefault(routeId)?.Rights;
                var missing = added.Where(r => own?.Contains(r) != true).Select(r => "route." + EnumText.Of(r)).ToList();
                if (missing.Count > 0) throw SecurityErrors.CannotGrant.ForField("roles", null, ("permissions", missing), ("side", "none"));
                if (added.Count > 0) await RightsGuard.RequireCoversSidesOfAsync(tx, access, await RoleService.MemberRefsAsync(tx, role.RoleId!), "roles");
            }
            foreach (var right in added) await tx.ExecuteAsync("INSERT INTO route_rights (route_id, role_id, granted) VALUES (@routeId, @RoleId, @right)", new { routeId, role.RoleId, right = EnumText.Of(right) });
            foreach (var right in removed) await tx.ExecuteAsync("DELETE FROM route_rights WHERE route_id = @routeId AND role_id = @RoleId AND granted = @right", new { routeId, role.RoleId, right = EnumText.Of(right) });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "route.rightsChanged")
            {
                Target = new AuditTarget("route", routeId, route), Changes = new AuditChanges().Add("routeRights", removed, added).Items, Details = new { role = names[role.RoleId!] },
            });
        }
    }

    public Task ChangedAsync(DbTx tx) => guard.BeginAsync(tx);

    public async Task<IReadOnlyList<PrincipalInfo>> HoldersAsync(DbSession session, string routeId, RouteRight right)
    {
        var route = await session.FirstAsync<RouteRow>("SELECT name, from_side, to_side, office_decides FROM routes WHERE id = @routeId", new { routeId });
        if (route is null) return [];
        var grant = new RouteGrant(routeId, EnumText.Parse<Side>(route.FromSide), EnumText.Parse<Side>(route.ToSide), route.OfficeDecides, new HashSet<RouteRight> { right });
        var rows = await session.QueryAsync<HolderRow>(
            """
            SELECT u.id, u.user_name, u.display_name, u.email, u.language, CASE WHEN u.source = 'local' THEN u.sides ELSE p.sides END AS sides
            FROM security_users u LEFT JOIN security_providers p ON p.id = u.source AND p.enabled = 1
            WHERE u.status = 'active' AND EXISTS (
                SELECT 1 FROM route_rights g JOIN security_roles r ON r.id = g.role_id JOIN security_role_members m ON m.role_id = r.id
                WHERE g.route_id = @routeId AND g.granted = @right AND r.status = 'active' AND ((m.member_kind = 'user' AND m.member_id = u.id)
                    OR (m.member_kind = 'group' AND EXISTS (SELECT 1 FROM security_group_members gm JOIN security_groups sg ON sg.id = gm.group_id WHERE gm.group_id = m.member_id AND gm.user_id = u.id AND sg.status = 'active'))))
            ORDER BY u.display_key, u.id
            """, new { routeId, right = EnumText.Of(right) });
        return [.. rows.Where(u => Sides.Read(u.Sides).Any(s => grant.Allows(right, s))).Select(u => new PrincipalInfo(u.Id, ActorKind.User, u.DisplayName, u.UserName, u.Email, true) { Language = u.Language })];
    }

    /// <summary>Rechte an Strecken für die Ansicht einer Rolle.</summary>
    internal static async Task<IReadOnlyList<RoleRoute>> OfRoleAsync(DbSession session, string roleId) =>
    [
        .. (await session.QueryAsync<RoleRouteRow>("SELECT r.id, r.name, g.granted FROM route_rights g JOIN routes r ON r.id = g.route_id WHERE g.role_id = @roleId ORDER BY r.name_key, r.id", new { roleId }))
            .GroupBy(r => (r.Id, r.Name)).Select(g => new RoleRoute(g.Key.Id, g.Key.Name, [.. g.Select(r => EnumText.Parse<RouteRight>(r.Granted)).Order()])),
    ];

    private static async Task<string> RouteNameAsync(DbSession session, string routeId) => await session.ScalarAsync<string>("SELECT name FROM routes WHERE id = @routeId", new { routeId }) ?? throw CommonErrors.NotFound.Error();

    private static async Task<IReadOnlyList<RouteRole>> ListAsync(DbSession session, string routeId)
    {
        await RouteNameAsync(session, routeId);
        var rights = (await session.QueryAsync<GrantRow>("SELECT role_id, granted FROM route_rights WHERE route_id = @routeId", new { routeId })).ToLookup(g => g.RoleId, g => EnumText.Parse<RouteRight>(g.Granted));
        var roles = await session.QueryAsync<RoleRow>(
            "SELECT r.id, r.name, r.built_in, r.name_customized, r.status, (SELECT COUNT(*) FROM security_role_members m WHERE m.role_id = r.id) AS member_count FROM security_roles r ORDER BY r.name_key, r.id");
        return
        [
            .. roles.Select(r => new RouteRole
            {
                RoleId = r.Id, Name = r.Name, NameKey = RoleNames.KeyOf(r.BuiltIn, r.NameCustomized), BuiltIn = r.BuiltIn, Status = r.Status, MemberCount = r.MemberCount, Rights = [.. rights[r.Id].Order()],
            }),
        ];
    }

    private sealed class RouteRow
    {
        public string Name { get; set; } = "";
        public string FromSide { get; set; } = "";
        public string ToSide { get; set; } = "";
        public bool OfficeDecides { get; set; }
    }

    private sealed class HolderRow
    {
        public string Id { get; set; } = "";
        public string UserName { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Email { get; set; }
        public string? Language { get; set; }
        public string? Sides { get; set; }
    }

    private sealed class RoleRouteRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Granted { get; set; } = "";
    }

    private sealed class GrantRow
    {
        public string RoleId { get; set; } = "";
        public string Granted { get; set; } = "";
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
        public bool NameCustomized { get; set; }
        public string Status { get; set; } = "";
        public int MemberCount { get; set; }
    }
}
