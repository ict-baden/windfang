// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Inspection;

/// <summary>Server mit echten Strecken, echter Prüfung samt Hilfsprozess und einem nachgebauten <c>clamd</c>; Tresor, Sendungen und Freigabe sind Nachbauten.</summary>
internal sealed class InspectionServer : IAsyncDisposable
{
    /// <summary>Schnell genug für Tests; auf das Ergebnis wartet <see cref="UntilAsync"/>.</summary>
    public static readonly InspectionTimes Quick = new()
    {
        Poll = TimeSpan.FromMilliseconds(50), Status = TimeSpan.FromMilliseconds(200), Again = TimeSpan.FromMilliseconds(100), Failed = TimeSpan.FromMilliseconds(200), Sweep = TimeSpan.FromMilliseconds(500),
        Retries = [TimeSpan.FromMilliseconds(100)],
    };

    private InspectionServer(WindfangFixture server) => Server = server;

    public WindfangFixture Server { get; }

    /// <summary>Der nachgebaute Scanner.</summary>
    public ClamdReplica Clamd { get; private set; } = null!;

    /// <summary>Kennung des eingerichteten Scanners.</summary>
    public string ScannerId { get; private set; } = "";

    /// <summary>Strecke vom Büro in die Anlage, in Betrieb.</summary>
    public RouteItem Route { get; private set; } = null!;

    public FakeShipments Shipments => Server.Get<FakeShipments>();

    public static Action<IServiceCollection> Replicas => s => s.AddFakeVault().AddFakeShipments().AddFakeApprovals().AddSingleton(Quick);

    public static Task<InspectionServer> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, RouteInput? route = null, ScannerConfig? config = null) => StartAsync(kind, route, config, null);

    /// <summary>Mit einem echten <c>clamd</c> statt des Nachbaus. Wie alt dessen Signaturen sind, ist hier gleich; geprüft wird bis 2 MB, damit die Grenze leicht zu überschreiten ist.</summary>
    public static Task<InspectionServer> StartRealAsync(string address, RouteInput route) => StartAsync(DatabaseKind.Sqlite, route, new ScannerConfig { MaxMegabytes = 2, WarnDays = 365, MaxDays = 365, ConnectSeconds = 60 }, address);

    /// <summary>Alle Module echt, nur die Dateiprüfung sagt, was der Test vorgibt. Abgeschickt wird über <see cref="ShipmentService"/>.</summary>
    public static Task<InspectionServer> StartWholeAsync(DatabaseKind kind, RouteInput route, IFileInspector inspector, InspectionTimes? times = null) => StartAsync(kind, route, null, null, s => s.AddSingleton(times ?? Quick).AddSingleton(inspector));

    /// <summary>Die Warteschlange mit einer Dateiprüfung, die der Test vorgibt, und eigenem Takt.</summary>
    public static Task<InspectionServer> StartQueueAsync(DatabaseKind kind, IFileInspector inspector, InspectionTimes times) =>
        StartAsync(kind, null, null, null, s => s.AddFakeVault().AddFakeShipments().AddFakeApprovals().AddSingleton(times).AddSingleton(inspector));

    private static async Task<InspectionServer> StartAsync(DatabaseKind kind, RouteInput? route, ScannerConfig? config, string? address, Action<IServiceCollection>? services = null)
    {
        var server = await WindfangFixture.StartAsync(kind, services: services ?? Replicas);
        var result = new InspectionServer(server) { Clamd = new ClamdReplica(() => server.Time.GetUtcNow()) };
        try
        {
            var scanner = await server.Get<ScannerService>().CreateAsync(server.System, new ScannerInput
            {
                Name = "ClamAV", Kind = ScannerKind.ClamAv, Settings = address is null ? (config ?? new ScannerConfig { TimeoutSeconds = 60 }) with { Address = result.Clamd.Address, MaxMegabytes = 1 } : config! with { Address = address },
            });
            result.ScannerId = scanner.Id;
            await result.UntilReadyAsync(true);
            result.Route = await server.Get<RouteService>().CreateAsync(server.System, (route ?? new RouteInput()) with { Name = "Rezepte", From = Side.Office, State = RouteState.Active, Roles = await SuggestedAsync(server) });
            return result;
        }
        catch
        {
            await result.DisposeAsync();
            throw;
        }
    }

    /// <summary>Übliche Rechte der mitgelieferten Rollen.</summary>
    public static async Task<IReadOnlyList<RouteRoleInput>> SuggestedAsync(WindfangFixture server)
    {
        var roles = new List<RouteRoleInput>();
        foreach (var (role, rights) in RouteRights.Suggested) roles.Add(new RouteRoleInput(await server.BuiltInRoleAsync(role), rights));
        return roles;
    }

    /// <summary>Schickt eine Sendung ab, wie das Modul <c>shipments</c> es täte.</summary>
    public async Task<string> SubmitAsync(params (string Name, byte[] Content)[] files)
    {
        var shipment = Shipments.Put(Route.Id, ShipmentState.Checking, Actor.System().ToRef(), files);
        await Server.Db.WriteAsync(tx => Server.Get<IInspections>().EnqueueAsync(tx, shipment.Id, InspectionCause.Submitted));
        return shipment.Id;
    }

    public Task<string> SubmitAsync(string name, string text) => SubmitAsync((name, Encoding.UTF8.GetBytes(text)));

    public ShipmentInfo Shipment(string id) => Shipments.All.Single(s => s.Id == id);

    /// <summary>Wartet, bis die Sendung in diesem Zustand ist.</summary>
    public async Task<ShipmentInfo> UntilAsync(string id, ShipmentState state)
    {
        ShipmentInfo? seen = null; // gleich danach kann die Sendung schon weiter sein, etwa bei einer Wiederholung
        await WaitAsync(() => Task.FromResult((seen = Shipment(id)).State == state), () => $"Erwartet {state}, ist {Shipment(id).State} ({Shipment(id).StateReason?.Key})");
        // Der Nachbau der Sendungen kennt keine Transaktion: Er zeigt den Zustand schon, bevor die Datenbank das Ergebnis festgeschrieben hat.
        await WaitAsync(async () => (await RunsAsync(id)).All(r => r.State != InspectionState.Running), () => "Eine Prüfung wird nicht fertig.");
        return seen!;
    }

    public Task UntilReadyAsync(bool ready) => WaitAsync(async () => await ReadyAsync() == ready, () => $"Der Scanner wurde nicht {(ready ? "bereit" : "gesperrt")}.");

    public Task<bool> ReadyAsync() => Server.Db.ReadAsync(r => Server.Get<IInspections>().IsReadyAsync(r));

    public Task<bool> CurrentAsync(string id) => Server.Db.ReadAsync(r => Server.Get<IInspections>().IsCurrentAsync(r, id));

    public Task<IReadOnlyList<InspectionInfo>> RunsAsync(string id) => Server.Db.ReadAsync(r => Server.Get<IInspections>().RunsAsync(r, id));

    /// <summary>Neue Signaturen: Der Scanner nennt eine höhere Nummer, und der Server fragt ihn gleich.</summary>
    public async Task RenewSignaturesAsync()
    {
        Clamd.Signatures++;
        await WaitAsync(async () =>
        {
            try
            {
                await Server.Get<ScannerPool>().TestAsync(ScannerId, default);
                return true;
            }
            catch (ApiException)
            {
                return false; // die täglichen Proben laufen gerade
            }
        }, () => "Der Scanner wurde nicht getestet.");
    }

    /// <summary>Wartet auf eine Bedingung, höchstens eine Minute.</summary>
    public static async Task WaitAsync(Func<Task<bool>> condition, Func<string> failure)
    {
        var until = Environment.TickCount64 + 60_000;
        while (!await condition())
        {
            if (Environment.TickCount64 > until) Assert.Fail(failure());
            await Task.Delay(20);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Server.DisposeAsync();
        if (Clamd is not null) await Clamd.DisposeAsync();
    }
}
