// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json.Nodes;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Das angemeldete Konto mit seinen Rechten.</summary>
public sealed record MeInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary><c>user</c> oder <c>apiClient</c>.</summary>
    public required ActorKind Kind { get; init; }

    /// <summary>Anmeldename.</summary>
    public required string UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public required string DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary><c>local</c> oder Kennung des Anbieters.</summary>
    public required string Source { get; init; }

    /// <summary>Gewählte Sprache.</summary>
    public string? Language { get; init; }

    /// <summary><c>system</c>, <c>light</c>, <c>dark</c>.</summary>
    public required string Theme { get; init; }

    /// <summary>Gewählte Zeitzone.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Freie Angaben der Oberfläche.</summary>
    public required JsonObject Preferences { get; init; }

    /// <summary>Seite dieser Anmeldung.</summary>
    public required Side Side { get; init; }

    /// <summary>Alle Seiten, auf denen das Konto gilt.</summary>
    public required IReadOnlyList<Side> Sides { get; init; }

    /// <summary>Hat hier alle allgemeinen Rechte (nur in der Verwaltung).</summary>
    public required bool Administrator { get; init; }

    /// <summary>Wirksame allgemeine Rechte.</summary>
    public required IReadOnlyList<string> Permissions { get; init; }

    /// <summary>Rechte an Strecken, die hier an mindestens einer Strecke gelten; danach richtet sich die Seitenleiste.</summary>
    public required IReadOnlyList<RouteRight> RouteRights { get; init; }

    /// <summary>Wirksame Rollen.</summary>
    public required IReadOnlyList<MeRole> Roles { get; init; }

    /// <summary>Gruppen.</summary>
    public required IReadOnlyList<NamedRef> Groups { get; init; }

    /// <summary>Kann hier sein Kennwort ändern.</summary>
    public required bool CanChangePassword { get; init; }

    /// <summary>Muss zuerst sein Kennwort ändern.</summary>
    public required bool PasswordChangeRequired { get; init; }

    /// <summary>Ende der Gültigkeit des Kennworts.</summary>
    public DateTimeOffset? PasswordExpiresAt { get; init; }

    /// <summary>Laufende Sitzung.</summary>
    public MeSession? Session { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Wirksame Rolle des angemeldeten Kontos.</summary>
public sealed record MeRole(string Id, string Name, string? NameKey, string? BuiltIn);

/// <summary>Laufende Sitzung.</summary>
public sealed record MeSession(string Id, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset IdleExpiresAt);

/// <summary>Änderung am eigenen Profil; nur angegebene Felder.</summary>
public sealed record ProfileUpdate
{
    /// <summary>Fassung; freiwillig.</summary>
    public int? Version { get; init; }

    /// <summary>Anzeigename.</summary>
    public Optional<string> DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public Optional<string?> Email { get; init; }

    /// <summary>Sprache.</summary>
    public Optional<string?> Language { get; init; }

    /// <summary>Darstellung.</summary>
    public Optional<string> Theme { get; init; }

    /// <summary>Zeitzone.</summary>
    public Optional<string?> TimeZone { get; init; }

    /// <summary>Freie Angaben; Schlüssel werden einzeln ersetzt, <c>null</c> entfernt.</summary>
    public Optional<JsonObject> Preferences { get; init; }
}

/// <summary>Eigenes Kennwort ändern.</summary>
public sealed record PasswordChange
{
    /// <summary>Jetziges Kennwort.</summary>
    public string? CurrentPassword { get; init; }

    /// <summary>Neues Kennwort.</summary>
    public string? NewPassword { get; init; }
}

/// <summary>Das eigene Konto.</summary>
internal sealed class ProfileService(
    Db db, AccountStore accounts, PasswordHasher hasher, LoginThrottle throttle, LoginFailures failures, SessionService sessions, RightsLoader loader, IAuditLog audit, IEventHub events, ISettings settings, Clock clock)
{
    private const int MaxPreferences = 32 * 1024;

    public async Task<PasswordPolicyView> PolicyAsync(CancellationToken ct = default) => (await settings.GetAsync<PasswordSettings>(ct)).ToPolicy();

    public async Task<MeInfo> GetAsync(IAccess access, string? sessionId, CancellationToken ct = default)
    {
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var limits = await settings.GetAsync<SessionSettings>(ct);
        if (access.Actor.Kind == ActorKind.ApiClient) return await db.ReadAsync(r => ClientAsync(r, access), ct);
        if (access is not { Actor.UserId: { } userId, Side: { } side }) throw SecurityErrors.SignInRequired.Error();
        return await db.ReadAsync(async r =>
        {
            var user = await AccountStore.FindAsync(r, userId) ?? throw SecurityErrors.SignInRequired.Error();
            // frisch gelesen: nach dem Einrichten gibt es noch keine angemeldete Anfrage, deren Rechte passen
            var rights = await loader.LoadAsync(r, PrincipalKind.User, userId, await RightsLoader.VersionAsync(r));
            var here = new Access(access.Actor, rights, side, clock.Now);
            var session = sessionId is null ? null : await r.FirstAsync<SessionRow>("SELECT id, created_at, last_seen_at FROM security_sessions WHERE id = @sessionId", new { sessionId });
            return new MeInfo
            {
                Id = user.Id,
                Kind = ActorKind.User,
                UserName = user.UserName,
                DisplayName = user.DisplayName,
                Email = user.Email,
                Source = user.Source,
                Language = user.Language,
                Theme = user.Theme,
                TimeZone = user.TimeZone,
                Preferences = WindfangJson.ReadObject(user.Preferences),
                Side = side,
                Sides = await AccountStore.SidesAsync(r, userId),
                Administrator = here.IsAdministrator,
                Permissions = PermissionsOf(here),
                RouteRights = RoutesOf(here),
                Roles = await RolesAsync(r, rights),
                Groups = [.. (await AccountStore.GroupsOfAsync(r, [userId]))[userId].Select(g => g.ToRef())],
                CanChangePassword = user.IsLocal,
                PasswordChangeRequired = user.MustChangePassword(rules, clock.Now),
                PasswordExpiresAt = user.PasswordExpiresAt(rules),
                Session = session is null ? null : new MeSession(session.Id, session.CreatedAt, session.CreatedAt.AddHours(limits.MaxHours), session.LastSeenAt.AddMinutes(limits.IdleMinutes)),
                Version = user.Version,
            };
        }, ct);
    }

    public async Task UpdateAsync(IAccess access, ProfileUpdate input, int? version, CancellationToken ct = default)
    {
        var userId = access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
        await db.WriteAsync(async tx =>
        {
            var old = await AccountStore.FindAsync(tx, userId) ?? throw SecurityErrors.SignInRequired.Error();
            if (version is not null && version != old.Version) throw CommonErrors.Changed.With(("version", old.Version));
            var validation = new Validation();
            var user = old with
            {
                DisplayName = input.DisplayName.HasValue ? validation.Required("displayName", input.DisplayName.Value) : old.DisplayName,
                Email = input.Email.HasValue ? validation.Email("email", input.Email.Value) : old.Email,
                Language = input.Language.HasValue ? UserService.CheckLanguage(validation, input.Language.Value) : old.Language,
                Theme = input.Theme.Or(old.Theme),
                TimeZone = input.TimeZone.HasValue ? string.IsNullOrEmpty(input.TimeZone.Value) ? null : input.TimeZone.Value : old.TimeZone,
                Preferences = input.Preferences is { HasValue: true, Value: { } changes } ? Merge(old.Preferences, changes) : old.Preferences,
            };
            if (user.Theme is not ("system" or "light" or "dark")) validation.Add("theme", "common.unknownValue");
            if (user.TimeZone is not null && !TimeZones.IsKnown(user.TimeZone)) validation.Add("timeZone", "common.timeZoneUnknown");
            if (Encoding.UTF8.GetByteCount(user.Preferences) > MaxPreferences) validation.Add("preferences", "common.tooLong", ("max", MaxPreferences));
            validation.ThrowIfInvalid();
            if (!old.IsLocal && (user.DisplayName != old.DisplayName || user.Email != old.Email)) throw SecurityErrors.ExternalAccount.Error();
            var audited = new AuditChanges().Add("displayName", old.DisplayName, user.DisplayName).Add("email", old.Email, user.Email);
            if (!audited.Any && user == old) return;
            await tx.ExecuteOneAsync(
                """
                UPDATE security_users SET display_name = @DisplayName, display_key = @displayKey, email = @Email, language = @Language, theme = @Theme, time_zone = @TimeZone, preferences = @Preferences,
                    updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version
                """,
                new { user.Id, user.DisplayName, displayKey = NameKey.Of(user.DisplayName), user.Email, user.Language, user.Theme, user.TimeZone, user.Preferences, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
            // Spaltenwahl und Farben sind keine Vorgänge für den Systemverlauf, Name und Adresse schon.
            if (audited.Any)
            {
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "user.updated") { Target = new AuditTarget("user", user.Id, user.UserName), Changes = audited.Items });
                events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "updated" });
            }
            events.PublishAfter(tx, SecurityTopics.Me, new { change = "profile" }, new EventScope { PrincipalId = user.Id });
        }, ct);
    }

    public async Task ChangePasswordAsync(IAccess access, PasswordChange input, string? sessionId, CancellationToken ct = default)
    {
        var userId = access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
        var attempt = await throttle.EnterAsync(access.Actor.Address, userId, ct);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var user = await db.ReadAsync(r => AccountStore.FindAsync(r, userId), ct) ?? throw SecurityErrors.SignInRequired.Error();
        if (!user.IsLocal) throw SecurityErrors.ExternalAccount.Error();
        await failures.RequireAllowedAsync(userId, access.Actor.Address, ct);
        if (input.CurrentPassword is not { Length: > 0 and <= PasswordRules.MaxLength } current || !await hasher.VerifyAsync(user.PasswordHash, current, ct))
        {
            // Wie bei der Anmeldung: Eine offene Sitzung darf nicht zum Durchprobieren des Kennworts taugen.
            await failures.CountAsync(user, access.Actor.Address, "passwordChange", ct);
            new Validation().Add("currentPassword", "security.password.wrong").ThrowIfInvalid();
            return;
        }
        attempt.Succeeded();
        if (input.NewPassword == input.CurrentPassword) new Validation().Add("newPassword", "security.password.same").ThrowIfInvalid();
        var hash = await db.ReadAsync(r => accounts.PrepareAsync(r, user, input.NewPassword, rules, "newPassword", ct), ct);
        await db.WriteAsync(async tx =>
        {
            var now = await AccountStore.FindAsync(tx, userId);
            if (now?.PasswordHash != user.PasswordHash) throw CommonErrors.Changed.Error();
            await accounts.SetPasswordAsync(tx, userId, hash, changeRequired: false, access.Actor, sessionId);
            sessions.NotifyEnded(tx, userId);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "user.passwordChanged") { Target = new AuditTarget("user", userId, user.UserName), Changes = new AuditChanges().Secret("password").Items });
        }, ct);
    }

    private async Task<MeInfo> ClientAsync(DbSession session, IAccess access)
    {
        var rights = ((Access)access).Rights;
        return new MeInfo
        {
            Id = access.Actor.ApiClientId!, Kind = ActorKind.ApiClient, UserName = access.Actor.DisplayName, DisplayName = access.Actor.DisplayName, Source = UserRow.LocalSource, Theme = "system",
            Preferences = [], Side = access.Side!.Value, Sides = [access.Side!.Value], Administrator = access.IsAdministrator, Permissions = PermissionsOf(access), RouteRights = RoutesOf(access), Roles = await RolesAsync(session, rights), Groups = [],
            CanChangePassword = false, PasswordChangeRequired = false,
            Version = (int)await session.ScalarAsync<long>("SELECT version FROM security_api_clients WHERE id = @id", new { id = access.Actor.ApiClientId }),
        };
    }

    private static IReadOnlyList<string> PermissionsOf(IAccess access) => [.. Permissions.All.Select(p => p.Key).Where(access.Has)];

    private static IReadOnlyList<RouteRight> RoutesOf(IAccess access) => [.. Enum.GetValues<RouteRight>().Where(r => access.RoutesWith(r).Count > 0)];

    private static async Task<IReadOnlyList<MeRole>> RolesAsync(DbSession session, EffectiveRights rights) =>
        [.. (await session.QueryAsync<MembershipRow>("SELECT id, name, built_in, name_customized, status FROM security_roles WHERE id {IN ids} ORDER BY name_key", new { ids = JsonList.Of(rights.Roles.Select(r => r.Id)) }))
            .Select(r => new MeRole(r.Id, r.Name, r.ToRole().NameKey, r.BuiltIn))];

    private static string Merge(string stored, JsonObject changes)
    {
        var preferences = WindfangJson.ReadObject(stored);
        foreach (var (key, value) in changes)
        {
            if (value is null) preferences.Remove(key);
            else preferences[key] = value.DeepClone();
        }
        return preferences.ToJsonString(WindfangJson.Column);
    }

    private sealed class SessionRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }
}
