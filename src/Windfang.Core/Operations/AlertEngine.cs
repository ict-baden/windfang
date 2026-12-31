// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>Art eines Alarms.</summary>
public enum AlertKind
{
    /// <summary>Etwas ist geschehen.</summary>
    Alert,

    /// <summary>Entwarnung.</summary>
    Recovery,

    /// <summary>Probe.</summary>
    Test,
}

/// <summary>Auslöser eines Alarms.</summary>
public enum AlertCause
{
    /// <summary>Ereignis.</summary>
    Event,

    /// <summary>Aufgabe gescheitert.</summary>
    Task,

    /// <summary>Speicherplatz knapp.</summary>
    Storage,
}

/// <summary>Eingeschaltete Regel.</summary>
internal sealed record ActiveRule(string Id, string Name, AlertDefinition Definition);

/// <summary>
/// Angaben zum Anlass, wie sie in Texte, Verlauf und Webhook eingehen. <see cref="Message"/> ist ein Text aus Schlüssel und Werten, damit jeder
/// Empfänger ihn in seiner Sprache bekommt.
/// </summary>
internal sealed record AlertContext
{
    public required AlertCause Cause { get; init; }
    public required LocalizedText Message { get; init; }
    public required EventSeverity Severity { get; init; }
    public required DateTimeOffset At { get; init; }
    public string? EventId { get; init; }
    public string? Type { get; init; }
    public string? Source { get; init; }
    public ErrorInfo? Error { get; init; }
    public string? Detail { get; init; }
    public EventSubject? Subject { get; init; }
    public string? User { get; init; }
}

/// <summary>
/// Leitet aus Ereignissen und Zuständen Alarme ab. Läuft in der Transaktion des Anlasses und reiht nur ein. Was beim Versand geschieht, wird
/// nirgends als Ereignis gemeldet – sonst löste ein ausgefallener Mailserver Alarm über Alarm aus.
/// </summary>
internal sealed class AlertEngine(ISettings settings, MailQueue mails, OutboxSignal signal, ITexts texts, IEventHub events, Clock clock) : IEventSink
{
    /// <summary>Platzhalter für Betreff und Text.</summary>
    public static readonly IReadOnlyList<string> Placeholders =
        ["message", "detail", "code", "type", "severity", "time", "source", "subject", "user", "suppressed", "rule", "server", "link"];

    public static async Task<IReadOnlyList<ActiveRule>> RulesAsync(DbSession session) =>
        [.. (await session.QueryAsync<RuleRow>("SELECT id, name, definition FROM alert_rules WHERE enabled = 1 ORDER BY id")).Select(r => new ActiveRule(r.Id, r.Name, WindfangJson.Read<AlertDefinition>(r.Definition)!))];

    public async Task HandleAsync(DbTx tx, string eventId, OperationalEvent entry)
    {
        var rules = await RulesAsync(tx);
        if (rules.Count == 0) return;
        var context = new AlertContext
        {
            Cause = entry.Type == "task.failed" ? AlertCause.Task : AlertCause.Event, Message = new LocalizedText($"event.{entry.Type}", entry.Args), Severity = entry.Severity, At = entry.OccurredAt ?? clock.Now, EventId = eventId,
            Type = entry.Type, Source = entry.Source, Error = entry.Error, Detail = entry.Detail, Subject = entry.Subject, User = entry.Actor?.Name,
        };
        var key = entry.ConditionKey is { } condition ? $"condition:{condition}" : $"event:{entry.Type}|{entry.Subject?.Id ?? entry.Subject?.Name}";
        foreach (var rule in rules)
        {
            if (entry.Resolved) await ResolveAsync(tx, rule, key, context.At);
            else if (Matches(rule.Definition, entry)) await RaiseAsync(tx, rule, key, context, holds: entry.ConditionKey is not null);
        }
    }

    /// <summary>
    /// Meldet einen Anlass, wenn die Wiederholsperre es zulässt; sonst wird nur gezählt. Bei <paramref name="once"/> kommt nichts mehr, solange der
    /// Zustand andauert.
    /// </summary>
    public async Task RaiseAsync(DbTx tx, ActiveRule rule, string key, AlertContext context, bool holds, bool once = false)
    {
        var now = clock.Now;
        var args = new { rule = rule.Id, key, now, ahead = clock.Ahead, before = now.AddMinutes(-rule.Definition.CooldownMinutes), active = holds, context = WindfangJson.Write(context) };
        // Erst anlegen, dann mit Bedingung ändern: Von zwei gleichzeitigen Anlässen meldet so genau einer.
        await tx.ExecuteAsync("INSERT INTO alert_states (rule_id, key, active, sent_at, suppressed, context) VALUES (@rule, @key, 0, 0, 0, @context) ON CONFLICT DO NOTHING", args);
        var suppressed = await tx.ScalarAsync<int>("SELECT suppressed FROM alert_states WHERE rule_id = @rule AND key = @key", args);
        var due = await tx.ExecuteAsync(
            $"UPDATE alert_states SET active = @active, sent_at = @now, suppressed = 0, context = @context WHERE rule_id = @rule AND key = @key AND (sent_at <= @before OR sent_at > @ahead){(once ? " AND active = 0" : "")}", args);
        if (due == 1) await SendAsync(tx, rule, AlertKind.Alert, context, suppressed);
        else if (!once) await tx.ExecuteAsync("UPDATE alert_states SET suppressed = suppressed + 1, active = @active WHERE rule_id = @rule AND key = @key", args);
    }

    /// <summary>Beendet einen Zustand; meldet Entwarnung, wenn er gemeldet worden war und die Regel es will.</summary>
    public async Task ResolveAsync(DbTx tx, ActiveRule rule, string key, DateTimeOffset at)
    {
        var state = await tx.FirstAsync<StateRow>("SELECT * FROM alert_states WHERE rule_id = @rule AND key = @key AND active = 1", new { rule = rule.Id, key });
        if (state is null || await tx.ExecuteAsync("UPDATE alert_states SET active = 0, suppressed = 0 WHERE rule_id = @rule AND key = @key AND active = 1", new { rule = rule.Id, key }) == 0 || !rule.Definition.Recovery) return;
        var context = WindfangJson.Read<AlertContext>(state.Context)!;
        await SendAsync(tx, rule, AlertKind.Recovery, context with { Message = new LocalizedText("alerts.recovered", new Dictionary<string, object?> { ["message"] = context.Message }), Severity = EventSeverity.Info, At = at, Error = null, Detail = null }, 0);
    }

    public Task<string> TestAsync(DbTx tx, ActiveRule rule, Actor actor) => SendAsync(tx, rule, AlertKind.Test, new AlertContext
    {
        Cause = AlertCause.Event, Message = new LocalizedText("alerts.sample.message"), Severity = EventSeverity.Error, At = clock.Now, Type = "task.failed", Source = "operations", Detail = "Sample 0x01",
        Error = new ErrorInfo("WFG-0000", "alerts.sample.message"), Subject = new EventSubject("scanner", null, "ClamAV"), User = actor.DisplayName,
    }, 0);

    private async Task<string> SendAsync(DbTx tx, ActiveRule rule, AlertKind kind, AlertContext context, int suppressed)
    {
        var now = clock.Now;
        var id = Ids.New(now);
        await tx.ExecuteAsync(
            """
            INSERT INTO alerts (id, at, rule_id, rule_name, kind, cause, severity, context, event_id, suppressed)
            VALUES (@id, @now, @Id2, @Name, @kind, @cause, @severity, @context, @EventId, @suppressed)
            """,
            new
            {
                id, now, Id2 = rule.Id, rule.Name, kind = EnumText.Of(kind), cause = EnumText.Of(context.Cause), severity = EnumText.Of(context.Severity), context = WindfangJson.Write(context), context.EventId, suppressed,
            });
        var general = await settings.GetAsync<GeneralSettings>(tx);
        var link = context.EventId is { } eventId ? $"#/verwaltung/ereignisse/{eventId}" : $"#/verwaltung/alarmverlauf/{id}";
        var args = ArgsOf(rule, kind, context, suppressed, general, Outbox.LinkOf(general, link)?.ToString());
        var definition = rule.Definition;
        if (definition.Recipients.Count > 0)
        {
            await mails.EnqueueAsync(tx, new MailMessage
            {
                Kind = "alert", To = definition.Recipients, Args = args, Link = definition.Body?.Contains("{link}", StringComparison.Ordinal) == true ? null : link, SenderName = definition.SenderName, SubjectKey = $"alerts.mail.subject.{EnumText.Of(kind)}", BodyKey = "alerts.mail.body",
                Subject = definition.Subject is null ? null : Prefix(kind, general) + SmtpSender.SingleLine(Fill(definition.Subject, args, general)), Body = definition.Body is null ? null : Fill(definition.Body, args, general),
            }, id);
        }
        foreach (var webhook in await tx.QueryAsync<WebhookName>("SELECT id, name FROM webhooks WHERE id {IN ids} AND enabled = 1 ORDER BY name_key", new { ids = JsonList.Of(definition.WebhookIds) }))
        {
            await tx.ExecuteAsync("INSERT INTO webhook_deliveries (id, alert_id, webhook_id, name, payload, status, attempts, next_at) VALUES (@delivery, @id, @webhook, @Name, @payload, 'pending', 0, @now)",
                new { delivery = Ids.New(now), id, webhook = webhook.Id, webhook.Name, payload = Payload(id, rule, kind, context, suppressed, general, link), now });
        }
        tx.AfterCommit(signal.Wake);
        events.PublishAfter(tx, "alerts", new { alert = id });
        return id;
    }

    /// <summary>Kennzeichnet Probe und Entwarnung auch dann, wenn der Betreff selbst geschrieben ist.</summary>
    private string Prefix(AlertKind kind, GeneralSettings general) => kind == AlertKind.Alert ? "" : $"[{texts.Get(general.DefaultLanguage, $"alerts.kind.{EnumText.Of(kind)}")}] ";

    private static Dictionary<string, object?> ArgsOf(ActiveRule rule, AlertKind kind, AlertContext context, int suppressed, GeneralSettings general, string? link)
    {
        var values = new Dictionary<string, object?>
        {
            ["message"] = context.Message, ["detail"] = context.Detail, ["code"] = context.Error?.Code, ["type"] = context.Type, ["severity"] = new LocalizedText($"events.severity.{EnumText.Of(context.Severity)}"),
            ["time"] = new { time = context.At }, ["source"] = context.Source is null ? null : new LocalizedText($"audit.area.{context.Source}"), ["subject"] = context.Subject?.Name,
            ["user"] = context.User, ["suppressed"] = suppressed, ["rule"] = rule.Name, ["server"] = general.InstanceName, ["link"] = link,
        };
        object? Line(string name, object? value) => value is null or "" ? null : new { key = $"alerts.mail.{name}", args = new { value } };
        values["lines"] = new
        {
            lines = new[]
            {
                context.Error is { } error && kind == AlertKind.Alert ? Line("error", new LocalizedText(error.Key, error.Args)) : null, Line("detail", context.Detail), Line("time", values["time"]), Line("subject", context.Subject?.Name),
                suppressed > 0 ? Line("suppressed", suppressed) : null, Line("rule", rule.Name),
            }.OfType<object>(),
        };
        return values;
    }

    /// <summary>Setzt Platzhalter in selbst geschriebene Texte ein, in der Sprache des Servers; Leeres wird „–“.</summary>
    private string Fill(string template, Dictionary<string, object?> args, GeneralSettings general) => AlertRules.PlaceholderPattern().Replace(template, match =>
        args.TryGetValue(match.Groups[1].Value, out var value) ? TextArgs.Text(texts, general.DefaultLanguage, value, general.Zone()) : match.Value);

    /// <summary>Inhalt des Webhooks. Ohne Namen von Personen: Das Ziel steht oft außer Haus.</summary>
    private string Payload(string id, ActiveRule rule, AlertKind kind, AlertContext context, int suppressed, GeneralSettings general, string link) => WindfangJson.Write(new
    {
        id, kind, rule = new NamedRef(rule.Id, rule.Name), server = general.InstanceName, environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor), at = context.At, cause = context.Cause, severity = context.Severity, type = context.Type, source = context.Source,
        message = TextArgs.Text(texts, general.DefaultLanguage, context.Message, general.Zone()), context.Detail, context.Error, context.Subject, suppressed,
        @event = context.EventId, link = Outbox.LinkOf(general, link)?.ToString(),
    });

    private static bool Matches(AlertDefinition rule, OperationalEvent entry) =>
        (rule.TaskFailed && entry.Type == "task.failed")
        || (rule.Events is { } trigger && entry.Severity >= trigger.MinSeverity && (trigger.Types.Count == 0 || trigger.Types.Contains(entry.Type)) && (trigger.Sources.Count == 0 || trigger.Sources.Contains(entry.Source)));

    internal sealed class StateRow
    {
        public string RuleId { get; set; } = "";
        public string Key { get; set; } = "";
        public bool Active { get; set; }
        public string Context { get; set; } = "";
    }

    private sealed class RuleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Definition { get; set; } = "";
    }

    private sealed class WebhookName
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
    }
}

/// <summary>Sieht jede Minute nach Zuständen, die erst mit der Zeit zum Alarm werden: ein voller Datenträger.</summary>
internal sealed class AlertWatchTask(Db db, AlertEngine engine, DataFolder folder, Clock clock) : IScheduledTask
{
    private const string Storage = "storage:";

    public string Name => "operations.alerts.watch";

    public TimeSpan Interval => TimeSpan.FromMinutes(1);

    /// <summary>Freier Platz am Datenordner; Tests setzen einen eigenen Wert.</summary>
    internal Func<long?> FreeBytes { get; set; } = () => FoundationNotices.FreeBytes(folder.Root);

    public async Task RunAsync(CancellationToken ct)
    {
        var rules = (await db.ReadAsync(AlertEngine.RulesAsync, ct)).Where(r => r.Definition.StorageBelowGigabytes is not null).ToList();
        if (rules.Count == 0) return;
        var now = clock.Now;
        var free = FreeBytes();
        foreach (var rule in rules)
        {
            var limit = rule.Definition.StorageBelowGigabytes!.Value;
            await db.WriteAsync(tx => free < limit * 1024L * 1024 * 1024
                ? engine.RaiseAsync(tx, rule, Storage, new AlertContext
                {
                    Cause = AlertCause.Storage, Severity = EventSeverity.Critical, At = now, Source = "operations",
                    Message = new LocalizedText("alerts.message.storage", new Dictionary<string, object?> { ["megabytes"] = free.Value / 1024 / 1024 }),
                }, holds: true, once: true)
                : engine.ResolveAsync(tx, rule, Storage, now), ct);
        }
    }
}
