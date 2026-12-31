// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>
/// Ereignisse, Mailwarteschlange, Webhooks und Alarme. Eine Mail wird erst beim Versand in Zustellungen je Empfänger aufgelöst; ihr Inhalt wird gelöscht, sobald
/// alle zugestellt sind. <c>alert_states</c> hält je Regel und Anlass die Wiederholsperre und ob ein Zustand noch andauert.
/// </summary>
public sealed class M002Messages() : Migration("operations", 2, "messages", """
    CREATE TABLE mails (
        id          TEXT    NOT NULL PRIMARY KEY,
        at          BIGINT  NOT NULL,
        kind        TEXT    NOT NULL,
        recipients  TEXT    NOT NULL,
        subject_key TEXT,
        body_key    TEXT,
        args        TEXT    NOT NULL,
        subject     TEXT,
        body        TEXT,
        link        TEXT,
        link_side   TEXT    NOT NULL,
        sender_name TEXT,
        dedupe      TEXT,
        once        INTEGER NOT NULL,
        expanded    INTEGER NOT NULL,
        alert_id    TEXT
    );
    CREATE UNIQUE INDEX ux_mails_dedupe ON mails (dedupe);
    CREATE INDEX ix_mails_expanded ON mails (expanded, id);
    CREATE INDEX ix_mails_alert ON mails (alert_id);
    CREATE INDEX ix_mails_at ON mails (at);

    CREATE TABLE mail_deliveries (
        id          TEXT    NOT NULL PRIMARY KEY,
        mail_id     TEXT    NOT NULL REFERENCES mails (id) ON DELETE CASCADE,
        recipient   TEXT    NOT NULL,
        address     TEXT,
        language    TEXT    NOT NULL,
        subject     TEXT    NOT NULL,
        status      TEXT    NOT NULL,
        attempts    INTEGER NOT NULL,
        next_at     BIGINT  NOT NULL,
        finished_at BIGINT,
        error       TEXT
    );
    CREATE INDEX ix_mail_deliveries_mail ON mail_deliveries (mail_id);
    CREATE INDEX ix_mail_deliveries_due ON mail_deliveries (status, next_at);

    CREATE TABLE webhooks (
        id         TEXT    NOT NULL PRIMARY KEY,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        url        TEXT    NOT NULL,
        secret     TEXT    NOT NULL,
        enabled    INTEGER NOT NULL,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_webhooks_name_key ON webhooks (name_key);

    CREATE TABLE operational_events (
        id               TEXT    NOT NULL PRIMARY KEY,
        at               BIGINT  NOT NULL,
        source           TEXT    NOT NULL,
        type             TEXT    NOT NULL,
        severity         TEXT    NOT NULL,
        error            TEXT,
        args             TEXT    NOT NULL,
        detail           TEXT,
        subject_type     TEXT,
        subject_id       TEXT,
        subject_name     TEXT,
        actor            TEXT,
        condition_key    TEXT,
        status           TEXT    NOT NULL,
        resolved_at      BIGINT,
        resolved_by      TEXT,
        resolved_comment TEXT
    );
    CREATE INDEX ix_operational_events_at ON operational_events (at, id);
    CREATE INDEX ix_operational_events_status ON operational_events (status, at);
    CREATE INDEX ix_operational_events_subject ON operational_events (subject_type, subject_id);
    CREATE INDEX ix_operational_events_condition ON operational_events (condition_key, status);

    CREATE TABLE alert_rules (
        id         TEXT    NOT NULL PRIMARY KEY,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        enabled    INTEGER NOT NULL,
        definition TEXT    NOT NULL,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_alert_rules_name_key ON alert_rules (name_key);

    CREATE TABLE alert_states (
        rule_id    TEXT    NOT NULL REFERENCES alert_rules (id) ON DELETE CASCADE,
        key        TEXT    NOT NULL,
        active     INTEGER NOT NULL,
        sent_at    BIGINT  NOT NULL,
        suppressed INTEGER NOT NULL,
        context    TEXT    NOT NULL,
        PRIMARY KEY (rule_id, key)
    );

    CREATE TABLE alerts (
        id         TEXT    NOT NULL PRIMARY KEY,
        at         BIGINT  NOT NULL,
        rule_id    TEXT    NOT NULL,
        rule_name  TEXT    NOT NULL,
        kind       TEXT    NOT NULL,
        cause      TEXT    NOT NULL,
        severity   TEXT    NOT NULL,
        context    TEXT    NOT NULL,
        event_id   TEXT,
        suppressed INTEGER NOT NULL
    );
    CREATE INDEX ix_alerts_at ON alerts (at, id);
    CREATE INDEX ix_alerts_event ON alerts (event_id);

    CREATE TABLE webhook_deliveries (
        id          TEXT    NOT NULL PRIMARY KEY,
        alert_id    TEXT    NOT NULL REFERENCES alerts (id) ON DELETE CASCADE,
        webhook_id  TEXT    NOT NULL,
        name        TEXT    NOT NULL,
        payload     TEXT    NOT NULL,
        status      TEXT    NOT NULL,
        attempts    INTEGER NOT NULL,
        next_at     BIGINT  NOT NULL,
        finished_at BIGINT,
        error       TEXT
    );
    CREATE INDEX ix_webhook_deliveries_alert ON webhook_deliveries (alert_id);
    CREATE INDEX ix_webhook_deliveries_due ON webhook_deliveries (status, next_at);
    """);

/// <summary>Stand einer Zustellung.</summary>
public enum DeliveryStatus
{
    /// <summary>Wartet auf den (nächsten) Versuch.</summary>
    Pending,

    /// <summary>Vom Mailserver oder Ziel angenommen.</summary>
    Sent,

    /// <summary>Endgültig gescheitert.</summary>
    Failed,

    /// <summary>Nicht versucht: kein Mailserver eingerichtet oder keine Adresse bekannt.</summary>
    NotDelivered,
}

/// <summary>Anmeldung der Dienste für Ereignisse, Mail und Alarme.</summary>
internal static class MessagesRegistration
{
    public static void AddMessages(this IServiceCollection services)
    {
        services.AddSingleton<EventLog>();
        services.AddSingleton<IEventLog>(sp => sp.GetRequiredService<EventLog>());
        services.AddSingleton<EventHistory>();
        services.AddSingleton<OutboxSignal>();
        services.AddSingleton<MailQueue>();
        services.AddSingleton<IMailQueue>(sp => sp.GetRequiredService<MailQueue>());
        services.AddSingleton<SmtpSender>();
        services.AddSingleton<MailService>();
        services.AddSingleton<Outbox>();
        services.AddHostedService<OutboxWorker>();
        services.AddSingleton<WebhookService>();
        services.AddSingleton<WebhookSender>();
        services.AddSecretColumn("webhooks", "secret");
        services.AddSingleton<AlertEngine>();
        services.AddSingleton<IEventSink>(sp => sp.GetRequiredService<AlertEngine>());
        services.AddSingleton<AlertRules>();
        services.AddSingleton<AlertHistory>();
        services.AddScheduledTask<AlertWatchTask>();
        services.AddScheduledTask<MessageCleanupTask>();
        services.AddRestoreCleanup<MessageRestoreCleanup>();
        services.AddEventTopic("alerts", Permissions.OperationsAlertsView);
        services.AddEventTopic(EventLog.Topic, Permissions.OperationsAlertsView);
        services.AddEventTopic("mails", Permissions.OperationsMail);
        services.AddSettings(new SettingsSection<RetentionSettings>("operations.retention", Permissions.OperationsSettings)
            .Integer(s => s.EventsDays, 0, 3650, "days")
            .Integer(s => s.MessagesDays, 0, 3650, "days"));
        services.AddSettings(new SettingsSection<MailSettings>("operations.mail", Permissions.OperationsMail)
            .Text(s => s.Host, required: false, max: 253)
            .Integer(s => s.Port, 1, 65535)
            .Choice(s => s.Security)
            .Text(s => s.UserName, required: false, max: 320)
            .Secret(s => s.Password)
            .Email(s => s.SenderAddress)
            .Text(s => s.SenderName, required: false, max: 100)
            .Validate((s, v) => MailSettings.Check(s, v))
            .ValidateChange(MailSettings.CheckChange));
    }
}
