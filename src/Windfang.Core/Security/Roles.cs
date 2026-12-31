// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Rolle in Listen.</summary>
public sealed record RoleItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel des Namens einer unveränderten mitgelieferten Rolle.</summary>
    public string? NameKey { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Textschlüssel der Beschreibung.</summary>
    public string? DescriptionKey { get; init; }

    /// <summary>Kennzeichen einer mitgelieferten Rolle.</summary>
    public string? BuiltIn { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Zahl der Mitglieder (Benutzer, Gruppen, API-Zugänge).</summary>
    public required int MemberCount { get; init; }

    /// <summary>Zahl der allgemeinen Rechte, wirksam nur in der Verwaltung.</summary>
    public required int PermissionCount { get; init; }

    /// <summary>Zahl der Strecken, an denen die Rolle Rechte hat.</summary>
    public required int RouteCount { get; init; }

    /// <summary>Enthält weitreichende Rechte.</summary>
    public required bool Elevated { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Rolle mit Rechten und Mitgliedern.</summary>
public sealed record RoleDetail
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Textschlüssel des Namens.</summary>
    public string? NameKey { get; init; }

    /// <summary>Beschreibung.</summary>
    public string? Description { get; init; }

    /// <summary>Textschlüssel der Beschreibung.</summary>
    public string? DescriptionKey { get; init; }

    /// <summary>Kennzeichen einer mitgelieferten Rolle.</summary>
    public string? BuiltIn { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Alles außer den Mitgliedern ist änderbar.</summary>
    public required bool Editable { get; init; }

    /// <summary>Allgemeine Rechte.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Rechte an Strecken; vergeben werden sie an der Strecke.</summary>
    public required IReadOnlyList<RoleRoute> Routes { get; init; }

    /// <summary>Mitglieder.</summary>
    public required IReadOnlyList<RoleMember> Members { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Mitglied einer Rolle.</summary>
public sealed record RoleMember(string Id, PrincipalKind Kind, string Name, string Status);

/// <summary>Verweis auf ein Mitglied in Anfragen.</summary>
public sealed record MemberRef(PrincipalKind Kind, string Id);

/// <summary>Neue oder geänderte Rolle; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record RoleInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Beschreibung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public Optional<string> Status { get; init; }

    /// <summary>Alle allgemeinen Rechte.</summary>
    public Optional<IReadOnlyList<string>> Permissions { get; init; }

    /// <summary>Alle Mitglieder.</summary>
    public Optional<IReadOnlyList<MemberRef>> Members { get; init; }
}

/// <summary>Rollen verwalten.</summary>
internal sealed class RoleService(Db db, RightsGuard guard, IAuditLog audit, IEventHub events, ITexts texts, Clock clock)
{
    private static readonly ListDefinition Roles = new ListDefinition(
            "r.*, (SELECT COUNT(*) FROM security_role_members m WHERE m.role_id = r.id) AS member_count, (SELECT COUNT(DISTINCT g.route_id) FROM route_rights g WHERE g.role_id = r.id) AS route_count", "security_roles r", "r.id")
        .Text("name", RoleNames.Shown("r.name", "name"), RoleNames.Shown("r.name_key", "key")).Token("status", "r.status").Time("createdAt", "r.created_at")
        .Search(RoleNames.Shown("r.name", "name"), "COALESCE(r.description, '')").DefaultSort("name");

    /// <summary>Rollen; Suche und Reihenfolge gelten für die Namen in <paramref name="language"/>, so wie die Oberfläche sie zeigt.</summary>
    public async Task<Page<RoleItem>> ListAsync(IAccess access, ListQuery query, string? language = null, CancellationToken ct = default)
    {
        RequireRead(access);
        return await db.ReadAsync(async r =>
        {
            var page = await Roles.PageAsync<Row>(r, query, args: RoleNames.Parameters(texts, language));
            var permissions = (await r.QueryAsync<PermissionRow>("SELECT role_id, permission FROM security_role_permissions WHERE role_id {IN ids}", new { ids = JsonList.Of(page.Items.Select(i => i.Id)) }))
                .ToLookup(p => p.RoleId, p => p.Permission);
            return page.Select(role =>
            {
                var keys = role.IsAdministrator ? [.. Permissions.All.Select(p => p.Key)] : permissions[role.Id].Where(p => Permissions.Find(p) is not null).ToList();
                return new RoleItem
                {
                    Id = role.Id, Name = role.Name, NameKey = RoleNames.KeyOf(role.BuiltIn, role.NameCustomized), Description = role.Description,
                    DescriptionKey = RoleNames.DescriptionKeyOf(role.BuiltIn, role.DescriptionCustomized), BuiltIn = role.BuiltIn, Status = role.Status, MemberCount = role.MemberCount,
                    PermissionCount = keys.Count, RouteCount = role.RouteCount, Elevated = keys.Any(k => Permissions.Find(k)!.Elevated), CreatedAt = role.CreatedAt, Version = role.Version,
                };
            });
        }, ct);
    }

    public async Task<RoleDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        RequireRead(access);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    public async Task<RoleDetail> CreateAsync(IAccess access, RoleInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        var role = Apply(new Row { Id = Ids.New(), Status = "active" }, input);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            await InsertAsync(tx, access, role);
            var changes = new AuditChanges().Add("name", null, role.Name).Add("status", null, role.Status);
            await RightsAsync(tx, role, input, changes);
            await RightsGuard.RequireCoversRolesAsync(tx, access, [role.Id]);
            await RightsGuard.RequireCoversSidesOfAsync(tx, access, await MembersAsync(tx, role, input, changes), "members");
            await RecordAsync(tx, access, "role.created", role, changes, "created");
            return await DetailAsync(tx, role.Id);
        }, ct);
    }

    public async Task<RoleDetail> DuplicateAsync(IAccess access, string id, string? name, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        var validation = new Validation();
        var newName = validation.Required("name", name, 100);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var source = await LoadAsync(tx, id, null);
            await RightsGuard.RequireCoversRolesAsync(tx, access, [id]);
            var role = new Row { Id = Ids.New(), Name = newName, Description = source.Description, Status = "active" };
            await InsertAsync(tx, access, role);
            if (source.IsAdministrator)
            {
                foreach (var permission in Permissions.All) await tx.ExecuteAsync("INSERT INTO security_role_permissions (role_id, permission) VALUES (@Id, @Key)", new { role.Id, permission.Key });
            }
            else await tx.ExecuteAsync("INSERT INTO security_role_permissions (role_id, permission) SELECT @newId, permission FROM security_role_permissions WHERE role_id = @id", new { newId = role.Id, id });
            await tx.ExecuteAsync("INSERT INTO route_rights (route_id, role_id, granted) SELECT route_id, @newId, granted FROM route_rights WHERE role_id = @id", new { newId = role.Id, id });
            await RecordAsync(tx, access, "role.created", role, new AuditChanges().Add("name", null, role.Name), "created", new { copiedFrom = source.Name });
            return await DetailAsync(tx, role.Id);
        }, ct);
    }

    public async Task<RoleDetail> UpdateAsync(IAccess access, string id, RoleInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return await db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, input, version), ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default) => DeleteCoreAsync(access, id, version, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return action switch
        {
            "enable" or "disable" => BulkResult.RunAsync(ids, id => db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, new RoleInput { Status = action == "enable" ? "active" : "disabled" }, null), ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteCoreAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    public async Task<RoleDetail> AddMembersAsync(IAccess access, string id, IReadOnlyList<MemberRef> members, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx); // vor dem Lesen: Sonst ginge verloren, was gleichzeitig jemand anders ändert.
            var current = await MemberRefsAsync(tx, id);
            return await UpdateCoreAsync(tx, access, id, new RoleInput { Members = new Optional<IReadOnlyList<MemberRef>>([.. current.Union(members)], true) }, null);
        }, ct);
    }

    public async Task<RoleDetail> RemoveMemberAsync(IAccess access, string id, MemberRef member, CancellationToken ct = default)
    {
        access.Require(Permissions.RolesManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var current = await MemberRefsAsync(tx, id);
            if (!current.Contains(member)) throw CommonErrors.NotFound.Error();
            return await UpdateCoreAsync(tx, access, id, new RoleInput { Members = new Optional<IReadOnlyList<MemberRef>>([.. current.Where(m => m != member)], true) }, null);
        }, ct);
    }

    private static void RequireRead(IAccess access)
    {
        if (!access.Has(Permissions.RolesManage)) access.Require(Permissions.UsersView);
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var role = await session.FirstAsync<Row>("SELECT * FROM security_roles WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || role.Version == version ? role : throw CommonErrors.Changed.With(("version", role.Version));
    }

    private static Row Apply(Row old, RoleInput input)
    {
        var validation = new Validation();
        var role = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            Status = input.Status.Or(old.Status),
        };
        if (role.Status is not ("active" or "disabled")) validation.Add("status", "common.unknownValue");
        if (input.Permissions.HasValue)
        {
            var unknown = (input.Permissions.Value ?? []).Where(p => Permissions.Find(p) is null).ToList();
            if (unknown.Count > 0) validation.Add("permissions", "common.unknownReference", ("ids", unknown));
        }
        validation.ThrowIfInvalid();
        role.NameCustomized |= role.Name != old.Name && old.Name.Length > 0;
        role.DescriptionCustomized |= role.Description != old.Description;
        return role;
    }

    private static async Task RequireFreeNameAsync(DbTx tx, Row role)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_roles WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(role.Name), role.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task InsertAsync(DbTx tx, IAccess access, Row role)
    {
        await RequireFreeNameAsync(tx, role);
        await tx.ExecuteAsync(
            """
            INSERT INTO security_roles (id, name, name_key, description, name_customized, description_customized, status, created_at, created_by, updated_at, updated_by, version)
            VALUES (@Id, @Name, @nameKey, @Description, 0, 0, @Status, @now, @by, @now, @by, 1)
            """, new { role.Id, role.Name, nameKey = NameKey.Of(role.Name), role.Description, role.Status, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
    }

    private async Task<RoleDetail> UpdateCoreAsync(DbTx tx, IAccess access, string id, RoleInput input, int? version)
    {
        await guard.BeginAsync(tx);
        var old = await LoadAsync(tx, id, version);
        await RightsGuard.RequireCoversRolesAsync(tx, access, [id]);
        if (old.IsAdministrator && (input.Name.HasValue || input.Description.HasValue || input.Status.HasValue || input.Permissions.HasValue))
            throw SecurityErrors.AdministratorFixed.Error();
        var role = Apply(old, input);
        if (NameKey.Of(role.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, role);
        var changes = new AuditChanges().Add("name", old.Name, role.Name).Add("description", old.Description, role.Description).Add("status", old.Status, role.Status);
        await tx.ExecuteOneAsync(
            """
            UPDATE security_roles SET name = @Name, name_key = @nameKey, description = @Description, name_customized = @NameCustomized, description_customized = @DescriptionCustomized, status = @Status
            WHERE id = @Id AND version = @Version
            """, new { role.Id, role.Name, nameKey = NameKey.Of(role.Name), role.Description, role.NameCustomized, role.DescriptionCustomized, role.Status, old.Version });
        await RightsAsync(tx, role, input, changes);
        await RightsGuard.RequireCoversRolesAsync(tx, access, [id]);
        var added = await MembersAsync(tx, role, input, changes);
        // Eine wieder eingeschaltete Rolle bekommen alle ihre Mitglieder neu.
        var revived = old.Status != "active" && role.Status == "active";
        await RightsGuard.RequireCoversSidesOfAsync(tx, access, revived ? await MemberRefsAsync(tx, id) : added, revived ? null : "members");
        if (!changes.Any) return await DetailAsync(tx, id);
        await tx.ExecuteOneAsync("UPDATE security_roles SET updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id", new { id, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
        await RightsGuard.EnsureAdministratorAsync(tx);
        await RecordAsync(tx, access, "role.updated", role, changes, "updated");
        return await DetailAsync(tx, id);
    }

    private static async Task RightsAsync(DbTx tx, Row role, RoleInput input, AuditChanges changes)
    {
        if (input.Permissions.HasValue)
        {
            var before = await tx.QueryAsync<string>("SELECT permission FROM security_role_permissions WHERE role_id = @Id", new { role.Id });
            var after = Permissions.Complete(input.Permissions.Value ?? []);
            foreach (var permission in after.Except(before)) await tx.ExecuteAsync("INSERT INTO security_role_permissions (role_id, permission) VALUES (@Id, @permission)", new { role.Id, permission });
            await tx.ExecuteAsync("DELETE FROM security_role_permissions WHERE role_id = @Id AND NOT permission {IN keep}", new { role.Id, keep = JsonList.Of(after) });
            changes.Add("permissions", before.Except(after).Order(), after.Except(before).Order());
        }
    }

    /// <summary>Wer diese Rolle unmittelbar hat.</summary>
    internal static async Task<IReadOnlyList<MemberRef>> MemberRefsAsync(DbSession session, string id) =>
        [.. (await session.QueryAsync<MemberRow>("SELECT member_kind, member_id FROM security_role_members WHERE role_id = @id", new { id })).Select(m => new MemberRef(EnumText.Parse<PrincipalKind>(m.MemberKind), m.MemberId))];

    /// <summary>Ersetzt die Mitglieder und liefert die neuen.</summary>
    private static async Task<IReadOnlyList<MemberRef>> MembersAsync(DbTx tx, Row role, RoleInput input, AuditChanges changes)
    {
        if (!input.Members.HasValue) return [];
        var wanted = (input.Members.Value ?? []).Distinct().ToList();
        var known = (await MembersOfAsync(tx, "id {IN ids}", new { ids = JsonList.Of(wanted.Select(m => m.Id ?? "")) })).ToDictionary(m => new MemberRef(m.Kind, m.Id));
        var missing = wanted.Where(m => !known.ContainsKey(m)).Select(m => m.Id).ToList();
        if (missing.Count > 0) new Validation().Add("members", "common.unknownReference", ("ids", missing)).ThrowIfInvalid();
        var current = await MemberRefsAsync(tx, role.Id);
        var added = wanted.Except(current).ToList();
        var removed = current.Except(wanted).ToList();
        if (added.Count + removed.Count == 0) return [];
        var gone = (await MembersOfAsync(tx, "id {IN ids}", new { ids = JsonList.Of(removed.Select(m => m.Id)) })).ToDictionary(m => new MemberRef(m.Kind, m.Id));
        foreach (var m in added) await tx.ExecuteAsync("INSERT INTO security_role_members (role_id, member_kind, member_id) VALUES (@Id, @kind, @member)", new { role.Id, kind = EnumText.Of(m.Kind), member = m.Id });
        foreach (var m in removed) await tx.ExecuteAsync("DELETE FROM security_role_members WHERE role_id = @Id AND member_kind = @kind AND member_id = @member", new { role.Id, kind = EnumText.Of(m.Kind), member = m.Id });
        changes.Add("members", removed.Select(m => gone.GetValueOrDefault(m)?.Name ?? m.Id).Order(), added.Select(m => known[m].Name).Order());
        return added;
    }

    /// <summary>Benutzer, Gruppen und API-Zugänge nach einer Bedingung an <c>id</c>.</summary>
    private static async Task<IReadOnlyList<RoleMember>> MembersOfAsync(DbSession session, string condition, object args) => [.. (await session.QueryAsync<PrincipalRow>(
        $"""
        SELECT * FROM (
            SELECT id, 'user' AS kind, display_name AS name, display_key AS sort, status FROM security_users WHERE {condition}
            UNION ALL SELECT id, 'group' AS kind, name, name_key AS sort, status FROM security_groups WHERE {condition}
            UNION ALL SELECT id, 'apiClient' AS kind, name, name_key AS sort, status FROM security_api_clients WHERE {condition}) members ORDER BY sort, id
        """, args)).Select(m => new RoleMember(m.Id, EnumText.Parse<PrincipalKind>(m.Kind), m.Name, m.Status))];

    private async Task DeleteCoreAsync(IAccess access, string id, int? version, CancellationToken ct)
    {
        access.Require(Permissions.RolesManage);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var role = await LoadAsync(tx, id, version);
            if (role.BuiltIn is not null) throw SecurityErrors.RoleBuiltIn.Error();
            await RightsGuard.RequireCoversRolesAsync(tx, access, [id]);
            await tx.ExecuteOneAsync("DELETE FROM security_roles WHERE id = @id", new { id });
            await RecordAsync(tx, access, "role.deleted", role, new AuditChanges(), "deleted");
        }, ct);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row role, AuditChanges changes, string change, object? details = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", action) { Target = new AuditTarget("role", role.Id, role.Name), Changes = changes.Items, Details = details });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "role", id = role.Id, change });
    }

    private async Task<RoleDetail> DetailAsync(DbSession session, string id)
    {
        var role = await LoadAsync(session, id, null);
        var permissions = role.IsAdministrator
            ? [.. Permissions.All.Select(p => p.Key)]
            : Permissions.Complete(await session.QueryAsync<string>("SELECT permission FROM security_role_permissions WHERE role_id = @id", new { id }));
        return new RoleDetail
        {
            Id = role.Id, Name = role.Name, NameKey = RoleNames.KeyOf(role.BuiltIn, role.NameCustomized), Description = role.Description,
            DescriptionKey = RoleNames.DescriptionKeyOf(role.BuiltIn, role.DescriptionCustomized), BuiltIn = role.BuiltIn, Status = role.Status, Editable = !role.IsAdministrator, Permissions = permissions, Routes = await RouteRightsService.OfRoleAsync(session, id),
            Members = await MembersOfAsync(session, "id IN (SELECT member_id FROM security_role_members WHERE role_id = @id)", new { id }),
            CreatedAt = role.CreatedAt, CreatedBy = PrincipalRef.FromColumn(role.CreatedBy), UpdatedAt = role.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(role.UpdatedBy), Version = role.Version,
        };
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? BuiltIn { get; set; }
        public bool NameCustomized { get; set; }
        public bool DescriptionCustomized { get; set; }
        public string Status { get; set; } = "";
        public int MemberCount { get; set; }
        public int RouteCount { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public int Version { get; set; }

        public bool IsAdministrator => BuiltIn == BuiltInRoles.Administrator;
    }

    private sealed class PermissionRow
    {
        public string RoleId { get; set; } = "";
        public string Permission { get; set; } = "";
    }

    private sealed class MemberRow
    {
        public string MemberKind { get; set; } = "";
        public string MemberId { get; set; } = "";
    }

    private sealed class PrincipalRow
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
    }
}
