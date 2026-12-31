// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Benutzer in Listen.</summary>
public record UserItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Anmeldename.</summary>
    public required string UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public required string DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary><c>local</c> oder Kennung des Anbieters.</summary>
    public required string Source { get; init; }

    /// <summary><c>active</c> oder <c>locked</c>.</summary>
    public required string Status { get; init; }

    /// <summary><c>manual</c>, <c>failures</c>, <c>inactive</c>.</summary>
    public string? LockReason { get; init; }

    /// <summary>Letzte Anmeldung.</summary>
    public DateTimeOffset? LastLoginAt { get; init; }

    /// <summary>Seiten, auf denen das Konto gilt; bei Konten eines Anmeldedienstes dessen Seiten.</summary>
    public required IReadOnlyList<Side> Sides { get; init; }

    /// <summary>Direkte Rollen.</summary>
    public required IReadOnlyList<RoleRef> Roles { get; init; }

    /// <summary>Gruppen.</summary>
    public required IReadOnlyList<NamedRef> Groups { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Benutzer mit allen Angaben.</summary>
public sealed record UserDetail : UserItem
{
    /// <summary>Sprache.</summary>
    public string? Language { get; init; }

    /// <summary>Muss das Kennwort bei der nächsten Anmeldung ändern.</summary>
    public required bool PasswordChangeRequired { get; init; }

    /// <summary>Letzter Wechsel des Kennworts.</summary>
    public DateTimeOffset? PasswordChangedAt { get; init; }

    /// <summary>Ende der Gültigkeit des Kennworts.</summary>
    public DateTimeOffset? PasswordExpiresAt { get; init; }

    /// <summary>Fehlversuche seit der letzten Anmeldung, über alle Adressen.</summary>
    public required int FailedLogins { get; init; }

    /// <summary>Adressen, die nach zu vielen Fehlversuchen warten müssen. Von anderen aus lässt sich das Konto weiter benutzen.</summary>
    public required IReadOnlyList<BlockedAddress> BlockedAddresses { get; init; }

    /// <summary>Offene Sitzungen.</summary>
    public required int Sessions { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Ist der letzte aktive Administrator.</summary>
    public required bool LastAdministrator { get; init; }
}

/// <summary>Neuer Benutzer.</summary>
public sealed record UserCreate
{
    /// <summary>Anmeldename.</summary>
    public string? UserName { get; init; }

    /// <summary>Anzeigename; sonst der Anmeldename.</summary>
    public string? DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Bemerkung.</summary>
    public string? Description { get; init; }

    /// <summary>Sprache.</summary>
    public string? Language { get; init; }

    /// <summary>Erstes Kennwort.</summary>
    public string? Password { get; init; }

    /// <summary>Muss es bei der ersten Anmeldung ändern.</summary>
    public bool PasswordChangeRequired { get; init; } = true;

    /// <summary>Seiten, auf denen sich das Konto anmelden kann; mindestens eine.</summary>
    public IReadOnlyList<Side>? Sides { get; init; }

    /// <summary>Direkte Rollen.</summary>
    public IReadOnlyList<string>? RoleIds { get; init; }

    /// <summary>Gruppen.</summary>
    public IReadOnlyList<string>? GroupIds { get; init; }

    /// <summary><c>active</c> oder <c>locked</c>.</summary>
    public string Status { get; init; } = "active";
}

/// <summary>Änderung an einem Benutzer; nur angegebene Felder.</summary>
public sealed record UserUpdate
{
    /// <summary>Fassung (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Anmeldename.</summary>
    public Optional<string> UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public Optional<string> DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public Optional<string?> Email { get; init; }

    /// <summary>Bemerkung.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Sprache.</summary>
    public Optional<string?> Language { get; init; }

    /// <summary>Muss das Kennwort ändern.</summary>
    public Optional<bool> PasswordChangeRequired { get; init; }

    /// <summary>Alle Seiten; nur bei eigenen Konten.</summary>
    public Optional<IReadOnlyList<Side>> Sides { get; init; }

    /// <summary>Alle direkten Rollen.</summary>
    public Optional<IReadOnlyList<string>> RoleIds { get; init; }

    /// <summary>Alle Gruppen.</summary>
    public Optional<IReadOnlyList<string>> GroupIds { get; init; }

    /// <summary><c>active</c> oder <c>locked</c>.</summary>
    public Optional<string> Status { get; init; }
}

/// <summary>Kennwort durch den Verwalter setzen.</summary>
public sealed record PasswordReset
{
    /// <summary>Neues Kennwort.</summary>
    public string? Password { get; init; }

    /// <summary>Muss es bei der nächsten Anmeldung ändern.</summary>
    public bool PasswordChangeRequired { get; init; } = true;
}

/// <summary>Rolle mit Herkunft.</summary>
public sealed record RoleOrigin(string Id, string Name, string? NameKey, string Status, bool Direct, IReadOnlyList<NamedRef> ViaGroups);

/// <summary>Wirksame Rechte eines Benutzers mit Herkunft.</summary>
public sealed record UserAccess(bool Administrator, IReadOnlyList<RoleOrigin> Roles, IReadOnlyList<PermissionOrigin> Permissions);

/// <summary>Recht und die Rollen, aus denen es kommt.</summary>
public sealed record PermissionOrigin(string Key, IReadOnlyList<RoleRef> Roles);

/// <summary>Zeile des Rechteberichts.</summary>
public sealed record UserReportItem(PrincipalRef User, string UserName, string Source, string Status, DateTimeOffset? LastLoginAt, IReadOnlyList<RoleOrigin> Roles);

/// <summary>Benutzer verwalten.</summary>
internal sealed class UserService(
    Db db, AccountStore accounts, SessionService sessions, RightsGuard guard, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    private static readonly ListDefinition Users = new ListDefinition($"u.*, {AccountStore.SidesColumn} AS effective_sides", "security_users u", "u.id")
        .Text("userName", "u.user_name", "u.name_key").Text("displayName", "u.display_name", "u.display_key").Text("email", "u.email").Token("source", "u.source").Token("status", "u.status")
        .Time("lastLoginAt", "u.last_login_at", nullable: true).Time("createdAt", "u.created_at")
        .Related("role", "EXISTS (SELECT 1 FROM security_role_members m WHERE m.role_id {0} AND ((m.member_kind = 'user' AND m.member_id = u.id) OR (m.member_kind = 'group' AND m.member_id IN (SELECT gm.group_id FROM security_group_members gm WHERE gm.user_id = u.id))))")
        .Related("group", "EXISTS (SELECT 1 FROM security_group_members gm WHERE gm.user_id = u.id AND gm.group_id {0})")
        .Search("u.user_name", "u.display_name", "COALESCE(u.email, '')", "COALESCE(u.description, '')").DefaultSort("displayName");

    public async Task<Page<UserItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        return await db.ReadAsync(async r =>
        {
            var page = await Users.PageAsync<ListRow>(r, query);
            var ids = page.Items.Select(u => u.Id).ToList();
            var roles = await AccountStore.RolesOfAsync(r, PrincipalKind.User, ids);
            var groups = await AccountStore.GroupsOfAsync(r, ids);
            return page.Select(u => new UserItem
            {
                Id = u.Id,
                UserName = u.UserName,
                DisplayName = u.DisplayName,
                Email = u.Email,
                Description = u.Description,
                Source = u.Source,
                Status = u.Status,
                LockReason = u.LockReason,
                LastLoginAt = u.LastLoginAt,
                Sides = Security.Sides.Read(u.EffectiveSides),
                Roles = [.. roles[u.Id].Select(m => m.ToRole())],
                Groups = [.. groups[u.Id].Select(m => m.ToRef())],
                CreatedAt = u.CreatedAt,
                Version = u.Version,
            });
        }, ct);
    }

    public async Task<UserDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        return await db.ReadAsync(r => DetailAsync(r, id, rules), ct);
    }

    public async Task<UserDetail> CreateAsync(IAccess access, UserCreate input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var validation = new Validation();
        var userName = CheckUserName(validation, input.UserName);
        var user = new UserRow
        {
            Id = Ids.New(),
            UserName = userName,
            DisplayName = validation.Text("displayName", input.DisplayName) ?? userName,
            Email = validation.Email("email", input.Email),
            Description = validation.Text("description", input.Description, 1000, multiline: true),
            Language = CheckLanguage(validation, input.Language),
            Sides = Security.Sides.Write(Security.Sides.Check(validation, input.Sides)),
            Status = CheckStatus(validation, input.Status),
            LockReason = input.Status == "locked" ? LockReasons.Manual : null,
            PasswordChangeRequired = input.PasswordChangeRequired,
            PasswordChangedAt = clock.Now,
            CreatedBy = access.Actor.ToRef().ToColumn(),
        };
        PasswordRules.Check(validation, "password", input.Password, userName, rules);
        validation.ThrowIfInvalid();
        user.PasswordHash = await accounts.PrepareAsync(null, user, input.Password, rules, "password", ct);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            await AccountStore.RequireFreeNameAsync(tx, userName, null);
            var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds, "roleIds");
            var groups = await AccountStore.ExistingAsync(tx, "security_groups", input.GroupIds, "groupIds");
            await RequireLocalGroupsAsync(tx, groups);
            await accounts.InsertAsync(tx, user);
            await AccountStore.SetRolesAsync(tx, PrincipalKind.User, user.Id, roles);
            await AccountStore.SetGroupsAsync(tx, user.Id, groups);
            await RightsGuard.RequireCoversSidesAsync(tx, access, Security.Sides.Read(user.Sides));
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, user.Id);
            var changes = new AuditChanges().Add("userName", null, userName).Add("displayName", null, user.DisplayName).Add("email", null, user.Email).Add("sides", [], Security.Sides.Read(user.Sides)).Add("status", null, user.Status);
            if (roles.Count > 0) changes.Add("roles", null, await AccountStore.NamesAsync(tx, "security_roles", roles));
            if (groups.Count > 0) changes.Add("groups", null, await AccountStore.NamesAsync(tx, "security_groups", groups));
            await RecordAsync(tx, access, "user.created", user, changes, "created");
            return await DetailAsync(tx, user.Id, rules);
        }, ct, nameField: "userName");
    }

    public async Task<UserDetail> UpdateAsync(IAccess access, string id, UserUpdate input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var old = await LoadAsync(tx, id, version);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, id);
            var validation = new Validation();
            var user = old with
            {
                UserName = input.UserName.HasValue ? CheckUserName(validation, input.UserName.Value) : old.UserName,
                DisplayName = input.DisplayName.HasValue ? validation.Required("displayName", input.DisplayName.Value) : old.DisplayName,
                Email = input.Email.HasValue ? validation.Email("email", input.Email.Value) : old.Email,
                Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
                Language = input.Language.HasValue ? CheckLanguage(validation, input.Language.Value) : old.Language,
                PasswordChangeRequired = input.PasswordChangeRequired.Or(old.PasswordChangeRequired),
                Sides = input.Sides.HasValue && old.IsLocal ? Security.Sides.Write(Security.Sides.Check(validation, input.Sides.Value)) : old.Sides,
            };
            var status = input.Status.HasValue ? CheckStatus(validation, input.Status.Value) : null;
            validation.ThrowIfInvalid();
            if (!old.IsLocal && (input.Sides.HasValue || user.UserName != old.UserName || user.DisplayName != old.DisplayName || user.Email != old.Email || user.PasswordChangeRequired != old.PasswordChangeRequired))
                throw SecurityErrors.ExternalAccount.Error();
            if (NameKey.Of(user.UserName) != NameKey.Of(old.UserName)) await AccountStore.RequireFreeNameAsync(tx, user.UserName, id);
            if (status == "locked" && !old.IsLocked)
            {
                RequireOther(access, id);
                (user.Status, user.LockReason) = ("locked", LockReasons.Manual);
            }
            else if (status == "active" && old.IsLocked)
            {
                (user.Status, user.LockReason, user.ActivatedAt) = ("active", null, clock.Now);
                await LoginFailures.ClearAsync(tx, id);
            }

            var (sidesBefore, sides) = (Security.Sides.Read(old.Sides), Security.Sides.Read(user.Sides));
            await RightsGuard.RequireCoversSidesAsync(tx, access, [.. sides.Except(sidesBefore)]);
            // Wer sich selbst aus der Verwaltung nimmt, merkt es erst, wenn er nicht mehr hineinkommt.
            if (id == access.Actor.UserId && sidesBefore.Contains(Side.Management) && !sides.Contains(Side.Management)) throw SecurityErrors.NotYourself.Error();

            var changes = new AuditChanges().Add("sides", sidesBefore, sides).Add("userName", old.UserName, user.UserName).Add("displayName", old.DisplayName, user.DisplayName).Add("email", old.Email, user.Email)
                .Add("description", old.Description, user.Description).Add("language", old.Language, user.Language).Add("passwordChangeRequired", old.PasswordChangeRequired, user.PasswordChangeRequired)
                .Add("status", old.Status, user.Status);
            if (input.RoleIds.HasValue)
            {
                var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds.Value, "roleIds");
                var (added, removed) = await AccountStore.SetRolesAsync(tx, PrincipalKind.User, id, roles);
                await RightsGuard.RequireCoversRolesAsync(tx, access, added, "roleIds");
                changes.Add("roles", await AccountStore.NamesAsync(tx, "security_roles", removed), await AccountStore.NamesAsync(tx, "security_roles", added));
            }
            if (input.GroupIds.HasValue)
            {
                var groups = await AccountStore.ExistingAsync(tx, "security_groups", input.GroupIds.Value, "groupIds");
                var (added, removed) = await AccountStore.SetGroupsAsync(tx, id, groups);
                await RequireLocalGroupsAsync(tx, [.. added, .. removed]);
                // Was dazukommt, für sich: Beim eigenen Konto sieht die Prüfung am Anfang nicht hin.
                foreach (var groupId in added) await RightsGuard.RequireCoversRolesAsync(tx, access, await RightsGuard.AllRoleIdsAsync(tx, PrincipalKind.Group, groupId));
                changes.Add("groups", await AccountStore.NamesAsync(tx, "security_groups", removed), await AccountStore.NamesAsync(tx, "security_groups", added));
            }
            if (!changes.Any) return await DetailAsync(tx, id, rules);
            await StoreAsync(tx, access, user, version);
            await RightsGuard.EnsureAdministratorAsync(tx);
            if (user.Status != "active" && old.Status == "active") await sessions.EndForUserAsync(tx, id);
            else if (sidesBefore.Except(sides).Any()) await sessions.EndOutsideAsync(tx, id, sides);
            await RecordAsync(tx, access, "user.updated", user, changes, "updated");
            events.PublishAfter(tx, SecurityTopics.Me, new { change = "profile" }, new EventScope { PrincipalId = id });
            return await DetailAsync(tx, id, rules);
        }, ct, nameField: "userName");
    }

    public async Task SetPasswordAsync(IAccess access, string id, PasswordReset input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        RequireOther(access, id); // das eigene nur über das Profil: dort zählen das bisherige Kennwort und der Verlauf
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var user = await db.ReadAsync(r => AccountStore.FindAsync(r, id), ct) ?? throw CommonErrors.NotFound.Error();
        if (!user.IsLocal) throw SecurityErrors.ExternalAccount.Error();
        var hash = await accounts.PrepareAsync(null, user, input.Password, rules, "password", ct);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            _ = await AccountStore.FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, id);
            await accounts.SetPasswordAsync(tx, id, hash, input.PasswordChangeRequired, access.Actor, keepSessionId: null);
            sessions.NotifyEnded(tx, id);
            await RecordAsync(tx, access, "user.passwordReset", user, new AuditChanges().Secret("password"), "updated");
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default) => DeleteCoreAsync(access, id, version, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersManage);
        return action switch
        {
            "lock" => BulkResult.RunAsync(ids, id => ChangeStatusAsync(access, id, "locked", LockReasons.Manual, null, ct)),
            "unlock" => BulkResult.RunAsync(ids, id => ChangeStatusAsync(access, id, "active", null, null, ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteCoreAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    /// <summary>Sperrt ein unbenutztes Konto, falls es inzwischen nicht doch benutzt wurde.</summary>
    public Task LockInactiveAsync(IAccess access, string id, DateTimeOffset notUsedSince, CancellationToken ct) => ChangeStatusAsync(access, id, "locked", LockReasons.Inactive, notUsedSince, ct);

    public async Task<UserAccess> AccessAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        return await db.ReadAsync(async r =>
        {
            _ = await AccountStore.FindAsync(r, id) ?? throw CommonErrors.NotFound.Error();
            var rights = await RightsLoader.LoadFreshAsync(r, PrincipalKind.User, id);
            var origins = await OriginsAsync(r, [id]);
            var names = origins[id].ToDictionary(o => o.Id, o => new RoleRef(o.Id, o.Name, o.NameKey));
            return new UserAccess(rights.IsAdministrator, origins[id],
                [.. rights.PermissionList().Select(p => new PermissionOrigin(p, [.. rights.Roles.Where(role => role.IsAdministrator || role.Permissions.Contains(p)).Select(role => names[role.Id])]))]);
        }, ct);
    }

    /// <summary>Alle Benutzer mit Rollen und deren Herkunft.</summary>
    public async Task<IReadOnlyList<UserReportItem>> ReportAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersView);
        return await db.SnapshotAsync(async r =>
        {
            var users = await r.QueryAsync<UserRow>("SELECT * FROM security_users ORDER BY display_key, id");
            var origins = await OriginsAsync(r, [.. users.Select(u => u.Id)]);
            return (IReadOnlyList<UserReportItem>)[.. users.Select(u => new UserReportItem(u.ToRef(), u.UserName, u.Source, u.Status, u.LastLoginAt, origins[u.Id]))];
        }, ct);
    }

    /// <summary>
    /// Setzt von der Befehlszeile aus ein neues Kennwort, hebt Sperren auf und gibt dem Konto auf Wunsch die Administratorrolle zurück.
    /// Wer die Datenbank öffnen kann, darf das ohnehin.
    /// </summary>
    public async Task ResetFromConsoleAsync(string userName, string password, bool makeAdministrator, CancellationToken ct = default)
    {
        var actor = Actor.System("Konsole");
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var user = await db.ReadAsync(r => AccountStore.FindByNameAsync(r, userName), ct) ?? throw CommonErrors.NotFound.Error();
        if (!user.IsLocal) throw SecurityErrors.ExternalAccount.Error();
        var hash = await accounts.PrepareAsync(null, user, password, rules, "password", ct);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            await accounts.SetPasswordAsync(tx, user.Id, hash, changeRequired: true, actor, keepSessionId: null);
            await tx.ExecuteAsync("UPDATE security_users SET status = 'active', lock_reason = NULL, activated_at = @now WHERE id = @Id", new { user.Id, now = clock.UnixMs });
            if (makeAdministrator)
            {
                await tx.ExecuteAsync("UPDATE security_users SET sides = @sides WHERE id = @Id", new { user.Id, sides = Security.Sides.Write([.. Security.Sides.Read(user.Sides), Side.Management]) });
                await tx.ExecuteAsync(
                    "INSERT INTO security_role_members (role_id, member_kind, member_id) SELECT id, 'user', @Id FROM security_roles WHERE built_in = 'administrator' ON CONFLICT DO NOTHING", new { user.Id });
            }
            sessions.NotifyEnded(tx, user.Id);
            await audit.AppendAsync(tx, actor, new AuditEntry("security", "user.passwordReset")
            {
                Target = new AuditTarget("user", user.Id, user.UserName),
                Changes = new AuditChanges().Secret("password").Items,
                Details = new { unlocked = user.IsLocked, administrator = makeAdministrator },
            });
        }, ct);
    }

    /// <summary>Namen der Administratoren, für die Befehlszeile.</summary>
    public Task<IReadOnlyList<string>> AdministratorNamesAsync(CancellationToken ct = default) => db.ReadAsync(r => r.QueryAsync<string>(
        """
        SELECT u.user_name FROM security_users u JOIN security_role_members m ON m.member_kind = 'user' AND m.member_id = u.id JOIN security_roles r ON r.id = m.role_id
        WHERE r.built_in = 'administrator' ORDER BY u.name_key
        """), ct);

    internal static string CheckUserName(Validation validation, string? value)
    {
        var name = validation.Required("userName", value, 100);
        if (name.IndexOfAny(['|', '\\', '/', ':', '"', '<', '>']) >= 0) validation.Add("userName", "security.userNameInvalid");
        return name;
    }

    internal static string? CheckLanguage(Validation validation, string? value, string field = "language")
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!ProductInfo.Languages.Contains(value)) validation.Add(field, "common.languageUnknown");
        return value;
    }

    private static string CheckStatus(Validation validation, string? value)
    {
        if (value is not ("active" or "locked")) validation.Add("status", "common.unknownValue");
        return value ?? "";
    }

    private static void RequireOther(IAccess access, string id)
    {
        if (access.Actor.UserId == id) throw SecurityErrors.NotYourself.Error();
    }

    /// <summary>Mitglieder von Gruppen eines Anbieters pflegt dieser selbst.</summary>
    private static async Task RequireLocalGroupsAsync(DbTx tx, IReadOnlyCollection<string> groupIds)
    {
        if (groupIds.Count > 0 && await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_groups WHERE source <> 'local' AND id {IN ids}", new { ids = JsonList.Of(groupIds) }) > 0)
            throw SecurityErrors.ExternalGroup.Error();
    }

    private static async Task<UserRow> LoadAsync(DbTx tx, string id, int? version)
    {
        var user = await AccountStore.FindAsync(tx, id) ?? throw CommonErrors.NotFound.Error();
        return version is null || user.Version == version ? user : throw CommonErrors.Changed.With(("version", user.Version));
    }

    private async Task ChangeStatusAsync(IAccess access, string id, string status, string? reason, DateTimeOffset? notUsedSince, CancellationToken ct)
    {
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var user = await LoadAsync(tx, id, null);
            if (status == "locked") RequireOther(access, id);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, id);
            // Entsperren lässt auch Adressen wieder zu, die nach Fehlversuchen warten müssen.
            var allowed = status == "active" && await LoginFailures.ClearAsync(tx, id);
            if (user.IsLocked == (status == "locked"))
            {
                if (allowed) await RecordAsync(tx, access, "user.unlocked", user, new AuditChanges(), "updated", new { reason = "failures" });
                return;
            }
            if (notUsedSince is { } since && (user.LastLoginAt >= since || user.ActivatedAt >= since)) return;
            var next = user with { Status = status, LockReason = reason };
            if (status == "active") next.ActivatedAt = clock.Now;
            await StoreAsync(tx, access, next, user.Version);
            await RightsGuard.EnsureAdministratorAsync(tx);
            if (status == "locked") await sessions.EndForUserAsync(tx, id);
            await RecordAsync(tx, access, status == "locked" ? "user.locked" : "user.unlocked", next, new AuditChanges(), "updated", reason is null ? null : new { reason });
        }, ct);
    }

    private async Task DeleteCoreAsync(IAccess access, string id, int? version, CancellationToken ct)
    {
        access.Require(Permissions.UsersManage);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var user = await LoadAsync(tx, id, version);
            RequireOther(access, id);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, id);
            await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = 'user' AND member_id = @id", new { id });
            await tx.ExecuteAsync("DELETE FROM notice_dismissals WHERE user_id = @id", new { id });
            await tx.ExecuteOneAsync("DELETE FROM security_users WHERE id = @id", new { id }); // Gruppen, Sitzungen und alte Kennwörter hängen daran
            await RightsGuard.EnsureAdministratorAsync(tx);
            sessions.NotifyEnded(tx, id);
            await RecordAsync(tx, access, "user.deleted", user, new AuditChanges(), "deleted");
        }, ct);
    }

    private Task StoreAsync(DbTx tx, IAccess access, UserRow user, int version) => tx.ExecuteOneAsync(
        """
        UPDATE security_users SET user_name = @UserName, name_key = @nameKey, display_name = @DisplayName, display_key = @displayKey, email = @Email, description = @Description, language = @Language, sides = @Sides,
            password_change_required = @PasswordChangeRequired, status = @Status, lock_reason = @LockReason, activated_at = @ActivatedAt,
            updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @version
        """,
        new
        {
            user.Id, user.UserName, nameKey = NameKey.Of(user.UserName), user.DisplayName, displayKey = NameKey.Of(user.DisplayName), user.Email, user.Description, user.Language, user.Sides,
            user.PasswordChangeRequired, user.Status, user.LockReason, user.ActivatedAt, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), version,
        });

    private async Task RecordAsync(DbTx tx, IAccess access, string action, UserRow user, AuditChanges changes, string change, object? details = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", action) { Target = new AuditTarget("user", user.Id, user.UserName), Changes = changes.Items, Details = details });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change });
    }

    private async Task<UserDetail> DetailAsync(DbSession session, string id, PasswordSettings rules)
    {
        var user = await AccountStore.FindAsync(session, id) ?? throw CommonErrors.NotFound.Error();
        var roles = await AccountStore.RolesOfAsync(session, PrincipalKind.User, [id]);
        var groups = await AccountStore.GroupsOfAsync(session, [id]);
        var (failures, blocked) = await LoginFailures.OfAsync(session, id, clock.UnixMs);
        return new UserDetail
        {
            Id = user.Id,
            UserName = user.UserName,
            DisplayName = user.DisplayName,
            Email = user.Email,
            Description = user.Description,
            Source = user.Source,
            Status = user.Status,
            LockReason = user.LockReason,
            LastLoginAt = user.LastLoginAt,
            Sides = await AccountStore.SidesAsync(session, id),
            Roles = [.. roles[id].Select(m => m.ToRole())],
            Groups = [.. groups[id].Select(m => m.ToRef())],
            CreatedAt = user.CreatedAt,
            Version = user.Version,
            Language = user.Language,
            PasswordChangeRequired = user.PasswordChangeRequired,
            PasswordChangedAt = user.PasswordChangedAt,
            PasswordExpiresAt = user.PasswordExpiresAt(rules),
            FailedLogins = failures,
            BlockedAddresses = blocked,
            Sessions = (int)await session.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions WHERE user_id = @id", new { id }),
            UpdatedAt = user.UpdatedAt,
            CreatedBy = PrincipalRef.FromColumn(user.CreatedBy),
            UpdatedBy = PrincipalRef.FromColumn(user.UpdatedBy),
            LastAdministrator = user.Status == "active" && user.IsLocal && await RightsGuard.AdministratorsAsync(session, exceptUserId: id) == 0,
        };
    }

    private static async Task<IReadOnlyDictionary<string, IReadOnlyList<RoleOrigin>>> OriginsAsync(DbSession session, IReadOnlyList<string> userIds)
    {
        var direct = await AccountStore.RolesOfAsync(session, PrincipalKind.User, userIds);
        var byGroup = await AccountStore.GroupRolesOfAsync(session, userIds);
        return userIds.ToDictionary(id => id, id => (IReadOnlyList<RoleOrigin>)
        [
            .. direct[id].Concat(byGroup[id]).GroupBy(m => m.Id).Select(g => new RoleOrigin(g.Key, g.First().Name, g.First().ToRole().NameKey,
                g.Any(m => m.Status == "active") ? "active" : "disabled", g.Any(m => m.GroupId is null),
                [.. g.Where(m => m.GroupId is not null).Select(m => new NamedRef(m.GroupId!, m.GroupName!))])),
        ]);
    }
}

/// <summary>Benutzer in Listen mit den Seiten, die wirklich gelten.</summary>
internal sealed record ListRow : UserRow
{
    public string? EffectiveSides { get; set; }
}

/// <summary>Eingaben für Sammelaktionen.</summary>
internal static class BulkInput
{
    public static ApiException UnknownAction()
    {
        var validation = new Validation().Add("action", "common.unknownValue");
        return new ApiException(CommonErrors.Invalid.Status, CommonErrors.Invalid.Code, CommonErrors.Invalid.Key) { Fields = validation.Fields };
    }
}
