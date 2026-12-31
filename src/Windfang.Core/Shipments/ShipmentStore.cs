// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Shipments;

/// <summary>Liest die Tabellen des Moduls. Kennt keine Rechte außer <see cref="VisibleTo"/>, der einen Regel, wer eine Sendung sieht.</summary>
internal static class ShipmentStore
{
    private const string Columns = "s.id, s.number, s.route_id, s.sender, s.subject, s.purpose, s.state, s.state_reason, s.state_since, s.manifest_sha256, s.submitted_at, s.expires_at, s.erase_at, s.version";

    /// <summary>Nummer, wie sie überall steht.</summary>
    public static string NumberText(long number) => "W-" + number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static async Task<ShipmentInfo?> FindAsync(DbSession session, string id) => (await session.FirstAsync<ShipmentRow>($"SELECT {Columns} FROM shipments s WHERE s.id = @id", new { id }))?.ToInfo();

    /// <summary>Dieselbe Regel wie in Listen, auf eine Sendung angewandt.</summary>
    public static async Task<ShipmentInfo?> FindVisibleAsync(DbSession session, IAccess access, string id)
    {
        var (where, args) = VisibleTo(access);
        args.Add("id", id);
        return (await session.FirstAsync<ShipmentRow>($"SELECT {Columns} FROM shipments s WHERE s.id = @id AND ({where})", args))?.ToInfo();
    }

    /// <summary>
    /// Wer eine Sendung sieht: ihr Absender auf der Seite, auf der er abgibt; ab dem Abschicken, wer an ihrer Strecke entscheiden darf oder sie lesen darf; wer abholen darf, sobald sie bereitliegt,
    /// und danach, wenn er sie wirklich geholt hat oder ein Programm es für seine Seite getan hat (ein späterer Fund geht ihn an). Entwürfe sind Sache des Absenders. Der Server selbst sieht alles.
    /// </summary>
    public static (string Where, Dapper.DynamicParameters Args) VisibleTo(IAccess access)
    {
        var args = new Dapper.DynamicParameters();
        args.Add("me", access.Actor.Id ?? "");
        if (access.Side is null) return ("1 = 1", args);
        args.Add("send", JsonList.Of(access.RoutesWith(RouteRight.Send)));
        args.Add("collect", JsonList.Of(access.RoutesWith(RouteRight.Collect)));
        args.Add("see", JsonList.Of(new[] { RouteRight.View, RouteRight.Approve, RouteRight.Inspect, RouteRight.Emergency }.SelectMany(access.RoutesWith).Distinct(StringComparer.Ordinal)));
        return ("""
            (s.sender_id = @me AND s.route_id {IN send})
            OR (s.state <> 'draft' AND s.route_id {IN see})
            OR (s.route_id {IN collect} AND (s.state IN ('available', 'collected') OR EXISTS (SELECT 1 FROM pickups vp WHERE vp.shipment_id = s.id AND (vp.actor_id = @me OR vp.actor LIKE 'apiClient|%'))))
            """, args);
    }

    public static async Task<IReadOnlyList<ShipmentFileInfo>> FilesAsync(DbSession session, string shipmentId) =>
        [.. (await session.QueryAsync<FileRow>("SELECT * FROM shipment_files WHERE shipment_id = @shipmentId ORDER BY position", new { shipmentId })).Select(f => f.ToInfo())];

    /// <summary>Dateien mehrerer Sendungen.</summary>
    public static async Task<ILookup<string, ShipmentFileInfo>> FilesAsync(DbSession session, IEnumerable<string> shipmentIds) =>
        (await session.QueryAsync<FileRow>("SELECT * FROM shipment_files WHERE shipment_id {IN ids} ORDER BY shipment_id, position", new { ids = JsonList.Of(shipmentIds) })).Select(f => f.ToInfo()).ToLookup(f => f.ShipmentId, StringComparer.Ordinal);

    public static async Task<IReadOnlyList<ShipmentEvent>> EventsAsync(DbSession session, string shipmentId) =>
    [
        .. (await session.QueryAsync<EventRow>("SELECT at, actor, kind, args FROM shipment_events WHERE shipment_id = @shipmentId ORDER BY at, id", new { shipmentId }))
            .Select(e => new ShipmentEvent(e.At, PrincipalRef.FromColumn(e.Actor)!, e.Kind, WindfangJson.Read<Dictionary<string, object?>>(e.Args) ?? [])),
    ];

    /// <summary>Hängt an die Zeitleiste an.</summary>
    public static Task AddEventAsync(DbTx tx, string shipmentId, Actor actor, string kind, IReadOnlyDictionary<string, object?>? args, Clock clock) => tx.ExecuteAsync(
        "INSERT INTO shipment_events (id, shipment_id, at, actor, kind, args) VALUES (@id, @shipmentId, @now, @actor, @kind, @args)",
        new { id = Ids.New(clock.Now), shipmentId, now = clock.UnixMs, actor = actor.ToRef().ToColumn(), kind, args = WindfangJson.Write(args ?? new Dictionary<string, object?>()) });

    /// <summary>
    /// Hält die Zeile bis zum Ende der Transaktion fest, damit zwei Vorgänge an einer Sendung nacheinander laufen. Bei SQLite schreibt ohnehin nur einer, bei PostgreSQL sperrt die Änderung.
    /// </summary>
    public static Task LockAsync(DbTx tx, string shipmentId) => tx.ExecuteAsync("UPDATE shipments SET version = version WHERE id = @shipmentId", new { shipmentId });

    private sealed class ShipmentRow
    {
        public string Id { get; set; } = "";
        public long Number { get; set; }
        public string RouteId { get; set; } = "";
        public string Sender { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Purpose { get; set; } = "";
        public string State { get; set; } = "";
        public string? StateReason { get; set; }
        public DateTimeOffset StateSince { get; set; }
        public string? ManifestSha256 { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? EraseAt { get; set; }
        public int Version { get; set; }

        public ShipmentInfo ToInfo() => new()
        {
            Id = Id, Number = NumberText(Number), RouteId = RouteId, Sender = PrincipalRef.FromColumn(Sender)!, Subject = Subject, Purpose = Purpose, State = EnumText.Parse<ShipmentState>(State),
            StateReason = WindfangJson.Read<ShipmentReason>(StateReason), StateSince = StateSince, ManifestSha256 = ManifestSha256, SubmittedAt = SubmittedAt, ExpiresAt = ExpiresAt, EraseAt = EraseAt, Version = Version,
        };
    }

    private sealed class FileRow
    {
        public string Id { get; set; } = "";
        public string ShipmentId { get; set; } = "";
        public int Position { get; set; }
        public string BlobId { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string? Sha256 { get; set; }
        public string? VendorSha256 { get; set; }
        public string? TypeId { get; set; }
        public string? Verdict { get; set; }

        public ShipmentFileInfo ToInfo() => new()
        {
            Id = Id, ShipmentId = ShipmentId, Position = Position, BlobId = BlobId, Name = Name, Size = Size, Sha256 = Sha256, VendorSha256 = VendorSha256, TypeId = TypeId,
            Verdict = Verdict is null ? null : EnumText.Parse<Verdict>(Verdict),
        };
    }

    private sealed class EventRow
    {
        public DateTimeOffset At { get; set; }
        public string Actor { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Args { get; set; } = "{}";
    }
}
