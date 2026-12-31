// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Zusammengefasster Stand aller Zustellungen eines Alarms.</summary>
public enum AlertDelivery
{
    /// <summary>Mindestens eine Zustellung steht noch aus.</summary>
    Pending,

    /// <summary>Alle zugestellt.</summary>
    Sent,

    /// <summary>Nur ein Teil zugestellt.</summary>
    Partial,

    /// <summary>Nichts zugestellt.</summary>
    Failed,
}

/// <summary>Ausgelöster Alarm.</summary>
public sealed record AlertItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Regel; ihr Name zum Zeitpunkt des Alarms.</summary>
    public required NamedRef Rule { get; init; }

    /// <summary>Alarm, Entwarnung oder Probe.</summary>
    public required AlertKind Kind { get; init; }

    /// <summary>Auslöser.</summary>
    public required AlertCause Cause { get; init; }

    /// <summary>Schweregrad.</summary>
    public required EventSeverity Severity { get; init; }

    /// <summary>Text.</summary>
    public required LocalizedText Message { get; init; }

    /// <summary>Auslösendes Ereignis.</summary>
    public string? EventId { get; init; }

    /// <summary>Gleiche Anlässe, die seit dem vorigen Alarm still blieben.</summary>
    public required int Suppressed { get; init; }

    /// <summary>Stand der Zustellung.</summary>
    public required AlertDelivery Status { get; init; }
}

/// <summary>Zustellung eines Alarms.</summary>
public sealed record AlertDeliveryItem
{
    /// <summary><c>mail</c> oder <c>webhook</c>.</summary>
    public required string Channel { get; init; }

    /// <summary>Empfänger oder Ziel.</summary>
    public required string Target { get; init; }

    /// <summary>Stand.</summary>
    public required DeliveryStatus Status { get; init; }

    /// <summary>Versuche.</summary>
    public required int Attempts { get; init; }

    /// <summary>Nächster Versuch.</summary>
    public DateTimeOffset? NextAt { get; init; }

    /// <summary>Abgeschlossen.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>Grund des letzten Fehlschlags.</summary>
    public ErrorInfo? Error { get; init; }
}

/// <summary>Alarm mit seinen Zustellungen.</summary>
public sealed record AlertDetail(AlertItem Alert, string? Detail, ErrorInfo? Error, IReadOnlyList<AlertDeliveryItem> Deliveries);

/// <summary>Verlauf der ausgelösten Alarme.</summary>
internal sealed class AlertHistory(Db db, IAuditLog audit)
{
    private const string Counts = """
        (SELECT COUNT(*) FROM mail_deliveries d JOIN mails m ON m.id = d.mail_id WHERE m.alert_id = a.id AND d.status {0}) + (SELECT COUNT(*) FROM webhook_deliveries w WHERE w.alert_id = a.id AND w.status {0})
        """;

    private static readonly string Status = $"""
        (CASE WHEN {Counts.Replace("{0}", "= 'pending'")} + (SELECT COUNT(*) FROM mails m WHERE m.alert_id = a.id AND m.expanded = 0) > 0 THEN 'pending'
            WHEN {Counts.Replace("{0}", "IN ('failed', 'notDelivered')")} = 0 THEN 'sent' WHEN {Counts.Replace("{0}", "= 'sent'")} > 0 THEN 'partial' ELSE 'failed' END)
        """;

    private static readonly ListDefinition Alerts = new ListDefinition($"a.*, {Status} AS status", "alerts a", "a.id")
        .Time("at", "a.at").Token("rule", "a.rule_id", sortable: false).Text("ruleName", "a.rule_name").Token("kind", "a.kind", sortable: false).Token("cause", "a.cause", sortable: false).Token("severity", "a.severity", sortable: false)
        .Token("event", "a.event_id", sortable: false).Token("status", Status, sortable: false)
        .Search("a.rule_name", "a.context").DefaultSort("-at").CountUpTo(10_000);

    public async Task<Page<AlertItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        return (await db.ReadAsync(r => Alerts.PageAsync<Row>(r, query), ct)).Select(Map);
    }

    public async Task<AlertDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        return await db.ReadAsync(async r =>
        {
            var row = await r.FirstAsync<Row>($"SELECT a.*, {Status} AS status FROM alerts a WHERE a.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
            var deliveries = await r.QueryAsync<DeliveryLine>(
                """
                SELECT 'mail' AS channel, d.recipient AS target, d.address, d.status, d.attempts, d.next_at, d.finished_at, d.error FROM mail_deliveries d JOIN mails m ON m.id = d.mail_id WHERE m.alert_id = @id
                UNION ALL SELECT 'webhook', w.name, NULL, w.status, w.attempts, w.next_at, w.finished_at, w.error FROM webhook_deliveries w WHERE w.alert_id = @id
                """, new { id });
            var context = WindfangJson.Read<AlertContext>(row.Context)!;
            return new AlertDetail(Map(row), context.Detail, context.Error,
            [
                .. deliveries.OrderBy(d => d.Channel, StringComparer.Ordinal).ThenBy(d => d.Target, StringComparer.Ordinal).Select(d => new AlertDeliveryItem
                {
                    Channel = d.Channel, Target = d.Address is null || d.Address == d.Target ? d.Target : $"{d.Target} <{d.Address}>",
                    Status = EnumText.Parse<DeliveryStatus>(d.Status), Attempts = d.Attempts, NextAt = d.Status == "pending" ? d.NextAt : null, FinishedAt = d.FinishedAt, Error = WindfangJson.Read<ErrorInfo>(d.Error),
                }),
            ]);
        }, ct);
    }

    public async Task ExportAsync(IAccess access, ListQuery query, string format, Func<AlertItem, Task> write, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        var count = await db.SnapshotAsync(async r =>
        {
            long written = 0;
            await foreach (var row in Alerts.StreamAsync<Row>(r, query).WithCancellation(ct))
            {
                await write(Map(row));
                written++;
            }
            return written;
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("operations", "list.exported") { Details = new { list = "alerts", format, count, filters = query.Filters, text = query.Text } }, ct);
    }

    private static AlertItem Map(Row row) => new()
    {
        Id = row.Id, At = row.At, Rule = new NamedRef(row.RuleId, row.RuleName), Kind = EnumText.Parse<AlertKind>(row.Kind), Cause = EnumText.Parse<AlertCause>(row.Cause), Severity = EnumText.Parse<EventSeverity>(row.Severity),
        Message = WindfangJson.Read<AlertContext>(row.Context)!.Message, EventId = row.EventId, Suppressed = row.Suppressed,
        Status = EnumText.Parse<AlertDelivery>(row.Status),
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string RuleId { get; set; } = "";
        public string RuleName { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Cause { get; set; } = "";
        public string Severity { get; set; } = "";
        public string Context { get; set; } = "{}";
        public string? EventId { get; set; }
        public int Suppressed { get; set; }
        public string Status { get; set; } = "pending";
    }

    private sealed class DeliveryLine
    {
        public string Channel { get; set; } = "";
        public string Target { get; set; } = "";
        public string? Address { get; set; }
        public string Status { get; set; } = "";
        public int Attempts { get; set; }
        public DateTimeOffset NextAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public string? Error { get; set; }
    }
}
