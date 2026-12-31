// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Verschlüsselung der Verbindung zum Mailserver.</summary>
public enum MailSecurity
{
    /// <summary>Unverschlüsselt beginnen, dann zwingend auf TLS umschalten (üblich an Port 587).</summary>
    StartTls,

    /// <summary>Von Anfang an TLS (üblich an Port 465).</summary>
    Tls,

    /// <summary>Unverschlüsselt; nur für einen Mailserver im eigenen Netz.</summary>
    None,
}

/// <summary>Mailserver und Absender (Einstellung <c>operations.mail</c>).</summary>
public sealed record MailSettings
{
    /// <summary>Mailserver; leer = kein Versand.</summary>
    public string? Host { get; init; }

    /// <summary>Port.</summary>
    public int Port { get; init; } = 587;

    /// <summary>Verschlüsselung.</summary>
    public MailSecurity Security { get; init; } = MailSecurity.StartTls;

    /// <summary>Anmeldename; leer = ohne Anmeldung.</summary>
    public string? UserName { get; init; }

    /// <summary>Kennwort.</summary>
    public string? Password { get; init; }

    /// <summary>Absenderadresse.</summary>
    public string? SenderAddress { get; init; }

    /// <summary>Absendername; leer = Name der Installation.</summary>
    public string? SenderName { get; init; }

    /// <summary>Es kann gesendet werden.</summary>
    internal bool IsConfigured => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(SenderAddress);

    /// <summary>Prüfung über mehrere Felder, gemeinsam für Speichern und Testmail.</summary>
    internal static void Check(MailSettings settings, Validation validation)
    {
        if (string.IsNullOrWhiteSpace(settings.Host)) return;
        if (Uri.CheckHostName(settings.Host.Trim()) == UriHostNameType.Unknown) validation.Add("host", "mail.hostInvalid");
        if (string.IsNullOrWhiteSpace(settings.SenderAddress)) validation.Add("senderAddress", "common.required");
        // Ein Kennwort geht nie unverschlüsselt über das Netz; auf dem eigenen Rechner gibt es keins.
        if (settings.Security == MailSecurity.None && !string.IsNullOrEmpty(settings.UserName) && !IsLocal(settings.Host.Trim())) validation.Add("security", "mail.passwordNeedsEncryption");
    }

    /// <summary>
    /// Das gespeicherte Kennwort gilt nur für Server, Port und Anmeldename, zu denen es eingegeben wurde, und nie schwächer verschlüsselt. Sonst
    /// ließe es sich mit einem eigenen Server abfangen. Gemeinsame Regel für Speichern und Testmail.
    /// </summary>
    internal static bool KeepsPassword(MailSettings stored, MailSettings next) =>
        string.Equals(stored.Host?.Trim(), next.Host?.Trim(), StringComparison.OrdinalIgnoreCase) && stored.Port == next.Port && stored.UserName?.Trim() == next.UserName?.Trim()
        && (next.Security != MailSecurity.None || stored.Security == MailSecurity.None);

    /// <summary>Verlangt das Kennwort noch einmal, wenn es sonst an ein neues Ziel ginge. Ohne Server oder Anmeldename wird es nicht benutzt.</summary>
    internal static void CheckChange(MailSettings before, MailSettings after, IReadOnlySet<string> given, Validation validation)
    {
        if (before.Password is null || given.Contains("password") || string.IsNullOrWhiteSpace(after.Host) || string.IsNullOrWhiteSpace(after.UserName)) return;
        if (!KeepsPassword(before, after)) validation.Add("password", "mail.passwordAgain");
    }

    private static bool IsLocal(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
}

/// <summary>Fehler beim Mailversand (7100–7109); <c>detail</c> ist die Antwort des Mailservers.</summary>
public static class MailErrors
{
    /// <summary>Kein Mailserver eingerichtet.</summary>
    public static readonly ErrorCode NotConfigured = new(409, "WFG-7100", "mail.notConfigured");

    /// <summary>Name des Mailservers nicht auflösbar.</summary>
    public static readonly ErrorCode HostUnknown = new(502, "WFG-7101", "mail.hostUnknown");

    /// <summary>Keine Verbindung.</summary>
    public static readonly ErrorCode ConnectFailed = new(502, "WFG-7102", "mail.connectFailed");

    /// <summary>Verschlüsselung gescheitert: Zertifikat nicht gültig oder STARTTLS nicht angeboten.</summary>
    public static readonly ErrorCode TlsFailed = new(502, "WFG-7103", "mail.tlsFailed");

    /// <summary>Anmeldung abgelehnt.</summary>
    public static readonly ErrorCode SignInFailed = new(502, "WFG-7104", "mail.signInFailed");

    /// <summary>Absender abgelehnt.</summary>
    public static readonly ErrorCode SenderRefused = new(502, "WFG-7105", "mail.senderRefused");

    /// <summary>Empfänger abgelehnt.</summary>
    public static readonly ErrorCode RecipientRefused = new(502, "WFG-7106", "mail.recipientRefused");

    /// <summary>Nachricht abgelehnt oder Gespräch mit dem Server abgebrochen.</summary>
    public static readonly ErrorCode Refused = new(502, "WFG-7107", "mail.refused");

    /// <summary>Für den Empfänger ist keine Adresse bekannt.</summary>
    public static readonly ErrorCode NoAddress = new(409, "WFG-7108", "mail.noAddress");

    /// <summary>Der Inhalt ist nicht mehr vorhanden, ein erneuter Versand nicht möglich.</summary>
    public static readonly ErrorCode NothingToRetry = new(409, "WFG-7109", "mail.nothingToRetry");
}

/// <summary>Fehlschlag einer Zustellung.</summary>
/// <param name="Error">Grund.</param>
/// <param name="Permanent">Eine Wiederholung hilft nicht.</param>
/// <param name="Connection">Betrifft den Server, nicht diese eine Mail.</param>
internal sealed record MailFailure(ApiException Error, bool Permanent, bool Connection);

/// <summary>Spricht mit dem Mailserver und nennt bei Fehlern die genaue Stufe.</summary>
internal sealed class SmtpSender(WindfangOptions options)
{
    private const int TimeoutMs = 20_000;

    /// <summary>Verbindet und meldet an; das Zertifikat des Servers wird immer geprüft.</summary>
    public async Task<SmtpClient> ConnectAsync(MailSettings settings, CancellationToken ct)
    {
        // Sperrlisten holt sonst niemand im Haus; in abgeschotteten Netzen scheiterte daran jede Mail.
        var client = new SmtpClient { Timeout = TimeoutMs, CheckCertificateRevocation = false };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeoutMs);
            options.RequireReachable(settings.Host!.Trim());
            await client.ConnectAsync(settings.Host!.Trim(), settings.Port, settings.Security switch
            {
                MailSecurity.Tls => SecureSocketOptions.SslOnConnect,
                MailSecurity.StartTls => SecureSocketOptions.StartTls,
                _ => SecureSocketOptions.None,
            }, limit.Token);
            if (!string.IsNullOrEmpty(settings.UserName)) await client.AuthenticateAsync(Encoding.UTF8, settings.UserName, settings.Password ?? "", limit.Token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Ordnet eine Ausnahme ihrer Stufe zu.</summary>
    public static MailFailure Explain(Exception exception)
    {
        MailFailure Failure(ErrorCode code, bool permanent = false, bool connection = true) => new(code.With(("detail", TextLimit.Cut(exception.Message.Trim(), 500))), permanent, connection);
        return exception switch
        {
            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } => Failure(MailErrors.HostUnknown),
            SslHandshakeException or System.Security.Authentication.AuthenticationException or NotSupportedException => Failure(MailErrors.TlsFailed),
            MailKit.Security.AuthenticationException or SaslException => Failure(MailErrors.SignInFailed),
            SocketException or TimeoutException or OperationCanceledException => Failure(MailErrors.ConnectFailed),
            SmtpCommandException command => command.ErrorCode switch
            {
                SmtpErrorCode.SenderNotAccepted => Failure(MailErrors.SenderRefused, connection: false),
                SmtpErrorCode.RecipientNotAccepted => Failure(MailErrors.RecipientRefused, (int)command.StatusCode >= 500, connection: false),
                _ => Failure(MailErrors.Refused, (int)command.StatusCode >= 500, connection: false),
            },
            IOException => Failure(MailErrors.ConnectFailed),
            _ => Failure(MailErrors.Refused),
        };
    }

    /// <summary>Baut die Nachricht: reiner Text und eine schlichte HTML-Fassung mit maskiertem Inhalt.</summary>
    public static MimeMessage Compose(MailSettings settings, string instance, string? senderName, string recipient, string address, string language, string subject, string body, Uri? link, string linkText, string footer, string messageId)
    {
        var message = new MimeMessage { Subject = SingleLine(subject), MessageId = messageId };
        message.From.Add(new MailboxAddress(SingleLine(senderName ?? (string.IsNullOrWhiteSpace(settings.SenderName) ? instance : settings.SenderName)), settings.SenderAddress!.Trim()));
        message.To.Add(new MailboxAddress(recipient == address ? null : SingleLine(recipient), address));
        message.Headers.Add("Auto-Submitted", "auto-generated"); // keine Abwesenheitsantworten
        message.Headers.Add("Content-Language", language);
        var text = new StringBuilder(body.ReplaceLineEndings("\n"));
        if (link is not null) text.Append("\n\n").Append(linkText).Append(":\n").Append(link);
        text.Append("\n\n-- \n").Append(footer).Append('\n');
        var html = new StringBuilder("<!doctype html><html lang=\"").Append(WebUtility.HtmlEncode(language)).Append("\"><head><meta charset=\"utf-8\"><title>").Append(WebUtility.HtmlEncode(SingleLine(subject)))
            .Append("</title></head><body style=\"font-family:system-ui,'Segoe UI',Arial,sans-serif;font-size:15px;line-height:1.5;color:#1c2126\">");
        foreach (var paragraph in body.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            html.Append("<p>").Append(string.Join("<br>", paragraph.Split('\n').Select(WebUtility.HtmlEncode))).Append("</p>");
        }
        if (link is not null) html.Append("<p><a href=\"").Append(WebUtility.HtmlEncode(link.ToString())).Append("\">").Append(WebUtility.HtmlEncode(linkText)).Append("</a></p>");
        html.Append("<p style=\"color:#5b6670;font-size:13px\">").Append(WebUtility.HtmlEncode(footer)).Append("</p></body></html>");
        message.Body = new BodyBuilder { TextBody = text.ToString(), HtmlBody = html.ToString() }.ToMessageBody();
        return message;
    }

    /// <summary>Entfernt Umbrüche und Steuerzeichen: Ein eingesetzter Wert darf keine weitere Kopfzeile beginnen.</summary>
    public static string SingleLine(string text) => string.Join(' ', new string([.. text.Select(c => char.IsControl(c) ? ' ' : c)]).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}

/// <summary>Nimmt Mails in der Transaktion ihres Anlasses an.</summary>
internal sealed class MailQueue(ISettings settings, Clock clock, OutboxSignal signal) : IMailQueue
{
    public Task<string> EnqueueAsync(DbTx tx, MailMessage message) => EnqueueAsync(tx, message, null);

    public async Task<string> EnqueueAsync(DbTx tx, MailMessage message, string? alertId)
    {
        var now = clock.Now;
        var id = Ids.New(now);
        var dedupe = message.DeduplicationKey is null ? null : $"{now.UtcDateTime:yyyy-MM-dd}|{message.DeduplicationKey}";
        var added = await tx.ExecuteAsync(
            """
            INSERT INTO mails (id, at, kind, recipients, subject_key, body_key, args, subject, body, link, link_side, sender_name, dedupe, once, expanded, alert_id)
            VALUES (@id, @now, @Kind, @recipients, @SubjectKey, @BodyKey, @args, @Subject, @Body, @Link, @linkSide, @SenderName, @dedupe, @Immediate, 0, @alertId)
            ON CONFLICT (dedupe) DO NOTHING
            """,
            new
            {
                id, now, message.Kind, recipients = WindfangJson.Write(message.To), message.SubjectKey, message.BodyKey, args = WindfangJson.Write(message.Args), message.Subject, message.Body, message.Link, linkSide = EnumText.Of(message.LinkSide),
                message.SenderName, dedupe, message.Immediate, alertId,
            });
        if (added == 0) return await tx.ScalarAsync<string>("SELECT id FROM mails WHERE dedupe = @dedupe", new { dedupe }) ?? id;
        tx.AfterCommit(signal.Wake);
        return id;
    }

    public async Task<bool> IsConfiguredAsync(CancellationToken ct = default) => (await settings.GetAsync<MailSettings>(ct)).IsConfigured;
}

/// <summary>Eintrag des Mailverlaufs: eine Mail an einen Empfänger.</summary>
public sealed record MailItem
{
    /// <summary>Kennung der Zustellung.</summary>
    public required string Id { get; init; }

    /// <summary>Eingereiht.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Anlass.</summary>
    public required string Kind { get; init; }

    /// <summary>Empfänger.</summary>
    public required string Recipient { get; init; }

    /// <summary>Adresse.</summary>
    public string? Address { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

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

/// <summary>Testmail: gerade eingegebene Werte, noch nicht gespeichert.</summary>
public sealed record MailTest
{
    /// <summary>Empfängeradresse.</summary>
    public required string To { get; init; }

    /// <summary>Mailserver.</summary>
    public string? Host { get; init; }

    /// <summary>Port.</summary>
    public int Port { get; init; } = 587;

    /// <summary>Verschlüsselung.</summary>
    public MailSecurity Security { get; init; }

    /// <summary>Anmeldename.</summary>
    public string? UserName { get; init; }

    /// <summary>Kennwort; <c>null</c> = das gespeicherte, aber nur für denselben Server und Anmeldenamen.</summary>
    public string? Password { get; init; }

    /// <summary>Absenderadresse.</summary>
    public string? SenderAddress { get; init; }

    /// <summary>Absendername.</summary>
    public string? SenderName { get; init; }
}

/// <summary>Mailverlauf, erneuter Versand und Testmail.</summary>
internal sealed class MailService(Db db, ISettings settings, SmtpSender smtp, ITexts texts, IAuditLog audit, OutboxSignal signal, Clock clock)
{
    private static readonly ListDefinition Deliveries = new ListDefinition("d.*, m.at, m.kind", "mail_deliveries d JOIN mails m ON m.id = d.mail_id", "d.id")
        .Time("at", "m.at").Token("status", "d.status", sortable: false).Token("kind", "m.kind", sortable: false).Text("recipient", "d.recipient").Text("address", "d.address").Text("subject", "d.subject")
        .Search("d.recipient", "COALESCE(d.address, '')", "d.subject", "m.kind").DefaultSort("-at").CountUpTo(10_000);

    private readonly Throttle _tests = new(clock, TimeSpan.FromMinutes(10));

    public async Task<Page<MailItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsMail);
        return (await db.ReadAsync(r => Deliveries.PageAsync<DeliveryRow>(r, query), ct)).Select(d => d.ToItem());
    }

    /// <summary>Stellt eine gescheiterte Mail noch einmal an.</summary>
    public Task RetryAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsMail);
        return db.WriteAsync(async tx =>
        {
            var row = await tx.FirstAsync<DeliveryRow>("SELECT d.*, m.at, m.kind FROM mail_deliveries d JOIN mails m ON m.id = d.mail_id WHERE d.id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
            if (row.Status is not ("failed" or "notDelivered") || row.Address is null) throw MailErrors.NothingToRetry.Error();
            await tx.ExecuteAsync("UPDATE mail_deliveries SET status = 'pending', attempts = 0, next_at = @now, finished_at = NULL, error = NULL WHERE id = @id", new { now = clock.Now, id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "mail.retried") { Target = new AuditTarget("mail", id, row.Subject) });
            tx.AfterCommit(signal.Wake);
        }, ct);
    }

    /// <summary>Sendet sofort mit den übergebenen Werten und wirft bei einem Fehlschlag den Fehler der betreffenden Stufe.</summary>
    public async Task TestAsync(IAccess access, MailTest input, string language, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsMail);
        var stored = await settings.GetAsync<MailSettings>(ct);
        var checks = new Validation();
        var to = checks.Required("to", input.To, 254);
        if (to.Length > 0 && !MailAddressText.IsValid(to)) checks.Add("to", "common.emailInvalid");
        var password = input.Password;
        if (password is null && !string.IsNullOrEmpty(input.UserName))
        {
            if (MailSettings.KeepsPassword(stored, new MailSettings { Host = input.Host, Port = input.Port, Security = input.Security, UserName = input.UserName })) password = stored.Password;
            else if (stored.Password is not null || input.Security != MailSecurity.None) checks.Add("password", "mail.passwordAgain");
        }
        var candidate = new MailSettings
        {
            Host = checks.Required("host", input.Host, 253), Port = (int)checks.Range("port", input.Port, 1, 65535), Security = input.Security, UserName = checks.Text("userName", input.UserName, 320), Password = password,
            SenderAddress = checks.Email("senderAddress", input.SenderAddress), SenderName = checks.Text("senderName", input.SenderName, 100),
        };
        if (checks.Ok) MailSettings.Check(candidate, checks);
        checks.ThrowIfInvalid();
        _tests.Enter(access.Actor.Id ?? "", 10);

        var general = await settings.GetAsync<GeneralSettings>(ct);
        MailFailure? failure = null;
        try
        {
            using var client = await smtp.ConnectAsync(candidate, ct);
            await client.SendAsync(new MailKit.SendRequest(SmtpSender.Compose(candidate, general.InstanceName, null, to, to, language, Label(texts, language, general) + texts.Get(language, "mail.test.subject", new Dictionary<string, object?> { ["server"] = general.InstanceName }),
                texts.Get(language, "mail.test.body", new Dictionary<string, object?> { ["server"] = general.InstanceName }), null, "", texts.Get(language, "mail.footer", new Dictionary<string, object?> { ["server"] = general.InstanceName }),
                MessageIdOf(Ids.New(), candidate))), ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failure = SmtpSender.Explain(ex);
        }
        await audit.WriteAsync(access.Actor, new AuditEntry("operations", "mail.tested") { Success = failure is null, Details = new { host = candidate.Host, recipient = to, error = failure?.Error.Code } }, ct);
        if (failure is not null) throw failure.Error;
    }

    /// <summary>Kennzeichen vor dem Betreff: Eine Mail vom Testserver darf niemand für eine echte halten.</summary>
    internal static string Label(ITexts texts, string language, GeneralSettings general) => general.EnvironmentLabel(texts, language) is { } label ? $"[{SmtpSender.SingleLine(label)}] " : "";

    /// <summary>Gleichbleibende Nachrichtenkennung: Stellt der Server nach einem Abbruch doppelt zu, erkennen Mailprogramme das.</summary>
    public static string MessageIdOf(string id, MailSettings settings) => $"{id}@{settings.SenderAddress!.Trim().Split('@')[^1]}";
}

/// <summary>Zeile von <c>mail_deliveries</c> mit Angaben der Mail.</summary>
internal sealed class DeliveryRow
{
    public string Id { get; set; } = "";
    public string MailId { get; set; } = "";
    public string Recipient { get; set; } = "";
    public string? Address { get; set; }
    public string Language { get; set; } = "en";
    public string Subject { get; set; } = "";
    public string Status { get; set; } = "";
    public int Attempts { get; set; }
    public DateTimeOffset NextAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset At { get; set; }
    public string Kind { get; set; } = "";

    public MailItem ToItem() => new()
    {
        Id = Id, At = At, Kind = Kind, Recipient = Recipient, Address = Address, Subject = Subject, Status = EnumText.Parse<DeliveryStatus>(Status), Attempts = Attempts,
        NextAt = Status == "pending" ? NextAt : null, FinishedAt = FinishedAt, Error = WindfangJson.Read<ErrorInfo>(Error),
    };
}
