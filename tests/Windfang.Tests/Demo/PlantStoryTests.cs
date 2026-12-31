// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Demo;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Demo;

/// <summary>Die Geschichte des Beispielwerks: jeder Zustand, richtige Reihenfolge, keine Regel umgangen, in jeder Sprache erzählbar.</summary>
public sealed class PlantStoryTests
{
    // Donnerstagmittag, mitten in einer Woche; die Geschichte muss von jedem Tag aus aufgehen
    private static readonly DateTimeOffset Present = new(2026, 6, 11, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ThreeMonthsWithEveryState()
    {
        await using var told = await TellAsync("de", Present);
        var all = told.Shipments.All;
        Assert.InRange(all.Count, 50, 70);
        Assert.Equal(Enum.GetValues<ShipmentState>().Order(), all.Select(s => s.State).Distinct().Order());
        Assert.All(all, s => Assert.InRange(s.StateSince, Present - DemoContext.History, Present.AddMinutes(5)));
        Assert.Equal(4, all.Select(s => s.RouteId).Distinct().Count());

        var held = Assert.Single(all, s => s.State == ShipmentState.Held);
        Assert.Equal(HoldKind.Content, held.StateReason!.Hold);
        Assert.Equal(2, all.Count(s => s.State == ShipmentState.Rejected)); // ein Fund, eine falsche Endung
        Assert.Equal("Orangenlimonade, neue Süßung", all.Where(s => s.State == ShipmentState.AwaitingApproval).MaxBy(s => s.SubmittedAt)!.Subject);
        Assert.Single(all, s => s.State == ShipmentState.Checking);
        Assert.Contains(all, s => s.State == ShipmentState.Available && s.RouteId == told.RouteTo(Side.Office));
    }

    [Fact]
    public async Task DecisionsAndPickupsFollowTheRules()
    {
        await using var told = await TellAsync("de", Present);
        var db = told.Server.Db;
        var kinds = new HashSet<DecisionKind>();
        foreach (var shipment in told.Shipments.All)
        {
            var decisions = await db.ReadAsync(r => told.Server.Get<IApprovals>().DecisionsAsync(r, shipment.Id));
            kinds.UnionWith(decisions.Select(d => d.Kind));
            Assert.All(decisions, d => Assert.False(d.Own, "Wer abgibt, gibt nicht frei"));
            var events = await db.ReadAsync(r => told.Shipments.EventsAsync(r, shipment.Id));
            Assert.Equal(events.OrderBy(e => e.At).Select(e => e.At), events.Select(e => e.At));
            if (shipment.State == ShipmentState.Collected) Assert.All(Assert.Single(told.Shipments.Pickups, p => p.Ticket.ShipmentId == shipment.Id).Files.Values, f => Assert.True(f.Complete));
        }
        Assert.Contains(DecisionKind.Emergency, kinds);
        Assert.Contains(told.Shipments.Pickups, p => p.Form == PickupForm.Package);

        // Notfreigabe mitten in der Nacht, durch den, der da ist
        var emergency = told.Story.Decided.Single(d => d.Kind == DecisionKind.Emergency);
        Assert.InRange(emergency.At.Hour, 0, 4);
        Assert.Equal(DemoAccounts.Collector, emergency.Account);
        Assert.Contains(told.Story.Decided, d => d.Kind == DecisionKind.Acknowledged && d.ShipmentId == emergency.ShipmentId && d.Account == DemoAccounts.Approver && d.At > emergency.At);
        Assert.Contains(told.Story.Decided, d => d.Kind == DecisionKind.Exception && d.Account == DemoAccounts.Inspector && d.Reason is not null);
    }

    [Fact]
    public async Task VendorChecksumsMatchAndTheDraftIsUnfinished()
    {
        await using var told = await TellAsync("de", Present);
        var files = new List<ShipmentFileInfo>();
        foreach (var shipment in told.Shipments.All) files.AddRange(await told.Server.Db.ReadAsync(r => told.Shipments.FilesAsync(r, shipment.Id)));
        Assert.InRange(files.Count(f => f.VendorSha256 is not null), 6, 12);
        Assert.All(files.Where(f => f.VendorSha256 is not null), f => Assert.Equal(f.VendorSha256, f.Sha256));
        var draft = Assert.Single(told.Shipments.All, s => s.State == ShipmentState.Draft);
        Assert.Equal([true, false], files.Where(f => f.ShipmentId == draft.Id).OrderBy(f => f.Position).Select(f => f.Sha256 is not null));
        Assert.All(files.Where(f => f.ShipmentId != draft.Id), f => Assert.NotNull(f.Sha256));
    }

    /// <summary>Alle Sprachen, und jeder Wochentag, jede Tageszeit und ein Jahreswechsel als Gegenwart.</summary>
    [Theory]
    [InlineData("en", "2026-06-12T00:05:00Z")]
    [InlineData("es", "2026-06-13T03:00:00Z")]
    [InlineData("fr", "2026-06-14T23:55:00Z")]
    [InlineData("zh-Hans", "2027-01-04T08:00:00Z")]
    public async Task EveryLanguageAndDay(string language, string present)
    {
        var now = DateTimeOffset.Parse(present, System.Globalization.CultureInfo.InvariantCulture);
        await using var told = await TellAsync(language, now);
        var all = told.Shipments.All;
        Assert.Equal(Enum.GetValues<ShipmentState>().Order(), all.Select(s => s.State).Distinct().Order());
        Assert.All(all, s => Assert.True(s.StateSince <= now.AddMinutes(5), s.Subject));
        var german = new DemoTexts(told.Server.Get<ITexts>(), "de");
        Assert.DoesNotContain(all, s => s.Purpose == german["orange.purpose"]);
    }

    private static async Task<Told> TellAsync(string language, DateTimeOffset present)
    {
        var clock = new DemoTime(new ShiftedTime(present));
        var server = await WindfangFixture.StartEmptyAsync(configure: o => o with { DemoLanguage = language }, services: s => s.AddFakeModules().AddSingleton<TimeProvider>(clock));
        try
        {
            var context = new DemoContext(server.Services);
            clock.TravelTo(clock.Present - DemoContext.History);
            await new SecurityDemo().SeedAsync(context, CancellationToken.None);
            var story = new Story(server);
            await story.SeedAsync(context, CancellationToken.None);
            clock.Return();
            return new Told(server, story);
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private sealed record Told(WindfangFixture Server, Story Story) : IAsyncDisposable
    {
        public FakeShipments Shipments => Server.Get<FakeShipments>();

        public string RouteTo(Side side) => Story.RouteIds.Single(r => r.Value == side).Key;

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    /// <summary>Die Geschichte mit den Nachbauten; geurteilt wird mit der echten Prüf-Engine.</summary>
    private sealed class Story : PlantStory
    {
        private readonly WindfangFixture _server;
        private readonly Dictionary<string, byte[]> _contents = new(StringComparer.Ordinal);

        public Story(WindfangFixture server)
        {
            _server = server;
            var inspections = server.Get<FakeInspections>();
            inspections.Paused = true;
            inspections.Judge = file => Encoding.UTF8.GetString(_contents[file.Id]).Contains(DemoFiles.ScannerMark, StringComparison.Ordinal)
                ? Verdict.Blocked
                : new FileInspector().InspectAsync(file.Name, new DemoFilesTests.Source(_contents[file.Id]), new InspectionPolicy(), CancellationToken.None).GetAwaiter().GetResult().Verdict;
        }

        public Dictionary<string, Side> RouteIds { get; } = [];

        public List<(DateTimeOffset At, DecisionKind Kind, string Account, string ShipmentId, string? Reason)> Decided { get; } = [];

        protected override async Task<string> CreateRouteAsync(DemoContext context, DemoRoute route, CancellationToken ct)
        {
            Assert.NotEmpty(context.Texts[$"route.{route.Key}.text"]);
            Assert.All(route.Types, t => Assert.NotNull(IctBaden.Inspection.Types.FileTypes.Find(t)));
            var created = await _server.Get<FakeRoutes>().AddAsync(_server, context.Texts["route." + route.Key], r => r with { From = route.From, To = route.From == Side.Office ? Side.Plant : Side.Office, Approval = route.Approval, AllowUnchecked = route.AllowUnchecked });
            foreach (var (role, rights) in route.Rights) await _server.GrantAsync(created.Id, await _server.BuiltInRoleAsync(role), [.. rights]);
            RouteIds[created.Id] = created.To;
            return created.Id;
        }

        protected override async Task InspectAsync(DemoContext context, CancellationToken ct)
        {
            var (inspections, shipments) = (_server.Get<FakeInspections>(), _server.Get<FakeShipments>());
            foreach (var (id, cause) in inspections.Enqueued.ToList())
            {
                foreach (var file in await _server.Db.ReadAsync(r => shipments.FilesAsync(r, id)))
                {
                    await using var content = await _server.Get<FakeVault>().OpenForInspectionAsync(file.BlobId, ct);
                    var bytes = new byte[content.Length];
                    await content.ReadAsync(0, bytes, ct);
                    _contents[file.Id] = bytes;
                }
                inspections.Paused = false;
                await _server.Db.WriteAsync(tx => inspections.EnqueueAsync(tx, id, cause), ct);
                inspections.Paused = true;
            }
            inspections.Enqueued.Clear();
        }

        protected override async Task DecideAsync(DemoContext context, DecisionKind kind, IAccess access, string shipmentId, string? reason, CancellationToken ct)
        {
            var route = _server.Get<FakeShipments>().All.Single(s => s.Id == shipmentId).RouteId;
            var right = kind switch { DecisionKind.Exception => RouteRight.Inspect, DecisionKind.Emergency => RouteRight.Emergency, _ => RouteRight.Approve };
            Assert.True(access.HasOnRoute(route, right), $"{kind}: Recht fehlt");
            Decided.Add((context.Time.GetUtcNow(), kind, context.UserIds.Single(u => u.Value == access.Actor.Id).Key, shipmentId, reason));
            if (kind is DecisionKind.Approved or DecisionKind.Emergency) await _server.Get<FakeApprovals>().ApproveAsync(shipmentId, access.Actor, kind);
            if (kind == DecisionKind.Declined) await MoveAsync(shipmentId, ShipmentState.AwaitingApproval, ShipmentState.Declined, access.Actor);
            if (kind == DecisionKind.Exception) await MoveAsync(shipmentId, ShipmentState.Held, ShipmentState.AwaitingApproval, access.Actor);
        }

        protected override async Task KeepDeadlinesAsync(DemoContext context, CancellationToken ct)
        {
            foreach (var due in _server.Get<FakeShipments>().All.Where(s => s.State == ShipmentState.Available && s.ExpiresAt <= context.Time.GetUtcNow())) await MoveAsync(due.Id, ShipmentState.Available, ShipmentState.Expired, Actor.System());
        }

        private Task MoveAsync(string id, ShipmentState from, ShipmentState to, Actor actor) => _server.Db.WriteAsync(tx => _server.Get<IShipmentFlow>().MoveAsync(tx, id, from, to, actor));
    }
}
