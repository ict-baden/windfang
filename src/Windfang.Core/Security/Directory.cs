// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>Treffer der Auswahl von Benutzern und Gruppen.</summary>
public sealed record PrincipalMatch(string Id, string Kind, string Name, string? Detail, string? Email, string Status);

/// <summary>Ergebnis der Auswahl.</summary>
public sealed record PrincipalMatches(IReadOnlyList<PrincipalMatch> Items, bool More);

/// <summary>Namen aus einer eingefügten Liste.</summary>
public sealed record PrincipalResolve(IReadOnlyList<PrincipalFound> Found, IReadOnlyList<string> Missing, IReadOnlyList<string> Ambiguous);

/// <summary>Gefundener Name.</summary>
public sealed record PrincipalFound(string Input, string Id, string Kind, string Name);

/// <summary>Verzeichnis der Konten, Gruppen und Rollen.</summary>
internal sealed class PrincipalDirectory(Db db, Clock clock) : IPrincipalDirectory
{
    private const string UserColumns = "SELECT id, 'user' AS kind, display_name AS name, user_name AS detail, email, language, CASE WHEN status <> 'active' THEN 'locked' ELSE 'active' END AS status, name_key, display_key AS sort FROM security_users";
    private const string GroupColumns = "SELECT id, 'group' AS kind, name, NULL AS detail, email, NULL AS language, status, name_key, name_key AS sort FROM security_groups";
    private const int MaxNames = 1000;

    /// <summary>Einer dieser Zugänge braucht die Auswahl.</summary>
    private static readonly string[] AnyOf = [Permissions.UsersView, Permissions.RolesManage, Permissions.OperationsAlerts];

    public Task<IReadOnlyDictionary<string, PrincipalInfo>> GetAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) => db.ReadAsync(async r =>
        (IReadOnlyDictionary<string, PrincipalInfo>)(await r.QueryAsync<Row>($"{UserColumns} WHERE id {{IN ids}} UNION ALL {GroupColumns} WHERE id {{IN ids}}", new { ids = JsonList.Of(ids) }))
            .ToDictionary(p => p.Id, p => p.ToInfo()), ct);

    public Task<IReadOnlyList<PrincipalInfo>> UsersInRolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default) => UsersAsync(
        """
        WHERE status = 'active' AND (id IN (SELECT m.member_id FROM security_role_members m JOIN security_roles r ON r.id = m.role_id WHERE m.member_kind = 'user' AND r.status = 'active' AND r.id {IN ids})
            OR id IN (SELECT gm.user_id FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id JOIN security_role_members m ON m.member_kind = 'group' AND m.member_id = g.id
                JOIN security_roles r ON r.id = m.role_id WHERE g.status = 'active' AND r.status = 'active' AND r.id {IN ids}))
        """, roleIds, ct);

    public Task<IReadOnlyList<PrincipalInfo>> UsersInGroupsAsync(IReadOnlyCollection<string> groupIds, CancellationToken ct = default) => UsersAsync(
        "WHERE status = 'active' AND id IN (SELECT gm.user_id FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id WHERE g.status = 'active' AND g.id {IN ids})", groupIds, ct);

    public Task<IReadOnlyDictionary<string, RoleRef>> RolesAsync(IReadOnlyCollection<string> roleIds, CancellationToken ct = default) => db.ReadAsync(async r =>
        (IReadOnlyDictionary<string, RoleRef>)(await r.QueryAsync<MembershipRow>("SELECT id, name, built_in, name_customized, status FROM security_roles WHERE id {IN ids}", new { ids = JsonList.Of(roleIds) }))
            .ToDictionary(role => role.Id, role => role.ToRole()), ct);

    /// <summary>Sucht für die Auswahl; Namen, die mit dem Text beginnen, stehen vorn.</summary>
    public async Task<PrincipalMatches> SearchAsync(IAccess access, string? text, PrincipalKind? kind, int limit, CancellationToken ct = default)
    {
        RequireAny(access);
        limit = Math.Clamp(limit, 1, 200);
        var query = text?.Trim() ?? "";
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            $$"""
            SELECT * FROM ({{UserColumns}} UNION ALL {{GroupColumns}}) principals
            WHERE (@kind = '' OR kind = @kind) AND (sort LIKE @contains ESCAPE '\' OR name_key LIKE @contains ESCAPE '\' OR {FOLD COALESCE(email, '')} LIKE @contains ESCAPE '\')
            ORDER BY CASE WHEN sort LIKE @starts ESCAPE '\' OR name_key LIKE @starts ESCAPE '\' THEN 0 ELSE 1 END, sort, id LIMIT @limit
            """, new { kind = kind is null ? "" : EnumText.Of(kind.Value), contains = Like.Contains(query), starts = Like.StartsWith(query), limit = limit + 1 }), ct);
        return new PrincipalMatches([.. rows.Take(limit).Select(p => new PrincipalMatch(p.Id, p.Kind, p.Name, p.Detail, p.Email, p.Status))], rows.Count > limit);
    }

    /// <summary>Aktive Benutzer und Gruppen zum Auswählen für jemanden, der keine Konten sehen darf: gesucht und geliefert wird nur der Name.</summary>
    public async Task<PrincipalMatches> NamesAsync(string? text, int limit, CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 200);
        var query = text?.Trim() ?? "";
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            $$"""
            SELECT * FROM ({{UserColumns}} UNION ALL {{GroupColumns}}) principals WHERE status = 'active' AND sort LIKE @contains ESCAPE '\'
            ORDER BY CASE WHEN sort LIKE @starts ESCAPE '\' THEN 0 ELSE 1 END, sort, id LIMIT @limit
            """, new { contains = Like.Contains(query), starts = Like.StartsWith(query), limit = limit + 1 }), ct);
        return new PrincipalMatches([.. rows.Take(limit).Select(p => new PrincipalMatch(p.Id, p.Kind, p.Name, null, null, p.Status))], rows.Count > limit);
    }

    /// <summary>Ordnet eingefügte Namen zu: Anmeldename, Anzeigename, E-Mail oder Gruppenname, jeweils ganz.</summary>
    public async Task<PrincipalResolve> ResolveAsync(IAccess access, IReadOnlyList<string> names, PrincipalKind? kind, CancellationToken ct = default)
    {
        RequireAny(access);
        if (names.Count > MaxNames) new Validation().Add("names", "common.tooMany", ("max", MaxNames)).ThrowIfInvalid();
        var inputs = names.Select(n => n?.Trim() ?? "").Where(n => n.Length > 0).DistinctBy(NameKey.Of).ToList();
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>(
            $$"""
            SELECT * FROM ({{UserColumns}} UNION ALL {{GroupColumns}}) principals
            WHERE (@kind = '' OR kind = @kind) AND (sort {IN keys} OR name_key {IN keys} OR {FOLD COALESCE(email, '')} {IN keys})
            """, new { kind = kind is null ? "" : EnumText.Of(kind.Value), keys = JsonList.Of(inputs.Select(NameKey.Of)) }), ct);
        var found = new List<PrincipalFound>();
        var missing = new List<string>();
        var ambiguous = new List<string>();
        foreach (var input in inputs)
        {
            var key = NameKey.Of(input);
            var exact = rows.Where(p => p.NameKey == key).ToList(); // Anmeldenamen sind eindeutig und gehen vor
            var matches = exact.Count > 0 ? exact : [.. rows.Where(p => p.Sort == key || NameKey.Of(p.Email) == key)];
            if (matches.Count == 1) found.Add(new PrincipalFound(input, matches[0].Id, matches[0].Kind, matches[0].Name));
            else (matches.Count == 0 ? missing : ambiguous).Add(input);
        }
        return new PrincipalResolve(found, missing, ambiguous);
    }

    private static void RequireAny(IAccess access)
    {
        if (!AnyOf.Any(access.Has)) access.Require(Permissions.UsersView);
    }

    private Task<IReadOnlyList<PrincipalInfo>> UsersAsync(string where, IReadOnlyCollection<string> ids, CancellationToken ct) => db.ReadAsync(async r =>
        (IReadOnlyList<PrincipalInfo>)[.. (await r.QueryAsync<Row>($"{UserColumns} {where} ORDER BY display_key, id", new { ids = JsonList.Of(ids), now = clock.UnixMs })).Select(p => p.ToInfo())], ct);

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Detail { get; set; }
        public string? Email { get; set; }
        public string? Language { get; set; }
        public string Status { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string Sort { get; set; } = "";

        public PrincipalInfo ToInfo() => new(Id, ActorKind.User, Name, Detail, Email, Status == "active") { IsGroup = Kind == "group", Language = Language };
    }
}
