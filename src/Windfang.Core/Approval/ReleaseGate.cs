// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Approval;

/// <summary>
/// Umsetzung von <see cref="IReleaseGate"/> und die einzige Stelle, die einen <see cref="ReleaseTicket"/> erzeugt. Sie glaubt keinem Zustand allein: Ein Schein entsteht nur, wenn Seite, Recht,
/// Zustand, Frist, Inhalt, Urteile, Entscheidung und Stand der Signaturen jedes für sich stimmen. Was sie nicht kennt, lehnt sie ab.
/// </summary>
internal sealed class ReleaseGate(ApprovalPeers peers, Clock clock) : IReleaseGate
{
    public async Task<ReleaseResult> CheckAsync(DbSession session, IAccess access, string shipmentId)
    {
        // Abholen kann, wer sich auf der Empfängerseite angemeldet hat, Mensch oder Programm. Der Server selbst holt nie etwas ab.
        if (access is not { Side: Side.Office or Side.Plant, Actor: { Id: not null, Kind: ActorKind.User or ActorKind.ApiClient } }) return ReleaseResult.Refused(ReleaseRefusal.NotFound);
        if (await ApprovalCase.LoadAsync(session, peers, shipmentId) is not { } c) return ReleaseResult.Refused(ReleaseRefusal.NotFound);
        if (c.Route.To != access.Side || !access.HasOnRoute(c.Route.Id, RouteRight.Collect)) return ReleaseResult.Refused(ReleaseRefusal.NotFound);

        if (c.Shipment.State is not (ShipmentState.Available or ShipmentState.Collected)) return ReleaseResult.Refused(ReleaseRefusal.NotAvailable);
        var now = clock.Now;
        if (c.Shipment.ExpiresAt <= now || c.Shipment.EraseAt <= now || (c.Shipment.State == ShipmentState.Available && c.Shipment.ExpiresAt is null)) return ReleaseResult.Refused(ReleaseRefusal.Expired);
        if (!c.IsReleased) return ReleaseResult.Refused(ReleaseRefusal.NotApproved);
        if (!await peers.Inspections.IsCurrentAsync(session, shipmentId)) return ReleaseResult.Refused(ReleaseRefusal.Outdated);

        return ReleaseResult.Released(new ReleaseTicket(c.Shipment.Id, c.Shipment.Number, c.Shipment.ManifestSha256!, access.Actor, access.Side.Value,
            [.. c.Files.OrderBy(f => f.Position).Select(f => new ReleasedFile(f.Id, f.Position, f.BlobId, f.Name, f.Size, f.Sha256!))], now));
    }

    public async Task<bool> IsReleasedAsync(DbSession session, string shipmentId) => await ApprovalCase.LoadAsync(session, peers, shipmentId) is { IsReleased: true };
}

/// <summary>
/// Schein für einen Abruf, wie ihn die Endpunkte brauchen: fragt die Freigabestelle und stößt bei neuen Signaturen die Prüfung an, statt nur abzulehnen. „Wer früher abholt, löst die Prüfung aus.“
/// </summary>
public sealed class ReleaseDesk(Db db, IReleaseGate gate, IServiceProvider services)
{
    /// <summary>Der Schein, sonst der Fehler für den Aufrufer. Außerhalb von Transaktionen aufrufen.</summary>
    public async Task<ReleaseTicket> RequireAsync(IAccess access, string shipmentId, CancellationToken ct = default)
    {
        var result = await db.ReadAsync(r => gate.CheckAsync(r, access, shipmentId), ct);
        if (result.Refusal == ReleaseRefusal.Outdated) await ReinspectAsync(shipmentId, ct);
        return result.Require();
    }

    private Task ReinspectAsync(string shipmentId, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        var inspections = new ApprovalPeers(services).Inspections;
        var waiting = (await inspections.RunsAsync(tx, shipmentId)).Any(r => r.State is InspectionState.Queued or InspectionState.Running);
        if (!waiting && !await inspections.IsCurrentAsync(tx, shipmentId)) await inspections.EnqueueAsync(tx, shipmentId, InspectionCause.NewSignatures);
    }, ct);
}
