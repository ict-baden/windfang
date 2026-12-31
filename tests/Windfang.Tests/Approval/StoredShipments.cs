// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Approval;

/// <summary>
/// Sendungen in den echten Tabellen, so einfach wie möglich: Freigabe und Nachweis fragen die Datenbank auch selbst und brauchen dort Zeilen. Geprüft wird mit <see cref="FakeInspections"/>,
/// die Mails kommen vom echten <see cref="ShipmentNotifier"/>.
/// </summary>
public sealed class StoredShipments(Db db, FakeVault vault, IServiceProvider services, Clock clock) : IShipments, IShipmentFlow, IPickups
{
    /// <summary>Notizen der Zeitleiste und Zustände in ihrer Reihenfolge.</summary>
    public List<(string ShipmentId, string Kind)> Notes { get; } = [];

    /// <summary>Gibt eine Sendung ab und lässt sie prüfen; der Zustand danach folgt aus <see cref="FakeInspections.Judge"/>.</summary>
    public async Task<ShipmentInfo> SendAsync(string routeId, PrincipalRef sender, params (string Name, string Content)[] files)
    {
        if (files.Length == 0) files = [("rezept.csv", "Menge;Zutat\n5;Hefe\n")];
        var id = Ids.New(clock.Now);
        var stored = files.Select((f, i) => (Info: vault.Store(Encoding.UTF8.GetBytes(f.Content)), f.Name, Position: i + 1)).ToList();
        return await db.WriteAsync(async tx =>
        {
            var number = 2041 + await tx.ScalarAsync<long>("SELECT COUNT(*) FROM shipments");
            await tx.ExecuteAsync(
                """
                INSERT INTO shipments (id, number, route_id, sender_id, sender, subject, purpose, state, state_since, created_at, submitted_at, version)
                VALUES (@id, @number, @routeId, @senderId, @sender, 'Rezept 12', 'Umstellung der Linie', 'checking', @now, @now, @now, 1)
                """, new { id, number, routeId, senderId = sender.Id, sender = sender.ToColumn(), now = clock.Now });
            foreach (var (info, name, position) in stored)
            {
                await tx.ExecuteAsync("INSERT INTO shipment_files (id, shipment_id, position, blob_id, name, size, sha256) VALUES (@file, @id, @position, @blob, @name, @Size, @Sha256)",
                    new { file = Ids.New(clock.Now), id, position, blob = info.Id, name, info.Size, info.Sha256 });
            }
            await tx.ExecuteAsync("UPDATE shipments SET manifest_sha256 = @manifest WHERE id = @id", new { id, manifest = ShipmentManifest.Sha256((await GetAsync(tx, id))!, await FilesAsync(tx, id)) });
            await services.GetRequiredService<IInspections>().EnqueueAsync(tx, id, InspectionCause.Submitted);
            return (await GetAsync(tx, id))!;
        });
    }

    /// <summary>Setzt eine Spalte an allen Regeln vorbei.</summary>
    public Task ForceAsync(string id, string column, object? value) => db.WriteAsync(tx => tx.ExecuteAsync($"UPDATE shipments SET {column} = @value WHERE id = @id", new { id, value = value is DateTimeOffset time ? time.ToUnixTimeMilliseconds() : value }));

    /// <summary>Stand einer Sendung.</summary>
    public async Task<ShipmentInfo> NowAsync(string id) => (await db.ReadAsync(r => GetAsync(r, id)))!;

    public async Task<ShipmentInfo?> GetAsync(DbSession session, string shipmentId)
    {
        var row = await session.FirstAsync<Row>("SELECT * FROM shipments WHERE id = @shipmentId", new { shipmentId });
        return row is null ? null : new ShipmentInfo
        {
            Id = row.Id, Number = $"W-{row.Number}", RouteId = row.RouteId, Sender = PrincipalRef.FromColumn(row.Sender)!, Subject = row.Subject, Purpose = row.Purpose, State = EnumText.Parse<ShipmentState>(row.State),
            StateReason = WindfangJson.Read<ShipmentReason>(row.StateReason), StateSince = row.StateSince, ManifestSha256 = row.ManifestSha256, SubmittedAt = row.SubmittedAt, ExpiresAt = row.ExpiresAt, EraseAt = row.EraseAt, Version = row.Version,
        };
    }

    public async Task<ShipmentInfo> RequireAsync(DbSession session, IAccess access, string shipmentId)
    {
        var shipment = await GetAsync(session, shipmentId) ?? throw CommonErrors.NotFound.Error();
        bool Has(RouteRight right) => access.HasOnRoute(shipment.RouteId, right);
        return (shipment.Sender.Id == access.Actor.Id && Has(RouteRight.Send)) || Has(RouteRight.View) || Has(RouteRight.Approve) || Has(RouteRight.Inspect) || Has(RouteRight.Emergency)
            || (Has(RouteRight.Collect) && shipment.State is ShipmentState.Available or ShipmentState.Collected) ? shipment : throw CommonErrors.NotFound.Error();
    }

    public async Task<IReadOnlyList<ShipmentFileInfo>> FilesAsync(DbSession session, string shipmentId) =>
    [
        .. (await session.QueryAsync<FileRow>("SELECT * FROM shipment_files WHERE shipment_id = @shipmentId ORDER BY position", new { shipmentId })).Select(f => new ShipmentFileInfo
        {
            Id = f.Id, ShipmentId = shipmentId, Position = f.Position, BlobId = f.BlobId, Name = f.Name, Size = f.Size, Sha256 = f.Sha256, VendorSha256 = f.VendorSha256, TypeId = f.TypeId, Verdict = f.Verdict is null ? null : EnumText.Parse<Verdict>(f.Verdict),
        }),
    ];

    public Task<IReadOnlyList<ShipmentEvent>> EventsAsync(DbSession session, string shipmentId) => Task.FromResult<IReadOnlyList<ShipmentEvent>>([]);

    public async Task<ShipmentInfo> MoveAsync(DbTx tx, string shipmentId, ShipmentState from, ShipmentState to, Actor actor, ShipmentReason? reason = null)
    {
        var before = await GetAsync(tx, shipmentId);
        if (!ShipmentTransitions.Allows(from, to) || await tx.ExecuteAsync(
            "UPDATE shipments SET state = @to, state_reason = @reason, state_since = @now, expires_at = COALESCE(@expires, expires_at), version = version + 1 WHERE id = @shipmentId AND state = @from",
            new { shipmentId, from = EnumText.Of(from), to = EnumText.Of(to), reason = reason is null ? null : WindfangJson.Write(reason), now = clock.Now, expires = to == ShipmentState.Available ? clock.Now.AddDays(14) : (DateTimeOffset?)null }) == 0)
            throw ShipmentsErrors.State.With(("state", EnumText.Of((await GetAsync(tx, shipmentId))!.State)));
        Notes.Add((shipmentId, EnumText.Of(to)));
        var after = (await GetAsync(tx, shipmentId))!;
        await services.GetRequiredService<ShipmentNotifier>().MovedAsync(tx, before!, after, await services.GetRequiredService<IRoutes>().GetAsync(tx, after.RouteId), actor);
        return after;
    }

    public Task NoteAsync(DbTx tx, string shipmentId, Actor actor, string kind, IReadOnlyDictionary<string, object?>? args = null)
    {
        Notes.Add((shipmentId, kind));
        return Task.CompletedTask;
    }

    public async Task SetResultAsync(DbTx tx, string fileId, string? typeId, Verdict verdict)
    {
        await tx.ExecuteAsync("UPDATE shipment_files SET type_id = @typeId, verdict = @verdict WHERE id = @fileId", new { fileId, typeId, verdict = EnumText.Of(verdict) });
        await tx.ExecuteAsync("UPDATE shipments SET version = version + 1 WHERE id = (SELECT shipment_id FROM shipment_files WHERE id = @fileId)", new { fileId });
    }

    public async Task<string> BeginAsync(DbTx tx, ReleaseTicket ticket, PickupForm form)
    {
        var id = Ids.New(clock.Now);
        await tx.ExecuteAsync("INSERT INTO pickups (id, shipment_id, actor_id, actor, address, started_at, form) VALUES (@id, @ShipmentId, @actorId, @actor, @Address, @now, @form)",
            new { id, ticket.ShipmentId, actorId = ticket.Actor.Id, actor = ticket.Actor.ToRef().ToColumn(), ticket.Actor.Address, now = clock.Now, form = EnumText.Of(form) });
        foreach (var file in ticket.Files) await tx.ExecuteAsync("INSERT INTO pickup_files (pickup_id, file_id, bytes, complete, confirmed) VALUES (@id, @FileId, 0, 0, 0)", new { id, file.FileId });
        return id;
    }

    public Task RequireOngoingAsync(string pickupId, CancellationToken ct = default) => Task.CompletedTask;

    public Task ServedAsync(string pickupId, string fileId, long bytes, bool complete, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        await tx.ExecuteAsync("UPDATE pickup_files SET bytes = @bytes, complete = @complete WHERE pickup_id = @pickupId AND file_id = @fileId", new { pickupId, fileId, bytes, complete });
        var shipmentId = (await tx.ScalarAsync<string>("SELECT shipment_id FROM pickups WHERE id = @pickupId", new { pickupId }))!;
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM pickup_files WHERE pickup_id = @pickupId AND complete = 0", new { pickupId }) == 0 && (await GetAsync(tx, shipmentId))!.State == ShipmentState.Available)
            await MoveAsync(tx, shipmentId, ShipmentState.Available, ShipmentState.Collected, Actor.System());
    }, ct);

    public Task ConfirmAsync(IAccess access, string pickupId, string fileId, string sha256, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ShipmentInfo> CreateAsync(IAccess access, ShipmentDraft input, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ShipmentFileInfo> AddFileAsync(IAccess access, string shipmentId, ShipmentFileInput input, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<VaultBlob> AppendAsync(IAccess access, string shipmentId, int position, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ShipmentInfo> SubmitAsync(IAccess access, string shipmentId, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<ShipmentInfo> RecallAsync(IAccess access, string shipmentId, string? comment, CancellationToken ct = default) => throw new NotSupportedException();

    private sealed class Row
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
    }

    private sealed class FileRow
    {
        public string Id { get; set; } = "";
        public int Position { get; set; }
        public string BlobId { get; set; } = "";
        public string Name { get; set; } = "";
        public long Size { get; set; }
        public string? Sha256 { get; set; }
        public string? VendorSha256 { get; set; }
        public string? TypeId { get; set; }
        public string? Verdict { get; set; }
    }
}

/// <summary>Eine Strecke mit ihren Leuten, bereit für Entscheidungen.</summary>
public sealed class Gate : IAsyncDisposable
{
    private readonly Dictionary<string, PrincipalRef> _people = new(StringComparer.Ordinal);

    private Gate(WindfangFixture server, RouteInfo route) => (Server, Route) = (server, route);

    public WindfangFixture Server { get; }

    public RouteInfo Route { get; }

    public StoredShipments Shipments => Server.Get<StoredShipments>();

    public FakeInspections Inspections => Server.Get<FakeInspections>();

    internal ApprovalService Approvals => Server.Get<ApprovalService>();

    /// <summary>Absender im Büro: „lena“.</summary>
    public PrincipalRef Sender => _people["lena"];

    /// <summary>
    /// Startet einen Server mit einer Strecke vom Büro in die Anlage. Es gibt lena (gibt ab), frank und greta (geben frei), ivo (prüft), nora (darf Notfreigaben), paul (holt ab) und viktor (liest).
    /// </summary>
    public static async Task<Gate> OpenAsync(DatabaseKind kind = DatabaseKind.Sqlite, Func<RouteInfo, RouteInfo>? route = null)
    {
        var server = await WindfangFixture.StartAsync(kind, services: s => s.AddFakeRoutes().AddFakeVault().AddFakeInspections().AddSingleton<StoredShipments>()
            .AddSingleton<IShipments>(x => x.GetRequiredService<StoredShipments>()).AddSingleton<IShipmentFlow>(x => x.GetRequiredService<StoredShipments>()).AddSingleton<IPickups>(x => x.GetRequiredService<StoredShipments>()));
        var gate = new Gate(server, await server.Get<FakeRoutes>().AddAsync(server, change: route));
        var emergency = (await server.Get<RoleService>().CreateAsync(server.System, new RoleInput { Name = "Nachtschicht" })).Id;
        await server.GrantAsync(gate.Route.Id, emergency, RouteRight.Emergency, RouteRight.Collect);
        await gate.AddAsync("lena", Side.Office, await server.BuiltInRoleAsync(BuiltInRoles.Sender));
        foreach (var name in new[] { "frank", "greta" }) await gate.AddAsync(name, Side.Plant, await server.BuiltInRoleAsync(BuiltInRoles.Approver));
        await gate.AddAsync("ivo", Side.Plant, await server.BuiltInRoleAsync(BuiltInRoles.Inspector));
        await gate.AddAsync("nora", Side.Plant, emergency);
        await gate.AddAsync("paul", Side.Plant, await server.BuiltInRoleAsync(BuiltInRoles.Collector));
        await gate.AddAsync("viktor", Side.Plant, await server.BuiltInRoleAsync(BuiltInRoles.Viewer));
        return gate;
    }

    /// <summary>Legt eine Person an.</summary>
    public async Task<PrincipalRef> AddAsync(string name, Side side, params string[] roles)
    {
        var user = await Server.CreatePersonAsync(name, side == Side.Management ? [Side.Management] : [Side.Office, Side.Plant], roles);
        await Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET email = @mail WHERE id = @Id", new { mail = name + "@werk.example", user.Id }));
        return _people[name] = new PrincipalRef(user.Id, user.DisplayName, ActorKind.User);
    }

    public PrincipalRef this[string name] => _people[name];

    /// <summary>Rechte einer Person, wie sie jetzt gelten.</summary>
    public async Task<IAccess> AsAsync(string name, Side side = Side.Plant) => (await Server.Get<IAccessFactory>().ForUserAsync(_people[name].Id!, side))!;

    /// <summary>Gibt als lena etwas ab.</summary>
    public Task<ShipmentInfo> SendAsync(params (string Name, string Content)[] files) => Shipments.SendAsync(Route.Id, Sender, files);

    /// <summary>Entscheidungen zu einer Sendung.</summary>
    public Task<IReadOnlyList<DecisionInfo>> DecisionsAsync(string id) => Server.Db.ReadAsync(r => Server.Get<IApprovals>().DecisionsAsync(r, id));

    /// <summary>Was jemand gerade darf.</summary>
    public async Task<DecisionOptions> OptionsAsync(string name, string id)
    {
        var access = await AsAsync(name);
        return await Server.Db.ReadAsync(r => Server.Get<IApprovals>().OptionsAsync(r, access, id));
    }

    /// <summary>Fragt die Freigabestelle.</summary>
    public async Task<ReleaseResult> CheckAsync(string id, string name = "paul", Side side = Side.Plant)
    {
        var access = await AsAsync(name, side);
        return await Server.Db.ReadAsync(r => Server.Get<IReleaseGate>().CheckAsync(r, access, id));
    }

    public ValueTask DisposeAsync() => Server.DisposeAsync();
}
