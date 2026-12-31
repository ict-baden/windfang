// SPDX-License-Identifier: MIT
using System.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Approval;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Core.Shipments;

/// <summary>
/// Abholen. Jeder Abruf fragt die Freigabestelle neu und bekommt den Inhalt nur gegen ihren Schein. Die Abholung steht im Systemverlauf, bevor das erste Byte hinausgeht. Mehrere Abrufe
/// derselben Person an derselben Sendung zählen als eine Abholung, auch wenn ein Abruf abbrach und mit <c>Range</c> weitergeht.
/// </summary>
internal sealed class PickupService(Db db, IServiceProvider services, IVault vault, ShipmentFlow flow, IAuditLog audit, Clock clock) : IPickups
{
    /// <summary>So lange gehört ein weiterer Abruf noch zur selben Abholung.</summary>
    private static readonly TimeSpan Together = TimeSpan.FromHours(12);

    /// <summary>So viel geht hinaus, bevor der Stand vermerkt und nachgesehen wird, ob die Sendung noch herausgegeben werden darf.</summary>
    internal const long Segment = PickupSegment.Bytes;

    private const int BufferBytes = 256 * 1024;

    /// <summary>Fragt die Freigabestelle und öffnet eine Datei. Die Abholung beginnt erst mit <see cref="Delivery.SendAsync"/>.</summary>
    public async Task<Delivery> OpenAsync(IAccess access, string shipmentId, int position, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        var ticket = await TicketAsync(access, shipmentId, ct);
        var file = ticket.Files.FirstOrDefault(f => f.Position == position) ?? throw CommonErrors.NotFound.Error();
        return new Delivery(this, ticket, file, await vault.OpenForPickupAsync(ticket, file.FileId, ct));
    }

    /// <summary>
    /// Schein der Freigabestelle. Ist die Prüfung nicht auf dem Stand der heutigen Signaturen, stößt der Versuch sie an; wer abholen will, erfährt das und probiert es gleich noch einmal.
    /// </summary>
    internal async Task<ReleaseTicket> TicketAsync(IAccess access, string shipmentId, CancellationToken ct)
    {
        var gate = services.GetService<IReleaseGate>() ?? throw CommonErrors.NotFound.Error(); // ohne Freigabestelle gibt es nichts abzuholen
        var result = await db.ReadAsync(r => gate.CheckAsync(r, access, shipmentId), ct);
        if (result.Refusal == ReleaseRefusal.Outdated)
        {
            var inspections = services.GetRequiredService<IInspections>();
            await db.WriteAsync(async tx =>
            {
                await ShipmentStore.LockAsync(tx, shipmentId);
                var newest = (await inspections.RunsAsync(tx, shipmentId)).GroupBy(run => run.FileId, StringComparer.Ordinal).Select(file => file.MaxBy(run => run.Run)!);
                if (!newest.Any(run => run.State is InspectionState.Queued or InspectionState.Running)) await inspections.EnqueueAsync(tx, shipmentId, InspectionCause.NewSignatures);
            }, ct);
        }
        return result.Require();
    }

    public async Task<string> BeginAsync(DbTx tx, ReleaseTicket ticket, PickupForm form)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!ticket.IsValid(clock.Now)) throw ApprovalErrors.NotReleased.With(("reason", "ticket"));
        var id = Ids.New(clock.Now);
        await tx.ExecuteAsync("INSERT INTO pickups (id, shipment_id, actor_id, actor, address, started_at, form) VALUES (@id, @ShipmentId, @actorId, @actor, @Address, @now, @form)",
            new { id, ticket.ShipmentId, actorId = ticket.Actor.Id ?? "", actor = ticket.Actor.ToRef().ToColumn(), ticket.Actor.Address, now = clock.UnixMs, form = EnumText.Of(form) });
        foreach (var file in ticket.Files) await tx.ExecuteAsync("INSERT INTO pickup_files (pickup_id, file_id, bytes, complete, confirmed) VALUES (@id, @FileId, 0, 0, 0)", new { id, file.FileId });
        await flow.NoteAsync(tx, ticket.ShipmentId, ticket.Actor, "pickupStarted", new Dictionary<string, object?> { ["form"] = EnumText.Of(form) });
        await audit.AppendAsync(tx, ticket.Actor, new AuditEntry("shipments", "shipment.pickupStarted") { Target = new AuditTarget("shipment", ticket.ShipmentId, ticket.Number), Details = new { form = EnumText.Of(form), side = EnumText.Of(ticket.Side) } });
        return id;
    }

    public Task ServedAsync(string pickupId, string fileId, long bytes, bool complete, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var pickup = await LockedAsync(tx, pickupId) ?? throw CommonErrors.NotFound.Error();
        await tx.ExecuteOneAsync("UPDATE pickup_files SET bytes = @bytes, complete = CASE WHEN complete = 1 THEN 1 ELSE @complete END WHERE pickup_id = @pickupId AND file_id = @fileId", new { bytes, complete = complete ? 1 : 0, pickupId, fileId });
        if (complete) await CheckCollectedAsync(tx, pickup);
    }, ct);

    public async Task ConfirmAsync(IAccess access, string pickupId, string fileId, string sha256, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        await db.WriteAsync(async tx =>
        {
            var pickup = await LockedAsync(tx, pickupId);
            var file = pickup is null ? null : await tx.FirstAsync<FileRow>("SELECT f.sha256, f.size, p.confirmed FROM pickup_files p JOIN shipment_files f ON f.id = p.file_id WHERE p.pickup_id = @pickupId AND p.file_id = @fileId", new { pickupId, fileId });
            if (pickup is null || file is null || pickup.ActorId != access.Actor.Id || !access.HasOnRoute(pickup.RouteId, RouteRight.Collect)) throw CommonErrors.NotFound.Error();
            if (!string.Equals(sha256, file.Sha256, StringComparison.OrdinalIgnoreCase)) throw ShipmentsErrors.ConfirmMismatch.Error();
            if (file.Confirmed) return;
            // Wer die richtige Prüfsumme der ganzen Datei nennt, hat sie ganz, gleich über wie viele Abrufe.
            await tx.ExecuteOneAsync("UPDATE pickup_files SET confirmed = 1, complete = 1, bytes = @Size WHERE pickup_id = @pickupId AND file_id = @fileId", new { file.Size, pickupId, fileId });
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM pickup_files WHERE pickup_id = @pickupId AND confirmed = 0", new { pickupId }) == 0)
            {
                await flow.NoteAsync(tx, pickup.ShipmentId, access.Actor, "pickupConfirmed");
                await audit.AppendAsync(tx, access.Actor, new AuditEntry("shipments", "shipment.pickupConfirmed") { Target = new AuditTarget("shipment", pickup.ShipmentId, ShipmentStore.NumberText(pickup.Number)) });
            }
            await CheckCollectedAsync(tx, pickup);
        }, ct);
    }

    /// <summary>Beginnt eine Abholung oder setzt die laufende fort. Liefert sie mit dem Stand der Datei: so viel ging schon lückenlos vom Anfang hinaus.</summary>
    private Task<(string Id, long Sent)> JoinAsync(ReleaseTicket ticket, ReleasedFile file, long from, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await ShipmentStore.LockAsync(tx, ticket.ShipmentId);
        var running = await tx.FirstAsync<RunningRow>(
            """
            SELECT p.id, f.bytes, f.complete FROM pickups p JOIN pickup_files f ON f.pickup_id = p.id AND f.file_id = @FileId
            WHERE p.shipment_id = @ShipmentId AND p.actor_id = @actorId AND p.form = 'files' AND p.started_at >= @since AND p.started_at <= @ahead ORDER BY p.started_at DESC, p.id DESC LIMIT 1
            """, new { file.FileId, ticket.ShipmentId, actorId = ticket.Actor.Id ?? "", since = clock.UnixMs - (long)Together.TotalMilliseconds, ahead = clock.Ahead });
        // Eine schon vollständig geholte Datei noch einmal von vorn: eine neue Abholung.
        return running is null || (from == 0 && running.Complete) ? (await BeginAsync(tx, ticket, PickupForm.Files), 0L) : (running.Id, running.Bytes);
    }, ct);

    /// <summary>
    /// Vermerkt vor dem Senden, bis wohin es gleich geht, damit auch nach einem Absturz des Servers ein fortgesetzter Abruf als vollständig zählt, und fragt in derselben Transaktion, ob es
    /// weitergehen darf.
    /// </summary>
    private Task ProgressAsync(string pickupId, string fileId, long bytes, CancellationToken ct) => db.WriteAsync(async tx =>
    {
        await RequireOngoingAsync(tx, pickupId);
        await tx.ExecuteAsync("UPDATE pickup_files SET bytes = @bytes WHERE pickup_id = @pickupId AND file_id = @fileId AND bytes < @bytes", new { bytes, pickupId, fileId });
    }, ct);

    public Task RequireOngoingAsync(string pickupId, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        await RequireOngoingAsync(r, pickupId);
        return true;
    }, ct);

    /// <summary>
    /// Die eine Stelle, die laufende Abrufe beendet, bei Dateien und Paketen: nach einem Fund, einem Halt oder dem Zurückziehen, wenn die Freigabe den heutigen Befund nicht mehr deckt, und wenn der
    /// Abholer gesperrt ist oder an der Strecke nichts mehr abholen darf. Bei Abgeholtem bleibt der Zustand nach einem neuen Befund stehen; deshalb genügt er allein nicht. Nur das Ende der
    /// Bereitstellung und neue Signaturen brechen nichts ab, was schon begonnen hat.
    /// </summary>
    private async Task RequireOngoingAsync(DbSession session, string pickupId)
    {
        var pickup = await session.FirstAsync<PickupRow>("SELECT p.shipment_id, p.actor, s.route_id, s.state FROM pickups p JOIN shipments s ON s.id = p.shipment_id WHERE p.id = @pickupId", new { pickupId });
        if (pickup?.State is "available" or "collected" or "expired" && await services.GetRequiredService<IRoutes>().GetAsync(session, pickup.RouteId) is { } route
            && await services.GetRequiredService<IAccessFactory>().ForAsync(session, PrincipalRef.FromColumn(pickup.Actor)!, route.To) is { } now && now.HasOnRoute(route.Id, RouteRight.Collect)
            && await services.GetRequiredService<IReleaseGate>().IsReleasedAsync(session, pickup.ShipmentId)) return;
        throw ApprovalErrors.NotReleased.With(("reason", "withdrawn"));
    }

    /// <summary>Ist jede Datei der Sendung einmal ganz hinausgegangen, gilt sie als abgeholt.</summary>
    private async Task CheckCollectedAsync(DbTx tx, PickupRow pickup)
    {
        if (pickup.State != "available") return;
        var open = await tx.ScalarAsync<long>(
            "SELECT COUNT(*) FROM shipment_files f WHERE f.shipment_id = @ShipmentId AND NOT EXISTS (SELECT 1 FROM pickup_files p WHERE p.file_id = f.id AND p.complete = 1)", new { pickup.ShipmentId });
        if (open > 0) return;
        var by = PrincipalRef.FromColumn(pickup.Actor)!;
        var actor = new Actor(by.Kind == ActorKind.User ? by.Id : null, by.Name, by.Kind, pickup.Address, by.Kind == ActorKind.ApiClient ? by.Id : null);
        await flow.MoveAsync(tx, pickup.ShipmentId, ShipmentState.Available, ShipmentState.Collected, actor);
    }

    /// <summary>Abholung mit dem Stand ihrer Sendung, die bis zum Ende der Transaktion niemand sonst ändert.</summary>
    private static async Task<PickupRow?> LockedAsync(DbTx tx, string pickupId)
    {
        if (await tx.ScalarAsync<string>("SELECT shipment_id FROM pickups WHERE id = @pickupId", new { pickupId }) is not { } shipmentId) return null;
        await ShipmentStore.LockAsync(tx, shipmentId);
        return await tx.FirstAsync<PickupRow>("SELECT p.shipment_id, p.actor_id, p.actor, p.address, s.route_id, s.number, s.state FROM pickups p JOIN shipments s ON s.id = p.shipment_id WHERE p.id = @pickupId", new { pickupId });
    }

    /// <summary>Eine freigegebene, geöffnete Datei.</summary>
    internal sealed class Delivery(PickupService owner, ReleaseTicket ticket, ReleasedFile file, IVaultContent content) : IAsyncDisposable
    {
        private long _sent;

        /// <summary>Die Datei.</summary>
        public ReleasedFile File => file;

        /// <summary>Abholung, zu der dieser Abruf gehört; nach <see cref="BeginAsync"/>.</summary>
        public string PickupId { get; private set; } = "";

        /// <summary>Hält die Abholung fest, bevor etwas hinausgeht.</summary>
        public async Task BeginAsync(long from, CancellationToken ct) => (PickupId, _sent) = await owner.JoinAsync(ticket, file, from, ct);

        /// <summary>Sendet einen Abschnitt und vermerkt, wie weit es kam, auch wenn die Verbindung abbricht.</summary>
        public async Task SendAsync(long from, long length, Stream target, CancellationToken ct)
        {
            if (PickupId.Length == 0) throw new InvalidOperationException("Die Abholung hat noch nicht begonnen.");
            var end = from + length;
            var position = from;
            var joins = from <= _sent; // schließt an das an, was schon hinausging
            var buffer = ArrayPool<byte>.Shared.Rent(BufferBytes);
            try
            {
                while (position < end)
                {
                    var until = Math.Min(end, position + Segment);
                    await owner.ProgressAsync(PickupId, file.FileId, joins ? until : 0, ct);
                    while (position < until)
                    {
                        var read = await content.ReadAsync(position, buffer.AsMemory(0, (int)Math.Min(BufferBytes, until - position)), ct);
                        if (read == 0) throw new EndOfStreamException("Der Inhalt endet zu früh.");
                        await target.WriteAsync(buffer.AsMemory(0, read), ct);
                        position += read;
                    }
                }
                await target.FlushAsync(ct);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                var reached = joins ? Math.Max(_sent, position) : _sent;
                await owner.ServedAsync(PickupId, file.FileId, reached, reached == file.Size, CancellationToken.None);
            }
        }

        public ValueTask DisposeAsync() => content.DisposeAsync();
    }

    private sealed class PickupRow
    {
        public string ShipmentId { get; set; } = "";
        public string ActorId { get; set; } = "";
        public string Actor { get; set; } = "";
        public string? Address { get; set; }
        public string RouteId { get; set; } = "";
        public long Number { get; set; }
        public string State { get; set; } = "";
    }

    private sealed class RunningRow
    {
        public string Id { get; set; } = "";
        public long Bytes { get; set; }
        public bool Complete { get; set; }
    }

    private sealed class FileRow
    {
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public bool Confirmed { get; set; }
    }
}
