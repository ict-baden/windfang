// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Inspection;

/// <summary>Große oder feindliche Dateien eines Absenders dürfen niemanden sonst aufhalten: Reihenfolge, Wiederholungen, Platz.</summary>
public sealed class QueueTests
{
    /// <summary>Hält jede Prüfung an, bis der Test sie weiterlässt.</summary>
    private sealed class SteppedInspector : IFileInspector
    {
        public ConcurrentQueue<string> Seen { get; } = [];
        public SemaphoreSlim Go { get; } = new(0);

        public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, CancellationToken ct)
        {
            Seen.Enqueue(fileName);
            await Go.WaitAsync(ct);
            return new InspectionReport(Verdict.Allowed, "text", [], true, "test");
        }
    }

    [DbTheory]
    public async Task Senders_take_turns(DatabaseKind kind)
    {
        var inspector = new SteppedInspector();
        await using var s = await InspectionServer.StartQueueAsync(kind, inspector, InspectionServer.Quick with { Slots = 1 });
        await s.SubmitAsync([.. Enumerable.Range(1, 4).Select(i => ($"viel{i}.txt", "x"u8.ToArray()))]);
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count == 1), () => "Die erste Prüfung begann nicht.");
        // Alles Weitere kommt später und ist trotzdem gleich nach der laufenden Datei an der Reihe
        await s.SubmitAsync("wenig.txt", "x");
        await s.SubmitAsync(("zwei1.txt", "x"u8.ToArray()), ("zwei2.txt", "x"u8.ToArray()));
        inspector.Go.Release(100);
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count == 7), () => "Es fehlen Prüfungen.");
        Assert.Equal(["viel", "wenig", "zwei", "viel", "zwei", "viel", "viel"], inspector.Seen.Select(n => n[..^4].TrimEnd('1', '2', '3', '4')));
    }

    [DbTheory]
    public async Task A_file_that_always_runs_out_of_time_is_not_tried_for_ever(DatabaseKind kind)
    {
        Finding Failure(string id) => new(id, Verdict.Unchecked, "", id == FindingIds.InspectionTimeout ? new Dictionary<string, string> { ["limit"] = "10" } : []);
        var inspector = new FakeInspector { Findings = name => [Failure(name == "platz.zip" ? FindingIds.InspectionSpace : name == "speicher.zip" ? FindingIds.InspectionMemory : FindingIds.InspectionTimeout)] };
        await using var s = await InspectionServer.StartQueueAsync(kind, inspector, InspectionServer.Quick);
        async Task<ShipmentInfo> UntilContentAsync(string id)
        {
            await InspectionServer.WaitAsync(() => Task.FromResult(s.Shipment(id) is { State: ShipmentState.Held, StateReason.Hold: HoldKind.Content }), () => "Die Datei wird endlos wiederholt.");
            return s.Shipment(id);
        }

        foreach (var name in new[] { "langsam.zip", "speicher.zip" })
        {
            var id = await s.SubmitAsync(name, "x");
            var held = await UntilContentAsync(id);
            Assert.Equal("inspection.reason.unable", held.StateReason!.Key);
            var runs = await s.RunsAsync(id);
            Assert.Equal([InspectionState.Done, InspectionState.Failed, InspectionState.Failed], runs.Select(r => r.State));
            Assert.All(runs, r => Assert.Equal(Verdict.Unchecked, r.Verdict));
        }
        // Fehlt nur Platz auf dem Server, liegt es nicht an der Datei: Sie kommt wieder an die Reihe
        var space = await s.SubmitAsync("platz.zip", "x");
        await InspectionServer.WaitAsync(async () => (await s.RunsAsync(space)).Count > 4, () => "Die Prüfung wurde nicht wiederholt.");
        Assert.DoesNotContain(await s.RunsAsync(space), r => r.State == InspectionState.Done);
    }

    [Fact]
    public async Task Unpacking_leaves_room_for_uploads_and_the_reserve()
    {
        const long mega = 1L << 20;
        var free = 1000 * mega;
        await using var server = await WindfangFixture.StartAsync(services: s => s.AddSingleton(new VaultLimits { Reserve = 100 * mega, FreeBytes = () => free }));
        var (space, vault) = (server.Get<InspectionSpace>(), server.Get<IVault>());
        Task<VaultBlob> Announce(string person, long size) => server.Db.WriteAsync(tx => vault.BeginAsync(tx, new PrincipalRef(person, person, ActorKind.User), size));
        await Announce("u1", 500 * mega);

        using var first = space.Begin();
        Assert.True(await first.TakeAsync(300 * mega, default)); // 1000 frei, 500 angekündigt, 100 Reserve
        using (var second = space.Begin()) Assert.False(await second.TakeAsync(101 * mega, default));
        // Zugesagt, aber noch nicht geschrieben: Auch ein Upload sieht das
        await Announce("u2", 200 * mega).Throws(VaultErrors.DiskFull);
        Assert.Equal(300 * mega, space.Used);

        // Bei der nächsten Bitte liegt das erste Stück auf der Platte
        free -= 300 * mega;
        Assert.True(await first.TakeAsync(100 * mega, default));
        free -= 100 * mega;
        Assert.False(await first.TakeAsync(1, default));
        first.Return(400 * mega);
        free += 400 * mega;
        Assert.Equal((0L, 0L), (space.Used, server.Get<PromisedSpace>().Bytes));
        using (var third = space.Begin()) Assert.True(await third.TakeAsync(400 * mega, default));
        Assert.Equal((0L, 0L), (space.Used, server.Get<PromisedSpace>().Bytes));

        // Alle zusammen haben eine Grenze, auch wenn noch viel frei ist
        free = 1L << 50;
        using var greedy = space.Begin();
        Assert.True(await greedy.TakeAsync(space.Largest, default));
        using (var late = space.Begin()) Assert.False(await late.TakeAsync(1, default));
    }
}
