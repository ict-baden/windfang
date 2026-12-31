// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>Rechte an einer Strecke mit dem, was über die Seite entscheidet.</summary>
/// <param name="RouteId">Strecke.</param>
/// <param name="From">Seite, auf der sie beginnt.</param>
/// <param name="To">Seite, auf der sie endet.</param>
/// <param name="OfficeDecides">Entscheiden geht auch auf der Büroseite.</param>
/// <param name="Rights">Rechte.</param>
internal sealed record RouteGrant(string RouteId, Side From, Side To, bool OfficeDecides, IReadOnlySet<RouteRight> Rights)
{
    /// <summary>Das Recht ist vergeben und gilt auf dieser Seite. Die einzige Stelle, an der das entschieden wird.</summary>
    public bool Allows(RouteRight right, Side? side) => Rights.Contains(right) && right switch
    {
        RouteRight.Send => side == From,
        RouteRight.Collect => side == To,
        RouteRight.View => side is not null,
        RouteRight.Approve or RouteRight.Inspect or RouteRight.Emergency => side == Side.Plant || (side == Side.Office && OfficeDecides),
        _ => false,
    };
}

/// <summary>Vertretung beim Freigeben: die Freigaberechte einer anderen Person für eine Zeit.</summary>
/// <param name="Person">Wer vertreten wird.</param>
/// <param name="From">Beginn.</param>
/// <param name="Until">Ende.</param>
/// <param name="Sides">Seiten, auf denen die vertretene Person selbst gerade arbeiten darf; nur dort gilt auch die Vertretung.</param>
/// <param name="Routes">Ihre Rechte an Strecken; weitergegeben wird davon nur das Freigeben.</param>
internal sealed record DeputyGrant(PrincipalRef Person, DateTimeOffset From, DateTimeOffset Until, IReadOnlyList<Side> Sides, IReadOnlyList<RouteGrant> Routes);

/// <summary>Eine wirksame Rolle.</summary>
internal sealed record RoleRights(string Id, string Name, bool IsAdministrator, IReadOnlySet<string> Permissions);

/// <summary>Wirksame Rechte eines Kontos: Vereinigung über seine Rollen. Unveränderlich, gilt für einen Stand der Datenbank.</summary>
internal sealed class EffectiveRights(IReadOnlyList<RoleRights> roles, IReadOnlyList<string> groupIds, IReadOnlyList<RouteGrant>? routes = null, IReadOnlyList<DeputyGrant>? deputies = null)
{
    private readonly HashSet<string> _permissions = [.. roles.SelectMany(r => r.Permissions)];

    public static readonly EffectiveRights None = new([], []);

    public IReadOnlyList<RoleRights> Roles => roles;

    public IReadOnlyList<string> GroupIds => groupIds;

    public bool IsAdministrator { get; } = roles.Any(r => r.IsAdministrator);

    public bool Has(string permission) => IsAdministrator || _permissions.Contains(permission);

    /// <summary>Rechte an Strecken nach deren Kennung.</summary>
    public IReadOnlyDictionary<string, RouteGrant> Routes { get; } = (routes ?? []).ToDictionary(r => r.RouteId, StringComparer.Ordinal);

    /// <summary>Vertretungen, auch künftige; ob eine gerade gilt, sagt ihre Zeit.</summary>
    public IReadOnlyList<DeputyGrant> Deputies { get; } = deputies ?? [];

    public IReadOnlyList<string> PermissionList() => [.. Permissions.All.Select(p => p.Key).Where(Has)];

    /// <summary>
    /// Was diesen Rechten zu den anderen fehlt (leer = umfasst alles). Bei den anderen zählt mit, was sie nur durch eine Vertretung haben, bei diesen nur das eigene: Geliehenes gibt niemand
    /// weiter. Ein Administrator darf auch Rechte an Strecken vergeben, die er selbst nicht hat: Er richtet sie ein, und der Systemverlauf hält es fest.
    /// </summary>
    public IReadOnlyList<string> Missing(EffectiveRights other)
    {
        if (IsAdministrator) return [];
        if (other.IsAdministrator) return ["administrator"];
        var wanted = other.Routes.Values.SelectMany(o => o.Rights.Select(r => (o.RouteId, Right: r)))
            .Concat(other.Deputies.SelectMany(d => d.Routes).Where(r => r.Rights.Contains(RouteRight.Approve)).Select(r => (r.RouteId, Right: RouteRight.Approve)));
        var onRoutes = wanted.Where(w => !Routes.TryGetValue(w.RouteId, out var own) || !own.Rights.Contains(w.Right)).Select(w => w.Right).Distinct().Order();
        return [.. other._permissions.Where(p => !Has(p)).Order(StringComparer.Ordinal), .. onRoutes.Select(r => "route." + EnumText.Of(r))];
    }
}

/// <summary>Rechte eines Handelnden, siehe <see cref="IAccess"/>.</summary>
/// <param name="actor">Wer handelt.</param>
/// <param name="rights">Rechte seiner Rollen.</param>
/// <param name="side">Seite; <c>null</c> nur beim Server selbst.</param>
/// <param name="now">Zeit der Anfrage, für Vertretungen.</param>
/// <param name="system">Der Server selbst.</param>
internal sealed class Access(Actor actor, EffectiveRights rights, Side? side, DateTimeOffset now, bool system = false) : IAccess
{
    public Actor Actor => actor;

    public EffectiveRights Rights => rights;

    /// <summary>Zeit der Anfrage.</summary>
    public DateTimeOffset Now => now;

    public Side? Side => side;

    /// <summary>Allgemeine Rechte gelten nur in der Verwaltung: Auf den anderen Seiten ist auch ein Administrator jemand wie jeder andere.</summary>
    private bool Manages => side == Security.Side.Management;

    public bool IsAdministrator => system || (Manages && rights.IsAdministrator);

    public IReadOnlyList<string> RoleIds { get; } = [.. rights.Roles.Select(r => r.Id)];

    public IReadOnlyList<string> GroupIds => rights.GroupIds;

    public bool Has(string permission) => system || (Manages && rights.Has(permission));

    public void Require(string permission)
    {
        if (Has(permission)) return;
        if (actor.Kind == ActorKind.Anonymous) throw SecurityErrors.SignInRequired.Error();
        throw CommonErrors.Forbidden.With(("permission", permission));
    }

    public void RequireSide(params ReadOnlySpan<Side> sides)
    {
        if (!system && !(side is { } own && sides.Contains(own))) throw CommonErrors.NotFound.Error();
    }

    public bool HasOnRoute(string routeId, RouteRight right)
    {
        if (system) return right == RouteRight.View; // Was der Server von selbst tut, braucht keine Rechte; herausgeben oder freigeben darf er nichts.
        if (actor.Kind == ActorKind.ApiClient && RouteRights.Deciding.Contains(right)) return false;
        return (rights.Routes.TryGetValue(routeId, out var own) && own.Allows(right, side)) || (right == RouteRight.Approve && Represented(routeId).Any());
    }

    public IReadOnlyList<string> RoutesWith(RouteRight right) =>
        [.. rights.Routes.Keys.Concat(right == RouteRight.Approve ? rights.Deputies.SelectMany(d => d.Routes).Select(r => r.RouteId) : []).Distinct(StringComparer.Ordinal).Where(id => HasOnRoute(id, right)).Order(StringComparer.Ordinal)];

    public IReadOnlyList<PrincipalRef> DeputyFor(string routeId) =>
        system || (rights.Routes.TryGetValue(routeId, out var own) && own.Allows(RouteRight.Approve, side)) ? [] : [.. Represented(routeId)];

    private IEnumerable<PrincipalRef> Represented(string routeId) => actor.Kind != ActorKind.User ? [] :
        rights.Deputies.Where(d => d.From <= now && now < d.Until && side is { } here && d.Sides.Contains(here) && d.Routes.Any(r => r.RouteId == routeId && r.Allows(RouteRight.Approve, side))).Select(d => d.Person);
}

/// <summary>
/// Lädt wirksame Rechte und hält sie je Konto, solange sich Konten und Rollen nicht geändert haben. Der Stand kommt bei jeder Anfrage aus
/// der Datenbank; eine Änderung wirkt deshalb sofort und auf allen Knoten.
/// </summary>
internal sealed class RightsLoader
{
    /// <summary>Stand aller Tabellen, aus denen Rechte folgen.</summary>
    public const string Stamp = "security.rights";

    private const int MaxEntries = 5000;
    private readonly ConcurrentDictionary<string, (long Version, EffectiveRights Rights)> _rights = new(StringComparer.Ordinal);

    /// <summary>Spalte für Abfragen, die den Stand gleich mitlesen.</summary>
    public const string VersionColumn = $"(SELECT value FROM stamps WHERE name = '{Stamp}') AS rights_stamp";

    public static async Task<long> VersionAsync(DbSession session) => await session.ScalarAsync<long?>("SELECT value FROM stamps WHERE name = @Stamp", new { Stamp }) ?? 0;

    public async Task<EffectiveRights> LoadAsync(DbSession session, PrincipalKind kind, string id, long version)
    {
        var key = $"{kind}:{id}";
        if (_rights.TryGetValue(key, out var cached) && cached.Version == version) return cached.Rights;
        var rights = await LoadFreshAsync(session, kind, id);
        if (_rights.Count >= MaxEntries) _rights.Clear();
        _rights[key] = (version, rights);
        return rights;
    }

    /// <summary>Rechte aus dem Stand der laufenden Sitzung, ohne Zwischenspeicher (innerhalb von Transaktionen).</summary>
    public static async Task<EffectiveRights> LoadFreshAsync(DbSession session, PrincipalKind kind, string id)
    {
        var groupIds = kind == PrincipalKind.User
            ? await session.QueryAsync<string>(
                "SELECT m.group_id FROM security_group_members m JOIN security_groups g ON g.id = m.group_id WHERE m.user_id = @id AND g.status = 'active' ORDER BY m.group_id", new { id })
            : [];
        var roleIds = await session.QueryAsync<string>(
            """
            SELECT DISTINCT m.role_id FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
            WHERE r.status = 'active' AND ((m.member_kind = @kind AND m.member_id = @id) OR (m.member_kind = 'group' AND m.member_id {IN groups}))
            """,
            new { kind = EnumText.Of(kind), id, groups = JsonList.Of(groupIds) });
        return new EffectiveRights(await RolesAsync(session, roleIds), groupIds, await RoutesAsync(session, roleIds), kind == PrincipalKind.User ? await DeputiesAsync(session, id) : []);
    }

    /// <summary>
    /// Alles, was diese Rollen und diese Konten zusammen geben oder ohne weiteres Zutun noch geben werden; dazu gehört das Freigeben aus laufenden und künftigen Vertretungen. Auch hier zählt mit, was gerade
    /// ruht, etwa weil die vertretene Person gesperrt ist: Es könnte jederzeit wieder gelten.
    /// </summary>
    public static async Task<EffectiveRights> ReachAsync(DbSession session, IReadOnlyCollection<string> roleIds, IReadOnlyCollection<string> userIds, DateTimeOffset now)
    {
        var represented = userIds.Count == 0 ? [] : await session.QueryAsync<string>("SELECT DISTINCT person_id FROM approval_deputies WHERE deputy_id {IN users} AND ends_at > @now", new { users = JsonList.Of(userIds), now });
        var deputies = new List<DeputyGrant>();
        foreach (var person in represented)
        {
            deputies.Add(new DeputyGrant(new PrincipalRef(person, "", ActorKind.User), now, DateTimeOffset.MaxValue, Sides.All, await RoutesAsync(session, await RightsGuard.AllRoleIdsAsync(session, PrincipalKind.User, person))));
        }
        return new EffectiveRights(await RolesAsync(session, roleIds), [], await RoutesAsync(session, roleIds), deputies);
    }

    private static async Task<IReadOnlyList<RouteGrant>> RoutesAsync(DbSession session, IReadOnlyCollection<string> roleIds)
    {
        if (roleIds.Count == 0) return [];
        var rows = await session.QueryAsync<RouteRow>(
            """
            SELECT DISTINCT g.route_id, g.granted, r.from_side, r.to_side, r.office_decides FROM route_rights g JOIN routes r ON r.id = g.route_id WHERE g.role_id {IN ids}
            """, new { ids = JsonList.Of(roleIds) });
        return
        [
            .. rows.GroupBy(r => r.RouteId, StringComparer.Ordinal).Select(g => new RouteGrant(g.Key, EnumText.Parse<Side>(g.First().FromSide), EnumText.Parse<Side>(g.First().ToSide), g.First().OfficeDecides,
                g.Select(r => EnumText.Parse<RouteRight>(r.Granted)).ToHashSet())),
        ];
    }

    /// <summary>Wen dieser Benutzer vertritt. Gesperrte Personen lassen sich nicht vertreten: Ihre Rechte ruhen. Auf einer Seite, die der vertretenen Person fehlt, ruhen sie ebenso.</summary>
    private static async Task<IReadOnlyList<DeputyGrant>> DeputiesAsync(DbSession session, string userId)
    {
        var rows = await session.QueryAsync<DeputyRow>(
            $"""
            SELECT d.person_id, u.display_name, d.starts_at, d.ends_at, {AccountStore.SidesColumn} AS sides FROM approval_deputies d JOIN security_users u ON u.id = d.person_id WHERE d.deputy_id = @userId AND u.status = 'active' ORDER BY d.starts_at, d.id
            """, new { userId });
        var result = new List<DeputyGrant>();
        foreach (var row in rows)
        {
            var roles = await session.QueryAsync<string>(
                """
                SELECT DISTINCT m.role_id FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
                WHERE r.status = 'active' AND ((m.member_kind = 'user' AND m.member_id = @PersonId) OR (m.member_kind = 'group' AND m.member_id IN (
                    SELECT gm.group_id FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id WHERE gm.user_id = @PersonId AND g.status = 'active')))
                """, new { row.PersonId });
            result.Add(new DeputyGrant(new PrincipalRef(row.PersonId, row.DisplayName, ActorKind.User), row.StartsAt, row.EndsAt, Sides.Read(row.Sides), await RoutesAsync(session, roles)));
        }
        return result;
    }

    private static async Task<IReadOnlyList<RoleRights>> RolesAsync(DbSession session, IReadOnlyCollection<string> ids)
    {
        if (ids.Count == 0) return [];
        var args = new { ids = JsonList.Of(ids) };
        var roles = await session.QueryAsync<RoleRow>("SELECT id, name, built_in FROM security_roles WHERE id {IN ids} ORDER BY id", args);
        var permissions = (await session.QueryAsync<PermissionRow>("SELECT role_id, permission FROM security_role_permissions WHERE role_id {IN ids}", args)).ToLookup(p => p.RoleId, p => p.Permission);
        return [.. roles.Select(r => new RoleRights(r.Id, r.Name, r.BuiltIn == BuiltInRoles.Administrator, permissions[r.Id].ToHashSet(StringComparer.Ordinal)))];
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
    }

    private sealed class RouteRow
    {
        public string RouteId { get; set; } = "";
        public string Granted { get; set; } = "";
        public string FromSide { get; set; } = "";
        public string ToSide { get; set; } = "";
        public bool OfficeDecides { get; set; }
    }

    private sealed class DeputyRow
    {
        public string PersonId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public DateTimeOffset StartsAt { get; set; }
        public DateTimeOffset EndsAt { get; set; }
        public string? Sides { get; set; }
    }

    private sealed class PermissionRow
    {
        public string RoleId { get; set; } = "";
        public string Permission { get; set; } = "";
    }
}

/// <summary>Arten von Konten in den Rollenmitgliedern.</summary>
public enum PrincipalKind
{
    /// <summary>Benutzer.</summary>
    User,

    /// <summary>Gruppe.</summary>
    Group,

    /// <summary>API-Zugang.</summary>
    ApiClient,
}

/// <summary>Kennzeichen der mitgelieferten Rollen.</summary>
public static class BuiltInRoles
{
    /// <summary>Alle allgemeinen Rechte, unveränderlich. Rechte an Strecken sind nicht darin.</summary>
    public const string Administrator = "administrator";

    /// <summary>Gibt Sendungen ab.</summary>
    public const string Sender = "sender";

    /// <summary>Gibt Sendungen frei oder lehnt sie ab.</summary>
    public const string Approver = "approver";

    /// <summary>Entscheidet über angehaltene Sendungen.</summary>
    public const string Inspector = "inspector";

    /// <summary>Holt Freigegebenes ab.</summary>
    public const string Collector = "collector";

    /// <summary>Liest Sendungen, Protokoll und Nachweis.</summary>
    public const string Viewer = "viewer";

    /// <summary>Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<string> All { get; } = [Administrator, Sender, Approver, Inspector, Collector, Viewer];
}
