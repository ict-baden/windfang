// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;

namespace Windfang.Core.Shipments;

/// <summary>Betriebsereignisse des Moduls. Texte: <c>event.&lt;Art&gt;</c> und <c>events.type.&lt;Art&gt;</c>.</summary>
internal static class ShipmentEvents
{
    /// <summary>Inhaltlich angehalten: Jemand muss entscheiden.</summary>
    public const string Held = "shipment.held";

    /// <summary>Fund oder Regelverstoß vor der Freigabe.</summary>
    public const string Rejected = "shipment.rejected";

    /// <summary>Fund in etwas, das schon bereitlag oder abgeholt ist.</summary>
    public const string LateFinding = "shipment.lateFinding";

    /// <summary>Alle.</summary>
    public static IReadOnlyList<string> All { get; } = [Held, Rejected, LateFinding];
}

/// <summary>
/// Sagt den Beteiligten, was mit einer Sendung geschehen ist: per Mail über die Warteschlange des Fundaments und als Betriebsereignis, aus dem Verwalter Alarme machen können. Wartet eine
/// Sendung auf Freigabe, erfahren es die Freigeber vom Modul <c>approval</c>. Wer etwas selbst getan hat, bekommt darüber keine Mail.
/// </summary>
internal sealed class ShipmentNotifier(IMailQueue mails, IEventLog log, ISettings settings, IRouteRights rights)
{
    /// <summary>Reiht alles in der Transaktion des Übergangs ein.</summary>
    public async Task MovedAsync(DbTx tx, ShipmentInfo before, ShipmentInfo after, RouteInfo? route, Actor actor)
    {
        var late = after.State == ShipmentState.Rejected && before.State is ShipmentState.Available or ShipmentState.Collected;
        var content = after is { State: ShipmentState.Held, StateReason.Hold: HoldKind.Content };
        var type = late ? ShipmentEvents.LateFinding : after.State == ShipmentState.Rejected ? ShipmentEvents.Rejected : content ? ShipmentEvents.Held : null;
        if (type is not null)
        {
            await log.AppendAsync(tx, new OperationalEvent("shipments", type, late ? EventSeverity.Critical : EventSeverity.Warning)
            {
                Args = new Dictionary<string, object?> { ["number"] = after.Number, ["route"] = route?.Name ?? "", ["reason"] = new LocalizedText(after.StateReason!.Key, after.StateReason.Args) }, Actor = actor.ToRef(), Subject = new EventSubject("shipment", after.Id, after.Number),
            });
        }
        if (route is null || !(await settings.GetAsync<MailSettings>(tx)).IsConfigured) return;

        Task<IReadOnlyList<PrincipalInfo>> Holders(RouteRight right) => rights.HoldersAsync(tx, route.Id, right);
        string[] sender = after.Sender is { Kind: ActorKind.User, Id: { } id } ? [id] : [];
        switch (after.State)
        {
            case ShipmentState.Available:
                await SendAsync("released", route.From, sender);
                await SendAsync("available", route.To, Ids(await Holders(RouteRight.Collect)));
                break;
            case ShipmentState.Held when content:
                await SendAsync("held", route.From, sender);
                await SendAsync("decide", Side.Plant, Ids(await Holders(RouteRight.Inspect)));
                break;
            case ShipmentState.Rejected when late:
                await SendAsync("lateFinding", route.From, sender);
                await SendAsync("lateFinding", Side.Plant, Ids(await Holders(RouteRight.Approve)).Except(sender));
                await SendAsync("lateFinding", route.To, await tx.QueryAsync<string>("SELECT DISTINCT actor_id FROM pickups WHERE shipment_id = @Id AND actor LIKE 'user|%'", new { after.Id }));
                break;
            case ShipmentState.Rejected:
                await SendAsync("rejected", route.From, sender);
                break;
            case ShipmentState.Declined:
                await SendAsync("declined", route.From, sender);
                break;
            case ShipmentState.Recalled:
                await SendAsync("recalled", route.From, sender);
                break;
            case ShipmentState.Expired:
                await SendAsync("expired", route.From, sender);
                break;
        }

        static IEnumerable<string> Ids(IEnumerable<PrincipalInfo> people) => people.Select(p => p.Id);

        async Task SendAsync(string about, Side side, IEnumerable<string> to)
        {
            var people = to.Where(p => p != actor.Id).Distinct(StringComparer.Ordinal).Select(p => new MailRecipient { UserId = p }).ToList();
            if (people.Count == 0) return;
            await mails.EnqueueAsync(tx, new MailMessage
            {
                Kind = "shipment", To = people, SubjectKey = $"shipments.mail.{about}.subject", BodyKey = $"shipments.mail.{about}.body", Args = Args(), Link = "#/sendungen/" + after.Id, LinkSide = side,
            });
        }

        Dictionary<string, object?> Args() => new()
        {
            ["number"] = after.Number,
            ["until"] = after.ExpiresAt is { } until ? new { time = until } : null,
            ["details"] = new
            {
                lines = new object?[]
                {
                    Line("subject", after.Subject), Line("route", route.Name), Line("sender", after.Sender.Name),
                    after.StateReason is { } reason && after.State is ShipmentState.Held or ShipmentState.Rejected ? Line("reason", new LocalizedText(reason.Key, reason.Args)) : null,
                    after.StateReason?.Comment is { } comment ? Line("comment", comment) : null,
                }.Where(l => l is not null).ToArray(),
            },
        };

        static LocalizedText Line(string name, object value) => new("shipments.mail.line." + name, new Dictionary<string, object?> { ["value"] = value });
    }
}
