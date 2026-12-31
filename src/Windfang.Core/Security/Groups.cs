// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Gruppe in Listen.</summary>
public record GroupItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Sammeladresse; sonst gehen Mails an die Mitglieder.</summary>
    public string? Email { get; init; }

    /// <summary><c>local</c> oder Kennung des Anbieters.</summary>
    public required string Source { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Zahl der Mitglieder.</summary>
    public required int MemberCount { get; init; }

    /// <summary>Rollen.</summary>
    public required IReadOnlyList<RoleRef> Roles { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Gruppe mit Mitgliedern.</summary>
public sealed record GroupDetail : GroupItem
{
    /// <summary>Mitglieder.</summary>
    public required IReadOnlyList<GroupMember> Members { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }
}

/// <summary>Mitglied einer Gruppe.</summary>
public sealed record GroupMember(string Id, string Name, string UserName, string Status);

/// <summary>Neue oder geänderte Gruppe; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record GroupInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Sammeladresse.</summary>
    public Optional<string?> Email { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public Optional<string> Status { get; init; }

    /// <summary>Alle Mitglieder.</summary>
    public Optional<IReadOnlyList<string>> MemberIds { get; init; }

    /// <summary>Alle Rollen.</summary>
    public Optional<IReadOnlyList<string>> RoleIds { get; init; }
}

/// <summary>Gruppen verwalten.</summary>
internal sealed class GroupService(Db db, RightsGuard guard, IAuditLog audit, IEventHub events, Clock clock)
{
    private static readonly ListDefinition Groups = new ListDefinition("g.*, (SELECT COUNT(*) FROM security_group_members m WHERE m.group_id = g.id) AS member_count", "security_groups g", "g.id")
        .Text("name", "g.name", "g.name_key").Text("email", "g.email").Token("status", "g.status").Token("source", "g.source").Time("createdAt", "g.created_at")
        .Search("g.name", "COALESCE(g.description, '')", "COALESCE(g.email, '')").DefaultSort("name");

    public async Task<Page<GroupItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        return await db.ReadAsync(async r =>
        {
            var page = await Groups.PageAsync<Row>(r, query);
            var roles = await AccountStore.RolesOfAsync(r, PrincipalKind.Group, page.Items.Select(g => g.Id));
            return page.Select(g => new GroupItem
            {
                Id = g.Id, Name = g.Name, Description = g.Description, Email = g.Email, Source = g.Source, Status = g.Status, MemberCount = g.MemberCount,
                Roles = [.. roles[g.Id].Select(m => m.ToRole())], CreatedAt = g.CreatedAt, Version = g.Version,
            });
        }, ct);
    }

    public async Task<GroupDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    public async Task<GroupDetail> CreateAsync(IAccess access, GroupInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        var group = Apply(new Row { Id = Ids.New(), Status = "active", Source = UserRow.LocalSource }, input);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            await RequireFreeNameAsync(tx, group);
            await tx.ExecuteAsync(
                """
                INSERT INTO security_groups (id, name, name_key, description, email, source, status, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Email, 'local', @Status, @now, @by, @now, @by, 1)
                """, new { group.Id, group.Name, nameKey = NameKey.Of(group.Name), group.Description, group.Email, group.Status, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            var changes = new AuditChanges().Add("name", null, group.Name).Add("email", null, group.Email).Add("status", null, group.Status);
            await MembershipAsync(tx, access, group, input, changes);
            await RecordAsync(tx, access, "group.created", group, changes, "created");
            return await DetailAsync(tx, group.Id);
        }, ct);
    }

    public async Task<GroupDetail> UpdateAsync(IAccess access, string id, GroupInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        return await db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, input, version), ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default) => DeleteCoreAsync(access, id, version, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        return action switch
        {
            "enable" or "disable" => BulkResult.RunAsync(ids, id => db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, new GroupInput { Status = action == "enable" ? "active" : "disabled" }, null), ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteCoreAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    public async Task<GroupDetail> AddMembersAsync(IAccess access, string id, IReadOnlyList<string> userIds, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx); // vor dem Lesen: Sonst ginge verloren, was gleichzeitig jemand anders ändert.
            var current = await MemberIdsAsync(tx, id);
            return await UpdateCoreAsync(tx, access, id, new GroupInput { MemberIds = new Optional<IReadOnlyList<string>>([.. current.Union(userIds)], true) }, null, "ids");
        }, ct);
    }

    public async Task<GroupDetail> RemoveMemberAsync(IAccess access, string id, string userId, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var current = await MemberIdsAsync(tx, id);
            if (!current.Contains(userId)) throw CommonErrors.NotFound.Error();
            return await UpdateCoreAsync(tx, access, id, new GroupInput { MemberIds = new Optional<IReadOnlyList<string>>([.. current.Where(m => m != userId)], true) }, null);
        }, ct);
    }

    private static Task<IReadOnlyList<string>> MemberIdsAsync(DbSession session, string id) => session.QueryAsync<string>("SELECT user_id FROM security_group_members WHERE group_id = @id", new { id });

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var group = await session.FirstAsync<Row>("SELECT * FROM security_groups WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || group.Version == version ? group : throw CommonErrors.Changed.With(("version", group.Version));
    }

    private static Row Apply(Row old, GroupInput input)
    {
        var validation = new Validation();
        var group = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            Email = input.Email.HasValue ? validation.Email("email", input.Email.Value) : old.Email,
            Status = input.Status.Or(old.Status),
        };
        if (group.Status is not ("active" or "disabled")) validation.Add("status", "common.unknownValue");
        validation.ThrowIfInvalid();
        return group;
    }

    private static async Task RequireFreeNameAsync(DbTx tx, Row group)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_groups WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(group.Name), group.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task<GroupDetail> UpdateCoreAsync(DbTx tx, IAccess access, string id, GroupInput input, int? version, string memberField = "memberIds")
    {
        await guard.BeginAsync(tx);
        var old = await LoadAsync(tx, id, version);
        await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.Group, id);
        var group = Apply(old, input);
        if (NameKey.Of(group.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, group);
        var changes = new AuditChanges().Add("name", old.Name, group.Name).Add("description", old.Description, group.Description).Add("email", old.Email, group.Email).Add("status", old.Status, group.Status);
        await MembershipAsync(tx, access, group, input, changes, memberField);
        if (!changes.Any) return await DetailAsync(tx, id);
        await tx.ExecuteOneAsync(
            """
            UPDATE security_groups SET name = @Name, name_key = @nameKey, description = @Description, email = @Email, status = @Status, updated_at = @now, updated_by = @by, version = version + 1
            WHERE id = @Id AND version = @Version
            """, new { group.Id, group.Name, nameKey = NameKey.Of(group.Name), group.Description, group.Email, group.Status, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
        await RightsGuard.EnsureAdministratorAsync(tx);
        await RecordAsync(tx, access, "group.updated", group, changes, "updated");
        return await DetailAsync(tx, id);
    }

    private async Task MembershipAsync(DbTx tx, IAccess access, Row group, GroupInput input, AuditChanges changes, string memberField = "memberIds")
    {
        if (input.MemberIds.HasValue)
        {
            var wanted = await AccountStore.ExistingAsync(tx, "security_users", input.MemberIds.Value, memberField);
            var current = await MemberIdsAsync(tx, group.Id);
            var added = wanted.Except(current).ToList();
            var removed = current.Except(wanted).ToList();
            if (added.Count + removed.Count > 0)
            {
                if (group.Source != UserRow.LocalSource) throw SecurityErrors.ExternalGroup.Error();
                await RightsGuard.RequireCoversSidesOfAsync(tx, access, added.Select(m => new MemberRef(PrincipalKind.User, m)), memberField);
                foreach (var userId in added) await tx.ExecuteAsync("INSERT INTO security_group_members (group_id, user_id) VALUES (@Id, @userId)", new { group.Id, userId });
                if (removed.Count > 0) await tx.ExecuteAsync("DELETE FROM security_group_members WHERE group_id = @Id AND user_id {IN removed}", new { group.Id, removed = JsonList.Of(removed) });
                changes.Add("members", await UserNamesAsync(tx, removed), await UserNamesAsync(tx, added));
            }
        }
        if (input.RoleIds.HasValue)
        {
            var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds.Value, "roleIds");
            var (added, removed) = await AccountStore.SetRolesAsync(tx, PrincipalKind.Group, group.Id, roles);
            await RightsGuard.RequireCoversRolesAsync(tx, access, added, "roleIds");
            changes.Add("roles", await AccountStore.NamesAsync(tx, "security_roles", removed), await AccountStore.NamesAsync(tx, "security_roles", added));
        }
    }

    private static Task<IReadOnlyList<string>> UserNamesAsync(DbSession session, IEnumerable<string> ids) =>
        session.QueryAsync<string>("SELECT user_name FROM security_users WHERE id {IN ids} ORDER BY name_key", new { ids = JsonList.Of(ids) });

    private async Task DeleteCoreAsync(IAccess access, string id, int? version, CancellationToken ct)
    {
        access.Require(Permissions.UsersManage);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var group = await LoadAsync(tx, id, version);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.Group, id);
            await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = 'group' AND member_id = @id", new { id });
            await tx.ExecuteOneAsync("DELETE FROM security_groups WHERE id = @id", new { id });
            await RightsGuard.EnsureAdministratorAsync(tx);
            await RecordAsync(tx, access, "group.deleted", group, new AuditChanges(), "deleted");
        }, ct);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row group, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", action) { Target = new AuditTarget("group", group.Id, group.Name), Changes = changes.Items });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "group", id = group.Id, change });
    }

    private async Task<GroupDetail> DetailAsync(DbSession session, string id)
    {
        var group = await LoadAsync(session, id, null);
        var roles = await AccountStore.RolesOfAsync(session, PrincipalKind.Group, [id]);
        var members = await session.QueryAsync<UserRow>("SELECT u.* FROM security_users u JOIN security_group_members m ON m.user_id = u.id WHERE m.group_id = @id ORDER BY u.display_key, u.id", new { id });
        return new GroupDetail
        {
            Id = group.Id, Name = group.Name, Description = group.Description, Email = group.Email, Source = group.Source, Status = group.Status, MemberCount = members.Count,
            Roles = [.. roles[id].Select(m => m.ToRole())], CreatedAt = group.CreatedAt, Version = group.Version,
            Members = [.. members.Select(u => new GroupMember(u.Id, u.DisplayName, u.UserName, u.IsLocked ? "locked" : "active"))],
            UpdatedAt = group.UpdatedAt, CreatedBy = PrincipalRef.FromColumn(group.CreatedBy), UpdatedBy = PrincipalRef.FromColumn(group.UpdatedBy),
        };
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Email { get; set; }
        public string Source { get; set; } = "";
        public string Status { get; set; } = "";
        public int MemberCount { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
        public int Version { get; set; }
    }
}
