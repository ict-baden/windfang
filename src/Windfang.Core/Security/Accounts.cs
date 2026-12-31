// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>Zeile von <c>security_users</c>.</summary>
internal record UserRow
{
    public const string LocalSource = "local";

    public string Id { get; set; } = "";
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? Email { get; set; }
    public string? Description { get; set; }
    public string Source { get; set; } = LocalSource;
    public string? ExternalId { get; set; }

    /// <summary>Seiten eines eigenen Kontos; bei Konten eines Anmeldedienstes gelten dessen Seiten (<see cref="AccountStore.SidesAsync"/>).</summary>
    public string Sides { get; set; } = "[]";
    public string Status { get; set; } = "active";
    public string? LockReason { get; set; }
    public string? PasswordHash { get; set; }
    public DateTimeOffset? PasswordChangedAt { get; set; }
    public bool PasswordChangeRequired { get; set; }
    public string? Language { get; set; }
    public string Theme { get; set; } = "system";
    public string? TimeZone { get; set; }
    public string Preferences { get; set; } = "{}";
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset ActivatedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public bool IsLocal => Source == LocalSource;

    public PrincipalRef ToRef() => new(Id, DisplayName, ActorKind.User);

    /// <summary>Gesperrt, bis ein Verwalter das aufhebt. Pausen einzelner Adressen nach Fehlversuchen führt <see cref="LoginFailures"/>.</summary>
    public bool IsLocked => Status != "active";

    /// <summary>Ende der Gültigkeit des Kennworts.</summary>
    public DateTimeOffset? PasswordExpiresAt(PasswordSettings rules) =>
        IsLocal && rules.MaxAgeDays > 0 && PasswordChangedAt is { } changed ? changed.AddDays(rules.MaxAgeDays) : null;

    /// <summary>Vor allem anderen ist ein neues Kennwort fällig.</summary>
    public bool MustChangePassword(PasswordSettings rules, DateTimeOffset now) => IsLocal && (PasswordChangeRequired || PasswordExpiresAt(rules) <= now);
}

/// <summary>Zugehörigkeit zu einer Rolle, auch in Listen.</summary>
internal sealed class MembershipRow
{
    public string OwnerId { get; set; } = "";
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? BuiltIn { get; set; }
    public bool NameCustomized { get; set; }
    public string Status { get; set; } = "";
    public string? GroupId { get; set; }
    public string? GroupName { get; set; }

    public RoleRef ToRole() => new(Id, Name, RoleNames.KeyOf(BuiltIn, NameCustomized));

    public NamedRef ToRef() => new(Id, Name);
}

/// <summary>Textschlüssel der mitgelieferten Rollen.</summary>
internal static class RoleNames
{
    /// <summary>Kennzeichen der mitgelieferten Rollen.</summary>
    public static IReadOnlyList<string> BuiltIn { get; } = BuiltInRoles.All;

    /// <summary>
    /// SQL-Ausdruck für den Namen, wie ihn die Oberfläche zeigt: bei unveränderten mitgelieferten Rollen der übersetzte aus dem Parameter
    /// <c>name_…</c> bzw. <c>key_…</c>, sonst der gespeicherte.
    /// </summary>
    public static string Shown(string column, string prefix) =>
        $"CASE WHEN r.built_in IS NULL OR r.name_customized = 1 THEN {column} {string.Join(' ', BuiltIn.Select(b => $"WHEN r.built_in = '{b}' THEN @{prefix}_{b}"))} ELSE {column} END";

    /// <summary>Parameter zu <see cref="Shown"/> in einer Sprache.</summary>
    public static IReadOnlyDictionary<string, object> Parameters(ITexts texts, string? language)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var role in BuiltIn)
        {
            var name = texts.Get(language ?? "en", KeyOf(role, customized: false)!);
            values[$"name_{role}"] = name;
            values[$"key_{role}"] = NameKey.Of(name);
        }
        return values;
    }

    public static string? KeyOf(string? builtIn, bool customized) => builtIn is null || customized ? null : $"security.role.{builtIn}";

    public static string? DescriptionKeyOf(string? builtIn, bool customized) => builtIn is null || customized ? null : $"security.role.{builtIn}.description";
}

/// <summary>Gemeinsame Abfragen und Änderungen an Konten.</summary>
internal sealed class AccountStore(PasswordHasher hasher, PasswordRules rules, Clock clock)
{
    /// <summary>
    /// SQL-Ausdruck für die Seiten, auf denen ein Konto <c>u</c> gerade gilt: bei eigenen Konten ihre, sonst die des eingeschalteten Anmeldedienstes; <c>NULL</c>, wenn keine.
    /// </summary>
    public const string SidesColumn = "CASE WHEN u.source = 'local' THEN u.sides ELSE (SELECT p.sides FROM security_providers p WHERE p.id = u.source AND p.enabled = 1) END";

    /// <summary>Seiten, auf denen ein Konto gerade gilt.</summary>
    public static async Task<IReadOnlyList<Side>> SidesAsync(DbSession session, string userId) =>
        Security.Sides.Read(await session.ScalarAsync<string>($"SELECT {SidesColumn} FROM security_users u WHERE u.id = @userId", new { userId }));

    /// <summary>
    /// Alle Seiten eines Kontos oder der Mitglieder einer Gruppe, auch wenn das Konto gesperrt oder sein Anmeldedienst ausgeschaltet ist: Sie könnten jederzeit wieder gelten. Zu einer Gruppe eines
    /// Anmeldedienstes gehören dessen Seiten, auch ohne Mitglieder.
    /// </summary>
    public static async Task<IReadOnlyList<Side>> AllSidesAsync(DbSession session, PrincipalKind kind, string id)
    {
        if (kind == PrincipalKind.ApiClient) return await session.ScalarAsync<string>("SELECT side FROM security_api_clients WHERE id = @id", new { id }) is { } side ? [EnumText.Parse<Side>(side)] : [];
        var columns = await session.QueryAsync<string>(
            """
            SELECT u.sides FROM security_users u WHERE u.source = 'local'
                AND ((@kind = 'user' AND u.id = @id) OR (@kind = 'group' AND u.id IN (SELECT user_id FROM security_group_members WHERE group_id = @id)))
            UNION SELECT p.sides FROM security_providers p WHERE p.id IN (SELECT u.source FROM security_users u
                WHERE (@kind = 'user' AND u.id = @id) OR (@kind = 'group' AND u.id IN (SELECT user_id FROM security_group_members WHERE group_id = @id)))
            UNION SELECT p.sides FROM security_providers p JOIN security_groups g ON g.source = p.id WHERE @kind = 'group' AND g.id = @id
            """, new { kind = EnumText.Of(kind), id });
        return [.. columns.SelectMany(c => Security.Sides.Read(c)).Distinct().Order()];
    }

    public static Task<UserRow?> FindAsync(DbSession session, string id) => session.FirstAsync<UserRow>("SELECT * FROM security_users WHERE id = @id", new { id });

    public static Task<UserRow?> FindByNameAsync(DbSession session, string userName) =>
        session.FirstAsync<UserRow>("SELECT * FROM security_users WHERE name_key = @key", new { key = NameKey.Of(userName) });

    /// <summary>Direkte Rollen je Konto, Gruppe oder API-Zugang.</summary>
    public static async Task<ILookup<string, MembershipRow>> RolesOfAsync(DbSession session, PrincipalKind kind, IEnumerable<string> ids) => (await session.QueryAsync<MembershipRow>(
        """
        SELECT m.member_id AS owner_id, r.id, r.name, r.built_in, r.name_customized, r.status FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
        WHERE m.member_kind = @kind AND m.member_id {IN ids} ORDER BY r.name_key
        """, new { kind = EnumText.Of(kind), ids = JsonList.Of(ids) })).ToLookup(m => m.OwnerId);

    /// <summary>Rollen zu Kennungen, wie die Oberfläche sie zeigt.</summary>
    public static async Task<IReadOnlyList<RoleRef>> RoleRefsAsync(DbSession session, IReadOnlyCollection<string> ids) => ids.Count == 0 ? [] :
        [.. (await session.QueryAsync<MembershipRow>("SELECT id, name, built_in, name_customized, status FROM security_roles WHERE id {IN ids} ORDER BY name_key", new { ids = JsonList.Of(ids) })).Select(r => r.ToRole())];

    /// <summary>Gruppen je Benutzer.</summary>
    public static async Task<ILookup<string, MembershipRow>> GroupsOfAsync(DbSession session, IEnumerable<string> userIds) => (await session.QueryAsync<MembershipRow>(
        """
        SELECT m.user_id AS owner_id, g.id, g.name, g.status FROM security_group_members m JOIN security_groups g ON g.id = m.group_id
        WHERE m.user_id {IN ids} ORDER BY g.name_key
        """, new { ids = JsonList.Of(userIds) })).ToLookup(m => m.OwnerId);

    /// <summary>Rollen je Benutzer über Gruppen, mit der Gruppe.</summary>
    public static async Task<ILookup<string, MembershipRow>> GroupRolesOfAsync(DbSession session, IEnumerable<string> userIds) => (await session.QueryAsync<MembershipRow>(
        """
        SELECT gm.user_id AS owner_id, r.id, r.name, r.built_in, r.name_customized, CASE WHEN g.status = 'active' THEN r.status ELSE 'disabled' END AS status, g.id AS group_id, g.name AS group_name
        FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id
            JOIN security_role_members m ON m.member_kind = 'group' AND m.member_id = g.id JOIN security_roles r ON r.id = m.role_id
        WHERE gm.user_id {IN ids} ORDER BY r.name_key, g.name_key
        """, new { ids = JsonList.Of(userIds) })).ToLookup(m => m.OwnerId);

    /// <summary>Prüft, dass es alle Kennungen gibt, und liefert sie ohne Doppelte.</summary>
    public static async Task<IReadOnlyList<string>> ExistingAsync(DbSession session, string table, IEnumerable<string>? ids, string field)
    {
        var wanted = (ids ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return wanted;
        var found = (await session.QueryAsync<string>($"SELECT id FROM {table} WHERE id {{IN ids}}", new { ids = JsonList.Of(wanted) })).ToHashSet(StringComparer.Ordinal);
        var missing = wanted.Where(id => !found.Contains(id)).ToList();
        if (missing.Count > 0) new Validation().Add(field, "common.unknownReference", ("ids", missing)).ThrowIfInvalid();
        return wanted;
    }

    /// <summary>Ersetzt die direkten Rollen; liefert neue und entfernte.</summary>
    public static async Task<(IReadOnlyList<string> Added, IReadOnlyList<string> Removed)> SetRolesAsync(DbTx tx, PrincipalKind kind, string id, IReadOnlyCollection<string> roleIds)
    {
        var args = new { kind = EnumText.Of(kind), id };
        var current = await tx.QueryAsync<string>("SELECT role_id FROM security_role_members WHERE member_kind = @kind AND member_id = @id", args);
        var added = roleIds.Except(current, StringComparer.Ordinal).ToList();
        var removed = current.Except(roleIds, StringComparer.Ordinal).ToList();
        foreach (var roleId in added) await tx.ExecuteAsync("INSERT INTO security_role_members (role_id, member_kind, member_id) VALUES (@roleId, @kind, @id)", new { roleId, args.kind, id });
        if (removed.Count > 0) await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = @kind AND member_id = @id AND role_id {IN removed}", new { args.kind, id, removed = JsonList.Of(removed) });
        return (added, removed);
    }

    /// <summary>Ersetzt die Gruppen eines Benutzers.</summary>
    public static async Task<(IReadOnlyList<string> Added, IReadOnlyList<string> Removed)> SetGroupsAsync(DbTx tx, string userId, IReadOnlyCollection<string> groupIds)
    {
        var current = await tx.QueryAsync<string>("SELECT group_id FROM security_group_members WHERE user_id = @userId", new { userId });
        var added = groupIds.Except(current, StringComparer.Ordinal).ToList();
        var removed = current.Except(groupIds, StringComparer.Ordinal).ToList();
        foreach (var groupId in added) await tx.ExecuteAsync("INSERT INTO security_group_members (group_id, user_id) VALUES (@groupId, @userId)", new { groupId, userId });
        if (removed.Count > 0) await tx.ExecuteAsync("DELETE FROM security_group_members WHERE user_id = @userId AND group_id {IN removed}", new { userId, removed = JsonList.Of(removed) });
        return (added, removed);
    }

    /// <summary>Namen zu Kennungen, für den Systemverlauf.</summary>
    public static async Task<IReadOnlyList<string>> NamesAsync(DbSession session, string table, IEnumerable<string> ids) =>
        await session.QueryAsync<string>($"SELECT name FROM {table} WHERE id {{IN ids}} ORDER BY name_key", new { ids = JsonList.Of(ids) });

    /// <summary>Legt ein Konto an. Name und Kennwort sind geprüft.</summary>
    public async Task InsertAsync(DbTx tx, UserRow user)
    {
        await tx.ExecuteAsync(
            """
            INSERT INTO security_users (id, user_name, name_key, display_name, display_key, email, description, source, external_id, sides, status, lock_reason, password_hash,
                password_changed_at, password_change_required, language, theme, preferences, activated_at, created_at, created_by, updated_at, updated_by, version)
            VALUES (@Id, @UserName, @nameKey, @DisplayName, @displayKey, @Email, @Description, @Source, @ExternalId, @Sides, @Status, @LockReason, @PasswordHash,
                @PasswordChangedAt, @PasswordChangeRequired, @Language, @Theme, @Preferences, @now, @now, @CreatedBy, @now, @CreatedBy, 1)
            """,
            new
            {
                user.Id, user.UserName, nameKey = NameKey.Of(user.UserName), user.DisplayName, displayKey = NameKey.Of(user.DisplayName), user.Email, user.Description, user.Source, user.ExternalId, user.Sides,
                user.Status, user.LockReason, user.PasswordHash, user.PasswordChangedAt, user.PasswordChangeRequired, user.Language, user.Theme, user.Preferences, user.CreatedBy, now = clock.UnixMs,
            });
        if (user.PasswordHash is not null) await RememberPasswordAsync(tx, user.Id, user.PasswordHash);
    }

    /// <summary>Name schon vergeben: 409 am Feld <paramref name="field"/>.</summary>
    public static async Task RequireFreeNameAsync(DbSession session, string userName, string? exceptId, string field = "userName")
    {
        if (await session.ScalarAsync<long>("SELECT COUNT(*) FROM security_users WHERE name_key = @key AND id <> @except", new { key = NameKey.Of(userName), except = exceptId ?? "" }) > 0)
            throw CommonErrors.NameTaken.ForField(field);
    }

    /// <summary>Prüft ein neues Kennwort und liefert den Hash. Außerhalb von Transaktionen aufrufen: Das Rechnen dauert.</summary>
    public async Task<string> PrepareAsync(DbSession? session, UserRow user, string? password, PasswordSettings settings, string field, CancellationToken ct)
    {
        var validation = new Validation();
        PasswordRules.Check(validation, field, password, user.UserName, settings);
        validation.ThrowIfInvalid();
        if (session is not null && settings.HistoryCount > 0 && await rules.WasUsedAsync(session, user.Id, password!, settings.HistoryCount))
            validation.Add(field, "security.password.reused", ("count", settings.HistoryCount)).ThrowIfInvalid();
        return await hasher.HashAsync(password!, ct);
    }

    /// <summary>Setzt ein geprüftes Kennwort, vergisst Fehlversuche und beendet Sitzungen des Kontos (außer einer).</summary>
    public async Task SetPasswordAsync(DbTx tx, string userId, string hash, bool changeRequired, Actor actor, string? keepSessionId)
    {
        await tx.ExecuteOneAsync(
            """
            UPDATE security_users SET password_hash = @hash, password_changed_at = @now, password_change_required = @changeRequired,
                updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @userId
            """, new { userId, hash, changeRequired, now = clock.UnixMs, by = actor.ToRef().ToColumn() });
        await LoginFailures.ClearAsync(tx, userId);
        await RememberPasswordAsync(tx, userId, hash);
        await tx.ExecuteAsync("DELETE FROM security_sessions WHERE user_id = @userId AND id <> @keep", new { userId, keep = keepSessionId ?? "" });
    }

    private async Task RememberPasswordAsync(DbTx tx, string userId, string hash)
    {
        await tx.ExecuteAsync("INSERT INTO security_password_history (user_id, created_at, password_hash) VALUES (@userId, @now, @hash)", new { userId, now = clock.UnixMs, hash });
        await tx.ExecuteAsync(
            """
            DELETE FROM security_password_history WHERE user_id = @userId AND created_at < (
                SELECT MIN(created_at) FROM (SELECT created_at FROM security_password_history WHERE user_id = @userId ORDER BY created_at DESC LIMIT 24) recent)
            """, new { userId });
    }
}
