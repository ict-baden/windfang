// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Vault;

namespace Windfang.Core.Shipments;

/// <summary>Gründe, die dieses Modul selbst setzt oder ergänzt. Texte: <c>shipments.reason.*</c>.</summary>
internal static class ShipmentReasons
{
    /// <summary>Niemand hat rechtzeitig abgeholt oder entschieden.</summary>
    public const string Expired = "shipments.reason.expired";

    /// <summary>Der Inhalt fehlt, etwa nach dem Zurückspielen einer Sicherung.</summary>
    public const string ContentMissing = "shipments.reason.contentMissing";

    /// <summary>Eine Sicherung wurde zurückgespielt; alles wird neu geprüft.</summary>
    public const string Restored = "shipments.reason.restored";

    /// <summary>Zurückgezogen.</summary>
    public const string Recalled = "shipments.reason.recalled";

    /// <summary>Angehalten ohne genaueren Grund.</summary>
    public const string Unchecked = "shipments.reason.unchecked";

    /// <summary>Gesperrt ohne genaueren Grund.</summary>
    public const string Blocked = "shipments.reason.blocked";
}

/// <summary>
/// Umsetzung von <see cref="IShipmentFlow"/>. Zustand, Fristen, Zeitleiste, Systemverlauf und Benachrichtigungen entstehen hier zusammen in einer Transaktion. Strecken holt sie erst beim
/// Aufruf, weil sich die Module gegenseitig brauchen.
/// </summary>
internal sealed class ShipmentFlow(IServiceProvider services, IVault vault, IAuditLog audit, IEventHub events, ISettings settings, ShipmentNotifier notifier, Clock clock) : IShipmentFlow
{
    public Task<ShipmentInfo> MoveAsync(DbTx tx, string shipmentId, ShipmentState from, ShipmentState to, Actor actor, ShipmentReason? reason = null) => MoveAsync(tx, shipmentId, from, to, actor, reason, quiet: false);

    /// <param name="tx">Transaktion.</param>
    /// <param name="shipmentId">Sendung.</param>
    /// <param name="from">Erwarteter Zustand.</param>
    /// <param name="to">Neuer Zustand.</param>
    /// <param name="actor">Wer.</param>
    /// <param name="reason">Grund.</param>
    /// <param name="quiet">Niemanden benachrichtigen (nach dem Zurückspielen einer Sicherung).</param>
    internal async Task<ShipmentInfo> MoveAsync(DbTx tx, string shipmentId, ShipmentState from, ShipmentState to, Actor actor, ShipmentReason? reason, bool quiet)
    {
        var before = await ShipmentStore.FindAsync(tx, shipmentId) ?? throw CommonErrors.NotFound.Error();
        if (before.State != from || !ShipmentTransitions.Allows(from, to)) throw WrongState(before.State);
        var route = await services.GetRequiredService<IRoutes>().GetAsync(tx, before.RouteId);
        if (to == ShipmentState.Checking) await RequireContentAsync(tx, shipmentId);
        reason = Complete(to, reason);
        var retention = await settings.GetAsync<ShipmentRetentionSettings>(tx);
        var now = clock.Now;
        var after = before with { State = to, StateReason = reason, StateSince = now, Version = before.Version + 1, ExpiresAt = ExpiryOf(before, to, now, route?.AvailableDays, retention), EraseAt = EraseOf(to, now, retention) };
        var changed = await tx.ExecuteAsync(
            "UPDATE shipments SET state = @to, state_reason = @reason, state_since = @now, expires_at = @ExpiresAt, erase_at = @EraseAt, version = version + 1 WHERE id = @Id AND state = @from",
            new { after.Id, to = EnumText.Of(to), reason = reason is null ? null : WindfangJson.Write(reason), now, after.ExpiresAt, after.EraseAt, from = EnumText.Of(from) });
        if (changed != 1) throw WrongState((await ShipmentStore.FindAsync(tx, shipmentId))?.State ?? before.State); // jemand war schneller
        await ShipmentStore.AddEventAsync(tx, shipmentId, actor, EnumText.Of(to), ArgsOf(before, reason), clock);
        if (!quiet) await notifier.MovedAsync(tx, before, after, route, actor);
        await audit.AppendAsync(tx, actor, new AuditEntry("shipments", "shipment." + EnumText.Of(to)) { Target = TargetOf(after), Details = new { reason = reason?.Key, comment = reason?.Comment } });
        Announce(tx, after);
        return after;
    }

    public async Task NoteAsync(DbTx tx, string shipmentId, Actor actor, string kind, IReadOnlyDictionary<string, object?>? args = null)
    {
        var shipment = await ShipmentStore.FindAsync(tx, shipmentId) ?? throw CommonErrors.NotFound.Error();
        await ShipmentStore.AddEventAsync(tx, shipmentId, actor, kind, args, clock);
        Announce(tx, shipment);
    }

    public async Task SetResultAsync(DbTx tx, string fileId, string? typeId, Verdict verdict)
    {
        await tx.ExecuteOneAsync("UPDATE shipment_files SET type_id = @typeId, verdict = @verdict WHERE id = @fileId", new { typeId, verdict = EnumText.Of(verdict), fileId });
        var shipmentId = await tx.ScalarAsync<string>("SELECT shipment_id FROM shipment_files WHERE id = @fileId", new { fileId });
        // Jeder Lauf zählt, auch mit gleichem Ergebnis: Wer entscheidet, nennt die Fassung, die er gesehen hat.
        await tx.ExecuteOneAsync("UPDATE shipments SET version = version + 1 WHERE id = @shipmentId", new { shipmentId });
        Announce(tx, (await ShipmentStore.FindAsync(tx, shipmentId!))!);
    }

    /// <summary>Meldet eine Änderung an offene Seiten; Entwürfe nur ihrem Absender.</summary>
    internal void Announce(DbTx tx, ShipmentInfo shipment) => events.PublishAfter(tx, ShipmentTopics.Shipments, new { id = shipment.Id, state = shipment.State },
        shipment.State == ShipmentState.Draft ? new EventScope { PrincipalId = shipment.Sender.Id } : new EventScope { RouteId = shipment.RouteId });

    internal static AuditTarget TargetOf(ShipmentInfo shipment) => new("shipment", shipment.Id, shipment.Number);

    internal static ApiException WrongState(ShipmentState state) => ShipmentsErrors.State.With(("state", EnumText.Of(state)));

    /// <summary>
    /// Bis zur Freigabe gilt die Frist zum Entscheiden, ab dem Abschicken gerechnet; mit der Freigabe beginnt die Bereitstellung. Wer Bereitliegendes noch einmal prüfen lässt, verlängert damit
    /// nichts. Nach einem Fehlalarm beginnt die Frist neu.
    /// </summary>
    private static DateTimeOffset? ExpiryOf(ShipmentInfo before, ShipmentState to, DateTimeOffset now, int? availableDays, ShipmentRetentionSettings retention) => to switch
    {
        ShipmentState.Available => now.AddDays(availableDays ?? 14),
        ShipmentState.Checking when before.State is ShipmentState.Draft or ShipmentState.Rejected => now.AddDays(retention.WaitingDays),
        ShipmentState.Declined or ShipmentState.Recalled or ShipmentState.Rejected => null,
        _ => before.ExpiresAt,
    };

    private static DateTimeOffset? EraseOf(ShipmentState to, DateTimeOffset now, ShipmentRetentionSettings retention) => to switch
    {
        ShipmentState.Collected => now.AddDays(retention.CollectedDays),
        ShipmentState.Rejected or ShipmentState.Declined or ShipmentState.Recalled or ShipmentState.Expired => now.AddDays(retention.DiscardedDays),
        _ => null,
    };

    /// <summary>Ein Halt ohne Angabe ist technisch, also von niemandem zu übergehen. Halt, Sperre und Ablauf nennen immer einen Grund.</summary>
    private static ShipmentReason? Complete(ShipmentState to, ShipmentReason? reason) => to switch
    {
        ShipmentState.Held => (reason ?? new ShipmentReason(ShipmentReasons.Unchecked)) is var held ? held with { Hold = held.Hold ?? HoldKind.Technical } : null,
        ShipmentState.Rejected => reason ?? new ShipmentReason(ShipmentReasons.Blocked),
        ShipmentState.Expired => reason ?? new ShipmentReason(ShipmentReasons.Expired),
        _ => reason,
    };

    private static Dictionary<string, object?> ArgsOf(ShipmentInfo before, ShipmentReason? reason)
    {
        var args = new Dictionary<string, object?> { ["from"] = EnumText.Of(before.State) };
        if (reason is null) return args;
        args["reason"] = new LocalizedText(reason.Key, reason.Args);
        if (reason.Comment is not null) args["comment"] = reason.Comment;
        if (reason.Hold is { } hold) args["hold"] = EnumText.Of(hold);
        return args;
    }

    /// <summary>Geprüft wird nur, was noch da ist.</summary>
    private async Task RequireContentAsync(DbTx tx, string shipmentId)
    {
        foreach (var file in await ShipmentStore.FilesAsync(tx, shipmentId))
        {
            if (await vault.GetAsync(tx, file.BlobId) is not { State: BlobState.Sealed }) throw VaultErrors.Erased.Error();
        }
    }
}
