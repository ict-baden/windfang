// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Woher eine Anfrage kommt.</summary>
/// <param name="Address">Adresse des Rechners.</param>
/// <param name="UserAgent">Kopfzeile <c>User-Agent</c>.</param>
/// <param name="Side">Seite, an deren Anschluss die Anfrage ankam.</param>
/// <param name="SessionId">Laufende Sitzung, falls es eine gibt.</param>
public sealed record ClientInfo(string? Address, string? UserAgent, Side Side, string? SessionId = null);

/// <summary>Sitzung für Listen und Profil.</summary>
public sealed record SessionInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Benutzer.</summary>
    public required PrincipalRef User { get; init; }

    /// <summary>Seite, auf der sie gilt.</summary>
    public required Side Side { get; init; }

    /// <summary>Ist die Sitzung dieser Anfrage.</summary>
    public required bool Current { get; init; }

    /// <summary>Beginn.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Letzte Aktivität, auf eine Minute genau.</summary>
    public required DateTimeOffset LastSeenAt { get; init; }

    /// <summary>Spätestes Ende.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>Ende ohne weitere Aktivität.</summary>
    public required DateTimeOffset IdleExpiresAt { get; init; }

    /// <summary>Adresse bei der Anmeldung.</summary>
    public string? Address { get; init; }

    /// <summary>Browser und Betriebssystem.</summary>
    public string? Client { get; init; }

    /// <summary>Anmeldeanbieter; <c>null</c> bei eigenen Konten.</summary>
    public string? Provider { get; init; }
}

/// <summary>Angemeldete Anfrage.</summary>
internal sealed record SignedIn(Access Access, string? SessionId, bool PasswordChangeRequired);

/// <summary>Sitzungen: anlegen, prüfen, auflisten, beenden.</summary>
internal sealed class SessionService(Db db, IAuditLog audit, IEventHub events, ISettings settings, RightsLoader loader, Clock clock)
{
    /// <summary>Die letzte Aktivität wird höchstens so oft geschrieben, damit nicht jede Anfrage den Schreiber braucht.</summary>
    private const long SeenEveryMs = 60_000;

    private static readonly ListDefinition Sessions = new ListDefinition("s.*, u.display_name", "security_sessions s JOIN security_users u ON u.id = s.user_id", "s.id")
        .Time("createdAt", "s.created_at").Time("lastSeenAt", "s.last_seen_at").Token("user", "s.user_id", sortable: false).Token("side", "s.side")
        .Search("u.user_name", "u.display_name", "COALESCE(s.address, '')").DefaultSort("-lastSeenAt");

    /// <summary>
    /// Legt in der laufenden Transaktion eine Sitzung an und liefert ihren Schlüssel für das Cookie. Die bisherige Sitzung desselben Browsers
    /// endet: Ihr Schlüssel wird gleich überschrieben und soll nicht unbemerkt weitergelten.
    /// </summary>
    /// <param name="tx">Laufende Transaktion.</param>
    /// <param name="userId">Benutzer.</param>
    /// <param name="provider">Anbieter; <c>null</c> bei eigenen Konten.</param>
    /// <param name="client">Woher die Anmeldung kommt.</param>
    /// <param name="signOutHint">Verschlüsselter Hinweis für die Abmeldung beim Anbieter.</param>
    public async Task<(string Id, string Key)> CreateAsync(DbTx tx, string userId, string? provider, ClientInfo client, string? signOutHint = null)
    {
        if (client.SessionId is { } previous
            && await tx.ScalarAsync<string>("DELETE FROM security_sessions WHERE id = @previous AND side = @side RETURNING user_id", new { previous, side = EnumText.Of(client.Side) }) is { } owner) NotifyEnded(tx, owner);
        var id = Ids.New();
        var key = SecretKeys.NewSessionKey();
        await tx.ExecuteAsync(
            """
            INSERT INTO security_sessions (id, user_id, side, key_hash, provider, sign_out_hint, address, client, created_at, last_seen_at)
            VALUES (@id, @userId, @side, @hash, @provider, @signOutHint, @address, @client, @now, @now)
            """,
            new { id, userId, side = EnumText.Of(client.Side), hash = SecretKeys.Hash(key), provider, signOutHint, address = client.Address, client = ClientNames.Describe(client.UserAgent), now = clock.UnixMs });
        return (id, key);
    }

    /// <summary>Prüft den Schlüssel aus dem Cookie. Eine Abfrage liest Sitzung, Konto und Stand der Rechte; Änderungen wirken deshalb sofort.</summary>
    /// <param name="key">Schlüssel.</param>
    /// <param name="side">Seite dieser Anfrage. Eine Sitzung gilt nur auf ihrer eigenen und nur, solange das Konto dort hindarf.</param>
    /// <param name="address">Adresse dieser Anfrage.</param>
    /// <param name="background">Anfrage im Hintergrund; verlängert die Sitzung nicht.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<SignedIn?> AuthenticateAsync(string key, Side side, string? address, bool background, CancellationToken ct = default)
    {
        if (key.Length is < 40 or > 64) return null;
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var now = clock.Now;
        var (row, rights) = await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<AuthRow>(
                $"""
                SELECT s.id AS session_id, s.created_at AS session_created_at, s.last_seen_at, u.id AS user_id, u.display_name, u.status, u.source, u.password_changed_at, u.password_change_required, {AccountStore.SidesColumn} AS sides,
                    {RightsLoader.VersionColumn}
                FROM security_sessions s JOIN security_users u ON u.id = s.user_id WHERE s.key_hash = @hash AND s.side = @side
                """, new { hash = SecretKeys.Hash(key), side = EnumText.Of(side) });
            if (found is null || !Sides.Read(found.Sides).Contains(side) || found.Status != "active" || found.LastSeenAt.AddMinutes(limits.IdleMinutes) <= now || found.SessionCreatedAt.AddHours(limits.MaxHours) <= now
                || found.SessionCreatedAt > clock.Ahead) return default; // aus einer Zeit, als die Uhr vorging; sie liefe sonst erst lange nach ihrer Frist ab
            return (found, await loader.LoadAsync(r, PrincipalKind.User, found.UserId, found.RightsStamp ?? 0));
        }, ct);
        if (row is null) return null;
        if (!background && now.ToUnixTimeMilliseconds() - row.LastSeenAt.ToUnixTimeMilliseconds() >= SeenEveryMs)
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_sessions SET last_seen_at = @now WHERE id = @id AND last_seen_at < @now", new { now, id = row.SessionId }), ct);
        }
        var user = new UserRow { Source = row.Source, PasswordChangedAt = row.PasswordChangedAt, PasswordChangeRequired = row.PasswordChangeRequired };
        return new SignedIn(new Access(new Actor(row.UserId, row.DisplayName, ActorKind.User, address, null), rights!, side, now), row.SessionId, user.MustChangePassword(rules, now));
    }

    /// <summary>Alle Sitzungen (Recht <c>users.sessions</c>).</summary>
    public async Task<Page<SessionInfo>> ListAsync(IAccess access, ListQuery query, string? currentId, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersSessions);
        var (limits, where, args) = await ValidAsync(ct);
        return (await db.ReadAsync(r => Sessions.PageAsync<Row>(r, query, where, args), ct)).Select(s => Map(s, limits, currentId));
    }

    /// <summary>Sitzungen eines Benutzers.</summary>
    public async Task<IReadOnlyList<SessionInfo>> OfUserAsync(IAccess access, string userId, string? currentId, CancellationToken ct = default)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.UsersSessions);
        var (limits, where, _) = await ValidAsync(ct);
        var now = clock.Now;
        return await db.ReadAsync(async r =>
        {
            if (await AccountStore.FindAsync(r, userId) is null) throw CommonErrors.NotFound.Error();
            var rows = await r.QueryAsync<Row>($"SELECT s.*, u.display_name FROM security_sessions s JOIN security_users u ON u.id = s.user_id WHERE s.user_id = @userId AND {where} ORDER BY s.last_seen_at DESC, s.id",
                new { userId, idle = now.AddMinutes(-limits.IdleMinutes), oldest = now.AddHours(-limits.MaxHours), ahead = clock.Ahead });
            return (IReadOnlyList<SessionInfo>)[.. rows.Select(s => Map(s, limits, currentId))];
        }, ct);
    }

    /// <summary>Beendet eine Sitzung: die eigene jeder, fremde nur mit Recht und nur von Konten, die nicht mehr dürfen als der Handelnde.</summary>
    public async Task EndAsync(IAccess access, string sessionId, bool ownOnly = false, CancellationToken ct = default)
    {
        await db.WriteAsync(async tx =>
        {
            var row = await tx.FirstAsync<Row>("SELECT s.*, u.display_name FROM security_sessions s JOIN security_users u ON u.id = s.user_id WHERE s.id = @sessionId", new { sessionId });
            var own = row is not null && row.UserId == access.Actor.UserId;
            if (!own && !ownOnly) access.Require(Permissions.UsersSessions);
            if (row is null || (!own && ownOnly)) throw CommonErrors.NotFound.Error();
            if (!own) await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, row.UserId);
            await tx.ExecuteAsync("DELETE FROM security_sessions WHERE id = @sessionId", new { sessionId });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "session.ended") { Target = new AuditTarget("user", row.UserId, row.DisplayName) });
            NotifyEnded(tx, row.UserId);
        }, ct);
    }

    /// <summary>Beendet alle Sitzungen eines Benutzers bis auf eine und liefert die Zahl.</summary>
    public async Task<int> EndAllAsync(IAccess access, string userId, string? keepId, CancellationToken ct = default)
    {
        if (access.Actor.UserId != userId) access.Require(Permissions.UsersSessions);
        return await db.WriteAsync(async tx =>
        {
            var user = await AccountStore.FindAsync(tx, userId) ?? throw CommonErrors.NotFound.Error();
            if (access.Actor.UserId != userId) await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.User, userId);
            var ended = await tx.ExecuteAsync("DELETE FROM security_sessions WHERE user_id = @userId AND id <> @keep", new { userId, keep = keepId ?? "" });
            if (ended == 0) return 0;
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "session.ended") { Target = new AuditTarget("user", userId, user.UserName), Details = new { count = ended } });
            NotifyEnded(tx, userId);
            return ended;
        }, ct);
    }

    /// <summary>Beendet alle Sitzungen eines Kontos: nach Sperre, Löschen oder neuem Kennwort.</summary>
    public async Task EndForUserAsync(DbTx tx, string userId)
    {
        await tx.ExecuteAsync("DELETE FROM security_sessions WHERE user_id = @userId", new { userId });
        NotifyEnded(tx, userId);
    }

    /// <summary>Beendet die Sitzungen eines Kontos auf allen Seiten außer diesen: Wer eine Seite verliert, soll dort nicht angemeldet bleiben.</summary>
    public async Task EndOutsideAsync(DbTx tx, string userId, IReadOnlyList<Side> sides)
    {
        if (await tx.ExecuteAsync("DELETE FROM security_sessions WHERE user_id = @userId AND NOT side {IN sides}", new { userId, sides = Sides.Write(sides) }) > 0) NotifyEnded(tx, userId);
    }

    /// <summary>Anbieter und Hinweis einer Sitzung für die Abmeldung dort.</summary>
    public async Task<(string? Provider, string? Hint)> ProviderOfAsync(string sessionId, CancellationToken ct = default) =>
        await db.ReadAsync(r => r.FirstAsync<Row>("SELECT provider, sign_out_hint FROM security_sessions WHERE id = @sessionId", new { sessionId }), ct) is { } row ? (row.Provider, row.SignOutHint) : default;

    /// <summary>Meldet nach dem Commit, dass Sitzungen eines Benutzers beendet sind; offene Ereignisverbindungen prüfen sich daraufhin neu.</summary>
    public void NotifyEnded(DbTx tx, string userId)
    {
        events.PublishAfter(tx, SecurityTopics.SessionsEnded, new { userId });
        events.PublishAfter(tx, SecurityTopics.Me, new { change = "sessions" }, new EventScope { PrincipalId = userId });
    }

    private async Task<(SessionSettings Limits, string Where, object Args)> ValidAsync(CancellationToken ct)
    {
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var now = clock.Now;
        return (limits, "s.last_seen_at > @idle AND s.created_at > @oldest AND s.created_at <= @ahead AND u.status = 'active'", new { idle = now.AddMinutes(-limits.IdleMinutes), oldest = now.AddHours(-limits.MaxHours), ahead = clock.Ahead });
    }

    private static SessionInfo Map(Row row, SessionSettings limits, string? currentId) => new()
    {
        Id = row.Id,
        User = new PrincipalRef(row.UserId, row.DisplayName, ActorKind.User),
        Side = EnumText.Parse<Side>(row.Side),
        Current = row.Id == currentId,
        CreatedAt = row.CreatedAt,
        LastSeenAt = row.LastSeenAt,
        ExpiresAt = row.CreatedAt.AddHours(limits.MaxHours),
        IdleExpiresAt = row.LastSeenAt.AddMinutes(limits.IdleMinutes),
        Address = row.Address,
        Client = row.Client,
        Provider = row.Provider,
    };

    private sealed class AuthRow
    {
        public long? RightsStamp { get; set; }
        public string SessionId { get; set; } = "";
        public DateTimeOffset SessionCreatedAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
        public string UserId { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Status { get; set; } = "";
        public string Source { get; set; } = "";
        public string? Sides { get; set; }
        public DateTimeOffset? PasswordChangedAt { get; set; }
        public bool PasswordChangeRequired { get; set; }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string UserId { get; set; } = "";
        public string Side { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Provider { get; set; }
        public string? SignOutHint { get; set; }
        public string? Address { get; set; }
        public string? Client { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastSeenAt { get; set; }
    }
}

/// <summary>Macht aus der Kopfzeile <c>User-Agent</c> eine kurze Angabe wie „Firefox 146 · Windows“.</summary>
internal static class ClientNames
{
    private static readonly (string Token, string Name)[] Browsers = [("Edg/", "Edge"), ("OPR/", "Opera"), ("Firefox/", "Firefox"), ("Chrome/", "Chrome"), ("Version/", "Safari")];
    private static readonly (string Token, string Name)[] Systems = [("Android", "Android"), ("iPhone", "iOS"), ("iPad", "iPadOS"), ("Windows", "Windows"), ("Mac OS X", "macOS"), ("Linux", "Linux")];

    public static string? Describe(string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(userAgent)) return null;
        var text = new string([.. userAgent.Where(c => !char.IsControl(c)).Take(300)]);
        string? browser = null;
        foreach (var (token, name) in Browsers)
        {
            var at = text.IndexOf(token, StringComparison.Ordinal);
            if (at < 0) continue;
            var version = new string([.. text[(at + token.Length)..].TakeWhile(char.IsAsciiDigit)]);
            browser = version.Length == 0 ? name : $"{name} {version}";
            break;
        }
        var system = Systems.FirstOrDefault(s => text.Contains(s.Token, StringComparison.Ordinal)).Name;
        var result = string.Join(" · ", new[] { browser, system }.OfType<string>());
        return result.Length > 0 ? result : text[..Math.Min(text.Length, 60)];
    }
}
