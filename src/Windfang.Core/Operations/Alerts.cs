// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Auslöser „Ereignis“: Alle gesetzten Bedingungen müssen zutreffen.</summary>
public sealed record AlertEventTrigger
{
    /// <summary>Ab diesem Schweregrad.</summary>
    public EventSeverity MinSeverity { get; init; } = EventSeverity.Error;

    /// <summary>Nur diese Arten; leer = alle.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    /// <summary>Nur aus diesen Modulen; leer = alle.</summary>
    public IReadOnlyList<string> Sources { get; init; } = [];
}

/// <summary>Was eine Regel auslöst, was sie sagt und wem. Mindestens ein Auslöser ist gesetzt.</summary>
public sealed record AlertDefinition
{
    /// <summary>Bei Ereignissen und Fehlern.</summary>
    public AlertEventTrigger? Events { get; init; }

    /// <summary>Wenn eine Aufgabe des Servers scheitert.</summary>
    public bool TaskFailed { get; init; }

    /// <summary>Wenn auf dem Datenträger des Servers weniger als so viele Gigabyte frei sind.</summary>
    public int? StorageBelowGigabytes { get; init; }

    /// <summary>Empfänger der Mail.</summary>
    public IReadOnlyList<MailRecipient> Recipients { get; init; } = [];

    /// <summary>Ziele für Webhooks.</summary>
    public IReadOnlyList<string> WebhookIds { get; init; } = [];

    /// <summary>Eigener Betreff mit Platzhaltern; leer = Standardtext in der Sprache des Empfängers.</summary>
    public string? Subject { get; init; }

    /// <summary>Eigener Text mit Platzhaltern.</summary>
    public string? Body { get; init; }

    /// <summary>Eigener Absendername.</summary>
    public string? SenderName { get; init; }

    /// <summary>So viele Minuten nach einer Meldung bleibt derselbe Anlass still.</summary>
    public int CooldownMinutes { get; init; } = 15;

    /// <summary>Melden, wenn der Zustand vorbei ist.</summary>
    public bool Recovery { get; init; } = true;
}

/// <summary>Alarmregel.</summary>
public sealed record AlertRule
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Inhalt.</summary>
    public required AlertDefinition Definition { get; init; }

    /// <summary>Empfänger mit Namen, in der Reihenfolge von <see cref="AlertDefinition.Recipients"/>; <c>null</c> = gibt es nicht mehr.</summary>
    public required IReadOnlyList<string?> RecipientNames { get; init; }

    /// <summary>Zuletzt ausgelöst.</summary>
    public DateTimeOffset? LastAt { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Angaben zu einer Regel.</summary>
public sealed record AlertRuleInput
{
    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Inhalt.</summary>
    public required AlertDefinition Definition { get; init; }

    /// <summary>Fassung beim Ändern.</summary>
    public int? Version { get; init; }
}

/// <summary>Auswahl für den Regeleditor.</summary>
/// <param name="Types">Bekannte Ereignisarten.</param>
/// <param name="Sources">Bekannte Quellen.</param>
/// <param name="Placeholders">Platzhalter für Betreff und Text; Erklärung: <c>alerts.placeholder.&lt;Name&gt;</c>.</param>
/// <param name="Subject">Standardbetreff in der Sprache des Servers, mit Platzhaltern.</param>
/// <param name="Body">Standardtext in der Sprache des Servers, mit Platzhaltern.</param>
/// <param name="MailConfigured">Ein Mailserver ist eingerichtet.</param>
public sealed record AlertOptions(
    IReadOnlyList<string> Types, IReadOnlyList<string> Sources, IReadOnlyList<string> Placeholders, string Subject, string Body, bool MailConfigured);

/// <summary>Verwaltet Alarmregeln.</summary>
internal sealed partial class AlertRules(
    Db db, ISettings settings, IPrincipalDirectory principals, AlertEngine engine, ITexts texts, IAuditLog audit, Clock clock, IEnumerable<EventType> eventTypes)
{
    private const int MaxRules = 200;

    /// <summary>Arten, die die Module dieses Servers melden; weitere kommen aus den gespeicherten Ereignissen dazu.</summary>
    private readonly IReadOnlyList<string> _knownTypes = [.. eventTypes.Select(t => t.Name)];

    private static readonly string[] KnownSources = ["shipments", "inspection", "approval", "operations"];

    private static readonly ListDefinition Rules = new ListDefinition("a.*, (SELECT MAX(x.at) FROM alerts x WHERE x.rule_id = a.id AND x.kind = 'alert') AS last_at", "alert_rules a", "a.id")
        .Text("name", "a.name", sortKey: "a.name_key").Flag("enabled", "a.enabled").Time("updatedAt", "a.updated_at").Search("a.name").DefaultSort("name");

    private readonly Throttle _tests = new(clock, TimeSpan.FromMinutes(10));

    public async Task<Page<AlertRule>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        var page = await db.ReadAsync(r => Rules.PageAsync<Row>(r, query), ct);
        var names = await NamesAsync(page.Items, ct);
        return page.Select(row => Map(row, names));
    }

    public async Task<AlertRule> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        var row = await db.ReadAsync(r => FindAsync(r, id), ct);
        return Map(row, await NamesAsync([row], ct));
    }

    public async Task<AlertOptions> OptionsAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        var (types, sources) = await db.ReadAsync(async r => (await r.QueryAsync<string>("SELECT DISTINCT type FROM operational_events"), await r.QueryAsync<string>("SELECT DISTINCT source FROM operational_events")), ct);
        var general = await settings.GetAsync<GeneralSettings>(ct);
        var raw = AlertEngine.Placeholders.ToDictionary(p => p, p => (object?)$"{{{p}}}");
        return new AlertOptions([.. types.Concat(_knownTypes).Distinct().Order(StringComparer.Ordinal)], [.. sources.Concat(KnownSources).Distinct().Order(StringComparer.Ordinal)], AlertEngine.Placeholders,
            texts.Get(general.DefaultLanguage, "alerts.template.subject", raw), texts.Get(general.DefaultLanguage, "alerts.template.body", raw), (await settings.GetAsync<MailSettings>(ct)).IsConfigured);
    }

    public async Task<AlertRule> CreateAsync(IAccess access, AlertRuleInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var (name, definition) = await CheckAsync(input, ct);
        var row = new Row { Id = Ids.New(), Name = name, NameKey = NameKey.Of(name), Enabled = input.Enabled, Definition = WindfangJson.Write(definition), UpdatedAt = clock.Now, UpdatedBy = access.Actor.ToRef().ToColumn(), Version = 1 };
        await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM alert_rules") >= MaxRules) throw new Validation().Add("name", "alerts.tooMany", ("max", MaxRules)).ToException();
            await tx.ExecuteAsync(
                """
                INSERT INTO alert_rules (id, name, name_key, enabled, definition, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @NameKey, @Enabled, @Definition, @UpdatedAt, @UpdatedBy, @UpdatedAt, @UpdatedBy, 1)
                """, row);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "alertRule.created") { Target = Target(row), Changes = Changes(null, row) });
        }, ct);
        return Map(row, await NamesAsync([row], ct));
    }

    public async Task<AlertRule> UpdateAsync(IAccess access, string id, AlertRuleInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var (name, definition) = await CheckAsync(input, ct);
        var row = await db.WriteAsync(async tx =>
        {
            var before = await FindAsync(tx, id);
            var after = new Row { Id = id, Name = name, NameKey = NameKey.Of(name), Enabled = input.Enabled, Definition = WindfangJson.Write(definition), UpdatedAt = clock.Now, UpdatedBy = access.Actor.ToRef().ToColumn(), Version = version, LastAt = before.LastAt };
            await tx.ExecuteOneAsync("UPDATE alert_rules SET name = @Name, name_key = @NameKey, enabled = @Enabled, definition = @Definition, updated_at = @UpdatedAt, updated_by = @UpdatedBy, version = version + 1 WHERE id = @Id AND version = @Version", after);
            after.Version++;
            // Andere Auslöser, andere Anlässe: Was unter der alten Fassung andauerte, wird neu festgestellt.
            if (before.Definition != after.Definition || !after.Enabled) await tx.ExecuteAsync("DELETE FROM alert_states WHERE rule_id = @id", new { id });
            if (Changes(before, after) is { Count: > 0 } changes) await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "alertRule.updated") { Target = Target(after), Changes = changes });
            return after;
        }, ct);
        return Map(row, await NamesAsync([row], ct));
    }

    public Task SetEnabledAsync(IAccess access, string id, bool enabled, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        return db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            if (row.Enabled == enabled) return;
            await tx.ExecuteAsync("UPDATE alert_rules SET enabled = @enabled, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @id", new { enabled, now = clock.Now, by = access.Actor.ToRef().ToColumn(), id });
            if (!enabled) await tx.ExecuteAsync("DELETE FROM alert_states WHERE rule_id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "alertRule.updated") { Target = Target(row), Changes = new AuditChanges().Add("enabled", row.Enabled, enabled).Items });
        }, ct);
    }

    public Task DeleteAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        return db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            await tx.ExecuteAsync("DELETE FROM alert_rules WHERE id = @id", new { id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "alertRule.deleted") { Target = Target(row) });
        }, ct);
    }

    /// <summary>Löst eine Regel mit Beispielwerten aus; zählt nicht für die Wiederholsperre. Liefert die Kennung des Alarms.</summary>
    public async Task<string> TestAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        _tests.Enter(access.Actor.Id ?? "", 10);
        return await db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            var alert = await engine.TestAsync(tx, new ActiveRule(row.Id, row.Name, WindfangJson.Read<AlertDefinition>(row.Definition)!), access.Actor);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "alertRule.tested") { Target = Target(row) });
            return alert;
        }, ct);
    }

    private async Task<(string Name, AlertDefinition Definition)> CheckAsync(AlertRuleInput input, CancellationToken ct)
    {
        var checks = new Validation();
        var name = checks.Required("name", input.Name, 100);
        var d = input.Definition;
        if (d is { Events: null, TaskFailed: false, StorageBelowGigabytes: null }) checks.Add("definition.triggers", "alerts.triggerRequired");
        if (d.StorageBelowGigabytes is { } storage) checks.Range("definition.storageBelowGigabytes", storage, 1, 100_000);
        checks.Range("definition.cooldownMinutes", d.CooldownMinutes, 0, 10_080);
        if (d.Recipients.Count == 0 && d.WebhookIds.Count == 0) checks.Add("definition.recipients", "alerts.recipientRequired");
        if (d.Recipients.Count > 100) checks.Add("definition.recipients", "common.outOfRange", ("min", 0), ("max", 100));
        foreach (var recipient in d.Recipients)
        {
            if (new[] { recipient.UserId, recipient.GroupId, recipient.RoleId, recipient.Address }.Count(v => v is not null) != 1) checks.Add("definition.recipients", "alerts.recipientInvalid", ("name", ""));
            else if (recipient.Address is { } address && !MailAddressText.IsValid(address)) checks.Add("definition.recipients", "alerts.recipientInvalid", ("name", address));
        }
        var hooks = await db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM webhooks"), ct);
        if (d.WebhookIds.Any(w => !hooks.Contains(w))) checks.Add("definition.webhookIds", "alerts.webhookUnknown");
        var subject = checks.Text("definition.subject", d.Subject, 300);
        var body = checks.Text("definition.body", d.Body, 10_000, multiline: true);
        foreach (var (field, text) in new[] { ("definition.subject", subject), ("definition.body", body) })
        {
            var unknown = PlaceholderPattern().Matches(text ?? "").Select(m => m.Groups[1].Value).Except(AlertEngine.Placeholders).Distinct().ToList();
            if (unknown.Count > 0) checks.Add(field, "alerts.placeholderUnknown", ("names", string.Join(", ", unknown.Select(u => $"{{{u}}}"))));
        }
        var sender = checks.Text("definition.senderName", d.SenderName, 100);
        if (new[] { d.Events?.Types ?? [], d.Events?.Sources ?? [] }.Any(l => l.Count > 500 || l.Any(v => v is null || v.Length > 200))) checks.Add("definition.events", "common.outOfRange", ("min", 0), ("max", 500));
        checks.ThrowIfInvalid();
        return (name, d with
        {
            Subject = subject, Body = body, SenderName = sender, Recipients = [.. d.Recipients.Distinct()], WebhookIds = [.. d.WebhookIds.Distinct()],
        });
    }

    private static IReadOnlyList<AuditChange> Changes(Row? before, Row after)
    {
        var (old, current) = (WindfangJson.Read<AlertDefinition>(before?.Definition), WindfangJson.Read<AlertDefinition>(after.Definition)!);
        var changes = new AuditChanges().Add("name", before?.Name, after.Name).Add("enabled", before?.Enabled, after.Enabled);
        changes.Add("triggers", old is null ? null : Triggers(old), Triggers(current)).Add("recipients", old?.Recipients, current.Recipients).Add("webhooks", old?.WebhookIds, current.WebhookIds)
            .Add("subject", old?.Subject, current.Subject).Add("body", old?.Body, current.Body).Add("senderName", old?.SenderName, current.SenderName).Add("cooldownMinutes", old?.CooldownMinutes, current.CooldownMinutes)
            .Add("recovery", old?.Recovery, current.Recovery);
        return changes.Items;

        static object Triggers(AlertDefinition d) => new { d.Events, d.TaskFailed, d.StorageBelowGigabytes };
    }

    private async Task<Dictionary<string, string>> NamesAsync(IReadOnlyList<Row> rows, CancellationToken ct)
    {
        var recipients = rows.SelectMany(r => WindfangJson.Read<AlertDefinition>(r.Definition)!.Recipients).ToList();
        var people = await principals.GetAsync([.. recipients.SelectMany(r => new[] { r.UserId, r.GroupId }).OfType<string>().Distinct()], ct);
        var roles = await principals.RolesAsync([.. recipients.Select(r => r.RoleId).OfType<string>().Distinct()], ct);
        return people.Values.Select(p => (p.Id, p.Name)).Concat(roles.Values.Select(r => (r.Id, r.NameKey ?? r.Name))).ToDictionary(p => p.Item1, p => p.Item2);
    }

    private static AlertRule Map(Row row, Dictionary<string, string> names)
    {
        var definition = WindfangJson.Read<AlertDefinition>(row.Definition)!;
        return new AlertRule
        {
            Id = row.Id, Name = row.Name, Enabled = row.Enabled, Definition = definition, LastAt = row.LastAt, UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
            RecipientNames = [.. definition.Recipients.Select(r => r.Address ?? names.GetValueOrDefault(r.UserId ?? r.GroupId ?? r.RoleId ?? ""))],
        };
    }

    private static AuditTarget Target(Row row) => new("alertRule", row.Id, row.Name);

    private static async Task<Row> FindAsync(DbSession session, string id) =>
        await session.FirstAsync<Row>("SELECT a.*, (SELECT MAX(x.at) FROM alerts x WHERE x.rule_id = a.id AND x.kind = 'alert') AS last_at FROM alert_rules a WHERE a.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    [GeneratedRegex(@"\{([\p{L}\d_.-]+)\}", RegexOptions.CultureInvariant)]
    internal static partial Regex PlaceholderPattern();

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string NameKey { get; set; } = "";
        public bool Enabled { get; set; }
        public string Definition { get; set; } = "{}";
        public DateTimeOffset UpdatedAt { get; set; }
        public string UpdatedBy { get; set; } = "";
        public int Version { get; set; }
        public DateTimeOffset? LastAt { get; set; }
    }
}
