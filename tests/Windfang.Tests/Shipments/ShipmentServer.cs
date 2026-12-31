// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;
using Windfang.Tests.Vault;

namespace Windfang.Tests.Shipments;

/// <summary>Server mit echtem Tresor und echten Sendungen; Strecken, Prüfung und Freigabe sind Nachbauten. Dazu eine Strecke vom Büro in die Anlage und je Rolle eine Person.</summary>
internal sealed class ShipmentServer : IAsyncDisposable
{
    public required WindfangFixture Fixture { get; init; }

    public RouteInfo Route { get; private set; } = null!;

    public IAccess Sender { get; private set; } = null!;

    public IAccess Approver { get; private set; } = null!;

    public IAccess Collector { get; private set; } = null!;

    public ShipmentService Shipments => Fixture.Get<ShipmentService>();

    public PickupService Pickups => Fixture.Get<PickupService>();

    public FakeInspections Inspections => Fixture.Get<FakeInspections>();

    public Db Db => Fixture.Db;

    public static async Task<ShipmentServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, Func<RouteInfo, RouteInfo>? route = null, Func<WindfangOptions, WindfangOptions>? configure = null)
    {
        var server = new ShipmentServer { Fixture = await WindfangFixture.StartAsync(kind, configure, Replicas) };
        server.Route = await server.Fixture.Get<FakeRoutes>().AddAsync(server.Fixture, "Rezepte → Linie 2", route);
        server.Sender = await server.PersonAsync(BuiltInRoles.Sender, Side.Office);
        server.Approver = await server.PersonAsync(BuiltInRoles.Approver, Side.Plant);
        server.Collector = await server.PersonAsync(BuiltInRoles.Collector, Side.Plant);
        return server;
    }

    public static void Replicas(IServiceCollection services) => services.AddFakeRoutes().AddFakeInspections().AddFakeApprovals();

    /// <summary>Person mit einer mitgelieferten Rolle; ihr Anmeldename ist <c>rolle-seite</c>.</summary>
    public async Task<IAccess> PersonAsync(string role, Side side, string suffix = "")
    {
        var user = await Fixture.CreatePersonAsync($"{role}-{EnumText.Of(side)}{suffix}", [side], await Fixture.BuiltInRoleAsync(role));
        await Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET email = @mail WHERE id = @Id", new { mail = $"{role}{suffix}@werk.example", user.Id }));
        return (await Fixture.Get<IAccessFactory>().ForUserAsync(user.Id, side))!;
    }

    public Task<TestClient> SignInAsync(string role, Side side, string suffix = "") => Fixture.SignInAsync($"{role}-{EnumText.Of(side)}{suffix}", side: side);

    /// <summary>Entwurf mit fertigen Dateien.</summary>
    public async Task<ShipmentInfo> DraftAsync(params (string Name, byte[] Content)[] files)
    {
        var draft = await Shipments.CreateAsync(Sender, new ShipmentDraft { RouteId = Route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
        foreach (var (name, content) in files)
        {
            var file = await Shipments.AddFileAsync(Sender, draft.Id, new ShipmentFileInput(name, content.Length));
            if (content.Length > 0) await Shipments.AppendAsync(Sender, draft.Id, file.Position, 0, content, VaultTests.Sha(content));
        }
        return draft;
    }

    /// <summary>Abgeschickte Sendung mit einer kleinen Datei; die Nachbauten prüfen sofort.</summary>
    public async Task<ShipmentInfo> SendAsync(string name = "rezept.csv") => await Shipments.SubmitAsync(Sender, (await DraftAsync((name, Bytes("Menge;Zutat\n5;Hefe\n")))).Id);

    /// <summary>Freigegebene Sendung.</summary>
    public async Task<ShipmentInfo> ReleaseAsync(params (string Name, byte[] Content)[] files)
    {
        var sent = files.Length == 0 ? await SendAsync() : await Shipments.SubmitAsync(Sender, (await DraftAsync(files)).Id);
        await Fixture.Get<FakeApprovals>().ApproveAsync(sent.Id, Approver.Actor);
        return await GetAsync(sent.Id);
    }

    public async Task<ShipmentInfo> GetAsync(string id) => (await Db.ReadAsync(r => Shipments.GetAsync(r, id)))!;

    public Task<ShipmentInfo> MoveAsync(string id, ShipmentState from, ShipmentState to, ShipmentReason? reason = null) => Db.WriteAsync(tx => Fixture.Get<IShipmentFlow>().MoveAsync(tx, id, from, to, Actor.System(), reason));

    /// <summary>Holt eine Datei ganz oder ab einer Stelle.</summary>
    public async Task<(string PickupId, byte[] Content)> CollectAsync(IAccess access, string id, int position, long from = 0, long? length = null)
    {
        await using var delivery = await Pickups.OpenAsync(access, id, position);
        await delivery.BeginAsync(from, default);
        using var target = new MemoryStream();
        await delivery.SendAsync(from, length ?? delivery.File.Size - from, target, default);
        return (delivery.PickupId, target.ToArray());
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    public ValueTask DisposeAsync() => Fixture.DisposeAsync();
}
