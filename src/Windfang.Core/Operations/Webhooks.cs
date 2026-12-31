// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Eingetragenes Ziel für Webhooks.</summary>
public sealed record WebhookItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Adresse.</summary>
    public required string Url { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Ziel samt Geheimnis; nur unmittelbar nach dem Anlegen oder Erneuern.</summary>
/// <param name="Webhook">Ziel.</param>
/// <param name="Secret">Geheimnis zum Prüfen der Signatur.</param>
public sealed record WebhookSecret(WebhookItem Webhook, string Secret);

/// <summary>Angaben zu einem Ziel.</summary>
/// <param name="Name">Name.</param>
/// <param name="Url">Adresse, <c>https</c> oder <c>http</c>.</param>
/// <param name="Enabled">Eingeschaltet.</param>
/// <param name="Version">Fassung beim Ändern.</param>
public sealed record WebhookInput(string Name, string Url, bool Enabled = true, int? Version = null);

/// <summary>Fehler der Webhooks und Alarme (7120–7129).</summary>
public static class AlertErrors
{
    /// <summary>Ziel nicht erreichbar.</summary>
    public static readonly ErrorCode WebhookUnreachable = new(502, "WFG-7120", "alerts.webhookUnreachable");

    /// <summary>Ziel hat abgelehnt.</summary>
    public static readonly ErrorCode WebhookRefused = new(502, "WFG-7121", "alerts.webhookRefused");

    /// <summary>Ziel gelöscht oder ausgeschaltet.</summary>
    public static readonly ErrorCode WebhookOff = new(409, "WFG-7122", "alerts.webhookOff");
}

/// <summary>Ein Modul, das Ziele benutzt. Als Dienst anmelden; ein benutztes Ziel lässt sich nicht löschen.</summary>
internal interface IWebhookUse
{
    /// <summary>Das Ziel wird gebraucht.</summary>
    Task<bool> UsesAsync(DbTx tx, string webhookId);
}

/// <summary>Verwaltet Ziele. Gesendet wird nur an sie, nie an eine Adresse aus einer Regel oder Anfrage.</summary>
internal sealed class WebhookService(Db db, ISecretProtector secrets, IAuditLog audit, Clock clock, IEnumerable<IWebhookUse> uses)
{
    /// <summary>Verwendungszweck der Verschlüsselung.</summary>
    public const string Purpose = "operations.webhook";

    private const int MaxWebhooks = 100;

    public async Task<IReadOnlyList<WebhookItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        return [.. (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM webhooks ORDER BY name_key"), ct)).Select(Map)];
    }

    public Task<WebhookSecret> CreateAsync(IAccess access, WebhookInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var (name, url) = Check(input);
        var secret = NewSecret();
        var row = new Row { Id = Ids.New(), Name = name, NameKey = NameKey.Of(name), Url = url, Secret = secrets.Protect(Purpose, secret), Enabled = input.Enabled, CreatedAt = clock.Now, CreatedBy = access.Actor.ToRef().ToColumn(), Version = 1 };
        return db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM webhooks") >= MaxWebhooks) throw new Validation().Add("name", "alerts.tooMany", ("max", MaxWebhooks)).ToException();
            await tx.ExecuteAsync(
                """
                INSERT INTO webhooks (id, name, name_key, url, secret, enabled, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @NameKey, @Url, @Secret, @Enabled, @CreatedAt, @CreatedBy, @CreatedAt, @CreatedBy, 1)
                """, row);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "webhook.created") { Target = Target(row), Changes = new AuditChanges().Add("url", (string?)null, row.Url).Secret("secret").Items });
            row.UpdatedAt = row.CreatedAt;
            return new WebhookSecret(Map(row), secret);
        }, ct);
    }

    public Task<WebhookItem> UpdateAsync(IAccess access, string id, WebhookInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var (name, url) = Check(input);
        return db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            var changes = new AuditChanges().Add("name", row.Name, name).Add("url", row.Url, url).Add("enabled", row.Enabled, input.Enabled);
            (row.Name, row.NameKey, row.Url, row.Enabled, row.UpdatedAt, row.UpdatedBy) = (name, NameKey.Of(name), url, input.Enabled, clock.Now, access.Actor.ToRef().ToColumn());
            await tx.ExecuteOneAsync("UPDATE webhooks SET name = @Name, name_key = @NameKey, url = @Url, enabled = @Enabled, updated_at = @UpdatedAt, updated_by = @UpdatedBy, version = version + 1 WHERE id = @Id AND version = @version",
                new { row.Name, row.NameKey, row.Url, row.Enabled, row.UpdatedAt, row.UpdatedBy, row.Id, version });
            row.Version = version + 1;
            if (changes.Any) await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "webhook.updated") { Target = Target(row), Changes = changes.Items });
            return Map(row);
        }, ct);
    }

    /// <summary>Neues Geheimnis; das alte gilt sofort nicht mehr.</summary>
    public Task<WebhookSecret> RenewSecretAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var secret = NewSecret();
        return db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            await tx.ExecuteAsync("UPDATE webhooks SET secret = @secret, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id", new { secret = secrets.Protect(Purpose, secret), now = clock.Now, by = access.Actor.ToRef().ToColumn(), id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "webhook.updated") { Target = Target(row), Changes = new AuditChanges().Secret("secret").Items });
            row.Version++;
            return new WebhookSecret(Map(row), secret);
        }, ct);
    }

    /// <summary>Namen der Ziele, ohne Adressen; für die Auswahl in anderen Modulen, die selbst das Recht prüfen.</summary>
    public Task<IReadOnlyList<NamedRef>> NamesAsync(CancellationToken ct = default) => db.ReadAsync(r => r.QueryAsync<NamedRef>("SELECT id, name FROM webhooks WHERE enabled = 1 ORDER BY name_key"), ct);

    /// <summary>Zustellung außerhalb der Alarme; ein gelöschtes Ziel gilt als ausgeschaltet.</summary>
    public async Task<WebhookRow> RowAsync(string id, string delivery, string payload, CancellationToken ct = default)
    {
        var row = await db.ReadAsync(r => r.FirstAsync<Row>("SELECT * FROM webhooks WHERE id = @id", new { id }), ct);
        return new WebhookRow { Id = delivery, WebhookId = id, Payload = payload, Url = row?.Url, Secret = row?.Secret, Enabled = row?.Enabled };
    }

    public Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        return db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            foreach (var use in uses) if (await use.UsesAsync(tx, id)) throw CommonErrors.InUse.Error();
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM alert_rules WHERE definition LIKE @pattern", new { pattern = $"%\"{id}\"%" }) > 0) throw CommonErrors.InUse.Error();
            await tx.ExecuteAsync("DELETE FROM webhooks WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "webhook.deleted") { Target = Target(row) });
        }, ct);
    }

    private static (string Name, string Url) Check(WebhookInput input)
    {
        var checks = new Validation();
        var name = checks.Required("name", input.Name, 100);
        var url = checks.Required("url", input.Url, 1000);
        if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0)) checks.Add("url", "common.urlInvalid");
        checks.ThrowIfInvalid();
        return (name, url);
    }

    private static string NewSecret() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static AuditTarget Target(Row row) => new("webhook", row.Id, row.Name);

    private static async Task<Row> FindAsync(DbTx tx, string id) => await tx.FirstAsync<Row>("SELECT * FROM webhooks WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    private static WebhookItem Map(Row row) => new() { Id = row.Id, Name = row.Name, Url = row.Url, Enabled = row.Enabled, UpdatedAt = row.UpdatedAt, Version = row.Version };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public string Url { get; set; } = "";
        public string Secret { get; set; } = "";
        public bool Enabled { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }
    }
}

/// <summary>Fällige Zustellung mit den heutigen Angaben des Ziels.</summary>
internal sealed class WebhookRow
{
    public string Id { get; set; } = "";
    public string AlertId { get; set; } = "";
    public string WebhookId { get; set; } = "";
    public string Payload { get; set; } = "";
    public int Attempts { get; set; }
    public string? Url { get; set; }
    public string? Secret { get; set; }
    public bool? Enabled { get; set; }
}

/// <summary>
/// Sendet an ein Ziel: <c>POST</c> mit JSON, Kopfzeile <c>X-Windfang-Signature: t=&lt;Unix-Sekunden&gt;,v1=&lt;HMAC-SHA256 über „t.Inhalt“&gt;</c>.
/// Folgt keiner Weiterleitung und liest die Antwort nicht.
/// </summary>
internal sealed class WebhookSender(ISecretProtector secrets, WindfangOptions options, Clock clock) : IDisposable
{
    private readonly HttpClient _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5), MaxResponseHeadersLength = 32,
    }) { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary><c>null</c>, wenn das Ziel angenommen hat (2xx).</summary>
    public async Task<MailFailure?> SendAsync(WebhookRow row, CancellationToken ct)
    {
        if (row is not { Url: { } url, Secret: { } cipher, Enabled: true }) return new MailFailure(AlertErrors.WebhookOff.Error(), true, false);
        try
        {
            var time = clock.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(row.Payload, Encoding.UTF8, "application/json") };
            request.Headers.TryAddWithoutValidation("User-Agent", $"{ProductInfo.Name}/{ProductInfo.Version}");
            request.Headers.TryAddWithoutValidation("X-Windfang-Delivery", row.Id);
            request.Headers.TryAddWithoutValidation("X-Windfang-Signature", $"t={time},v1={Sign(secrets.Unprotect(WebhookService.Purpose, cipher), time, row.Payload)}");
            options.RequireReachable(request.RequestUri!.Host);
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.IsSuccessStatusCode) return null;
            // 410 sagt ausdrücklich „nie wieder“; alles andere kann vorübergehend sein.
            return new MailFailure(AlertErrors.WebhookRefused.With(("status", (int)response.StatusCode)), response.StatusCode == HttpStatusCode.Gone, false);
        }
        catch (ApiException ex)
        {
            return new MailFailure(ex, true, false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or IOException or SocketException or AuthenticationException && !ct.IsCancellationRequested)
        {
            return new MailFailure(AlertErrors.WebhookUnreachable.With(("detail", (ex.InnerException ?? ex).Message)), false, true);
        }
    }

    /// <summary>Signatur über Zeitpunkt und Inhalt; die Zeit darin verhindert, dass ein mitgeschnittener Aufruf später noch gilt.</summary>
    public static string Sign(string secret, string time, string payload) => Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{time}.{payload}")));

    public void Dispose() => _client.Dispose();
}
