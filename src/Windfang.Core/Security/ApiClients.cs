// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>API-Zugang eines Fremdprogramms.</summary>
public sealed record ApiClientItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Zweck.</summary>
    public string? Description { get; init; }

    /// <summary>Ansprechpartner.</summary>
    public string? Contact { get; init; }

    /// <summary>Die eine Seite, auf der seine Schlüssel gelten.</summary>
    public required Side Side { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public required string Status { get; init; }

    /// <summary>Ablaufdatum ist vorbei.</summary>
    public required bool Expired { get; init; }

    /// <summary>Gültig bis.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Zugelassene Adressen und Netze; leer = alle.</summary>
    public required IReadOnlyList<string> AllowedNetworks { get; init; }

    /// <summary>Anfragen je Minute; 0 = unbegrenzt.</summary>
    public required int RequestsPerMinute { get; init; }

    /// <summary>Rollen.</summary>
    public required IReadOnlyList<RoleRef> Roles { get; init; }

    /// <summary>Schlüssel ohne ihren geheimen Teil.</summary>
    public required IReadOnlyList<ApiKeyItem> Keys { get; init; }

    /// <summary>Letzte Benutzung.</summary>
    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>Adresse der letzten Benutzung.</summary>
    public string? LastUsedAddress { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Schlüssel eines API-Zugangs.</summary>
public sealed record ApiKeyItem(string Id, string Prefix, DateTimeOffset CreatedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? LastUsedAt);

/// <summary>Zugang mit neuem Schlüssel; nur diese Antwort enthält ihn.</summary>
public sealed record ApiClientWithKey(ApiClientItem Client, string Key);

/// <summary>Neuer oder geänderter API-Zugang; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record ApiClientInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Zweck.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Ansprechpartner.</summary>
    public Optional<string?> Contact { get; init; }

    /// <summary>Seite, auf der seine Schlüssel gelten; beim Anlegen Pflicht, danach fest.</summary>
    public Optional<Side> Side { get; init; }

    /// <summary><c>active</c> oder <c>disabled</c>.</summary>
    public Optional<string> Status { get; init; }

    /// <summary>Gültig bis.</summary>
    public Optional<DateTimeOffset?> ExpiresAt { get; init; }

    /// <summary>Zugelassene Adressen und Netze.</summary>
    public Optional<IReadOnlyList<string>> AllowedNetworks { get; init; }

    /// <summary>Anfragen je Minute.</summary>
    public Optional<int> RequestsPerMinute { get; init; }

    /// <summary>Rollen.</summary>
    public Optional<IReadOnlyList<string>> RoleIds { get; init; }
}

/// <summary>API-Zugänge verwalten und prüfen.</summary>
internal sealed class ApiClientService(Db db, RightsGuard guard, RightsLoader loader, LoginThrottle throttle, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxKeys = 10;
    private const long UsedEveryMs = 60_000;
    private readonly Throttle _requests = new(clock, TimeSpan.FromMinutes(1));

    private static readonly ListDefinition Clients = new ListDefinition("c.*", "security_api_clients c", "c.id")
        .Text("name", "c.name", "c.name_key").Token("status", "c.status").Token("side", "c.side").Time("expiresAt", "c.expires_at", nullable: true).Time("lastUsedAt", "c.last_used_at", nullable: true).Time("createdAt", "c.created_at")
        .Search("c.name", "COALESCE(c.description, '')", "COALESCE(c.contact, '')").DefaultSort("name");

    /// <summary>Prüft einen Schlüssel aus <c>Authorization: Bearer</c>. Jeder Grund ergibt nach außen denselben Fehler; der genaue steht im Verlauf.</summary>
    /// <param name="key">Schlüssel.</param>
    /// <param name="side">Seite der Anfrage; auf einer anderen als der eigenen gilt der Schlüssel nicht.</param>
    /// <param name="address">Adresse der Anfrage.</param>
    /// <param name="recheck">Erneute Prüfung einer offenen Verbindung; zählt nicht zu den Anfragen je Minute.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<SignedIn> AuthenticateAsync(string key, Side side, string? address, bool recheck = false, CancellationToken ct = default)
    {
        var plausible = key.Length is > 40 and < 100 && key.StartsWith(SecretKeys.ApiPrefix, StringComparison.Ordinal);
        var (row, rights) = plausible ? await db.ReadAsync(async r =>
        {
            var found = await r.FirstAsync<AuthRow>(
                $"""
                SELECT k.id AS key_id, k.expires_at AS key_expires_at, k.last_used_at AS key_last_used_at, c.id AS client_id, c.name, c.side, c.status, c.expires_at, c.allowed_networks, c.requests_per_minute,
                    {RightsLoader.VersionColumn}
                FROM security_api_keys k JOIN security_api_clients c ON c.id = k.client_id WHERE k.key_hash = @hash
                """, new { hash = SecretKeys.Hash(key) });
            return found is null ? default : (found, await loader.LoadAsync(r, PrincipalKind.ApiClient, found.ClientId, found.RightsStamp ?? 0));
        }, ct) : default;
        var now = clock.Now;
        var reason = row is null ? "unknown" : row.Status != "active" ? "disabled" : row.ExpiresAt <= now || row.KeyExpiresAt <= now ? "expired" : row.Side != EnumText.Of(side) ? "side" : !Networks.Allows(WindfangJson.ReadList(row.AllowedNetworks), address) ? "address" : null;
        if (reason is not null)
        {
            await throttle.CountWrongKeyAsync(address, ct); // wirft 429
            await audit.WriteAsync(Actor.Anonymous(address), new AuditEntry("security", "session.denied")
            {
                Success = false,
                Target = row is null ? null : new AuditTarget("apiClient", row.ClientId, row.Name),
                Details = new { reason, side },
            }, ct);
            throw SecurityErrors.ApiKeyInvalid.Error();
        }
        if (!recheck) _requests.Enter(row!.ClientId, row.RequestsPerMinute);
        if (row!.KeyLastUsedAt is null || now.ToUnixTimeMilliseconds() - row.KeyLastUsedAt.Value.ToUnixTimeMilliseconds() >= UsedEveryMs)
        {
            await db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("UPDATE security_api_keys SET last_used_at = @now WHERE id = @KeyId", new { now, row.KeyId });
                await tx.ExecuteAsync("UPDATE security_api_clients SET last_used_at = @now, last_used_address = @address WHERE id = @ClientId", new { now, address, row.ClientId });
            }, ct);
        }
        return new SignedIn(new Access(new Actor(null, row.Name, ActorKind.ApiClient, address, row.ClientId), rights!, side, now), null, false);
    }

    public async Task<Page<ApiClientItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        return await db.ReadAsync(async r =>
        {
            var page = await Clients.PageAsync<Row>(r, query);
            var items = await MapAsync(r, page.Items);
            return new Page<ApiClientItem>(items, page.Next, page.Total);
        }, ct);
    }

    public async Task<ApiClientItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    public async Task<ApiClientWithKey> CreateAsync(IAccess access, ApiClientInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        var client = Apply(new Row { Id = Ids.New(), Status = "active", AllowedNetworks = "[]", RequestsPerMinute = 600 }, input);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            await RequireFreeNameAsync(tx, client);
            await RightsGuard.RequireCoversSidesAsync(tx, access, [EnumText.Parse<Side>(client.Side)]);
            await tx.ExecuteAsync(
                """
                INSERT INTO security_api_clients (id, name, name_key, description, contact, side, status, expires_at, allowed_networks, requests_per_minute, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @Contact, @Side, @Status, @ExpiresAt, @AllowedNetworks, @RequestsPerMinute, @now, @by, @now, @by, 1)
                """,
                new { client.Id, client.Name, nameKey = NameKey.Of(client.Name), client.Description, client.Contact, client.Side, client.Status, client.ExpiresAt, client.AllowedNetworks, client.RequestsPerMinute, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn() });
            var changes = new AuditChanges().Add("name", null, client.Name).Add("side", null, client.Side).Add("status", null, client.Status).Add("expiresAt", null, client.ExpiresAt).Add("allowedNetworks", [], WindfangJson.ReadList(client.AllowedNetworks));
            await RolesAsync(tx, access, client, input, changes);
            var key = await AddKeyAsync(tx, client.Id);
            await RecordAsync(tx, access, "apiClient.created", client, changes, "created");
            return new ApiClientWithKey(await DetailAsync(tx, client.Id), key);
        }, ct);
    }

    public async Task<ApiClientItem> UpdateAsync(IAccess access, string id, ApiClientInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        return await db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, input, version), ct);
    }

    public Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default) => DeleteCoreAsync(access, id, version, ct);

    public Task<BulkResult> BulkAsync(IAccess access, string action, IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        return action switch
        {
            "enable" or "disable" => BulkResult.RunAsync(ids, id => db.WriteAsync(tx => UpdateCoreAsync(tx, access, id, new ApiClientInput { Status = action == "enable" ? "active" : "disabled" }, null), ct)),
            "delete" => BulkResult.RunAsync(ids, id => DeleteCoreAsync(access, id, null, ct)),
            _ => throw BulkInput.UnknownAction(),
        };
    }

    /// <summary>Neuer Schlüssel; die bisherigen laufen nach der Übergangszeit ab.</summary>
    public async Task<ApiClientWithKey> RenewKeyAsync(IAccess access, string id, int graceHours, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        var validation = new Validation();
        validation.Range("graceHours", graceHours, 0, 720);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var client = await LoadAsync(tx, id, null);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.ApiClient, id);
            var until = clock.Now.AddHours(graceHours);
            if (graceHours == 0) await tx.ExecuteAsync("DELETE FROM security_api_keys WHERE client_id = @id", new { id });
            else await tx.ExecuteAsync("UPDATE security_api_keys SET expires_at = @until WHERE client_id = @id AND (expires_at IS NULL OR expires_at > @until)", new { id, until });
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_api_keys WHERE client_id = @id", new { id }) >= MaxKeys) throw SecurityErrors.TooManyKeys.With(("max", MaxKeys));
            var key = await AddKeyAsync(tx, id);
            await RecordAsync(tx, access, "apiClient.keyCreated", client, new AuditChanges().Secret("key"), "updated", new { graceHours });
            return new ApiClientWithKey(await DetailAsync(tx, id), key);
        }, ct);
    }

    public async Task<ApiClientItem> DeleteKeyAsync(IAccess access, string id, string keyId, CancellationToken ct = default)
    {
        access.Require(Permissions.ApiClientsManage);
        return await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var client = await LoadAsync(tx, id, null);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.ApiClient, id);
            var prefix = await tx.ScalarAsync<string>("DELETE FROM security_api_keys WHERE id = @keyId AND client_id = @id RETURNING prefix", new { id, keyId }) ?? throw CommonErrors.NotFound.Error();
            await RecordAsync(tx, access, "apiClient.keyDeleted", client, new AuditChanges(), "updated", new { prefix });
            return await DetailAsync(tx, id);
        }, ct);
    }

    private Row Apply(Row old, ApiClientInput input)
    {
        var validation = new Validation();
        var networks = input.AllowedNetworks.HasValue ? (input.AllowedNetworks.Value ?? []).Select(n => n?.Trim() ?? "").Distinct().ToList() : null;
        var client = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, 1000, multiline: true) : old.Description,
            Contact = input.Contact.HasValue ? validation.Text("contact", input.Contact.Value) : old.Contact,
            Side = input.Side.HasValue ? EnumText.Of(input.Side.Value) : old.Side,
            Status = input.Status.Or(old.Status),
            ExpiresAt = input.ExpiresAt.Or(old.ExpiresAt),
            RequestsPerMinute = input.RequestsPerMinute.Or(old.RequestsPerMinute),
            AllowedNetworks = networks is null ? old.AllowedNetworks : JsonList.Of(networks),
        };
        // Fest: Ein Schlüssel, der bei einem Programm im Büro liegt, soll nicht durch einen Klick auf der Anlagenseite gelten.
        if (client.Side.Length == 0) validation.Add("side", "common.required");
        else if (old.Side.Length > 0 && client.Side != old.Side) validation.Add("side", "security.sideFixed");
        else if (!EnumText.TryParse<Side>(client.Side, out _)) validation.Add("side", "common.unknownValue");
        if (client.Status is not ("active" or "disabled")) validation.Add("status", "common.unknownValue");
        // Nur beim Setzen: Ein abgelaufener Zugang lässt sich weiter umbenennen.
        if (client.ExpiresAt != old.ExpiresAt && client.ExpiresAt <= clock.Now) validation.Add("expiresAt", "common.notInFuture");
        validation.Range("requestsPerMinute", client.RequestsPerMinute, 0, 100_000);
        if (networks?.Count > 100) validation.Add("allowedNetworks", "common.tooMany", ("max", 100));
        foreach (var network in networks ?? [])
        {
            if (!Networks.IsValid(network)) validation.Add("allowedNetworks", "common.networkInvalid", ("value", network));
        }
        validation.ThrowIfInvalid();
        return client;
    }

    private static async Task<Row> LoadAsync(DbSession session, string id, int? version)
    {
        var client = await session.FirstAsync<Row>("SELECT * FROM security_api_clients WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || client.Version == version ? client : throw CommonErrors.Changed.With(("version", client.Version));
    }

    private static async Task RequireFreeNameAsync(DbTx tx, Row client)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_api_clients WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(client.Name), client.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private async Task<ApiClientItem> UpdateCoreAsync(DbTx tx, IAccess access, string id, ApiClientInput input, int? version)
    {
        await guard.BeginAsync(tx);
        var old = await LoadAsync(tx, id, version);
        await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.ApiClient, id);
        var client = Apply(old, input);
        if (NameKey.Of(client.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, client);
        var changes = new AuditChanges().Add("name", old.Name, client.Name).Add("description", old.Description, client.Description).Add("contact", old.Contact, client.Contact).Add("status", old.Status, client.Status)
            .Add("expiresAt", old.ExpiresAt, client.ExpiresAt).Add("requestsPerMinute", old.RequestsPerMinute, client.RequestsPerMinute)
            .Add("allowedNetworks", WindfangJson.ReadList(old.AllowedNetworks), WindfangJson.ReadList(client.AllowedNetworks));
        await RolesAsync(tx, access, client, input, changes);
        if (!changes.Any) return await DetailAsync(tx, id);
        await tx.ExecuteOneAsync(
            """
            UPDATE security_api_clients SET name = @Name, name_key = @nameKey, description = @Description, contact = @Contact, status = @Status, expires_at = @ExpiresAt, allowed_networks = @AllowedNetworks,
                requests_per_minute = @RequestsPerMinute, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version
            """,
            new { client.Id, client.Name, nameKey = NameKey.Of(client.Name), client.Description, client.Contact, client.Status, client.ExpiresAt, client.AllowedNetworks, client.RequestsPerMinute, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), old.Version });
        await RecordAsync(tx, access, "apiClient.updated", client, changes, "updated");
        return await DetailAsync(tx, id);
    }

    private async Task RolesAsync(DbTx tx, IAccess access, Row client, ApiClientInput input, AuditChanges changes)
    {
        if (!input.RoleIds.HasValue) return;
        var roles = await AccountStore.ExistingAsync(tx, "security_roles", input.RoleIds.Value, "roleIds");
        var (added, removed) = await AccountStore.SetRolesAsync(tx, PrincipalKind.ApiClient, client.Id, roles);
        await RightsGuard.RequireCoversRolesAsync(tx, access, added, "roleIds");
        changes.Add("roles", await AccountStore.NamesAsync(tx, "security_roles", removed), await AccountStore.NamesAsync(tx, "security_roles", added));
    }

    private async Task<string> AddKeyAsync(DbTx tx, string clientId)
    {
        var key = SecretKeys.NewApiKey();
        await tx.ExecuteAsync("INSERT INTO security_api_keys (id, client_id, key_hash, prefix, created_at) VALUES (@id, @clientId, @hash, @prefix, @now)",
            new { id = Ids.New(), clientId, hash = SecretKeys.Hash(key), prefix = key[..(SecretKeys.ApiPrefix.Length + 4)], now = clock.UnixMs });
        return key;
    }

    private async Task DeleteCoreAsync(IAccess access, string id, int? version, CancellationToken ct)
    {
        access.Require(Permissions.ApiClientsManage);
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx);
            var client = await LoadAsync(tx, id, version);
            await RightsGuard.RequireCoversAsync(tx, access, PrincipalKind.ApiClient, id);
            await tx.ExecuteAsync("DELETE FROM security_role_members WHERE member_kind = 'apiClient' AND member_id = @id", new { id });
            await tx.ExecuteAsync("DELETE FROM notice_dismissals WHERE user_id = @id", new { id });
            await tx.ExecuteOneAsync("DELETE FROM security_api_clients WHERE id = @id", new { id });
            await RecordAsync(tx, access, "apiClient.deleted", client, new AuditChanges(), "deleted");
        }, ct);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, Row client, AuditChanges changes, string change, object? details = null)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("security", action) { Target = new AuditTarget("apiClient", client.Id, client.Name), Changes = changes.Items, Details = details });
        events.PublishAfter(tx, SecurityTopics.ApiClients, new { id = client.Id, change });
    }

    private async Task<ApiClientItem> DetailAsync(DbSession session, string id) => (await MapAsync(session, [await LoadAsync(session, id, null)]))[0];

    private async Task<IReadOnlyList<ApiClientItem>> MapAsync(DbSession session, IReadOnlyList<Row> rows)
    {
        var ids = rows.Select(r => r.Id).ToList();
        var roles = await AccountStore.RolesOfAsync(session, PrincipalKind.ApiClient, ids);
        var keys = (await session.QueryAsync<KeyRow>("SELECT id, client_id, prefix, created_at, expires_at, last_used_at FROM security_api_keys WHERE client_id {IN ids} ORDER BY created_at DESC, id", new { ids = JsonList.Of(ids) })).ToLookup(k => k.ClientId);
        return
        [
            .. rows.Select(c => new ApiClientItem
            {
                Id = c.Id, Name = c.Name, Description = c.Description, Contact = c.Contact, Side = EnumText.Parse<Side>(c.Side), Status = c.Status, Expired = c.ExpiresAt <= clock.Now, ExpiresAt = c.ExpiresAt,
                AllowedNetworks = WindfangJson.ReadList(c.AllowedNetworks), RequestsPerMinute = c.RequestsPerMinute, Roles = [.. roles[c.Id].Select(m => m.ToRole())],
                Keys = [.. keys[c.Id].Select(k => new ApiKeyItem(k.Id, k.Prefix, k.CreatedAt, k.ExpiresAt, k.LastUsedAt))],
                LastUsedAt = c.LastUsedAt, LastUsedAddress = c.LastUsedAddress, CreatedAt = c.CreatedAt, CreatedBy = PrincipalRef.FromColumn(c.CreatedBy), Version = c.Version,
            }),
        ];
    }

    private sealed class AuthRow
    {
        public long? RightsStamp { get; set; }
        public string KeyId { get; set; } = "";
        public DateTimeOffset? KeyExpiresAt { get; set; }
        public DateTimeOffset? KeyLastUsedAt { get; set; }
        public string ClientId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Side { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTimeOffset? ExpiresAt { get; set; }
        public string AllowedNetworks { get; set; } = "[]";
        public int RequestsPerMinute { get; set; }
    }

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? Contact { get; set; }
        public string Side { get; set; } = "";
        public string Status { get; set; } = "";
        public DateTimeOffset? ExpiresAt { get; set; }
        public string AllowedNetworks { get; set; } = "[]";
        public int RequestsPerMinute { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        public string? LastUsedAddress { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public int Version { get; set; }
    }

    private sealed class KeyRow
    {
        public string Id { get; set; } = "";
        public string ClientId { get; set; } = "";
        public string Prefix { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
    }
}
