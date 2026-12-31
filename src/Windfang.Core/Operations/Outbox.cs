// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Weckt den Versand, sobald etwas eingereiht ist; ohne Signal sieht er im Takt nach.</summary>
internal sealed class OutboxSignal
{
    private readonly SemaphoreSlim _mails = new(0, 1);
    private readonly SemaphoreSlim _webhooks = new(0, 1);

    public void Wake()
    {
        foreach (var signal in (SemaphoreSlim[])[_mails, _webhooks])
        {
            try
            {
                signal.Release();
            }
            catch (SemaphoreFullException)
            {
                // ist schon geweckt
            }
        }
    }

    public Task WaitAsync(bool mails, TimeSpan poll, CancellationToken ct) => (mails ? _mails : _webhooks).WaitAsync(poll, ct);
}

/// <summary>
/// Stellt Mails und Webhooks zu. Jede Art läuft unter eigenem Alleinrecht und unabhängig von der anderen, damit ein hängender Mailserver keinen
/// Webhook aufhält. Zugestellt wird mindestens einmal: Stirbt der Server zwischen Annahme und Vermerk, geht eine Nachricht doppelt hinaus.
/// </summary>
internal sealed class Outbox(
    Db db, ISettings settings, IPrincipalDirectory principals, SmtpSender smtp, WebhookSender webhooks, ITexts texts, ILeases leases, IEventHub events, Clock clock, ILogger<Outbox> log)
{
    /// <summary>Wartezeit nach dem n-ten Fehlschlag; danach ist Schluss. Zusammen gut zwei Tage.</summary>
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromHours(24),
    ];

    private const int Batch = 50;

    /// <summary>Später setzt niemand einen Versuch an; steht es doch da, ging die Uhr vor, und er ist jetzt fällig.</summary>
    private DateTimeOffset Latest => clock.Ahead + Delays[^1];

    /// <summary>Nächster Versuch nach <paramref name="attempts"/> Fehlschlägen oder <c>null</c>.</summary>
    internal static TimeSpan? DelayAfter(int attempts) => attempts <= Delays.Length ? Delays[attempts - 1] : null;

    /// <summary>Löst neue Mails in Empfänger auf und versucht alle fälligen Zustellungen.</summary>
    public async Task MailsAsync(CancellationToken ct)
    {
        if (await db.ReadAsync(r => r.ScalarAsync<long>(
            "SELECT COUNT(*) FROM (SELECT id FROM mails WHERE expanded = 0 UNION ALL SELECT id FROM mail_deliveries WHERE status = 'pending' AND (next_at <= @now OR next_at > @latest)) open_mails", new { now = clock.Now, latest = Latest }), ct) == 0) return;
        await using var lease = await leases.TryAcquireAsync("operations.outbox.mail", ct);
        if (lease is null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        ct = linked.Token;
        var mail = await settings.GetAsync<MailSettings>(ct);
        var general = await settings.GetAsync<GeneralSettings>(ct);
        while (await ExpandAsync(mail, general, ct)) { }
        while (mail.IsConfigured)
        {
            var due = await db.ReadAsync(r => r.QueryAsync<DeliveryRow>(
                "SELECT d.*, m.at, m.kind FROM mail_deliveries d JOIN mails m ON m.id = d.mail_id WHERE d.status = 'pending' AND (d.next_at <= @now OR d.next_at > @latest) ORDER BY d.next_at, d.id LIMIT @limit", new { now = clock.Now, latest = Latest, limit = Batch }), ct);
            if (due.Count == 0) return;
            if (!await SendAsync(due, mail, general, ct)) return;
        }
        if (!mail.IsConfigured)
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE mail_deliveries SET status = 'notDelivered', finished_at = @now, error = @error WHERE status = 'pending'",
                new { now = clock.Now, error = WindfangJson.Write(MailErrors.NotConfigured.Error().ToInfo()) }), ct);
        }
    }

    /// <summary>Versucht alle fälligen Webhooks.</summary>
    public async Task WebhooksAsync(CancellationToken ct)
    {
        const string Due = "SELECT d.*, w.url, w.secret, w.enabled FROM webhook_deliveries d LEFT JOIN webhooks w ON w.id = d.webhook_id WHERE d.status = 'pending' AND (d.next_at <= @now OR d.next_at > @latest) ORDER BY d.next_at, d.id LIMIT @limit";
        if ((await db.ReadAsync(r => r.QueryAsync<WebhookRow>(Due, new { now = clock.Now, latest = Latest, limit = 1 }), ct)).Count == 0) return;
        await using var lease = await leases.TryAcquireAsync("operations.outbox.webhook", ct);
        if (lease is null) return;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Lost);
        while (await db.ReadAsync(r => r.QueryAsync<WebhookRow>(Due, new { now = clock.Now, latest = Latest, limit = Batch }), linked.Token) is { Count: > 0 } due)
        {
            // Je Ziel nacheinander, die Ziele nebeneinander: Ein langsames hält die anderen nicht auf, und die Reihenfolge bleibt.
            await Task.WhenAll(due.GroupBy(d => d.WebhookId).Select(async target =>
            {
                foreach (var row in target)
                {
                    var error = await webhooks.SendAsync(row, linked.Token);
                    await FinishAsync("webhook_deliveries", row.Id, row.Attempts, error?.Error, error?.Permanent ?? false, linked.Token);
                    events.Publish("alerts", new { alert = row.AlertId });
                }
            }));
        }
    }

    private async Task<bool> ExpandAsync(MailSettings mail, GeneralSettings general, CancellationToken ct)
    {
        var mails = await db.ReadAsync(r => r.QueryAsync<MailRow>("SELECT * FROM mails WHERE expanded = 0 ORDER BY id LIMIT @limit", new { limit = Batch }), ct);
        foreach (var row in mails)
        {
            var recipients = await ResolveAsync(WindfangJson.Read<List<MailRecipient>>(row.Recipients) ?? [], general.DefaultLanguage, ct);
            await db.WriteAsync(async tx =>
            {
                if (await tx.ExecuteAsync("UPDATE mails SET expanded = 1 WHERE id = @Id AND expanded = 0", new { row.Id }) == 0) return;
                foreach (var recipient in recipients)
                {
                    var error = recipient.Address is null ? MailErrors.NoAddress.With(("name", recipient.Name)) : mail.IsConfigured ? null : MailErrors.NotConfigured.Error();
                    await tx.ExecuteAsync(
                        """
                        INSERT INTO mail_deliveries (id, mail_id, recipient, address, language, subject, status, attempts, next_at, finished_at, error)
                        VALUES (@id, @mail, @Name, @Address, @Language, @subject, @status, 0, @now, @finished, @error)
                        """,
                        new
                        {
                            id = Ids.New(clock.Now), mail = row.Id, recipient.Name, recipient.Address, recipient.Language, subject = TextLimit.Cut(SubjectOf(row, recipient.Language, general), 500), now = clock.Now,
                            status = EnumText.Of(error is null ? DeliveryStatus.Pending : DeliveryStatus.NotDelivered), finished = error is null ? (DateTimeOffset?)null : clock.Now,
                            error = error is null ? null : WindfangJson.Write(error.ToInfo()),
                        });
                }
            }, ct);
            Announce(row);
        }
        return mails.Count == Batch;
    }

    /// <summary>Verschickt über eine Verbindung; <c>false</c>, wenn der Server nicht will und der Rest warten muss.</summary>
    private async Task<bool> SendAsync(IReadOnlyList<DeliveryRow> due, MailSettings mail, GeneralSettings general, CancellationToken ct)
    {
        MailKit.Net.Smtp.SmtpClient? client = null;
        try
        {
            foreach (var row in due)
            {
                var message = await db.ReadAsync(r => r.FirstAsync<MailRow>("SELECT * FROM mails WHERE id = @MailId", new { row.MailId }), ct);
                if (message is null) continue;
                MailFailure? failure = null;
                try
                {
                    client ??= await smtp.ConnectAsync(mail, ct);
                    await client.SendAsync(new MailKit.SendRequest(Compose(message, row, mail, general)), ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    failure = SmtpSender.Explain(ex);
                    log.LogWarning("Mail {Id} ({Kind}) nicht zugestellt, Versuch {Attempt}: {Code} {Detail}", row.Id, message.Kind, row.Attempts + 1, failure.Error.Code, failure.Error.Args.GetValueOrDefault("detail"));
                    client?.Dispose();
                    client = null;
                }
                await FinishAsync("mail_deliveries", row.Id, row.Attempts, failure?.Error, failure is not null && (failure.Permanent || message.Once), ct);
                if (failure is null) await ForgetAsync(row.MailId, ct);
                Announce(message);
                if (failure is { Connection: true }) return false;
            }
            if (client is not null) await client.DisconnectAsync(true, ct);
            return true;
        }
        catch (Exception ex) when (ex is IOException or MailKit.ProtocolException)
        {
            return true; // nur der Abschied ist misslungen
        }
        finally
        {
            client?.Dispose();
        }
    }

    private Task FinishAsync(string table, string id, int attempts, ApiException? error, bool permanent, CancellationToken ct)
    {
        var delay = error is null || permanent ? null : DelayAfter(attempts + 1);
        var status = error is null ? DeliveryStatus.Sent : delay is null ? DeliveryStatus.Failed : DeliveryStatus.Pending;
        return db.WriteAsync(tx => tx.ExecuteAsync(
            $"UPDATE {table} SET status = @status, attempts = attempts + 1, next_at = @next, finished_at = @finished, error = @error WHERE id = @id",
            new { status = EnumText.Of(status), next = clock.Now + (delay ?? TimeSpan.Zero), finished = delay is null ? clock.Now : (DateTimeOffset?)null, error = error is null ? null : WindfangJson.Write(error.ToInfo()), id }), ct);
    }

    /// <summary>Löscht den Inhalt, sobald alle Empfänger ihn haben: Er kann Persönliches enthalten und wird nicht mehr gebraucht.</summary>
    private Task ForgetAsync(string mailId, CancellationToken ct) => db.WriteAsync(tx => tx.ExecuteAsync(
        "UPDATE mails SET args = '{}', body = NULL, subject = NULL WHERE id = @mailId AND NOT EXISTS (SELECT 1 FROM mail_deliveries d WHERE d.mail_id = @mailId AND d.status <> 'sent')", new { mailId }), ct);

    private MimeKit.MimeMessage Compose(MailRow mail, DeliveryRow row, MailSettings settings, GeneralSettings general)
    {
        var args = ArgsOf(mail, general);
        var body = mail.Body ?? (mail.BodyKey is null ? "" : TextArgs.Get(texts, row.Language, mail.BodyKey, args, general.Zone()));
        return SmtpSender.Compose(settings, general.InstanceName, mail.SenderName, row.Recipient, row.Address!, row.Language, row.Subject, body, LinkOf(general, mail.Link, EnumText.Parse<Side>(mail.LinkSide)), texts.Get(row.Language, "mail.open"),
            texts.Get(row.Language, "mail.footer", new Dictionary<string, object?> { ["server"] = general.InstanceName }), MailService.MessageIdOf(row.Id, settings));
    }

    private string SubjectOf(MailRow mail, string language, GeneralSettings general) =>
        MailService.Label(texts, language, general) + SmtpSender.SingleLine(mail.Subject ?? (mail.SubjectKey is null ? "" : TextArgs.Get(texts, language, mail.SubjectKey, ArgsOf(mail, general), general.Zone())));

    private static Dictionary<string, object?> ArgsOf(MailRow mail, GeneralSettings general)
    {
        var args = WindfangJson.Read<Dictionary<string, object?>>(mail.Args) ?? [];
        args.TryAdd("server", general.InstanceName);
        return args;
    }

    /// <summary>Verweis in die Oberfläche einer Seite; ohne deren öffentliche Adresse keiner.</summary>
    public static Uri? LinkOf(GeneralSettings general, string? link, Side side = Side.Management) =>
        string.IsNullOrEmpty(link) || !Uri.TryCreate(general.UrlOf(side)?.TrimEnd('/') + "/", UriKind.Absolute, out var root) || root.Scheme is not ("https" or "http") || !Uri.TryCreate(root, link.TrimStart('/'), out var address) || address.Host != root.Host ? null : address;

    private async Task<IReadOnlyList<Recipient>> ResolveAsync(IReadOnlyList<MailRecipient> to, string language, CancellationToken ct)
    {
        var found = new List<Recipient>();
        var people = await principals.GetAsync([.. to.SelectMany(r => new[] { r.UserId, r.GroupId }).OfType<string>()], ct);
        foreach (var recipient in to)
        {
            if (recipient.Address is { } address) found.Add(new Recipient(address, address, language));
            else if (recipient.UserId is { } user && people.TryGetValue(user, out var person) && person.Active) found.Add(Of(person));
            else if (recipient.GroupId is { } group && people.TryGetValue(group, out var team))
            {
                if (!string.IsNullOrEmpty(team.Email)) found.Add(Of(team));
                else found.AddRange((await principals.UsersInGroupsAsync([group], ct)).Select(Of));
            }
            else if (recipient.RoleId is { } role) found.AddRange((await principals.UsersInRolesAsync([role], ct)).Select(Of));
        }
        // Wer über mehrere Wege genannt ist, bekommt eine Mail; niemand Erreichbares ist selbst eine Meldung wert.
        var unique = found.GroupBy(r => r.Address?.ToUpperInvariant() ?? "\n" + r.Name).Select(g => g.First()).ToList();
        return unique.Count > 0 ? unique : [new Recipient("", null, language)];

        Recipient Of(PrincipalInfo info) => new(info.Name, string.IsNullOrWhiteSpace(info.Email) ? null : info.Email.Trim(), info.Language ?? language);
    }

    private void Announce(MailRow mail)
    {
        events.Publish("mails", new { mail = mail.Id });
        if (mail.AlertId is { } alert) events.Publish("alerts", new { alert });
    }

    private sealed record Recipient(string Name, string? Address, string Language);

    private sealed class MailRow
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Recipients { get; set; } = "[]";
        public string? SubjectKey { get; set; }
        public string? BodyKey { get; set; }
        public string Args { get; set; } = "{}";
        public string? Subject { get; set; }
        public string? Body { get; set; }
        public string? Link { get; set; }
        public string LinkSide { get; set; } = "";
        public string? SenderName { get; set; }
        public bool Once { get; set; }
        public string? AlertId { get; set; }
    }
}

/// <summary>Hält die beiden Versandschleifen am Laufen.</summary>
internal sealed class OutboxWorker(Outbox outbox, OutboxSignal signal, ILogger<OutboxWorker> log) : BackgroundService
{
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(10);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(LoopAsync(true, outbox.MailsAsync, stoppingToken), LoopAsync(false, outbox.WebhooksAsync, stoppingToken));

    private async Task LoopAsync(bool mails, Func<CancellationToken, Task> run, CancellationToken stopping)
    {
        await Task.Yield();
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await run(stopping);
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                log.LogWarning("Versand unterbrochen, nächster Versuch in Kürze: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await signal.WaitAsync(mails, Poll, stopping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}

/// <summary>Löscht alte Ereignisse, Mails, Alarme und abgelaufene Wiederholsperren nach den Fristen aus <c>operations.retention</c>.</summary>
internal sealed class MessageCleanupTask(Db db, ISettings settings, Clock clock) : IScheduledTask
{
    public string Name => "operations.messages.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var now = clock.Now;
        await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM alert_states WHERE active = 0 AND sent_at < @before", new { before = now.AddDays(-30) }), ct);
        var keep = await settings.GetAsync<RetentionSettings>(ct);
        if (keep.EventsDays > 0)
        {
            var old = now.AddDays(-keep.EventsDays);
            while (await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM operational_events WHERE id IN (SELECT id FROM operational_events WHERE at < @old LIMIT 500)", new { old }), ct) > 0) { }
        }
        if (keep.MessagesDays == 0) return;
        var before = now.AddDays(-keep.MessagesDays);
        while (await db.WriteAsync(tx => tx.ExecuteAsync(
            "DELETE FROM mails WHERE id IN (SELECT m.id FROM mails m WHERE m.at < @before AND NOT EXISTS (SELECT 1 FROM mail_deliveries d WHERE d.mail_id = m.id AND d.status = 'pending') LIMIT 500)", new { before }), ct) > 0) { }
        while (await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM alerts WHERE id IN (SELECT id FROM alerts WHERE at < @before LIMIT 500)", new { before }), ct) > 0) { }
    }
}

/// <summary>Nach dem Zurückspielen einer Sicherung geht nichts hinaus, was damals noch wartete: Es ist längst zugestellt oder überholt.</summary>
internal sealed class MessageRestoreCleanup(Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var args = new { now = clock.Now, error = WindfangJson.Write(new ErrorInfo("", "mail.stoppedByRestore")) };
        await tx.ExecuteAsync("UPDATE mails SET expanded = 1 WHERE expanded = 0");
        await tx.ExecuteAsync("UPDATE mail_deliveries SET status = 'notDelivered', finished_at = @now, error = @error WHERE status = 'pending'", args);
        await tx.ExecuteAsync("UPDATE webhook_deliveries SET status = 'notDelivered', finished_at = @now, error = @error WHERE status = 'pending'", args);
        await tx.ExecuteAsync("DELETE FROM alert_states");
    }
}
