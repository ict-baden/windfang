// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Aufbewahrung von Ereignissen, Alarmen und Mails (Einstellung <c>operations.retention</c>); 0 = für immer.</summary>
public sealed record RetentionSettings
{
    /// <summary>Ereignisse und Fehler.</summary>
    public int EventsDays { get; init; } = 365;

    /// <summary>Ausgelöste Alarme und Mails.</summary>
    public int MessagesDays { get; init; } = 365;
}

/// <summary>Stand eines Ereignisses.</summary>
public enum EventStatus
{
    /// <summary>Braucht nichts weiter.</summary>
    Closed,

    /// <summary>Noch nicht behoben.</summary>
    Open,

    /// <summary>Behoben, von selbst oder von jemandem.</summary>
    Resolved,
}

/// <summary>Gespeichertes Ereignis.</summary>
public sealed record EventItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Modul.</summary>
    public required string Source { get; init; }

    /// <summary>Art; Text: <c>event.&lt;Art&gt;</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Schweregrad.</summary>
    public required EventSeverity Severity { get; init; }

    /// <summary>Text.</summary>
    public required LocalizedText Message { get; init; }

    /// <summary>Fehler.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Technische Einzelheiten.</summary>
    public string? Detail { get; init; }

    /// <summary>Worum es geht.</summary>
    public EventSubject? Subject { get; init; }

    /// <summary>Wer es ausgelöst hat.</summary>
    public PrincipalRef? Actor { get; init; }

    /// <summary>Stand.</summary>
    public required EventStatus Status { get; init; }

    /// <summary>Behoben am.</summary>
    public DateTimeOffset? ResolvedAt { get; init; }

    /// <summary>Als erledigt gekennzeichnet von; <c>null</c>, wenn es sich von selbst erledigt hat.</summary>
    public PrincipalRef? ResolvedBy { get; init; }

    /// <summary>Bemerkung dazu.</summary>
    public string? ResolvedComment { get; init; }
}

/// <summary>Speichert Betriebsereignisse, schließt beendete Zustände ab und reicht jedes Ereignis an die Alarme weiter.</summary>
internal sealed class EventLog(Db db, IEventHub events, Clock clock, IEnumerable<IEventSink> sinks, ILogger<EventLog> log) : IEventLog
{
    internal const string Topic = "operationalEvents";
    private readonly IReadOnlyList<IEventSink> _sinks = [.. sinks];

    public Task<string> WriteAsync(OperationalEvent entry, CancellationToken ct = default) => db.WriteAsync(tx => AppendAsync(tx, entry), ct);

    public async Task<string> AppendAsync(DbTx tx, OperationalEvent entry)
    {
        var now = clock.Now;
        var at = entry.OccurredAt is { } occurred && occurred < now ? occurred : now;
        var id = Ids.New(at);
        await tx.ExecuteAsync(
            """
            INSERT INTO operational_events (id, at, source, type, severity, error, args, detail, subject_type, subject_id, subject_name, actor, condition_key, status)
            VALUES (@id, @at, @Source, @Type, @severity, @error, @args, @detail, @subjectType, @subjectId, @subjectName, @actor, @ConditionKey, @status)
            """,
            new
            {
                id, at, entry.Source, entry.Type, severity = EnumText.Of(entry.Severity), error = entry.Error is null ? null : WindfangJson.Write(entry.Error), args = WindfangJson.Write(entry.Args), detail = TextLimit.Cut(entry.Detail, 20_000),
                subjectType = entry.Subject?.Type, subjectId = entry.Subject?.Id, subjectName = TextLimit.Cut(entry.Subject?.Name, 500), actor = entry.Actor?.ToColumn(), entry.ConditionKey,
                status = EnumText.Of(!entry.Resolved && entry.Severity >= EventSeverity.Warning ? EventStatus.Open : EventStatus.Closed),
            });
        if (entry is { Resolved: true, ConditionKey: { } key })
        {
            await tx.ExecuteAsync("UPDATE operational_events SET status = 'resolved', resolved_at = @at WHERE condition_key = @key AND status = 'open' AND id <> @id", new { at, key, id });
        }
        foreach (var sink in _sinks) await sink.HandleAsync(tx, id, entry);
        events.PublishAfter(tx, Topic, new { @event = id, severity = entry.Severity });
        if (entry.Severity >= EventSeverity.Error) log.LogWarning("Ereignis {Type} aus {Source}, {Subject}: {Reason}", entry.Type, entry.Source, entry.Subject?.Name ?? "–", entry.Error?.Code ?? entry.Detail ?? "–");
        return id;
    }
}

/// <summary>Ereignisse und Fehler des Betriebs: Liste, erledigen, Export.</summary>
internal sealed class EventHistory(Db db, IAuditLog audit, IEventHub events, Clock clock)
{
    private static readonly ListDefinition Events = new ListDefinition("e.*", "operational_events e", "e.id")
        .Time("at", "e.at").Token("severity", "e.severity", sortable: false).Token("status", "e.status", sortable: false).Token("type", "e.type").Token("source", "e.source")
        .Token("subjectType", "e.subject_type", sortable: false).Token("subject", "e.subject_id", sortable: false).Text("subjectName", "e.subject_name")
        .Search("COALESCE(e.detail, '')", "COALESCE(e.subject_name, '')", "COALESCE(e.error, '')", "e.args", "e.type", "e.id").DefaultSort("-at").CountUpTo(10_000);

    public async Task<Page<EventItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        return (await db.ReadAsync(r => Events.PageAsync<Row>(r, query), ct)).Select(Map);
    }

    public async Task<EventItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        return Map(await db.ReadAsync(r => FindAsync(r, id), ct));
    }

    /// <summary>Kennzeichnet ein offenes Ereignis als erledigt; schon erledigte bleiben, wie sie sind.</summary>
    public async Task<EventItem> ResolveAsync(IAccess access, string id, string? comment, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlerts);
        var checks = new Validation();
        comment = checks.Text("comment", comment, 1000, multiline: true);
        checks.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id);
            if (row.Status != "open") return Map(row);
            await tx.ExecuteAsync("UPDATE operational_events SET status = 'resolved', resolved_at = @now, resolved_by = @by, resolved_comment = @comment WHERE id = @id",
                new { now = clock.Now, by = access.Actor.ToRef().ToColumn(), comment, id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "event.resolved") { Target = new AuditTarget("event", id, row.SubjectName ?? row.Type), Details = new { comment } });
            events.PublishAfter(tx, EventLog.Topic, new { @event = id, severity = row.Severity });
            return Map(await FindAsync(tx, id));
        }, ct);
    }

    public async Task ExportAsync(IAccess access, ListQuery query, string format, Func<EventItem, Task> write, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsAlertsView);
        var count = await db.SnapshotAsync(async r =>
        {
            long written = 0;
            await foreach (var row in Events.StreamAsync<Row>(r, query).WithCancellation(ct))
            {
                await write(Map(row));
                written++;
            }
            return written;
        }, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("operations", "list.exported") { Details = new { list = "events", format, count, filters = query.Filters, text = query.Text } }, ct);
    }

    private static async Task<Row> FindAsync(DbSession session, string id) =>
        await session.FirstAsync<Row>("SELECT * FROM operational_events WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();

    private static EventItem Map(Row row) => new()
    {
        Id = row.Id, At = row.At, Source = row.Source, Type = row.Type, Severity = EnumText.Parse<EventSeverity>(row.Severity), Message = new LocalizedText($"event.{row.Type}", WindfangJson.Read<Dictionary<string, object?>>(row.Args)),
        Error = WindfangJson.Read<ErrorInfo>(row.Error), Detail = row.Detail, Subject = row.SubjectType is null ? null : new EventSubject(row.SubjectType, row.SubjectId, row.SubjectName ?? ""), Actor = PrincipalRef.FromColumn(row.Actor),
        Status = EnumText.Parse<EventStatus>(row.Status), ResolvedAt = row.ResolvedAt, ResolvedBy = PrincipalRef.FromColumn(row.ResolvedBy), ResolvedComment = row.ResolvedComment,
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public DateTimeOffset At { get; set; }
        public string Source { get; set; } = "";
        public string Type { get; set; } = "";
        public string Severity { get; set; } = "";
        public string? Error { get; set; }
        public string Args { get; set; } = "{}";
        public string? Detail { get; set; }
        public string? SubjectType { get; set; }
        public string? SubjectId { get; set; }
        public string? SubjectName { get; set; }
        public string? Actor { get; set; }
        public string Status { get; set; } = "closed";
        public DateTimeOffset? ResolvedAt { get; set; }
        public string? ResolvedBy { get; set; }
        public string? ResolvedComment { get; set; }
    }
}

/// <summary>Kürzt Texte fremder Herkunft auf die Länge einer Spalte.</summary>
internal static class TextLimit
{
    /// <summary>Höchstens <paramref name="max"/> Zeichen, ohne Nullzeichen und ohne halbe Ersatzzeichenpaare.</summary>
    public static string? Cut(string? text, int max)
    {
        if (text is null) return null;
        if (text.Contains('\0')) text = text.Replace("\0", "", StringComparison.Ordinal);
        if (text.Length <= max) return text;
        var end = char.IsHighSurrogate(text[max - 2]) ? max - 2 : max - 1;
        return text[..end] + "…";
    }
}
