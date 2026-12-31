// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security.Oidc;

namespace Windfang.Core.Security;

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class SecurityTopics
{
    /// <summary>Eigenes Konto: <c>{ change: rights | profile | sessions }</c>.</summary>
    public const string Me = "me";

    /// <summary>Konten, Gruppen, Rollen.</summary>
    public const string Users = "users";

    /// <summary>API-Zugänge.</summary>
    public const string ApiClients = "apiClients";

    /// <summary>Anmeldeanbieter.</summary>
    public const string Providers = "loginProviders";

    /// <summary>Intern: Rechte haben sich geändert.</summary>
    internal const string Rights = "security.rights";

    /// <summary>Intern: Sitzungen wurden beendet.</summary>
    internal const string SessionsEnded = "security.sessionsEnded";
}

/// <summary>Dauer der Sitzungen (Einstellung <c>security.sessions</c>).</summary>
public sealed record SessionSettings
{
    /// <summary>Ende nach so vielen Minuten ohne Aktivität.</summary>
    public int IdleMinutes { get; init; } = 60;

    /// <summary>Ende spätestens nach so vielen Stunden.</summary>
    public int MaxHours { get; init; } = 12;
}

/// <summary>Schutz der Anmeldung (Einstellung <c>security.login</c>).</summary>
public sealed record LoginSettings
{
    /// <summary>Fehlversuche je Adresse und Minute.</summary>
    public int AttemptsPerMinute { get; init; } = 20;
}

/// <summary>Modul <c>security</c>.</summary>
public sealed class SecurityModule : IModule
{
    /// <inheritdoc/>
    public string Name => "security";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton(sp => MasterKey.Load(options, sp.GetRequiredService<DataFolder>(), sp.GetRequiredService<ILogger<MasterKey>>()));
        services.AddSingleton<ISecretProtector, SecretProtector>();
        services.AddSingleton(_ => new PasswordHasher(options.PasswordIterations));
        services.AddSingleton<PasswordRules>();
        services.AddSingleton<RightsLoader>();
        services.AddSingleton<RightsGuard>();
        services.AddSingleton<AccountStore>();
        services.AddSingleton<LoginThrottle>();
        services.AddSingleton<LoginFailures>();
        services.AddSingleton<SessionService>();
        services.AddSingleton<OidcClient>();
        services.AddSingleton<ProviderService>();
        services.AddSingleton<ILoginProviderSource>(sp => sp.GetRequiredService<ProviderService>());
        services.AddSingleton<AccountSync>();
        services.AddSingleton<DirectorySync>();
        services.AddSingleton<SignInService>();
        services.AddSingleton<IReauthentication>(sp => sp.GetRequiredService<SignInService>());
        services.AddSingleton<ProfileService>();
        services.AddSingleton<UserService>();
        services.AddSingleton<GroupService>();
        services.AddSingleton<RoleService>();
        services.AddSingleton<RouteRightsService>();
        services.AddSingleton<IRouteRights>(sp => sp.GetRequiredService<RouteRightsService>());
        services.AddSingleton<ApiClientService>();
        services.AddSingleton<ClientAuthority>();
        services.AddSingleton<ClientAuthorityService>();
        services.AddSingleton<SetupService>();
        services.AddSingleton<SetupGuide>();
        services.AddSetupStep<AccessStep>();
        services.AddSetupStep<PeopleStep>();
        services.AddSingleton<PrincipalDirectory>();
        services.AddSingleton<IPrincipalDirectory>(sp => sp.GetRequiredService<PrincipalDirectory>());
        services.AddSingleton<IAccessFactory, AccessFactory>();

        services.AddStartupStep<BuiltInRoleStep>();
        services.AddRestoreCleanup<SecurityRestoreCleanup>();
        services.AddScheduledTask<SessionCleanupTask>();
        services.AddScheduledTask<InactiveAccountsTask>();
        services.AddScheduledTask<DirectorySyncTask>();
        services.AddNoticeSource<DirectorySyncNotices>();
        services.AddSecretColumn("security_providers", "secret");
        services.AddMetricSource<SecurityMetrics>();
        services.AddEventTopic(SecurityTopics.Me);
        services.AddEventTopic(SecurityTopics.Users, Permissions.UsersView);
        services.AddEventTopic(SecurityTopics.ApiClients, Permissions.ApiClientsManage);
        services.AddEventTopic(SecurityTopics.Providers, Permissions.UsersAuthentication);

        services.AddSettings(new SettingsSection<SessionSettings>("security.sessions", Permissions.UsersAuthentication)
            .Integer(s => s.IdleMinutes, 5, 1440, "minutes")
            .Integer(s => s.MaxHours, 1, 720, "hours"));
        services.AddSettings(new SettingsSection<PasswordSettings>("security.passwords", Permissions.UsersPasswordPolicy)
            .Integer(s => s.MinLength, 8, 64, "characters")
            .Flag(s => s.RequireMixedCase)
            .Flag(s => s.RequireDigit)
            .Flag(s => s.RequireSymbol)
            .Flag(s => s.ForbidUserName)
            .Flag(s => s.ForbidCommon)
            .Integer(s => s.HistoryCount, 0, 24)
            .Integer(s => s.MaxAgeDays, 0, 3650, "days")
            .Integer(s => s.LockAfterFailures, 0, 100)
            .Integer(s => s.LockMinutes, 0, 1440, "minutes")
            .Integer(s => s.InactiveLockDays, 0, 3650, "days"));
        services.AddSettings(new SettingsSection<LoginSettings>("security.login", Permissions.UsersAuthentication)
            .Integer(s => s.AttemptsPerMinute, 3, 1000));
    }
}

/// <summary>
/// Bremse für Fehlversuche. Anmeldungen zählen je Konto und Adresse und mit höherer Grenze je Adresse: Hinter einer gemeinsamen Adresse
/// bremst einer, der sich vertippt, nicht die anderen aus. Falsche API-Schlüssel zählen getrennt; ein falsch eingerichtetes Programm
/// darf am selben Rechner niemanden an der Anmeldung hindern.
/// </summary>
internal sealed class LoginThrottle(Clock clock, ISettings settings)
{
    /// <summary>So viele Konten dürfen von einer Adresse aus ihre Grenze je Minute ausschöpfen.</summary>
    public const int AccountsPerAddress = 5;

    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private readonly Throttle _accounts = new(clock, Minute);
    private readonly Throttle _addresses = new(clock, Minute);
    private readonly Throttle _keys = new(clock, Minute);
    private readonly Throttle _setup = new(clock, TimeSpan.FromMinutes(5));

    /// <summary>Bucht einen Versuch für ein Konto; <paramref name="account"/> ist der eingegebene Name oder die Kennung des Angemeldeten.</summary>
    public async Task<LoginAttempt> EnterAsync(string? address, string account, CancellationToken ct)
    {
        var limit = (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute;
        var from = Networks.CountingKey(address);
        // Erst das Konto: Was schon dort abgewiesen wird, zählt nicht zur Adresse.
        var one = _accounts.Enter($"{from} {(account.Length <= 200 ? NameKey.Of(account) : "")}", limit);
        try
        {
            return new LoginAttempt(one, _addresses.Enter(from, limit * AccountsPerAddress));
        }
        catch (ApiException)
        {
            one.Succeeded();
            throw;
        }
    }

    /// <summary>Zählt einen abgewiesenen API-Schlüssel; wirft 429, wenn es von dieser Adresse zu viele sind.</summary>
    public async Task CountWrongKeyAsync(string? address, CancellationToken ct) =>
        _keys.Enter(Networks.CountingKey(address), (await settings.GetAsync<LoginSettings>(ct)).AttemptsPerMinute);

    public Throttle.Attempt EnterSetup(string? address) => _setup.Enter(Networks.CountingKey(address), 10);
}

/// <summary>Gebuchter Anmeldeversuch.</summary>
internal readonly struct LoginAttempt(Throttle.Attempt account, Throttle.Attempt address)
{
    /// <summary>War erfolgreich und zählt nicht.</summary>
    public void Succeeded()
    {
        account.Succeeded();
        address.Succeeded();
    }
}

/// <summary>Regeln beim Ändern von Rechten: nicht über die eigenen hinaus, immer mindestens ein Administrator.</summary>
internal sealed class RightsGuard(IStamps stamps, IEventHub events)
{
    /// <summary>
    /// Beginnt eine Änderung an Konten, Gruppen, Rollen oder Mitgliedschaften. Erhöht den Stand der Rechte; dadurch laufen solche Änderungen
    /// nacheinander, und die Prüfung auf den letzten Administrator sieht keine halbfertigen anderen.
    /// </summary>
    public async Task BeginAsync(DbTx tx)
    {
        await stamps.BumpAsync(tx, RightsLoader.Stamp);
        events.PublishAfter(tx, SecurityTopics.Rights, new { });
    }

    /// <summary>
    /// Zahl der aktiven eigenen Konten mit der Administratorrolle, direkt oder über aktive Gruppen, die sich in der Verwaltung anmelden können. Konten eines Anmeldeanbieters zählen nicht:
    /// Fällt das Verzeichnis aus, käme sonst niemand mehr hinein.
    /// </summary>
    public static Task<long> AdministratorsAsync(DbSession session, string? exceptUserId = null) => session.ScalarAsync<long>(
        $"""
        SELECT COUNT(*) FROM security_users u
        WHERE u.status = 'active' AND u.source = 'local' AND {Sides.Contains("u.sides", Side.Management)} AND u.id <> @except AND EXISTS (
            SELECT 1 FROM security_role_members m JOIN security_roles r ON r.id = m.role_id
            WHERE r.built_in = 'administrator' AND ((m.member_kind = 'user' AND m.member_id = u.id)
                OR (m.member_kind = 'group' AND EXISTS (SELECT 1 FROM security_group_members gm JOIN security_groups g ON g.id = gm.group_id
                    WHERE gm.group_id = m.member_id AND gm.user_id = u.id AND g.status = 'active'))))
        """, new { except = exceptUserId ?? "" });

    /// <summary>Nach der Änderung aufrufen: Es muss noch einen aktiven Administrator mit eigenem Konto geben.</summary>
    public static async Task EnsureAdministratorAsync(DbTx tx)
    {
        if (await AdministratorsAsync(tx) == 0) throw SecurityErrors.LastAdministrator.Error();
    }

    /// <summary>Alle Rollen eines Kontos oder einer Gruppe, auch stillgelegte und über stillgelegte Gruppen: Sie könnten jederzeit wieder gelten.</summary>
    public static Task<IReadOnlyList<string>> AllRoleIdsAsync(DbSession session, PrincipalKind kind, string id) => session.QueryAsync<string>(
        """
        SELECT DISTINCT m.role_id FROM security_role_members m
        WHERE (m.member_kind = @kind AND m.member_id = @id)
           OR (@kind = 'user' AND m.member_kind = 'group' AND m.member_id IN (SELECT group_id FROM security_group_members WHERE user_id = @id))
        """, new { kind = EnumText.Of(kind), id });

    /// <summary>Der Handelnde hat selbst alles, was diese Rollen geben; sonst 403. Für den Eingriff in ein bestehendes Konto ist <see cref="RequireCoversAsync(DbTx, IAccess, PrincipalKind, string)"/> da.</summary>
    public static Task RequireCoversRolesAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> roleIds, string? field = null) => RequireCoversAsync(tx, access, roleIds, [], [], field);

    /// <summary>
    /// Der Handelnde hat selbst alles, was diese Rollen und diese Konten geben, auch durch eine Vertretung, und darf selbst auf diese Seiten; sonst 403. Die eine Stelle für jeden Eingriff, mit
    /// dem jemand ein Konto übernehmen könnte: Kennwort, Anmeldename, E-Mail, Seiten, Rollen, Gruppen, Sitzungen, Schlüssel und Anmeldedienst.
    /// </summary>
    public static async Task RequireCoversAsync(DbTx tx, IAccess access, IReadOnlyCollection<string> roleIds, IReadOnlyCollection<string> userIds, IReadOnlyCollection<Side> sides, string? field = null)
    {
        if (access.IsAdministrator || roleIds.Count + userIds.Count + sides.Count == 0) return;
        var own = (Access)access;
        IReadOnlyList<string> missing = [.. own.Rights.Missing(await RightsLoader.ReachAsync(tx, roleIds, userIds, own.Now)), .. await MissingSidesAsync(tx, access, sides)];
        if (missing.Count == 0) return;
        throw Refuse(field, missing);
    }

    /// <summary>Öffnet jemandem neue Seiten: Das darf ein Administrator, sonst nur, wer selbst auf diese Seiten darf; sonst 403.</summary>
    public static async Task RequireCoversSidesAsync(DbTx tx, IAccess access, IReadOnlyCollection<Side> added)
    {
        if (access.IsAdministrator) return;
        var missing = await MissingSidesAsync(tx, access, added);
        if (missing.Count > 0) throw Refuse("sides", missing);
    }

    /// <summary>
    /// Das Konto hat nicht mehr Rechte als der Handelnde, auch nicht durch eine laufende oder künftige Vertretung, und gilt auf keiner Seite, auf die er nicht darf; sonst 403. Bei einer Gruppe
    /// zählen die Seiten ihrer Mitglieder. Das eigene Konto übernimmt niemand; was ihm hinzugefügt wird, prüft der Aufrufer wie bei jedem anderen.
    /// </summary>
    public static async Task RequireCoversAsync(DbTx tx, IAccess access, PrincipalKind kind, string id)
    {
        if (access.IsAdministrator || (kind == PrincipalKind.User && id == access.Actor.UserId)) return;
        await RequireCoversAsync(tx, access, await AllRoleIdsAsync(tx, kind, id), kind == PrincipalKind.User ? [id] : [], await AccountStore.AllSidesAsync(tx, kind, id));
    }

    /// <summary>Wem etwas gegeben wird, der gilt auf keiner Seite, auf die der Handelnde nicht darf; sonst 403. Ein Recht wirkt dort, wo der andere sich anmeldet.</summary>
    public static async Task RequireCoversSidesOfAsync(DbTx tx, IAccess access, IEnumerable<MemberRef> receivers, string? field = null)
    {
        if (access.IsAdministrator) return;
        var sides = new HashSet<Side>();
        foreach (var receiver in receivers) sides.UnionWith(await AccountStore.AllSidesAsync(tx, receiver.Kind, receiver.Id));
        await RequireCoversAsync(tx, access, [], [], sides, field);
    }

    /// <summary>Welche dieser Seiten dem Handelnden selbst fehlen. Ein API-Zugang hat genau eine.</summary>
    /// <summary>Fehlt der Zugang zu einer Seite, sagt der Text das (<c>side</c>): „Rechte, die Sie nicht haben“ hülfe da niemandem weiter.</summary>
    private static ApiException Refuse(string? field, IReadOnlyList<string> missing)
    {
        (string, object?)[] args = [("permissions", missing), ("side", missing.FirstOrDefault(m => m.StartsWith(SidePrefix, StringComparison.Ordinal))?[SidePrefix.Length..] ?? "none")];
        return field is null ? SecurityErrors.CannotGrant.With(args) : SecurityErrors.CannotGrant.ForField(field, null, args);
    }

    private const string SidePrefix = "side.";

    private static async Task<IReadOnlyList<string>> MissingSidesAsync(DbTx tx, IAccess access, IReadOnlyCollection<Side> sides)
    {
        if (sides.Count == 0) return [];
        IReadOnlyList<Side> own = access.Actor.UserId is { } userId ? await AccountStore.SidesAsync(tx, userId) : access.Side is { } side ? [side] : [];
        return [.. sides.Except(own).Order().Select(s => SidePrefix + EnumText.Of(s))];
    }
}

/// <summary>Rechte außerhalb einer Anfrage.</summary>
internal sealed class AccessFactory(Db db, RightsLoader loader, Clock clock) : IAccessFactory
{
    public IAccess System(string name = ProductInfo.Name) => new Access(Actor.System(name), EffectiveRights.None, null, clock.Now, system: true);

    public Task<IAccess?> ForUserAsync(string userId, Side side, CancellationToken ct = default) => db.ReadAsync(r => UserAsync(r, userId, side), ct);

    public Task<IAccess?> ForApiClientAsync(string apiClientId, CancellationToken ct = default) => db.ReadAsync(r => ApiClientAsync(r, apiClientId), ct);

    public async Task<IAccess?> ForAsync(DbSession session, PrincipalRef who, Side side) => who switch
    {
        { Kind: ActorKind.System } => System(who.Name),
        { Kind: ActorKind.User, Id: { } id } => await UserAsync(session, id, side),
        { Kind: ActorKind.ApiClient, Id: { } id } => await ApiClientAsync(session, id) is { } client && client.Side == side ? client : null,
        _ => null,
    };

    private async Task<IAccess?> UserAsync(DbSession session, string userId, Side side)
    {
        var user = await session.FirstAsync<PrincipalRow>("SELECT display_name AS name FROM security_users WHERE id = @userId AND status = 'active'", new { userId });
        if (user is null || !(await AccountStore.SidesAsync(session, userId)).Contains(side)) return null;
        return new Access(new Actor(userId, user.Name, ActorKind.User, null, null), await RightsAsync(session, PrincipalKind.User, userId), side, clock.Now);
    }

    private async Task<IAccess?> ApiClientAsync(DbSession session, string apiClientId)
    {
        var client = await session.FirstAsync<PrincipalRow>("SELECT name, side FROM security_api_clients WHERE id = @apiClientId AND status = 'active' AND (expires_at IS NULL OR expires_at > @now)", new { apiClientId, now = clock.UnixMs });
        return client is null ? null : new Access(new Actor(null, client.Name, ActorKind.ApiClient, null, apiClientId), await RightsAsync(session, PrincipalKind.ApiClient, apiClientId), EnumText.Parse<Side>(client.Side), clock.Now);
    }

    /// <summary>In einer Transaktion ohne Zwischenspeicher: Was sie selbst geändert hat, darf nicht als allgemeiner Stand gelten.</summary>
    private async Task<EffectiveRights> RightsAsync(DbSession session, PrincipalKind kind, string id) =>
        session is DbTx ? await RightsLoader.LoadFreshAsync(session, kind, id) : await loader.LoadAsync(session, kind, id, await RightsLoader.VersionAsync(session));

    private sealed class PrincipalRow
    {
        public string Name { get; set; } = "";
        public string Side { get; set; } = "";
    }
}

/// <summary>Sitzungen, die mit der Sicherung zurückkommen, können inzwischen beendet worden sein; ihre Fehlversuche sind überholt.</summary>
internal sealed class SecurityRestoreCleanup : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        await tx.ExecuteAsync("DELETE FROM security_sessions");
        await tx.ExecuteAsync("DELETE FROM security_confirmations");
        await tx.ExecuteAsync("DELETE FROM security_login_failures");
    }
}

/// <summary>Legt die mitgelieferten Rollen an. Vorhandene bleiben, wie der Verwalter sie eingerichtet hat.</summary>
internal sealed class BuiltInRoleStep(Db db, Clock clock) : IStartupStep
{
    // Absender, Freigeber, Prüfer und Abholer arbeiten auf Büro- und Anlagenseite; dort zählen nur Rechte an Strecken (RouteRights.Suggested).
    private static readonly IReadOnlyList<Definition> Definitions =
    [
        new(BuiltInRoles.Administrator, "Administrator", []),
        new(BuiltInRoles.Sender, "Sender", []),
        new(BuiltInRoles.Approver, "Approver", []),
        new(BuiltInRoles.Inspector, "Inspector", []),
        new(BuiltInRoles.Collector, "Collector", []),
        new(BuiltInRoles.Viewer, "Viewer", [Permissions.RoutesView, Permissions.ScannersView, Permissions.ReportsView, Permissions.AuditView]),
    ];

    public async Task RunAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_roles WHERE built_in IS NOT NULL"), ct) == Definitions.Count) return;
        await db.WriteAsync(async tx =>
        {
            foreach (var role in Definitions)
            {
                var id = Ids.New();
                var added = await tx.ExecuteAsync(
                    """
                    INSERT INTO security_roles (id, name, name_key, built_in, name_customized, description_customized, status, created_at, created_by, updated_at, updated_by, version)
                    VALUES (@id, @Name, @nameKey, @Key, 0, 0, 'active', @now, @by, @now, @by, 1) ON CONFLICT DO NOTHING
                    """,
                    new { id, role.Name, nameKey = NameKey.Of(role.Name), role.Key, now = clock.UnixMs, by = Actor.System().ToRef().ToColumn() });
                if (added == 0) continue;
                foreach (var permission in Permissions.Complete(role.Permissions)) await tx.ExecuteAsync("INSERT INTO security_role_permissions (role_id, permission) VALUES (@id, @permission)", new { id, permission });
            }
        }, ct);
    }

    private sealed record Definition(string Key, string Name, string[] Permissions);
}

/// <summary>Räumt abgelaufene Sitzungen und API-Schlüssel weg.</summary>
internal sealed class SessionCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "security.sessions.cleanup";

    public TimeSpan Interval => TimeSpan.FromMinutes(15);

    public async Task RunAsync(CancellationToken ct)
    {
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var now = clock.Now;
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM security_sessions WHERE last_seen_at <= @idle OR created_at < @oldest OR created_at > @ahead", new { idle = now.AddMinutes(-limits.IdleMinutes), oldest = now.AddHours(-limits.MaxHours), ahead = clock.Ahead });
            await tx.ExecuteAsync("DELETE FROM security_api_keys WHERE expires_at < @old", new { old = now.AddDays(-30) });
            await tx.ExecuteAsync("DELETE FROM security_confirmations WHERE expires_at <= @now", new { now });
            await LoginFailures.CleanupAsync(tx, now);
        }, ct);
    }
}

/// <summary>Sperrt Konten, die lange niemand benutzt hat (Einstellung <c>inactiveLockDays</c>), nie den letzten Administrator.</summary>
internal sealed class InactiveAccountsTask(Db db, ISettings settings, UserService users, IAccessFactory access, Clock clock, ILogger<InactiveAccountsTask> log) : IScheduledTask
{
    public string Name => "security.accounts.inactive";

    public TimeSpan Interval => TimeSpan.FromHours(12);

    public async Task RunAsync(CancellationToken ct)
    {
        var days = (await settings.GetAsync<PasswordSettings>(ct)).InactiveLockDays;
        if (days == 0) return;
        var old = clock.Now.AddDays(-days);
        var ids = await db.ReadAsync(r => r.QueryAsync<string>(
            "SELECT id FROM security_users WHERE status = 'active' AND activated_at < @old AND COALESCE(last_login_at, 0) < @old ORDER BY COALESCE(last_login_at, 0), id", new { old }), ct);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await users.LockInactiveAsync(access.System(), id, old, ct);
            }
            catch (ApiException ex)
            {
                log.LogInformation("Unbenutztes Konto {Id} bleibt aktiv: {Reason}", id, ex.Key);
            }
        }
    }
}

/// <summary>Messwerte zu Konten und Sitzungen.</summary>
internal sealed class SecurityMetrics(Db db, SignInService signIn) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        writer.Gauge("windfang_sessions", "Open browser sessions.", await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions"), ct));
        writer.Counter("windfang_sign_ins_total", "Sign-in attempts on this node.", signIn.Succeeded, ("result", "success"));
        writer.Counter("windfang_sign_ins_total", "Sign-in attempts on this node.", signIn.Failed, ("result", "failure"));
    }
}
