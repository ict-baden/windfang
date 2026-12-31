// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security.Ldap;
using Windfang.Core.Security.Oidc;

namespace Windfang.Core.Security;

/// <summary>Art eines eingerichteten Anmeldeanbieters.</summary>
public enum ProviderKind
{
    /// <summary>Verzeichnis (LDAP, Active Directory).</summary>
    Ldap,

    /// <summary>OpenID Connect.</summary>
    Oidc,
}

/// <summary>Letzter Abgleich mit einem Verzeichnis.</summary>
/// <param name="At">Zeitpunkt.</param>
/// <param name="Ok">Gelungen.</param>
/// <param name="Checked">Geprüfte Konten.</param>
/// <param name="Updated">Geänderte Konten.</param>
/// <param name="Locked">Gesperrte Konten.</param>
/// <param name="Unlocked">Entsperrte Konten.</param>
/// <param name="Error">Grund des Scheiterns.</param>
public sealed record SyncResult(DateTimeOffset At, bool Ok, int Checked, int Updated, int Locked, int Unlocked, ErrorInfo? Error);

/// <summary>Eingerichteter Anmeldeanbieter. Geheimnisse fehlen in jeder Antwort.</summary>
public sealed record ProviderItem
{
    /// <summary>Kurzname; steht in der Rücksprungadresse und an den Konten.</summary>
    public required string Id { get; init; }

    /// <summary>Name auf der Anmeldeseite.</summary>
    public required string Name { get; init; }

    /// <summary>Art.</summary>
    public required ProviderKind Kind { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Reihenfolge auf der Anmeldeseite.</summary>
    public required int Position { get; init; }

    /// <summary>Konten bei der ersten Anmeldung anlegen.</summary>
    public required bool CreateUsers { get; init; }

    /// <summary>Seiten, auf denen er gilt.</summary>
    public required IReadOnlyList<Side> Sides { get; init; }

    /// <summary>Rollen neu angelegter Konten.</summary>
    public required IReadOnlyList<RoleRef> Roles { get; init; }

    /// <summary>Einstellungen eines Verzeichnisses.</summary>
    public LdapSettings? Ldap { get; init; }

    /// <summary>Einstellungen für OpenID Connect.</summary>
    public OidcSettings? Oidc { get; init; }

    /// <summary>Ein Kennwort oder Geheimnis ist gespeichert.</summary>
    public required bool HasSecret { get; init; }

    /// <summary>Anzahl der Konten.</summary>
    public required long UserCount { get; init; }

    /// <summary>Anzahl der zugeordneten Gruppen.</summary>
    public required long GroupCount { get; init; }

    /// <summary>Letzter Abgleich.</summary>
    public SyncResult? LastSync { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Zuletzt geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Zuletzt geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angaben beim Anlegen, Ändern und Prüfen eines Anbieters.</summary>
public sealed record ProviderInput
{
    /// <summary>Kurzname; nach dem Anlegen fest.</summary>
    public string? Id { get; init; }

    /// <summary>Name.</summary>
    public Optional<string?> Name { get; init; }

    /// <summary>Art; nach dem Anlegen fest.</summary>
    public Optional<ProviderKind> Kind { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Reihenfolge.</summary>
    public Optional<int> Position { get; init; }

    /// <summary>Konten anlegen.</summary>
    public Optional<bool> CreateUsers { get; init; }

    /// <summary>Seiten, auf denen er gilt; beim Anlegen Pflicht.</summary>
    public Optional<IReadOnlyList<Side>> Sides { get; init; }

    /// <summary>Rollen neuer Konten.</summary>
    public Optional<IReadOnlyList<string>> RoleIds { get; init; }

    /// <summary>Einstellungen eines Verzeichnisses.</summary>
    public LdapSettings? Ldap { get; init; }

    /// <summary>Einstellungen für OpenID Connect.</summary>
    public OidcSettings? Oidc { get; init; }

    /// <summary>Kennwort des Dienstkontos oder Geheimnis der Anwendung. Fehlt es, bleibt das gespeicherte, solange Server und Konto gleich bleiben.</summary>
    public Optional<string?> Secret { get; init; }

    /// <summary>Fassung, auf der die Änderung beruht.</summary>
    public int? Version { get; init; }
}

/// <summary>Probe eines Anbieters.</summary>
public sealed record ProviderTestRequest
{
    /// <summary>Vorhandener Anbieter.</summary>
    public string? Id { get; init; }

    /// <summary>Angaben aus dem Formular; ohne sie gilt der gespeicherte Anbieter.</summary>
    public ProviderInput? Provider { get; init; }

    /// <summary>Anmeldename einer Person (nur Verzeichnis).</summary>
    public string? UserName { get; init; }

    /// <summary>Kennwort der Person; ohne es wird nur nachgeschlagen.</summary>
    public string? Password { get; init; }
}

/// <summary>Schritt einer Probe: <c>connect</c>, <c>service</c>, <c>user</c>, <c>password</c>, <c>groups</c>, <c>discovery</c>, <c>keys</c>.</summary>
/// <param name="Step">Schritt.</param>
/// <param name="Ok">Gelungen.</param>
/// <param name="Milliseconds">Dauer.</param>
/// <param name="Detail">Benutzter Server oder Meldung.</param>
public sealed record ProviderTestStep(string Step, bool Ok, long Milliseconds, string? Detail);

/// <summary>Gruppe aus einer Probe.</summary>
/// <param name="Id">Kennung beim Anbieter.</param>
/// <param name="Name">Name der zugeordneten Gruppe; <c>null</c> = nicht zugeordnet.</param>
public sealed record ProviderTestGroup(string Id, string? Name);

/// <summary>Empfangene Angabe.</summary>
public sealed record ProviderTestClaim(string Name, string Value);

/// <summary>Person, wie sie sich anmelden würde.</summary>
public sealed record ProviderTestPerson
{
    /// <summary>Unveränderliche Kennung.</summary>
    public required string Subject { get; init; }

    /// <summary>Anmeldename.</summary>
    public required string UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public string? DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Was eine Anmeldung bewirkte: <c>signIn</c>, <c>create</c>, <c>noAccount</c>, <c>conflict</c>, <c>locked</c>, <c>disabled</c>.</summary>
    public required string Outcome { get; init; }

    /// <summary>Gruppen beim Anbieter, zugeordnete zuerst (höchstens 200).</summary>
    public required IReadOnlyList<ProviderTestGroup> Groups { get; init; }

    /// <summary>Empfangene Angaben (nur OpenID Connect).</summary>
    public IReadOnlyList<ProviderTestClaim>? Claims { get; init; }
}

/// <summary>Ergebnis einer Probe.</summary>
public sealed record ProviderTestResult(bool Ok, IReadOnlyList<ProviderTestStep> Steps, ProviderTestPerson? Person);

/// <summary>Ergebnis einer Probeanmeldung: die Person oder der Grund des Scheiterns.</summary>
public sealed record ProviderTrialResult(ProviderTestPerson? Person, ErrorInfo? Error);

/// <summary>Gruppe des Anbieters, die Mitglieder und Rollen bekommt.</summary>
public sealed record LinkedGroup
{
    /// <summary>Kennung der Gruppe in Windfang.</summary>
    public required string Id { get; init; }

    /// <summary>Kennung beim Anbieter.</summary>
    public required string ExternalId { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Mitglieder, die sich schon angemeldet haben.</summary>
    public required long MemberCount { get; init; }

    /// <summary>Rollen.</summary>
    public required IReadOnlyList<RoleRef> Roles { get; init; }
}

/// <summary>Neue Zuordnung.</summary>
public sealed record GroupLink
{
    /// <summary>Kennung beim Anbieter: SID, entryUUID oder Wert der Angabe.</summary>
    public string? ExternalId { get; init; }

    /// <summary>Name in Windfang.</summary>
    public string? Name { get; init; }

    /// <summary>Rollen.</summary>
    public IReadOnlyList<string> RoleIds { get; init; } = [];
}

/// <summary>Anmeldeanbieter: Pflege, Probe, Zuordnung von Gruppen.</summary>
internal sealed class ProviderService(
    Db db, ISecretProtector secrets, RightsGuard guard, SessionService sessions, OidcClient oidc, IAuditLog audit, IEventHub events, WindfangOptions options, Clock clock, ILogger<ProviderService> log) : ILoginProviderSource
{
    internal const string Purpose = "security.provider";
    private const int MaxProviders = 50;
    private const int MaxClaims = 60;
    private static readonly TimeSpan TrialTime = TimeSpan.FromMinutes(10);

    // ---- Für die Anmeldung ----

    public async Task<IReadOnlyList<ILoginProvider>> GetAsync(CancellationToken ct)
    {
        var rows = await db.ReadAsync(r => r.QueryAsync<ProviderRow>("SELECT * FROM security_providers WHERE enabled = 1 ORDER BY position, name_key"), ct);
        var result = new List<ILoginProvider>();
        foreach (var row in rows)
        {
            try
            {
                result.Add(Build(row));
            }
            catch (Exception ex) when (ex is ApiException or JsonException)
            {
                log.LogError(ex, "Anmeldeanbieter {Provider} ist nicht lesbar und fehlt auf der Anmeldeseite.", row.Id);
            }
        }
        return result;
    }

    /// <summary>Anbieter mit eigener Anmeldeseite für die Probe, auch wenn er noch ausgeschaltet ist.</summary>
    public async Task<OidcLoginProvider> ForTrialAsync(string id, CancellationToken ct) => Build(await RowAsync(id, ct)) as OidcLoginProvider ?? throw CommonErrors.NotFound.Error();

    /// <summary>Verzeichnisse für den Abgleich.</summary>
    public async Task<IReadOnlyList<(ProviderRow Row, LdapSettings Settings)>> DirectoriesAsync(CancellationToken ct) =>
        [.. (await db.ReadAsync(r => r.QueryAsync<ProviderRow>("SELECT * FROM security_providers WHERE enabled = 1 AND kind = 'ldap' ORDER BY position, name_key"), ct)).Select(r => (r, WindfangJson.Read<LdapSettings>(r.Settings)!))];

    public LdapLoginProvider Directory(ProviderRow row) => (LdapLoginProvider)Build(row);

    public Task<ProviderRow> RowAsync(string id, CancellationToken ct) => db.ReadAsync(r => LoadAsync(r, id, null), ct);

    // ---- Pflege ----

    public async Task<IReadOnlyList<ProviderItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return await db.ReadAsync(async r =>
        {
            var result = new List<ProviderItem>();
            foreach (var row in await r.QueryAsync<ProviderRow>("SELECT * FROM security_providers ORDER BY position, name_key")) result.Add(await ItemAsync(r, row));
            return result;
        }, ct);
    }

    public async Task<ProviderItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return await db.ReadAsync(async r => await ItemAsync(r, await LoadAsync(r, id, null)), ct);
    }

    public async Task<ProviderItem> CreateAsync(IAccess access, ProviderInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        var row = Apply(new ProviderRow { Id = CheckId(input.Id), CreateUsers = true, Position = 10 }, input, creating: true);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_providers") >= MaxProviders) throw CommonErrors.Invalid.ForField("id", "common.tooMany", ("max", MaxProviders));
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_providers WHERE id = @Id", new { row.Id }) > 0) throw CommonErrors.NameTaken.ForField("id");
            await RequireFreeNameAsync(tx, row);
            row.RoleIds = await RolesAsync(tx, access, input, "[]");
            await RightsGuard.RequireCoversSidesAsync(tx, access, Security.Sides.Read(row.Sides));
            await tx.ExecuteAsync(
                """
                INSERT INTO security_providers (id, name, name_key, kind, enabled, position, create_users, role_ids, sides, settings, secret, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Kind, @Enabled, @Position, @CreateUsers, @RoleIds, @Sides, @Settings, @Secret, @now, @by, @now, @by, 1)
                """, Values(row, access));
            await RecordAsync(tx, access, "provider.created", row, (await DifferenceAsync(tx, new ProviderRow(), row)).Add("kind", null, row.Kind));
            return await ItemAsync(tx, await LoadAsync(tx, row.Id, null));
        }, ct);
    }

    public async Task<ProviderItem> UpdateAsync(IAccess access, string id, ProviderInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var old = await LoadAsync(tx, id, version);
            await RequireCoversAsync(tx, access, old);
            var row = Apply(old, input, creating: false);
            if (NameKey.Of(row.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, row);
            row.RoleIds = await RolesAsync(tx, access, input, old.RoleIds);
            var sides = Security.Sides.Read(row.Sides);
            await RightsGuard.RequireCoversSidesAsync(tx, access, [.. sides.Except(Security.Sides.Read(old.Sides))]);
            var changes = await DifferenceAsync(tx, old, row);
            if (!changes.Any) return await ItemAsync(tx, old);
            await tx.ExecuteOneAsync(
                """
                UPDATE security_providers SET name = @Name, name_key = @nameKey, enabled = @Enabled, position = @Position, create_users = @CreateUsers, role_ids = @RoleIds, sides = @Sides, settings = @Settings, secret = @Secret,
                    updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version
                """, Values(row, access));
            // Wer sich über einen ausgeschalteten Anbieter nicht mehr anmelden kann, soll auch nicht angemeldet bleiben.
            if (old.Enabled && !row.Enabled) await EndSessionsAsync(tx, id, []);
            else if (old.Sides != row.Sides) await EndSessionsAsync(tx, id, sides);
            await RecordAsync(tx, access, "provider.updated", row, changes);
            return await ItemAsync(tx, await LoadAsync(tx, id, null));
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var row = await LoadAsync(tx, id, version);
            await RequireCoversAsync(tx, access, row);
            // Konten ohne Anbieter wären tot, und ein neuer Anbieter mit demselben Kurznamen bekäme sie samt ihren Rechten.
            var users = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_users WHERE source = @id", new { id });
            if (users > 0) throw SecurityErrors.ProviderInUse.With(("count", users));
            await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = 'group' AND member_id IN (SELECT id FROM security_groups WHERE source = @id)", new { id });
            await tx.ExecuteAsync("DELETE FROM security_groups WHERE source = @id", new { id });
            await tx.ExecuteOneAsync("DELETE FROM security_providers WHERE id = @id", new { id });
            await RecordAsync(tx, access, "provider.deleted", row, new AuditChanges());
            events.PublishAfter(tx, SecurityTopics.Users, new { type = "group", change = "deleted" });
        }, ct);
    }

    // ---- Gruppen ----

    public async Task<IReadOnlyList<LinkedGroup>> GroupsAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return await db.ReadAsync(async r =>
        {
            await LoadAsync(r, id, null);
            var rows = await r.QueryAsync<GroupRow>(
                "SELECT g.id, g.external_id, g.name, (SELECT COUNT(*) FROM security_group_members m WHERE m.group_id = g.id) AS member_count FROM security_groups g WHERE g.source = @id ORDER BY g.name_key", new { id });
            var roles = await AccountStore.RolesOfAsync(r, PrincipalKind.Group, rows.Select(g => g.Id));
            return (IReadOnlyList<LinkedGroup>)[.. rows.Select(g => new LinkedGroup { Id = g.Id, ExternalId = g.ExternalId, Name = g.Name, MemberCount = g.MemberCount, Roles = [.. roles[g.Id].Select(m => m.ToRole())] })];
        }, ct);
    }

    /// <summary>Sucht Gruppen im Verzeichnis. Anbieter mit eigener Anmeldeseite bieten keine Suche; dort trägt man den Wert ein.</summary>
    public async Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(IAccess access, string id, string? text, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        var row = await RowAsync(id, ct);
        if (Build(row) is not LdapLoginProvider provider || WindfangJson.Read<LdapSettings>(row.Settings)!.Bind != LdapBind.Service) return [];
        try
        {
            await using var connection = await provider.Directory.OpenAsync(ct);
            return await provider.Directory.SearchGroupsAsync(connection, text is { Length: > 100 } ? text[..100] : text ?? "", ct);
        }
        catch (DirectoryException ex)
        {
            log.LogWarning("Gruppensuche in {Provider} gescheitert ({Step}): {Reason}", id, ex.Step, ex.Message);
            throw SecurityErrors.ProviderUnavailable.With(("provider", row.Name), ("detail", ex.Message));
        }
    }

    /// <summary>Ordnet eine Gruppe des Anbieters zu: Sie wird zu einer Gruppe in Windfang, deren Mitglieder der Anbieter bestimmt.</summary>
    public async Task<LinkedGroup> LinkAsync(IAccess access, string id, GroupLink input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        var validation = new Validation();
        var externalId = validation.Required("externalId", input.ExternalId, 500);
        var name = validation.Required("name", input.Name, 100);
        validation.ThrowIfInvalid();
        var groupId = Ids.New();
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var provider = await LoadAsync(tx, id, null);
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_groups WHERE source = @id AND external_id = @externalId", new { id, externalId }) > 0) throw CommonErrors.NameTaken.ForField("externalId", "security.groupLinked");
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_groups WHERE name_key = @key", new { key = NameKey.Of(name) }) > 0) throw CommonErrors.NameTaken.ForField("name");
            var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds, "roleIds");
            await RightsGuard.RequireCoversRolesAsync(tx, access, roles, "roleIds");
            // Die Mitglieder bestimmt der Anbieter: Die Rollen wirken überall, wo man sich mit ihm anmeldet.
            await RightsGuard.RequireCoversAsync(tx, access, [], [], Security.Sides.Read(provider.Sides));
            await tx.ExecuteAsync(
                """
                INSERT INTO security_groups (id, name, name_key, source, external_id, status, created_at, created_by, updated_at, updated_by, version)
                VALUES (@groupId, @name, @nameKey, @id, @externalId, 'active', @now, @by, @now, @by, 1)
                """, new { groupId, name, nameKey = NameKey.Of(name), id, externalId, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            await AccountStore.SetRolesAsync(tx, PrincipalKind.Group, groupId, roles);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "group.created")
            {
                Target = new AuditTarget("group", groupId, name),
                Changes = new AuditChanges().Add("name", null, name).Add("roles", null, await AccountStore.NamesAsync(tx, "security_roles", roles)).Items,
                Details = new { provider = id, externalId },
            });
            events.PublishAfter(tx, SecurityTopics.Users, new { type = "group", id = groupId, change = "created" });
        }, ct);
        return (await GroupsAsync(access, id, ct)).First(g => g.Id == groupId);
    }

    /// <summary>Hebt eine Zuordnung auf; die Gruppe verschwindet samt Mitgliedschaften und Rollen.</summary>
    public Task UnlinkAsync(IAccess access, string id, string groupId, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        return db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var name = await tx.ScalarAsync<string>("SELECT name FROM security_groups WHERE id = @groupId AND source = @id", new { groupId, id }) ?? throw CommonErrors.NotFound.Error();
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.Group, groupId);
            await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = 'group' AND member_id = @groupId", new { groupId });
            await tx.ExecuteOneAsync("DELETE FROM security_groups WHERE id = @groupId", new { groupId });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", "group.deleted") { Target = new AuditTarget("group", groupId, name), Details = new { provider = id } });
            events.PublishAfter(tx, SecurityTopics.Users, new { type = "group", id = groupId, change = "deleted" });
        }, ct);
    }

    // ---- Probe ----

    /// <summary>Prüft Erreichbarkeit und Einstellungen Schritt für Schritt; bei einem Verzeichnis auf Wunsch mit einer Person.</summary>
    public async Task<ProviderTestResult> TestAsync(IAccess access, ProviderTestRequest input, CancellationToken ct = default)
    {
        access.Require(Permissions.UsersAuthentication);
        if (input.Id is null && input.Provider is null) throw new Validation().Add("provider", "common.required").ToException();
        var row = input.Id is { } id ? await RowAsync(id, ct) : new ProviderRow { Id = "test", CreateUsers = true };
        if (input.Provider is { } draft) row = Apply(row, draft with { Name = draft.Name.Value ?? "Test", Sides = draft.Sides.HasValue || input.Id is not null ? draft.Sides : new Optional<IReadOnlyList<Side>>([Side.Management], true) }, creating: input.Id is null);
        var steps = new List<ProviderTestStep>();
        var person = Build(row) switch
        {
            LdapLoginProvider ldap => await TestDirectoryAsync(ldap, input.UserName, input.Password, steps, ct),
            _ => await TestOidcAsync(WindfangJson.Read<OidcSettings>(row.Settings)!, steps, ct),
        };
        var ok = steps.All(s => s.Ok);
        await audit.WriteAsync(access.Actor, new AuditEntry("security", "provider.tested") { Target = new AuditTarget("provider", input.Id, row.Name), Success = ok, Details = new { userName = input.UserName } }, ct);
        return new ProviderTestResult(ok, steps, person);
    }

    private async Task<ProviderTestPerson?> TestDirectoryAsync(LdapLoginProvider provider, string? userName, string? password, List<ProviderTestStep> steps, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var directory = provider.Directory;
        var service = directory.UsesService;
        try
        {
            await using var connection = await directory.OpenAsync(ct);
            Done("connect", true, connection.Endpoint.ToString());
            if (service) Done("service", true, null);
            if (string.IsNullOrWhiteSpace(userName)) return null;
            LdapPerson? person;
            IReadOnlyList<string> groups;
            if (!string.IsNullOrEmpty(password))
            {
                var found = service ? await directory.FindAsync(connection, userName, ct) : null;
                if (service) Done("user", found is not null, found?.Dn);
                if (service && found is null) return null;
                var result = await directory.AuthenticateAsync(userName, password, ct);
                Done("password", result is not null, null);
                if (result is null) return null;
                (person, groups) = result.Value;
            }
            else
            {
                person = service ? await directory.FindAsync(connection, userName, ct) : null;
                Done("user", person is not null, person?.Dn);
                if (person is null) return null;
                groups = await directory.GroupsAsync(connection, person, ct);
            }
            Done("groups", true, groups.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return await PersonAsync(provider.Identity(person, groups), person.Disabled, null, ct);
        }
        catch (DirectoryException ex)
        {
            if (ex.Step == "service" && steps.All(s => s.Step != "connect")) Done("connect", true, null);
            Done(ex.Step == "search" ? "user" : ex.Step, false, ex.Message);
        }
        catch (Exception ex) when (ex is LdapException or IOException or TimeoutException)
        {
            Done("user", false, ex.Message);
        }
        return null;

        void Done(string step, bool ok, string? detail)
        {
            steps.Add(new ProviderTestStep(step, ok, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, detail));
            started = Stopwatch.GetTimestamp();
        }
    }

    private async Task<ProviderTestPerson?> TestOidcAsync(OidcSettings settings, List<ProviderTestStep> steps, CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var metadata = await oidc.MetadataAsync(settings.Issuer, true, ct);
            steps.Add(new ProviderTestStep("discovery", true, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, metadata.AuthorizationEndpoint));
            started = Stopwatch.GetTimestamp();
            var keys = await oidc.KeysAsync(metadata, null, true, ct);
            steps.Add(new ProviderTestStep("keys", true, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, keys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (OidcException ex)
        {
            steps.Add(new ProviderTestStep(ex.Step, false, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, ex.Message));
        }
        return null;
    }

    /// <summary>
    /// Schließt eine Probeanmeldung ab. Niemand wird angemeldet; das Ergebnis geht verschlüsselt an den Browser zurück und lässt sich nur mit
    /// dem Recht für Anmeldeanbieter öffnen.
    /// </summary>
    public async Task<string> CompleteTrialAsync(string id, Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct)
    {
        ProviderTrialResult result;
        try
        {
            var provider = await ForTrialAsync(id, ct);
            var (identity, claims) = await provider.ReadAsync(callback, query, state, ct);
            var received = claims.EnumerateObject().Take(MaxClaims).Select(c => new ProviderTestClaim(c.Name, Shorten(c.Value.ValueKind == JsonValueKind.String ? c.Value.GetString()! : c.Value.GetRawText()))).ToList();
            var person = await PersonAsync(identity, false, received, ct);
            // In der Adresse ist wenig Platz
            result = new ProviderTrialResult(person with { Groups = [.. person.Groups.Take(40)] }, null);
        }
        catch (ApiException ex)
        {
            result = new ProviderTrialResult(null, ex.ToInfo());
        }
        return secrets.Protect(Purpose + ".trial", WindfangJson.Write(new Trial(id, clock.Now + TrialTime, result)));

        static string Shorten(string text) => text.Length > 120 ? text[..120] + "…" : text;
    }

    /// <summary>Öffnet das Ergebnis einer Probeanmeldung.</summary>
    public ProviderTrialResult ReadTrial(IAccess access, string id, string? cipher)
    {
        access.Require(Permissions.UsersAuthentication);
        try
        {
            if (cipher is { Length: > 0 and < 100_000 } && WindfangJson.Read<Trial>(secrets.Unprotect(Purpose + ".trial", cipher)) is { } trial && trial.Provider == id && trial.ExpiresAt > clock.Now) return trial.Result;
        }
        catch (Exception ex) when (ex is ApiException or JsonException or FormatException or CryptographicException)
        {
            // verändert oder von einem anderen Server
        }
        throw SecurityErrors.ExternalSignInFailed.Error();
    }

    private async Task<ProviderTestPerson> PersonAsync(ExternalIdentity identity, bool disabled, IReadOnlyList<ProviderTestClaim>? claims, CancellationToken ct) => await db.ReadAsync(async r =>
    {
        var user = await r.FirstAsync<UserRow>("SELECT * FROM security_users WHERE source = @ProviderId AND external_id = @Subject", new { identity.ProviderId, identity.Subject });
        var outcome = disabled ? "disabled"
            : user is not null ? user.IsLocked && user.LockReason != LockReasons.Directory ? "locked" : "signIn"
            : !identity.CreateUser ? "noAccount"
            : await AccountStore.FindByNameAsync(r, identity.UserName) is not null ? "conflict" : "create";
        var linked = (await r.QueryAsync<GroupRow>("SELECT id, external_id, name FROM security_groups WHERE source = @ProviderId AND external_id {IN external}", new { identity.ProviderId, external = JsonList.Of(identity.Groups) }))
            .ToDictionary(g => g.ExternalId, g => g.Name, StringComparer.Ordinal);
        return new ProviderTestPerson
        {
            Subject = identity.Subject, UserName = identity.UserName, DisplayName = identity.DisplayName, Email = identity.Email, Outcome = outcome, Claims = claims,
            Groups = [.. identity.Groups.Select(g => new ProviderTestGroup(g, linked.GetValueOrDefault(g))).OrderBy(g => g.Name is null).ThenBy(g => g.Name ?? g.Id, StringComparer.CurrentCultureIgnoreCase).Take(200)],
        };
    }, ct);

    // ---- Prüfen und Speichern ----

    private ILoginProvider Build(ProviderRow row)
    {
        var secret = row.Secret is null ? null : secrets.Unprotect(Purpose, row.Secret);
        return EnumText.Parse<ProviderKind>(row.Kind) == ProviderKind.Ldap
            ? new LdapLoginProvider(row, new LdapDirectory(WindfangJson.Read<LdapSettings>(row.Settings)!, secret, options), log)
            : new OidcLoginProvider(row, WindfangJson.Read<OidcSettings>(row.Settings)!, secret, oidc, clock, log);
    }

    private static string CheckId(string? id)
    {
        var value = id?.Trim() ?? "";
        if (value.Length is < 2 or > 40 || value == UserRow.LocalSource || !char.IsAsciiLetterLower(value[0]) || !value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            throw new Validation().Add("id", value.Length == 0 ? "common.required" : "security.providerIdInvalid").ToException();
        return value;
    }

    private ProviderRow Apply(ProviderRow old, ProviderInput input, bool creating)
    {
        var validation = new Validation();
        var row = old with
        {
            Name = input.Name.HasValue || creating ? validation.Required("name", input.Name.Value, 60) : old.Name,
            Enabled = input.Enabled.Or(old.Enabled),
            Position = input.Position.HasValue ? (int)validation.Range("position", input.Position.Value, 0, 1000) : old.Position,
            CreateUsers = input.CreateUsers.Or(old.CreateUsers),
            Sides = input.Sides.HasValue || creating ? Security.Sides.Write(Security.Sides.Check(validation, input.Sides.Value)) : old.Sides,
        };
        if (creating)
        {
            if (!input.Kind.HasValue) throw validation.Add("kind", "common.required").ToException();
            row.Kind = EnumText.Of(input.Kind.Value);
        }
        else if (input.Kind.HasValue && EnumText.Of(input.Kind.Value) != old.Kind) validation.Add("kind", "security.providerKindFixed");

        bool sameTarget;
        var needsSecret = false;
        if (row.Kind == EnumText.Of(ProviderKind.Ldap))
        {
            var before = creating ? null : WindfangJson.Read<LdapSettings>(old.Settings);
            var next = input.Ldap ?? before;
            if (next is null) throw validation.Add("ldap", "common.required").ToException();
            next = CheckLdap(next, validation);
            row.Settings = WindfangJson.Write(next);
            needsSecret = next.Bind == LdapBind.Service;
            sameTarget = before is not null && before.ServiceUser == next.ServiceUser && before.Security == next.Security && before.Certificates == next.Certificates
                && next.Servers.All(s => before.Servers.Contains(s, StringComparer.OrdinalIgnoreCase));
        }
        else
        {
            var before = creating ? null : WindfangJson.Read<OidcSettings>(old.Settings);
            var next = input.Oidc ?? before;
            if (next is null) throw validation.Add("oidc", "common.required").ToException();
            next = CheckOidc(next, validation);
            row.Settings = WindfangJson.Write(next);
            sameTarget = before is not null && before.Issuer == next.Issuer && before.ClientId == next.ClientId;
        }

        if (input.Secret.HasValue)
        {
            if (input.Secret.Value?.Length > 2000) validation.Add("secret", "common.tooLong", ("max", 2000));
            else row.Secret = string.IsNullOrEmpty(input.Secret.Value) ? null : secrets.Protect(Purpose, input.Secret.Value);
        }
        else if (old.Secret is not null && !sameTarget) validation.Add("secret", "security.secretAgain"); // sonst ließe es sich an einen fremden Server schicken
        if (needsSecret && row.Secret is null && validation.Ok) validation.Add("secret", "common.required");
        validation.ThrowIfInvalid();
        return row;
    }

    private static LdapSettings CheckLdap(LdapSettings input, Validation validation)
    {
        var next = input with
        {
            Servers = [.. input.Servers.Select(s => s?.Trim() ?? "").Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)],
            Certificates = Blank(input.Certificates),
            ServiceUser = input.Bind == LdapBind.Service ? validation.Required("ldap.serviceUser", input.ServiceUser, 500) : null,
            DirectName = input.Bind == LdapBind.Direct ? validation.Required("ldap.directName", input.DirectName, 500) : null,
            BaseDn = validation.Required("ldap.baseDn", input.BaseDn, 500),
            GroupBaseDn = validation.Text("ldap.groupBaseDn", input.GroupBaseDn, 500),
            UserFilter = Blank(input.UserFilter),
            SyncMinutes = input.Bind == LdapBind.Service ? input.SyncMinutes : 0,
            SubjectAttribute = Attribute("subjectAttribute", input.SubjectAttribute), UserNameAttribute = Attribute("userNameAttribute", input.UserNameAttribute),
            DisplayNameAttribute = Attribute("displayNameAttribute", input.DisplayNameAttribute), EmailAttribute = Attribute("emailAttribute", input.EmailAttribute),
            GroupSubjectAttribute = Attribute("groupSubjectAttribute", input.GroupSubjectAttribute),
        };
        if (next.Servers.Count == 0) validation.Add("ldap.servers", "common.required");
        else if (next.Servers.Count > 10) validation.Add("ldap.servers", "common.tooMany", ("max", 10));
        foreach (var server in next.Servers)
        {
            if (!LdapEndpoint.TryParse(server, next.Security, null, TimeSpan.FromSeconds(1), out var endpoint)) validation.Add("ldap.servers", "security.serverInvalid", ("server", server));
            else if (next.Security == LdapSecurity.None && !endpoint.IsLoopback) validation.Add("ldap.security", "security.encryptionRequired");
        }
        validation.Range("ldap.timeoutSeconds", next.TimeoutSeconds, 1, 120);
        if (next.SyncMinutes != 0) validation.Range("ldap.syncMinutes", next.SyncMinutes, 5, 10080);
        if (next.DirectName is { Length: > 0 } direct && !direct.Contains("{user}", StringComparison.Ordinal)) validation.Add("ldap.directName", "security.userPlaceholder", ("placeholder", "{user}"));
        if (next.UserFilter is { } filter)
        {
            if (filter.Length > 2000) validation.Add("ldap.userFilter", "common.tooLong", ("max", 2000));
            else if (!filter.Contains("{user}", StringComparison.Ordinal)) validation.Add("ldap.userFilter", "security.userPlaceholder", ("placeholder", "{user}"));
            else if (!LdapFilter.IsValid(filter.Replace("{user}", "x", StringComparison.Ordinal))) validation.Add("ldap.userFilter", "security.filterInvalid");
        }
        if (next.Certificates is { } pem)
        {
            try
            {
                if (pem.Length > 200_000) throw new CryptographicException();
                LdapDirectory.ReadCertificates(pem);
            }
            catch (CryptographicException)
            {
                validation.Add("ldap.certificates", "security.certificateInvalid");
            }
        }
        return next;

        string? Attribute(string field, string? value)
        {
            var text = Blank(value);
            if (text is not null && (text.Length > 100 || !text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))) validation.Add($"ldap.{field}", "security.attributeInvalid");
            return text;
        }
    }

    private static OidcSettings CheckOidc(OidcSettings input, Validation validation)
    {
        var next = input with
        {
            Issuer = validation.Required("oidc.issuer", input.Issuer, 500), ClientId = validation.Required("oidc.clientId", input.ClientId, 200), Scopes = string.Join(' ', (input.Scopes ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)),
            SubjectClaim = Claim("subjectClaim", input.SubjectClaim, "sub"), UserNameClaim = Claim("userNameClaim", input.UserNameClaim, "preferred_username"), DisplayNameClaim = Claim("displayNameClaim", input.DisplayNameClaim, "name"),
            EmailClaim = Claim("emailClaim", input.EmailClaim, "email"), GroupClaims = [.. (input.GroupClaims ?? []).Select(c => c?.Trim() ?? "").Where(c => c.Length > 0).Distinct(StringComparer.Ordinal)],
        };
        if (next.Issuer.Length > 0 && !OidcClient.IsAllowed(next.Issuer)) validation.Add("oidc.issuer", "security.issuerInvalid");
        // „common“ und „organizations“ ließen Konten jeder Firma der Welt zu.
        else if (next.Issuer.Contains("login.microsoftonline.com/", StringComparison.OrdinalIgnoreCase) && new[] { "/common/", "/organizations/", "/consumers/", "{" }.Any(p => next.Issuer.Contains(p, StringComparison.OrdinalIgnoreCase))) validation.Add("oidc.issuer", "security.issuerTenant");
        if (!next.Scopes.Split(' ').Contains("openid")) next = next with { Scopes = $"openid {next.Scopes}".Trim() };
        if (next.Scopes.Length > 500) validation.Add("oidc.scopes", "common.tooLong", ("max", 500));
        if (next.GroupClaims.Count > 10) validation.Add("oidc.groupClaims", "common.tooMany", ("max", 10));
        return next;

        string Claim(string field, string? value, string fallback)
        {
            var text = Blank(value) ?? fallback;
            if (text.Length > 200 || text.Any(char.IsControl)) validation.Add($"oidc.{field}", "security.attributeInvalid");
            return text;
        }
    }

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private async Task<string> RolesAsync(DbTx tx, IAccess access, ProviderInput input, string old)
    {
        if (!input.RoleIds.HasValue) return old;
        var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds.Value, "roleIds");
        await RightsGuard.RequireCoversRolesAsync(tx, access, [.. roles.Except(WindfangJson.ReadList(old))], "roleIds");
        return WindfangJson.Write(roles);
    }

    /// <summary>
    /// Wer einen Anbieter ändert, kann bestimmen, wer als wer gilt. Deshalb darf das nur, wer selbst alles darf, was Konten und Gruppen dieses
    /// Anbieters dürfen, auch durch Vertretungen, und selbst auf dessen Seiten darf; ob er gerade eingeschaltet ist, zählt nicht.
    /// </summary>
    private async Task RequireCoversAsync(DbTx tx, IAccess access, ProviderRow row)
    {
        if (access.IsAdministrator) return;
        var roles = await tx.QueryAsync<string>(
            """
            SELECT DISTINCT m.role_id FROM security_role_members m
            WHERE (m.member_kind = 'group' AND m.member_id IN (SELECT id FROM security_groups WHERE source = @Id))
               OR (m.member_kind = 'user' AND m.member_id IN (SELECT id FROM security_users WHERE source = @Id))
               OR (m.member_kind = 'group' AND m.member_id IN (SELECT gm.group_id FROM security_group_members gm JOIN security_users u ON u.id = gm.user_id WHERE u.source = @Id))
            """, new { row.Id });
        var users = await tx.QueryAsync<string>("SELECT id FROM security_users WHERE source = @Id", new { row.Id });
        await RightsGuard.RequireCoversAsync(tx, access, [.. roles.Union(WindfangJson.ReadList(row.RoleIds))], users, Security.Sides.Read(row.Sides));
    }

    private async Task EndSessionsAsync(DbTx tx, string id, IReadOnlyList<Side> remaining)
    {
        foreach (var userId in await tx.QueryAsync<string>("SELECT id FROM security_users WHERE source = @id", new { id })) await sessions.EndOutsideAsync(tx, userId, remaining);
    }

    private static async Task RequireFreeNameAsync(DbTx tx, ProviderRow row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_providers WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private object Values(ProviderRow row, IAccess access) => new
    {
        row.Id, row.Name, nameKey = NameKey.Of(row.Name), row.Kind, row.Enabled, row.Position, row.CreateUsers, row.RoleIds, row.Sides, row.Settings, row.Secret, row.Version, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(),
    };

    private static async Task<AuditChanges> DifferenceAsync(DbSession session, ProviderRow old, ProviderRow row)
    {
        var changes = new AuditChanges().Add("name", old.Name.Length == 0 ? null : old.Name, row.Name).Add("enabled", old.Enabled, row.Enabled).Add("position", old.Position, row.Position).Add("createUsers", old.CreateUsers, row.CreateUsers).Add("sides", Security.Sides.Read(old.Sides), Security.Sides.Read(row.Sides));
        if (old.RoleIds != row.RoleIds) changes.Add("roles", await AccountStore.NamesAsync(session, "security_roles", WindfangJson.ReadList(old.RoleIds)), await AccountStore.NamesAsync(session, "security_roles", WindfangJson.ReadList(row.RoleIds)));
        var before = Fields(old);
        var after = Fields(row);
        foreach (var name in before.Keys.Union(after.Keys)) changes.Add($"provider.{name}", before.GetValueOrDefault(name), after.GetValueOrDefault(name));
        return changes.Secret("secret", old.Secret != row.Secret);

        static Dictionary<string, string?> Fields(ProviderRow provider)
        {
            var fields = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(provider.Settings)!
                .ToDictionary(p => p.Key, p => p.Value.ValueKind switch { JsonValueKind.Null => null, JsonValueKind.String => p.Value.GetString(), _ => p.Value.GetRawText() }, StringComparer.Ordinal);
            // vom Zertifikat nur Name und Fingerabdruck
            if (fields.GetValueOrDefault("certificates") is { } pem) fields["certificates"] = string.Join("; ", LdapDirectory.ReadCertificates(pem)!.Select(c => $"{c.Subject} ({c.Thumbprint})"));
            return fields;
        }
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, ProviderRow row, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", action) { Target = new AuditTarget("provider", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, SecurityTopics.Providers, new { id = row.Id });
    }

    private static async Task<ProviderRow> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<ProviderRow>("SELECT * FROM security_providers WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private static async Task<ProviderItem> ItemAsync(DbSession session, ProviderRow row)
    {
        var ldap = row.Kind == EnumText.Of(ProviderKind.Ldap);
        return new ProviderItem
        {
            Id = row.Id, Name = row.Name, Kind = EnumText.Parse<ProviderKind>(row.Kind), Enabled = row.Enabled, Position = row.Position, CreateUsers = row.CreateUsers, Sides = Security.Sides.Read(row.Sides),
            Roles = await AccountStore.RoleRefsAsync(session, WindfangJson.ReadList(row.RoleIds)),
            Ldap = ldap ? WindfangJson.Read<LdapSettings>(row.Settings) : null, Oidc = ldap ? null : WindfangJson.Read<OidcSettings>(row.Settings), HasSecret = row.Secret is not null,
            UserCount = await session.ScalarAsync<long>("SELECT COUNT(*) FROM security_users WHERE source = @Id", new { row.Id }),
            GroupCount = await session.ScalarAsync<long>("SELECT COUNT(*) FROM security_groups WHERE source = @Id", new { row.Id }),
            LastSync = WindfangJson.Read<SyncResult>(row.LastSync),
            CreatedAt = row.CreatedAt, CreatedBy = PrincipalRef.FromColumn(row.CreatedBy), UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
        };
    }

    private sealed record Trial(string Provider, DateTimeOffset ExpiresAt, ProviderTrialResult Result);

    private sealed class GroupRow
    {
        public string Id { get; set; } = "";
        public string ExternalId { get; set; } = "";
        public string Name { get; set; } = "";
        public long MemberCount { get; set; }
    }
}

/// <summary>Gründe einer Sperre (<c>lock_reason</c>).</summary>
internal static class LockReasons
{
    /// <summary>Von Hand.</summary>
    public const string Manual = "manual";

    /// <summary>Lange nicht benutzt.</summary>
    public const string Inactive = "inactive";

    /// <summary>Im Verzeichnis gesperrt oder nicht mehr vorhanden; hebt sich mit dem nächsten Abgleich wieder auf.</summary>
    public const string Directory = "directory";
}
