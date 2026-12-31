// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Adresse, die nach zu vielen Fehlversuchen an einem Konto warten muss.</summary>
/// <param name="Address">Adresse; bei IPv6 das /64-Netz.</param>
/// <param name="Until">Ende der Wartezeit.</param>
public sealed record BlockedAddress(string Address, DateTimeOffset Until);

/// <summary>
/// Zählt falsche Kennwörter je Konto und Adresse, gleich ob bei der Anmeldung, einer erneuten Anmeldung oder beim Kennwortwechsel. Ist die
/// Grenze erreicht, wartet diese Adresse; das Konto selbst bleibt benutzbar. Nur wenn der Verwalter „bis zum Aufheben“ gewählt hat, wird das
/// Konto gesperrt – nie das des letzten Administrators, denn das könnte niemand mehr aufheben.
/// </summary>
internal sealed class LoginFailures(Db db, RightsGuard guard, SessionService sessions, IAuditLog audit, ISettings settings, IEventHub events, Clock clock)
{
    private const int FallbackMinutes = 15;

    /// <summary>Die Adresse muss bei diesem Konto noch warten.</summary>
    public async Task<bool> IsBlockedAsync(string userId, string? address, CancellationToken ct) => await UntilAsync(userId, address, ct) is not null;

    /// <summary>Wirft 429 mit der Wartezeit, wenn die Adresse bei diesem Konto noch warten muss. Nur für Angemeldete; die Anmeldung selbst verrät nichts.</summary>
    public async Task RequireAllowedAsync(string userId, string? address, CancellationToken ct)
    {
        if (await UntilAsync(userId, address, ct) is { } until)
            throw CommonErrors.TooManyRequests.With(("retryAfter", Math.Max(1, (int)Math.Ceiling((until - clock.Now).TotalSeconds))));
    }

    /// <summary>Zählt einen Fehlversuch, schreibt ihn in den Verlauf und lässt die Adresse warten, wenn die Grenze erreicht ist.</summary>
    public async Task CountAsync(UserRow user, string? address, string reason, CancellationToken ct)
    {
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var from = Networks.CountingKey(address);
        await db.WriteAsync(async tx =>
        {
            var failures = await tx.ScalarAsync<long>(
                """
                INSERT INTO security_login_failures (user_id, address, failures, last_at) VALUES (@Id, @from, 1, @now)
                ON CONFLICT (user_id, address) DO UPDATE SET failures = security_login_failures.failures + 1, last_at = excluded.last_at
                RETURNING failures
                """, new { user.Id, from, now = clock.UnixMs });
            await audit.AppendAsync(tx, Actor.Anonymous(address), Entry(user, reason, null));
            if (rules.LockAfterFailures == 0 || failures < rules.LockAfterFailures) return;
            if (rules.LockMinutes == 0 && await RightsGuard.AdministratorsAsync(tx, exceptUserId: user.Id) > 0)
            {
                await guard.BeginAsync(tx);
                await tx.ExecuteAsync("UPDATE security_users SET status = 'locked', lock_reason = 'failures', version = version + 1 WHERE id = @Id AND status = 'active'", new { user.Id });
                await tx.ExecuteAsync("DELETE FROM security_sessions WHERE user_id = @Id", new { user.Id });
                await ClearAsync(tx, user.Id);
                sessions.NotifyEnded(tx, user.Id);
                await LockedAsync(tx, user, new { reason = "failures" });
            }
            else
            {
                var minutes = rules.LockMinutes == 0 ? FallbackMinutes : rules.LockMinutes;
                await tx.ExecuteAsync("UPDATE security_login_failures SET failures = 0, locked_until = @until WHERE user_id = @Id AND address = @from",
                    new { user.Id, from, until = clock.Now.AddMinutes(minutes) });
                await LockedAsync(tx, user, new { reason = "failures", minutes, address = from });
            }
        }, ct);
    }

    /// <summary>Eintrag für eine abgewiesene Anmeldung.</summary>
    public static AuditEntry Entry(UserRow? user, string reason, string? provider, Side? side = null) => new("security", "session.failed")
    {
        Success = false,
        Target = user is null ? null : new AuditTarget("user", user.Id, user.UserName),
        Details = new { reason, side, provider },
    };

    /// <summary>Fehlversuche über alle Adressen und die Adressen, die gerade warten.</summary>
    public static async Task<(int Failures, IReadOnlyList<BlockedAddress> Blocked)> OfAsync(DbSession session, string userId, long now)
    {
        var rows = await session.QueryAsync<Row>("SELECT address, failures, locked_until FROM security_login_failures WHERE user_id = @userId ORDER BY address", new { userId });
        return (rows.Sum(r => r.Failures), [.. rows.Where(r => r.LockedUntil?.ToUnixTimeMilliseconds() > now).Select(r => new BlockedAddress(r.Address, r.LockedUntil!.Value))]);
    }

    /// <summary>Vergisst alle Fehlversuche eines Kontos, auf Wunsch nur die einer Adresse; liefert, ob es welche gab.</summary>
    public static async Task<bool> ClearAsync(DbTx tx, string userId) => await tx.ExecuteAsync("DELETE FROM security_login_failures WHERE user_id = @userId", new { userId }) > 0;

    /// <inheritdoc cref="ClearAsync(DbTx, string)"/>
    public static Task ClearAsync(DbTx tx, string userId, string? address) =>
        tx.ExecuteAsync("DELETE FROM security_login_failures WHERE user_id = @userId AND address = @from", new { userId, from = Networks.CountingKey(address) });

    /// <summary>Vergisst Fehlversuche, die einen Tag her sind und niemanden mehr warten lassen.</summary>
    public static Task CleanupAsync(DbTx tx, DateTimeOffset now) =>
        tx.ExecuteAsync("DELETE FROM security_login_failures WHERE last_at < @old AND COALESCE(locked_until, 0) < @now", new { now, old = now.AddDays(-1) });

    private async Task LockedAsync(DbTx tx, UserRow user, object details)
    {
        await audit.AppendAsync(tx, Actor.System(), new AuditEntry("security", "user.locked") { Target = new AuditTarget("user", user.Id, user.UserName), Details = details });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "updated" });
    }

    private Task<DateTimeOffset?> UntilAsync(string userId, string? address, CancellationToken ct) => db.ReadAsync(r => r.ScalarAsync<DateTimeOffset?>(
        "SELECT locked_until FROM security_login_failures WHERE user_id = @userId AND address = @from AND locked_until > @now", new { userId, from = Networks.CountingKey(address), now = clock.UnixMs }), ct);

    private sealed class Row
    {
        public string Address { get; set; } = "";
        public int Failures { get; set; }
        public DateTimeOffset? LockedUntil { get; set; }
    }
}
