// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;
using Windfang.Tests.Vault;

namespace Windfang.Tests.Inspection;

/// <summary>Große oder feindliche Dateien eines Absenders dürfen niemanden sonst aufhalten: Reihenfolge, Wiederholungen, Platz.</summary>
public sealed class QueueTests
{
    /// <summary>Hält jede Prüfung an, bis der Test sie weiterlässt.</summary>
    private sealed class SteppedInspector : IFileInspector
    {
        public ConcurrentQueue<string> Seen { get; } = [];
        public SemaphoreSlim Go { get; } = new(0);

        public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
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

    /// <summary>Große warten am Scanner aufeinander. Belegten sie dabei alle Plätze, stünde auch alles Kleine, sogar vom selben Absender.</summary>
    [DbTheory]
    public async Task Large_files_leave_places_for_small_ones(DatabaseKind kind)
    {
        var inspector = new SteppedInspector();
        await using var s = await InspectionServer.StartQueueAsync(kind, inspector, InspectionServer.Quick with { Slots = 4, LargeBytes = 1000 });
        await SubmitAsync(1, [.. Enumerable.Range(1, 8).Select(i => ($"gross{i}.txt", 1000))]);
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count >= 2), () => "Die ersten Prüfungen begannen nicht.");
        await SubmitAsync(2, ("klein1.txt", 999), ("klein2.txt", 10));

        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count(n => n.StartsWith("klein", StringComparison.Ordinal)) == 2), () => "Kleines wartet auf Großes.");
        Assert.Equal(2, inspector.Seen.Count(n => n.StartsWith("gross", StringComparison.Ordinal)));
        inspector.Go.Release(100);
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count == 10), () => "Es fehlen Prüfungen.");

        // Der Nachbau der Sendungen schreibt keine Zeilen; die Warteschlange liest daraus die Größe
        async Task SubmitAsync(int number, params (string Name, int Size)[] files)
        {
            var shipment = s.Shipments.Put(s.Route.Id, ShipmentState.Checking, Actor.System().ToRef(), [.. files.Select(f => (f.Name, new byte[f.Size]))]);
            await s.Server.Db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("INSERT INTO shipments (id, number, route_id, sender_id, sender, subject, purpose, state, state_since, created_at, version) VALUES (@Id, @number, @RouteId, 'lena', '', '', '', 'checking', 0, 0, 1)", new { shipment.Id, number, shipment.RouteId });
                foreach (var file in await s.Shipments.FilesAsync(tx, shipment.Id))
                    await tx.ExecuteAsync("INSERT INTO shipment_files (id, shipment_id, position, blob_id, name, size) VALUES (@Id, @shipment, @Position, @BlobId, @Name, @Size)", new { file.Id, shipment = shipment.Id, file.Position, file.BlobId, file.Name, file.Size });
                await s.Server.Get<IInspections>().EnqueueAsync(tx, shipment.Id, InspectionCause.Submitted);
            });
        }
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
            // Der Nachbau der Sendungen zeigt den Zustand schon, bevor die Datenbank das Ergebnis festgeschrieben hat
            await InspectionServer.WaitAsync(async () => (await s.RunsAsync(id)).All(r => r.State != InspectionState.Running), () => "Eine Prüfung wird nicht fertig.");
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

    /// <summary>
    /// Kommen neue Signaturen, nachdem das erste Stück eines Archivs geprüft ist, gilt das Archiv mit dem alten Stand. Der darf danach nicht als der neueste dastehen: Sonst ginge das Archiv
    /// hinaus, und alles schon neu Geprüfte käme noch einmal an die Reihe.
    /// </summary>
    [DbTheory]
    public async Task Signatures_that_arrive_during_a_long_check_stay_the_newest(DatabaseKind kind)
    {
        var inspector = new GatedInspector { Unpacks = true, IsOpen = _ => false };
        await using var s = await InspectionServer.StartQueueAsync(kind, inspector, InspectionServer.Quick);
        var id = await s.SubmitAsync("lang.zip", "x");
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count == 1), () => "Die Prüfung begann nicht.");
        await s.RenewSignaturesAsync();
        var (newest, renewedAt) = await NewestAsync();
        // Bis das Archiv fertig ist, vergeht mehr Zeit, als alle Scans zusammen brauchten
        s.Server.Time.Advance(TimeSpan.FromMinutes(1));
        inspector.IsOpen = _ => true;
        await InspectionServer.WaitAsync(async () => (await s.RunsAsync(id)).Any(r => r.State == InspectionState.Done), () => "Die Prüfung wurde nicht fertig.");
        Assert.Equal(0, await s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM scanner_checks WHERE at > @renewedAt AND signature_stamp <> @newest", new { renewedAt, newest })));
        // Das Archiv selbst wird mit dem neuen Stand noch einmal geprüft
        await InspectionServer.WaitAsync(async () => await s.CurrentAsync(id) && (await s.RunsAsync(id)).Count == 2, () => "Das Archiv wurde nicht erneuert.");

        async Task<(string Stamp, long At)> NewestAsync() => await s.Server.Db.ReadAsync(async r =>
            (await r.ScalarAsync<string>("SELECT signature_stamp FROM scanner_checks ORDER BY at DESC, id DESC LIMIT 1") ?? "", await r.ScalarAsync<long>("SELECT MAX(at) FROM scanner_checks")));
    }

    /// <summary>
    /// Fehlt der Tresor, sagt eine gescheiterte Prüfung nichts über die Datei: Sie wartet auf ihn, ohne dass ein Fehlversuch zählt. Ist er zurück, kommt gleich an die Reihe, was sonst noch
    /// lange auf seinen nächsten Versuch wartete.
    /// </summary>
    [DbTheory]
    public async Task Checks_wait_for_the_vault_and_go_on_as_soon_as_it_is_back(DatabaseKind kind)
    {
        var broken = true;
        var inspector = new GatedInspector { IsOpen = name => name != "lang.zip" };
        await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput(), inspector, InspectionServer.Quick with { Slots = 2, Retries = [TimeSpan.FromHours(6)] });
        var server = s.Server;
        var mark = Path.Combine(server.Get<VaultFiles>().Folder, VaultFiles.MarkName);
        inspector.Findings = _ => broken || !File.Exists(mark) ? [new Finding(FindingIds.InspectionReadFailed, Verdict.Unchecked, "", new Dictionary<string, string>())] : [];
        var user = await server.CreatePersonAsync(BuiltInRoles.Sender, [Side.Office], await server.BuiltInRoleAsync(BuiltInRoles.Sender));
        var sender = (await server.Get<IAccessFactory>().ForUserAsync(user.Id, Side.Office))!;
        var failed = await SubmitAsync("fehler.csv");
        await UntilAsync(failed, ShipmentState.Held);
        var running = await SubmitAsync("lang.zip");
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Contains("lang.zip")), () => "Die Prüfung begann nicht.");

        // Wie ein Laufwerk, das nicht eingehängt ist: Der Ordner ist da, seine Kennung nicht.
        File.Move(mark, mark + ".weg");
        broken = false;
        inspector.IsOpen = _ => true;
        await InspectionServer.WaitAsync(async () => (await s.RunsAsync(running)).Single().State != InspectionState.Running, () => "Die Prüfung endete nicht.");
        Assert.Equal(InspectionState.Queued, (await s.RunsAsync(running)).Single().State);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT attempts FROM inspections WHERE shipment_id = @running", new { running })));
        Assert.Equal(ShipmentState.Checking, (await NowAsync(running)).State);

        File.Move(mark + ".weg", mark);
        await UntilAsync(running, ShipmentState.AwaitingApproval);
        await UntilAsync(failed, ShipmentState.AwaitingApproval);
        Assert.Single(await s.RunsAsync(running));

        async Task<string> SubmitAsync(string name)
        {
            var (shipments, content) = (server.Get<ShipmentService>(), "Menge;Zutat"u8.ToArray());
            var draft = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = s.Route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
            var file = await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput(name, content.Length));
            await shipments.AppendAsync(sender, draft.Id, file.Position, 0, content, VaultTests.Sha(content));
            return (await shipments.SubmitAsync(sender, draft.Id)).Id;
        }

        async Task<ShipmentInfo> NowAsync(string id) => (await server.Db.ReadAsync(r => server.Get<ShipmentService>().GetAsync(r, id)))!;

        async Task UntilAsync(string id, ShipmentState state)
        {
            ShipmentInfo? now = null;
            await InspectionServer.WaitAsync(async () => (now = await NowAsync(id)).State == state, () => $"Erwartet {state}, ist {now?.State} ({now?.StateReason?.Key})");
        }
    }

    private const long Mega = 1L << 20;

    /// <summary>Server mit vorgespieltem Platz. Was in <paramref name="apart"/> steht, liegt auf einem eigenen Laufwerk.</summary>
    private static Task<WindfangFixture> StartAsync(Func<long> free, Func<string, bool>? apart = null, Func<long>? own = null) => WindfangFixture.StartAsync(services: s =>
    {
        s.AddSingleton(new VaultLimits { Reserve = 100 * Mega, FreeBytes = () => free() });
        if (apart is not null) s.AddSingleton(p => new InspectionVolume(p.GetRequiredService<DataFolder>(), p.GetRequiredService<WindfangOptions>()) { AreSame = (_, other) => !apart(other), Free = _ => (own ?? free)() });
    });

    private static bool IsVault(string path) => Path.GetFileName(path) == "tresor";

    private static Task<VaultBlob> AnnounceAsync(WindfangFixture server, string person, long size) => server.Db.WriteAsync(tx => server.Get<IVault>().BeginAsync(tx, new PrincipalRef(person, person, ActorKind.User), size));

    [Fact]
    public async Task Unpacking_leaves_room_for_uploads_and_the_reserve()
    {
        var free = 1000 * Mega;
        await using var server = await StartAsync(() => free);
        var space = server.Get<InspectionSpace>();
        await AnnounceAsync(server, "u1", 500 * Mega);

        using var first = space.Begin();
        Assert.Equal(SpaceAnswer.Granted, await first.TakeAsync(300 * Mega, default)); // 1000 frei, 500 angekündigt, 100 Reserve
        using (var second = space.Begin()) Assert.Equal(SpaceAnswer.Busy, await second.TakeAsync(101 * Mega, default));
        // Zugesagt, aber noch nicht geschrieben: Auch ein Upload sieht das
        await AnnounceAsync(server, "u2", 200 * Mega).Throws(VaultErrors.DiskFull);
        Assert.Equal(300 * Mega, space.Used);

        // Bei der nächsten Bitte liegt das erste Stück auf der Platte
        free -= 300 * Mega;
        Assert.Equal(SpaceAnswer.Granted, await first.TakeAsync(100 * Mega, default));
        free -= 100 * Mega;
        Assert.Equal(SpaceAnswer.Busy, await first.TakeAsync(1, default));
        first.Return(400 * Mega);
        free += 400 * Mega;
        Assert.Equal((0L, 0L), (space.Used, server.Get<PromisedSpace>().Bytes));
        using (var third = space.Begin()) Assert.Equal(SpaceAnswer.Granted, await third.TakeAsync(400 * Mega, default));
        Assert.Equal((0L, 0L), (space.Used, server.Get<PromisedSpace>().Bytes));
    }

    [Fact]
    public async Task All_checks_together_get_half_of_a_large_disk()
    {
        var free = 100 * Mega + (40L << 30);
        await using var server = await StartAsync(() => free);
        var space = server.Get<InspectionSpace>();
        // Eine einzelne Datei darf mehr brauchen als die 8 GB, die es immer gibt
        using var large = space.Begin();
        Assert.Equal(SpaceAnswer.Granted, await large.TakeAsync(9L << 30, default));
        free -= 9L << 30;
        Assert.Equal(SpaceAnswer.Granted, await large.TakeAsync(11L << 30, default));
        // Die nächste muss warten, bis die große fertig ist
        using (var other = space.Begin()) Assert.Equal(SpaceAnswer.Busy, await other.TakeAsync(Mega, default));
        free -= 11L << 30;
        Assert.Equal(SpaceAnswer.TooLarge, await large.TakeAsync(Mega, default));

        free = 9L << 30;
        large.Return(20L << 30);
        using var small = space.Begin();
        Assert.Equal(SpaceAnswer.Granted, await small.TakeAsync(space.Least, default));
        free -= space.Least;
        Assert.Equal(SpaceAnswer.TooLarge, await small.TakeAsync(1, default));
    }

    [Fact]
    public async Task Another_folder_on_the_same_disk_does_not_bypass_the_reserve()
    {
        await using var server = await StartAsync(() => 0);
        // Ein Nachbarordner des Datenordners: anderer Pfad, dasselbe Laufwerk
        var neighbour = Path.Combine(Path.GetDirectoryName(server.Get<DataFolder>().Root)!, "nebenan");
        var volume = new InspectionVolume(server.Get<DataFolder>(), server.Get<WindfangOptions>() with { InspectionFolder = neighbour });
        Assert.True(volume.IsWithVault);
        Assert.True(volume.IsWithData);
        var space = new InspectionSpace(server.Get<IVault>(), server.Get<VaultLimits>(), new PromisedSpace(), volume);
        using var share = space.Begin();
        Assert.Equal(SpaceAnswer.Busy, await share.TakeAsync(Mega, default));
        // Was sich nicht feststellen lässt, gilt als geteilt
        Assert.True(new InspectionVolume(server.Get<DataFolder>(), server.Get<WindfangOptions>()) { AreSame = (_, _) => null }.IsWithVault);
    }

    [Fact]
    public async Task Uploads_into_a_vault_elsewhere_do_not_take_room_from_the_check()
    {
        var (vault, data) = (1000L << 30, 1000 * Mega);
        await using var server = await StartAsync(() => vault, IsVault, () => data);
        var space = server.Get<InspectionSpace>();
        await AnnounceAsync(server, "u1", 100L << 30);
        using var share = space.Begin();
        Assert.Equal(SpaceAnswer.Granted, await share.TakeAsync(900 * Mega, default));
        data -= 900 * Mega;
        // Die Reserve bleibt, denn die Datenbank liegt daneben
        Assert.Equal(SpaceAnswer.Busy, await share.TakeAsync(Mega, default));
        // Umgekehrt nimmt die Prüfung dem Tresor nichts weg
        vault = 200 * Mega;
        await AnnounceAsync(server, "u2", 10 * Mega).Throws(VaultErrors.DiskFull); // wegen der Ankündigung von u1
        vault = (100L << 30) + 200 * Mega;
        await AnnounceAsync(server, "u2", 70 * Mega);
    }

    [Fact]
    public async Task A_disk_of_its_own_is_used_up_to_the_end()
    {
        var free = 1000 * Mega;
        await using var server = await StartAsync(() => 0, _ => true, () => free);
        var space = server.Get<InspectionSpace>();
        using var first = space.Begin();
        using var second = space.Begin();
        Assert.Equal(SpaceAnswer.Granted, await first.TakeAsync(500 * Mega, default));
        Assert.Equal(SpaceAnswer.Granted, await second.TakeAsync(400 * Mega, default));
        free -= 500 * Mega;
        Assert.Equal(SpaceAnswer.Busy, await first.TakeAsync(100 * Mega, default));
        second.Dispose();
        Assert.Equal(SpaceAnswer.Granted, await first.TakeAsync(400 * Mega, default));
        free -= 400 * Mega;
        // Jetzt ist niemand mehr da, auf den sich zu warten lohnte
        Assert.Equal(SpaceAnswer.TooLarge, await first.TakeAsync(100 * Mega, default));
    }

    [DbTheory]
    public async Task A_file_that_never_fits_is_not_tried_again(DatabaseKind kind)
    {
        var inspector = new FakeInspector { Findings = _ => [new Finding(FindingIds.InspectionTooLarge, Verdict.Unchecked, "", new Dictionary<string, string>())] };
        await using var s = await InspectionServer.StartQueueAsync(kind, inspector, InspectionServer.Quick);
        var id = await s.SubmitAsync("abbild.zip", "x");
        Assert.Equal(HoldKind.Content, (await s.UntilAsync(id, ShipmentState.Held)).StateReason?.Hold);
        Assert.Equal([InspectionState.Done], (await s.RunsAsync(id)).Select(r => r.State));
    }

    // ---------- Laufwerke ----------

    private static readonly string[] Mounts =
    [
        "46 1 0:38 /root / rw,relatime shared:1 - btrfs /dev/nvme0n1p3 rw,subvol=/root",
        "65 46 0:52 /home /home rw,relatime shared:163 - btrfs /dev/nvme0n1p3 rw,subvol=/home",
        "66 46 0:53 / /tmp rw,nosuid shared:123 - tmpfs tmpfs rw",
        "67 46 0:54 / /run rw,nosuid shared:124 - tmpfs tmpfs rw",
        "68 46 8:17 / /srv/große\\040Platte rw - ext4 /dev/sdb1 rw",
        "69 46 0:60 / /tank/a rw - zfs tank/a rw",
        "70 46 0:61 / /tank/b rw - zfs tank/b rw",
        "71 46 0:62 / /andere rw - zfs pool2/a rw",
        "72 46 8:33 / /doppelt rw - ext4 /dev/sdc1 rw",
        "73 72 8:17 /x /doppelt rw - ext4 /dev/sdb1 rw",
    ];

    [Theory]
    [InlineData("/var/lib/a", "/var/tmp", true)]
    // Zwei Teile eines Btrfs: eigene Gerätenummern, derselbe Platz
    [InlineData("/var/lib/a", "/home/b", true)]
    [InlineData("/var/lib/a", "/tmp/b", false)]
    [InlineData("/tmp/a", "/run/b", false)]
    [InlineData("/tmp/a", "/tmpx/b", false)]
    [InlineData("/srv/große Platte/a", "/srv/a", false)]
    [InlineData("/srv/große Platte/a", "/srv/große Platte", true)]
    [InlineData("/srv/große Platte/a", "/doppelt/a", true)]
    [InlineData("/tank/a/x", "/tank/b", true)]
    [InlineData("/tank/a/x", "/andere", false)]
    public void Folders_on_the_same_disk(string first, string second, bool same) => Assert.Equal(same, Volumes.AreSame(Mounts, first, second));

    [Fact]
    public void Unknown_disks()
    {
        Assert.Null(Volumes.AreSame([], "/a", "/b"));
        using var folder = new TempFolder();
        Assert.True(Volumes.AreSame(folder.Path, Path.Combine(folder.Path, "gibt", "es", "nicht")));
    }
}
