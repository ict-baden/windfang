// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;

namespace Windfang.Core.Shipments;

/// <summary>Betriebsereignisse des Moduls, höchstens eines je Vorgang; sonst löste derselbe Fund zwei Alarme aus. Texte: <c>event.&lt;Art&gt;</c> und <c>events.type.&lt;Art&gt;</c>.</summary>
internal static class ShipmentEvents
{
    /// <summary>Inhaltlich angehalten: Jemand muss entscheiden.</summary>
    public const string Held = "shipment.held";

    /// <summary>Fund eines Scanners vor der Freigabe.</summary>
    public const string Threat = "shipment.threat";

    /// <summary>Regelverstoß vor der Freigabe.</summary>
    public const string Rejected = "shipment.rejected";

    /// <summary>Fund in etwas, das bereitlag oder aus dem schon jemand etwas abgeholt hat, gleich was dazwischen geschah.</summary>
    public const string LateFinding = "shipment.lateFinding";

    /// <summary>Alle.</summary>
    public static IReadOnlyList<string> All { get; } = [Held, Threat, Rejected, LateFinding];
}

/// <summary>
/// Sagt den Beteiligten, was mit einer Sendung geschehen ist: per Mail über die Warteschlange des Fundaments und als Betriebsereignis, aus dem Verwalter Alarme machen können. Alle Mails zu
/// Sendungen entstehen hier und nur hier. Je Vorgang bekommt jeder höchstens eine: Wer mehrere Rollen hat, bekommt die, bei der er etwas tun kann. Wer selbst gehandelt hat, bekommt keine.
/// </summary>
internal sealed class ShipmentNotifier(IMailQueue mails, IEventLog log, ISettings settings, IRouteRights rights, IAccessFactory accesses, Clock clock)
{
    /// <summary>So viele Dateien nennt eine Mail beim Namen.</summary>
    private const int MaxNames = 5;

    /// <summary>Reiht alles in der Transaktion des Übergangs ein. Ob eine geprüfte Sendung auf jemanden wartet, weiß erst das Modul <c>approval</c>; es ruft dann <see cref="WaitingAsync"/>.</summary>
    public async Task MovedAsync(DbTx tx, ShipmentInfo before, ShipmentInfo after, RouteInfo? route, Actor actor)
    {
        // Der vorige Zustand allein genügt nicht: Wer nur einen Teil geholt hat, hat ihn auch dann, wenn die Sendung danach noch einmal wartete, angehalten war oder neu geprüft wurde
        var late = after.State == ShipmentState.Rejected && (before.State is ShipmentState.Available or ShipmentState.Collected || await HasLeftAsync(tx, after));
        var content = after is { State: ShipmentState.Held, StateReason.Hold: HoldKind.Content };
        var type = late ? ShipmentEvents.LateFinding : content ? ShipmentEvents.Held : after.State != ShipmentState.Rejected ? null
            : after.StateReason?.Key == Judgement.ThreatReason ? ShipmentEvents.Threat : ShipmentEvents.Rejected;
        if (type is not null)
        {
            await log.AppendAsync(tx, new OperationalEvent("shipments", type, late ? EventSeverity.Critical : EventSeverity.Warning)
            {
                Args = new Dictionary<string, object?> { ["number"] = after.Number, ["route"] = route?.Name ?? "", ["reason"] = new LocalizedText(after.StateReason!.Key, after.StateReason.Args) }, Actor = actor.ToRef(), Subject = new EventSubject("shipment", after.Id, after.Number),
            });
        }
        if (route is null) return;

        var letters = new Letters(tx, after, route, actor.Id);
        switch (after.State)
        {
            case ShipmentState.Available:
                if (after.StateReason?.Key == ApprovalStates.Emergency) await ToDecidersAsync(letters, "emergency", RouteRight.Approve);
                await SendAsync(letters, "available", route.To, Ids(await rights.HoldersAsync(tx, route.Id, RouteRight.Collect)), "#/abholen");
                await SendAsync(letters, "released", route.From, letters.Sender);
                break;
            case ShipmentState.Held when content:
                await ToDecidersAsync(letters, "decide", RouteRight.Inspect);
                await SendAsync(letters, "held", route.From, letters.Sender);
                break;
            case ShipmentState.Rejected when late:
                await SendAsync(letters, "lateFinding", route.To, await CollectorsAsync(tx, after, route));
                await SendAsync(letters, "lateFinding", route.From, letters.Sender);
                await ToDecidersAsync(letters, "lateFinding", RouteRight.Approve);
                break;
            case ShipmentState.Expired when after.StateReason?.Key == ShipmentReasons.ContentMissing:
                await SendAsync(letters, "lost", route.From, letters.Sender);
                break;
            case ShipmentState.Rejected or ShipmentState.Declined or ShipmentState.Recalled or ShipmentState.Expired:
                await SendAsync(letters, EnumText.Of(after.State), route.From, letters.Sender);
                break;
        }
    }

    /// <summary>Eine geprüfte Sendung wartet auf einen Menschen. Der Absender gehört nur dazu, wenn er sie selbst freigeben darf.</summary>
    public async Task WaitingAsync(DbTx tx, ShipmentInfo shipment, RouteInfo route)
    {
        var letters = new Letters(tx, shipment, route, null);
        if (!route.OwnAllowed) letters.Told.UnionWith(letters.Sender);
        await ToDecidersAsync(letters, "waiting", RouteRight.Approve);
    }

    /// <summary>
    /// Alle, die an der Strecke entscheiden können, jeder mit einem Verweis auf die Seite, auf der er es tut; beim Freigeben samt laufender Vertretungen. Im Zweifel die Anlagenseite, dort geht es immer.
    /// </summary>
    private async Task ToDecidersAsync(Letters letters, string about, RouteRight right)
    {
        var (tx, route) = (letters.Tx, letters.Route);
        var people = (await rights.HoldersAsync(tx, route.Id, right)).ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        if (right == RouteRight.Approve && people.Count > 0)
        {
            var deputies = await tx.QueryAsync<Person>(
                """
                SELECT DISTINCT u.id, u.display_name FROM approval_deputies d JOIN security_users u ON u.id = d.deputy_id
                WHERE d.person_id {IN people} AND d.starts_at <= @now AND d.ends_at > @now AND u.status = 'active'
                """, new { people = JsonList.Of(people.Keys), now = clock.Now });
            foreach (var deputy in deputies) people.TryAdd(deputy.Id, deputy.DisplayName);
        }
        var office = new List<string>();
        var plant = new List<string>();
        foreach (var (id, name) in people)
        {
            var decidesInPlant = !route.OfficeDecides || (await accesses.ForAsync(tx, new PrincipalRef(id, name, ActorKind.User), Side.Plant))?.HasOnRoute(route.Id, right) == true;
            (decidesInPlant ? plant : office).Add(id);
        }
        var link = about == "lateFinding" ? null : "#/freigeben/" + letters.Shipment.Id;
        await SendAsync(letters, about, Side.Plant, plant, link);
        await SendAsync(letters, about, Side.Office, office, link);
    }

    /// <summary>Es hat schon jemand begonnen, etwas daraus abzuholen.</summary>
    private static async Task<bool> HasLeftAsync(DbTx tx, ShipmentInfo shipment) => await tx.ScalarAsync<long>("SELECT COUNT(*) FROM pickups WHERE shipment_id = @Id", new { shipment.Id }) > 0;

    /// <summary>Wer die Dateien hat. Hat ein Programm abgeholt, weiß der Server nicht, wer mit ihnen arbeitet: Dann sind es alle, die an der Strecke abholen dürfen.</summary>
    private async Task<IEnumerable<string>> CollectorsAsync(DbTx tx, ShipmentInfo shipment, RouteInfo route)
    {
        var people = await tx.QueryAsync<string>("SELECT DISTINCT actor_id FROM pickups WHERE shipment_id = @Id AND actor LIKE 'user|%'", new { shipment.Id });
        var byProgram = await tx.ScalarAsync<long>("SELECT COUNT(*) FROM pickups WHERE shipment_id = @Id AND actor LIKE 'apiClient|%'", new { shipment.Id }) > 0;
        return byProgram ? people.Concat(Ids(await rights.HoldersAsync(tx, route.Id, RouteRight.Collect))) : people;
    }

    private async Task SendAsync(Letters letters, string about, Side side, IEnumerable<string> to, string? link = null)
    {
        var emergency = about == "emergency";
        // Ohne Mailserver sammelte sich im Mailverlauf nur, was nie ankam. Bei einer Notfreigabe soll genau das dort stehen.
        if (!emergency && !(await settings.GetAsync<MailSettings>(letters.Tx)).IsConfigured) return;
        var wanted = to.Where(p => !letters.Told.Contains(p)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) return;
        var people = await letters.Tx.QueryAsync<string>("SELECT id FROM security_users WHERE id {IN wanted} AND status = 'active' AND email IS NOT NULL AND email <> '' ORDER BY display_key, id", new { wanted = JsonList.Of(wanted) });
        if (people.Count == 0) return;
        letters.Told.UnionWith(people);
        await mails.EnqueueAsync(letters.Tx, new MailMessage
        {
            Kind = emergency ? "emergencyRelease" : "shipment", To = [.. people.Select(p => new MailRecipient { UserId = p })], SubjectKey = $"shipments.mail.{about}.subject", BodyKey = $"shipments.mail.{about}.body",
            Args = await ArgsAsync(letters), Link = link ?? "#/sendungen/" + letters.Shipment.Id, LinkSide = side,
        });
    }

    private static async Task<Dictionary<string, object?>> ArgsAsync(Letters letters)
    {
        var shipment = letters.Shipment;
        var files = await ShipmentStore.FilesAsync(letters.Tx, shipment.Id);
        var open = files.Where(f => f.Verdict == Verdict.Unchecked).ToList();
        var lines = new List<LocalizedText> { Line("route", letters.Route.Name), Line("sender", shipment.Sender.Name), Line("purpose", shipment.Purpose), Line("files", files.Count) };
        if (open.Count > 0) lines.Add(new LocalizedText("shipments.mail.line.unchecked", new Dictionary<string, object?> { ["value"] = string.Join(", ", open.Take(MaxNames).Select(f => f.Name)), ["more"] = Math.Max(0, open.Count - MaxNames) }));
        // „Freigegeben von …“ ist eine Entscheidung, alles andere ein Grund. Dass nichts auffiel, braucht keine eigene Zeile.
        if (shipment.StateReason is { Key: not ApprovalStates.Automatic } reason) lines.Add(Line(reason.Key.StartsWith(ApprovalStates.Prefix, StringComparison.Ordinal) && reason.Args.ContainsKey("person") ? "decision" : "reason", new LocalizedText(reason.Key, reason.Args)));
        if (shipment.StateReason?.Comment is { } comment) lines.Add(Line("comment", comment));
        return new Dictionary<string, object?>
        {
            ["number"] = shipment.Number, ["subject"] = shipment.Subject, ["until"] = shipment.ExpiresAt is { } until ? new { time = until } : null, ["details"] = new { lines },
            // „Geprüft“ und „freigegeben“ stehen nur dort, wo es stimmt.
            ["checked"] = new LocalizedText(open.Count == 0 ? "shipments.mail.checked" : "shipments.mail.excepted"),
            ["release"] = shipment.State != ShipmentState.Available ? null : new LocalizedText(ReleaseForms.TextOf(ReleaseForms.Of((await DecisionStore.OfAsync(letters.Tx, shipment.Id)).Select(d => (d.Kind, d.Person.Kind)), files.Select(f => f.Verdict)))),
        };
    }

    private static LocalizedText Line(string name, object value) => new("shipments.mail.line." + name, new Dictionary<string, object?> { ["value"] = value });

    private static IEnumerable<string> Ids(IEnumerable<PrincipalInfo> people) => people.Select(p => p.Id);

    /// <summary>Die Mails zu einem Vorgang. <see cref="Told"/> hält fest, wer schon eine hat, und beginnt mit dem Handelnden.</summary>
    private sealed record Letters(DbTx Tx, ShipmentInfo Shipment, RouteInfo Route, string? ActorId)
    {
        public HashSet<string> Told { get; } = ActorId is null ? new(StringComparer.Ordinal) : new([ActorId], StringComparer.Ordinal);

        public IReadOnlyList<string> Sender => Shipment.Sender is { Kind: ActorKind.User, Id: { } id } ? [id] : [];
    }

    private sealed class Person
    {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
    }
}
