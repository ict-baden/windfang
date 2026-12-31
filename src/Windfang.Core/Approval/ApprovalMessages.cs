// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>
/// Nachrichten rund um die Freigabe. Eingereiht wird in der Transaktion des Anlasses, verschickt danach. Jede Mail führt auf die Seite, auf der ihr Empfänger etwas tun kann.
/// </summary>
/// <remarks>Öffentlich, damit das Modul <c>inspection</c> die Prüfer benachrichtigen kann (<see cref="HeldAsync"/>), wenn es eine Sendung inhaltlich anhält.</remarks>
public sealed class ApprovalMessages
{
    private readonly ApprovalPeers _peers;
    private readonly IRouteRights _rights;
    private readonly IAccessFactory _accesses;
    private readonly IMailQueue _mails;
    private readonly ISettings _settings;
    private readonly Clock _clock;

    internal ApprovalMessages(ApprovalPeers peers, IRouteRights rights, IAccessFactory accesses, IMailQueue mails, ISettings settings, Clock clock) =>
        (_peers, _rights, _accesses, _mails, _settings, _clock) = (peers, rights, accesses, mails, settings, clock);

    /// <summary>Eine Sendung ist inhaltlich angehalten: Wer an der Strecke prüft, erfährt es. Lässt die Strecke keine Ausnahmen zu, geschieht nichts.</summary>
    public async Task HeldAsync(DbTx tx, string shipmentId)
    {
        if (await ApprovalCase.LoadAsync(tx, _peers, shipmentId) is not { Route.AllowUnchecked: true } c) return;
        foreach (var (side, people) in await DecidersAsync(tx, c, RouteRight.Inspect, null))
        {
            await SendAsync(tx, new MailMessage { Kind = "shipmentHeld", To = people, SubjectKey = "approval.mail.held.subject", BodyKey = "approval.mail.held.body", Args = Args(c), Link = Link(c), LinkSide = side, DeduplicationKey = $"held:{c.Shipment.Id}:{c.Shipment.Version}" });
        }
    }

    /// <summary>Eine Sendung wartet auf Freigabe.</summary>
    internal async Task WaitingAsync(DbTx tx, ApprovalCase c)
    {
        foreach (var (side, people) in await DecidersAsync(tx, c, RouteRight.Approve, c.Route.OwnAllowed ? null : c.Shipment.Sender.Id))
        {
            await SendAsync(tx, new MailMessage { Kind = "shipmentWaiting", To = people, SubjectKey = "approval.mail.waiting.subject", BodyKey = "approval.mail.waiting.body", Args = Args(c), Link = Link(c), LinkSide = side, DeduplicationKey = $"waiting:{c.Shipment.Id}:{c.Shipment.Version}" });
        }
    }

    /// <summary>Notfreigabe: an alle Freigeber, auch ohne eingerichteten Mailserver. Dann steht im Mailverlauf, dass sie niemanden erreicht hat.</summary>
    internal async Task EmergencyAsync(DbTx tx, ApprovalCase c, Actor person, string reason)
    {
        foreach (var (side, people) in await DecidersAsync(tx, c, RouteRight.Approve, person.UserId))
        {
            await _mails.EnqueueAsync(tx, new MailMessage { Kind = "emergencyRelease", To = people, SubjectKey = "approval.mail.emergency.subject", BodyKey = "approval.mail.emergency.body", Args = Args(c, ("person", person.DisplayName), ("reason", reason)), Link = Link(c), LinkSide = side });
        }
    }

    /// <summary>Ein Mensch hat freigegeben: der Absender erfährt es, und wer abholt.</summary>
    internal async Task ReadyAsync(DbTx tx, ApprovalCase c, Actor person)
    {
        if (await SenderAsync(tx, c, person) is { } sender)
        {
            await SendAsync(tx, new MailMessage { Kind = "shipmentReady", To = [sender], SubjectKey = "approval.mail.approved.subject", BodyKey = "approval.mail.approved.body", Args = Args(c, ("person", person.DisplayName)), Link = $"#/sendungen/{c.Shipment.Id}", LinkSide = c.Route.From });
        }
        var collectors = Recipients(await _rights.HoldersAsync(tx, c.Route.Id, RouteRight.Collect), person.UserId);
        if (collectors.Count > 0) await SendAsync(tx, new MailMessage { Kind = "shipmentReady", To = collectors, SubjectKey = "approval.mail.ready.subject", BodyKey = "approval.mail.ready.body", Args = Args(c), Link = "#/abholen", LinkSide = c.Route.To });
    }

    /// <summary>Abgelehnt: der Absender erfährt es mit der Begründung.</summary>
    internal async Task DeclinedAsync(DbTx tx, ApprovalCase c, Actor person, string reason)
    {
        if (await SenderAsync(tx, c, person) is not { } sender) return;
        await SendAsync(tx, new MailMessage { Kind = "shipmentDeclined", To = [sender], SubjectKey = "approval.mail.declined.subject", BodyKey = "approval.mail.declined.body", Args = Args(c, ("person", person.DisplayName), ("reason", reason)), Link = $"#/sendungen/{c.Shipment.Id}", LinkSide = c.Route.From });
    }

    /// <summary>Neue Vertretung: die vertretende Person erfährt, von wann bis wann.</summary>
    internal Task DeputyAsync(DbTx tx, PrincipalRef person, string deputyId, DateTimeOffset from, DateTimeOffset until, Side side) => SendAsync(tx, new MailMessage
    {
        Kind = "deputy", To = [new MailRecipient { UserId = deputyId }], SubjectKey = "approval.mail.deputy.subject", BodyKey = "approval.mail.deputy.body",
        Args = new Dictionary<string, object?> { ["person"] = person.Name, ["from"] = new { time = Times.Format(from) }, ["until"] = new { time = Times.Format(until) } }, Link = "#/freigeben", LinkSide = side,
    });

    /// <summary>
    /// Wer an der Strecke entscheiden kann, nach der Seite, auf der er es tut; beim Freigeben samt laufender Vertretungen. Im Zweifel die Anlagenseite, dort geht es immer.
    /// </summary>
    private async Task<IReadOnlyList<(Side Side, IReadOnlyList<MailRecipient> People)>> DecidersAsync(DbTx tx, ApprovalCase c, RouteRight right, string? except)
    {
        var people = (await _rights.HoldersAsync(tx, c.Route.Id, right)).ToDictionary(p => p.Id, StringComparer.Ordinal);
        if (right == RouteRight.Approve && people.Count > 0)
        {
            var deputies = await tx.QueryAsync<Person>(
                """
                SELECT DISTINCT u.id, u.display_name, u.email FROM approval_deputies d JOIN security_users u ON u.id = d.deputy_id
                WHERE d.person_id {IN people} AND d.starts_at <= @now AND d.ends_at > @now AND u.status = 'active'
                """, new { people = JsonList.Of(people.Keys), now = _clock.Now });
            foreach (var deputy in deputies) people.TryAdd(deputy.Id, new PrincipalInfo(deputy.Id, ActorKind.User, deputy.DisplayName, null, deputy.Email, true));
        }
        var office = new List<PrincipalInfo>();
        var plant = new List<PrincipalInfo>();
        foreach (var person in people.Values)
        {
            var decidesInPlant = !c.Route.OfficeDecides || (await _accesses.ForAsync(tx, new PrincipalRef(person.Id, person.Name, ActorKind.User), Side.Plant))?.HasOnRoute(c.Route.Id, right) == true;
            (decidesInPlant ? plant : office).Add(person);
        }
        return [.. new[] { (Side.Plant, Recipients(plant, except)), (Side.Office, Recipients(office, except)) }.Where(g => g.Item2.Count > 0)];
    }

    /// <summary>Ohne den Handelnden selbst und ohne alle, die keine Adresse haben.</summary>
    private static IReadOnlyList<MailRecipient> Recipients(IEnumerable<PrincipalInfo> people, string? except) => [.. people.Where(p => p.Id != except && !string.IsNullOrEmpty(p.Email)).Select(p => new MailRecipient { UserId = p.Id })];

    private static async Task<MailRecipient?> SenderAsync(DbTx tx, ApprovalCase c, Actor person)
    {
        if (c.Shipment.Sender is not { Kind: ActorKind.User, Id: { } id } || id == person.UserId) return null;
        return await tx.ScalarAsync<string>("SELECT email FROM security_users WHERE id = @id AND status = 'active'", new { id }) is { Length: > 0 } ? new MailRecipient { UserId = id } : null;
    }

    private async Task SendAsync(DbTx tx, MailMessage message)
    {
        // Ohne Mailserver sammelte sich im Mailverlauf nur, was nie ankam.
        if ((await _settings.GetAsync<MailSettings>(tx)).IsConfigured) await _mails.EnqueueAsync(tx, message);
    }

    private static string Link(ApprovalCase c) => $"#/freigeben/{c.Shipment.Id}";

    private static Dictionary<string, object?> Args(ApprovalCase c, params ReadOnlySpan<(string Name, object? Value)> more)
    {
        var args = new Dictionary<string, object?>
        {
            ["number"] = c.Shipment.Number, ["subject"] = c.Shipment.Subject, ["purpose"] = c.Shipment.Purpose, ["sender"] = c.Shipment.Sender.Name, ["route"] = c.Route.Name, ["count"] = c.Files.Count,
        };
        foreach (var (name, value) in more) args[name] = value;
        return args;
    }

    private sealed class Person
    {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Email { get; set; }
    }
}
