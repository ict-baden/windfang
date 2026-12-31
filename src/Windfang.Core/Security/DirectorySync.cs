// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security.Ldap;

namespace Windfang.Core.Security;

/// <summary>Überträgt, was ein Anbieter über eine Person sagt, auf ihr Konto: Name, E-Mail, zugeordnete Gruppen.</summary>
internal sealed class AccountSync(AccountStore accounts, RightsGuard guard, IAuditLog audit, IEventHub events, Clock clock, ILogger<AccountSync> log)
{
    /// <summary>Legt das Konto an oder gleicht es ab. Eine Sperre durch den Abgleich fällt weg: Der Anbieter kennt die Person wieder.</summary>
    public async Task<(UserRow User, bool Changed)> ApplyAsync(DbTx tx, ExternalIdentity identity)
    {
        var actor = Actor.System();
        var userName = identity.UserName.Trim();
        var displayName = string.IsNullOrWhiteSpace(identity.DisplayName) ? userName : identity.DisplayName.Trim();
        var email = identity.Email is { } mail && MailAddressText.IsValid(mail.Trim()) ? mail.Trim() : null;
        var user = await FindAsync(tx, identity.ProviderId, identity.Subject);
        var groups = await tx.QueryAsync<string>("SELECT id FROM security_groups WHERE source = @ProviderId AND external_id {IN external}", new { identity.ProviderId, external = JsonList.Of(identity.Groups) });
        var started = false;
        var changed = false;
        if (user is null)
        {
            if (!identity.CreateUser) throw SecurityErrors.NoAccount.With(("userName", userName));
            if (await AccountStore.FindByNameAsync(tx, userName) is not null) throw SecurityErrors.AccountConflict.With(("userName", userName));
            await BeginAsync();
            user = new UserRow { Id = Ids.New(), UserName = userName, DisplayName = displayName, Email = email, Source = identity.ProviderId, ExternalId = identity.Subject, CreatedBy = actor.ToRef().ToColumn(), Version = 1 };
            await accounts.InsertAsync(tx, user);
            var roles = await tx.QueryAsync<string>("SELECT id FROM security_roles WHERE id {IN ids}", new { ids = JsonList.Of(identity.InitialRoleIds) });
            await AccountStore.SetRolesAsync(tx, PrincipalKind.User, user.Id, roles);
            await audit.AppendAsync(tx, actor, new AuditEntry("security", "user.created") { Target = new AuditTarget("user", user.Id, userName), Details = new { source = identity.ProviderId } });
            events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "created" });
            changed = true;
        }
        else
        {
            if (user is { IsLocked: true, LockReason: LockReasons.Directory })
            {
                await BeginAsync();
                await SetStatusAsync(tx, user, locked: false, identity.ProviderId);
                (user.Status, user.LockReason) = ("active", null);
                changed = true;
            }
            var changes = new AuditChanges().Add("displayName", user.DisplayName, displayName).Add("email", user.Email, email ?? user.Email);
            var nameFree = NameKey.Of(userName) == NameKey.Of(user.UserName) || await AccountStore.FindByNameAsync(tx, userName) is null;
            if (nameFree) changes.Add("userName", user.UserName, userName);
            else log.LogWarning("Umbenanntes Konto {Old} behält seinen Namen, weil „{New}“ schon vergeben ist.", user.UserName, userName);
            if (changes.Any)
            {
                user.DisplayName = displayName;
                user.Email = email ?? user.Email;
                if (nameFree) user.UserName = userName;
                await tx.ExecuteAsync(
                    """
                    UPDATE security_users SET user_name = @UserName, name_key = @nameKey, display_name = @DisplayName, display_key = @displayKey, email = @Email,
                        updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id
                    """, new { user.UserName, nameKey = NameKey.Of(user.UserName), user.DisplayName, displayKey = NameKey.Of(user.DisplayName), user.Email, user.Id, now = clock.UnixMs, by = actor.ToRef().ToColumn() });
                await audit.AppendAsync(tx, actor, new AuditEntry("security", "user.updated") { Target = new AuditTarget("user", user.Id, user.UserName), Changes = changes.Items });
                events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "updated" });
                changed = true;
            }
        }

        // Nur Gruppen dieses Anbieters; hier gepflegte Mitgliedschaften bleiben. Ein Administrator bleibt immer: Mitglieder dieser Gruppen
        // sind Konten des Anbieters, und die zählen dafür nicht (RightsGuard.AdministratorsAsync).
        var current = await tx.QueryAsync<string>(
            "SELECT g.id FROM security_group_members m JOIN security_groups g ON g.id = m.group_id WHERE m.user_id = @Id AND g.source = @ProviderId", new { user.Id, identity.ProviderId });
        var added = groups.Except(current).ToList();
        var removed = current.Except(groups).ToList();
        if (added.Count == 0 && removed.Count == 0) return (user, changed);
        await BeginAsync();
        foreach (var groupId in added) await tx.ExecuteAsync("INSERT INTO security_group_members (group_id, user_id) VALUES (@groupId, @Id)", new { groupId, user.Id });
        foreach (var groupId in removed) await tx.ExecuteAsync("DELETE FROM security_group_members WHERE group_id = @groupId AND user_id = @Id", new { groupId, user.Id });
        await audit.AppendAsync(tx, actor, new AuditEntry("security", "user.updated")
        {
            Target = new AuditTarget("user", user.Id, user.UserName),
            Changes = [new AuditChange("groups", await AccountStore.NamesAsync(tx, "security_groups", removed), await AccountStore.NamesAsync(tx, "security_groups", added))],
            Details = new { source = identity.ProviderId },
        });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "updated" });
        return (user, true);

        async Task BeginAsync()
        {
            if (!started) await guard.BeginAsync(tx);
            started = true;
        }
    }

    /// <summary>Sperrt ein Konto, das der Anbieter nicht mehr kennt oder selbst gesperrt hat; <c>false</c>, wenn es schon gesperrt ist.</summary>
    public async Task<bool> LockAsync(DbTx tx, SessionService sessions, string userId)
    {
        await guard.BeginAsync(tx);
        if (await AccountStore.FindAsync(tx, userId) is not { IsLocked: false } user) return false;
        await SetStatusAsync(tx, user, locked: true, user.Source);
        await sessions.EndForUserAsync(tx, userId);
        return true;
    }

    private static Task<UserRow?> FindAsync(DbTx tx, string provider, string subject) =>
        tx.FirstAsync<UserRow>("SELECT * FROM security_users WHERE source = @provider AND external_id = @subject", new { provider, subject });

    private async Task SetStatusAsync(DbTx tx, UserRow user, bool locked, string provider)
    {
        var actor = Actor.System();
        await tx.ExecuteAsync(
            """
            UPDATE security_users SET status = @status, lock_reason = @reason, activated_at = CASE WHEN @status = 'active' THEN @now ELSE activated_at END,
                updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id
            """, new { user.Id, status = locked ? "locked" : "active", reason = locked ? LockReasons.Directory : null, now = clock.UnixMs, by = actor.ToRef().ToColumn() });
        await audit.AppendAsync(tx, actor, new AuditEntry("security", locked ? "user.locked" : "user.unlocked")
        {
            Target = new AuditTarget("user", user.Id, user.UserName), Details = new { reason = LockReasons.Directory, source = provider },
        });
        events.PublishAfter(tx, SecurityTopics.Users, new { type = "user", id = user.Id, change = "updated" });
    }
}

/// <summary>
/// Abgleich mit Verzeichnissen: Wer dort gesperrt oder gelöscht ist, soll auch hier nicht angemeldet bleiben, und geänderte Gruppen wirken ohne
/// neue Anmeldung. Angelegt wird niemand; Konten entstehen bei der ersten Anmeldung.
/// </summary>
internal sealed class DirectorySync(Db db, ProviderService providers, AccountSync accounts, SessionService sessions, ILeases leases, IAuditLog audit, IEventHub events, Clock clock, ILogger<DirectorySync> log)
{
    /// <summary>Ab so vielen Sperren auf einmal wird geprüft, ob sie glaubhaft sind.</summary>
    private const int FewLocks = 5;

    /// <summary>Von Hand; wartet auf das Ergebnis.</summary>
    public async Task<SyncResult> RunAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        var row = await providers.RowAsync(id, ct);
        if (row.Kind != EnumText.Of(ProviderKind.Ldap) || WindfangJson.Read<LdapSettings>(row.Settings)!.Bind != LdapBind.Service) throw CommonErrors.NotAllowed.Error();
        var result = await RunAsync(row, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("security", "provider.synchronised")
        {
            Target = new AuditTarget("provider", row.Id, row.Name), Success = result.Ok, Details = new { count = result.Checked, updated = result.Updated, locked = result.Locked },
        }, ct);
        return result;
    }

    /// <summary>Gleicht ein Verzeichnis ab und merkt sich das Ergebnis.</summary>
    public async Task<SyncResult> RunAsync(ProviderRow row, CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync($"security.sync:{row.Id}", ct) ?? throw SecurityErrors.SyncRunning.Error();
        SyncResult result;
        try
        {
            result = await CompareAsync(row, ct);
        }
        catch (Exception ex) when (ex is ApiException or DirectoryException or LdapException or IOException or TimeoutException)
        {
            log.LogError(ex, "Abgleich mit {Provider} ist gescheitert: {Reason}", row.Id, ex.Message);
            var error = ex as ApiException ?? SecurityErrors.ProviderUnavailable.With(("provider", row.Name), ("detail", ex.Message));
            result = new SyncResult(clock.Now, false, 0, 0, 0, 0, error.ToInfo());
        }
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE security_providers SET last_sync_at = @At, last_sync_ok = @Ok, last_sync = @json WHERE id = @Id", new { result.At, result.Ok, json = WindfangJson.Write(result), row.Id });
            events.PublishAfter(tx, SecurityTopics.Providers, new { id = row.Id });
            if (row.LastSyncOk != result.Ok) events.PublishAfter(tx, "notices", new { });
        }, ct);
        return result;
    }

    private async Task<SyncResult> CompareAsync(ProviderRow row, CancellationToken ct)
    {
        var users = await db.ReadAsync(r => r.QueryAsync<UserRow>("SELECT * FROM security_users WHERE source = @Id ORDER BY id", new { row.Id }), ct);
        var provider = providers.Directory(row);
        var found = new Dictionary<string, ExternalIdentity>(StringComparer.Ordinal);
        await using (var connection = await provider.Directory.OpenAsync(ct))
        {
            if (users.Count > 0)
            {
                foreach (var (subject, person) in await provider.Directory.LoadAsync(connection, [.. users.Select(u => u.ExternalId!)], ct))
                {
                    if (!person.Disabled) found[subject] = provider.Identity(person, await provider.Directory.GroupsAsync(connection, person, ct)) with { CreateUser = false };
                }
            }
        }
        var active = users.Where(u => !u.IsLocked).ToList();
        var gone = active.Where(u => !found.ContainsKey(u.ExternalId!)).ToList();
        // Ein geänderter Filter oder ein verlorenes Leserecht sieht aus wie „alle entlassen“.
        if ((gone.Count > FewLocks && gone.Count * 2 > active.Count) || (found.Count == 0 && active.Count > 1)) throw SecurityErrors.SyncImplausible.With(("count", gone.Count), ("total", active.Count));

        var (updated, unlocked, locked) = (0, 0, 0);
        foreach (var user in users)
        {
            ct.ThrowIfCancellationRequested();
            if (found.TryGetValue(user.ExternalId!, out var identity))
            {
                var changed = await db.WriteAsync(async tx => await AccountStore.FindAsync(tx, user.Id) is not null && (await accounts.ApplyAsync(tx, identity)).Changed, ct);
                if (changed) updated++;
                if (user is { IsLocked: true, LockReason: LockReasons.Directory }) unlocked++;
            }
            else if (!user.IsLocked && await db.WriteAsync(tx => accounts.LockAsync(tx, sessions, user.Id), ct)) locked++;
        }
        if (updated + locked > 0) log.LogInformation("Abgleich mit {Provider}: {Updated} Konten geändert, {Locked} gesperrt, {Unlocked} entsperrt.", row.Id, updated, locked, unlocked);
        return new SyncResult(clock.Now, true, users.Count, updated, locked, unlocked, null);
    }
}

/// <summary>Regelmäßiger Abgleich; jedes Verzeichnis hat seinen eigenen Abstand.</summary>
internal sealed class DirectorySyncTask(ProviderService providers, DirectorySync sync, Clock clock, ILogger<DirectorySyncTask> log) : IScheduledTask
{
    public string Name => "security.directory.sync";

    public TimeSpan Interval => TimeSpan.FromMinutes(5);

    public async Task RunAsync(CancellationToken ct)
    {
        foreach (var (row, settings) in await providers.DirectoriesAsync(ct))
        {
            if (settings.SyncMinutes == 0 || settings.Bind != LdapBind.Service || (row.LastSyncAt is { } last && last.AddMinutes(settings.SyncMinutes) > clock.Now)) continue;
            try
            {
                await sync.RunAsync(row, ct);
            }
            catch (ApiException ex)
            {
                log.LogInformation("Abgleich mit {Provider} entfällt: {Reason}", row.Id, ex.Key);
            }
        }
    }
}

/// <summary>Hinweis, solange der letzte Abgleich mit einem Verzeichnis gescheitert ist.</summary>
internal sealed class DirectorySyncNotices(Db db) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.UsersAuthentication)) return [];
        var rows = await db.ReadAsync(r => r.QueryAsync<ProviderRow>("SELECT * FROM security_providers WHERE enabled = 1 AND last_sync_ok = 0 ORDER BY position, name_key"), ct);
        return
        [
            .. rows.Select(p => new Notice($"security.sync.{p.Id}", NoticeSeverity.Warning, WindfangJson.Read<SyncResult>(p.LastSync)?.Error?.Key == SecurityErrors.SyncImplausible.Key ? "security.notice.syncImplausible" : "security.notice.syncFailed")
            {
                Args = new Dictionary<string, object?> { ["name"] = p.Name }, Link = $"#/benutzer/anmeldedienste/{p.Id}", Since = p.LastSyncAt,
            }),
        ];
    }
}
