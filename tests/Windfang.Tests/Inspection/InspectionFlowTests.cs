// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Inspection;

/// <summary>Der ganze Weg einer Sendung durch die Prüfung, mit echtem Hilfsprozess und nachgebautem Scanner.</summary>
public sealed class InspectionFlowTests
{
    private const string Recipe = "Menge;Zutat\n5;Hefe\n12;Wasser\n";

    [DbTheory]
    public async Task Every_file_is_inspected_and_scanned_before_somebody_may_approve(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind);
        var id = await s.SubmitAsync(("rezept.csv", Encoding.UTF8.GetBytes(Recipe)), ("hinweise.txt", "Bitte vor der Schicht laden.\n"u8.ToArray()), ("archiv.zip", Zip(("a.csv", Encoding.UTF8.GetBytes(Recipe)))));

        await s.UntilAsync(id, ShipmentState.AwaitingApproval);

        var runs = await s.RunsAsync(id);
        Assert.Equal(3, runs.Count);
        Assert.All(runs, r => Assert.True(r is { State: InspectionState.Done, Verdict: Verdict.Allowed, Run: 1, Cause: InspectionCause.Submitted, Report.Complete: true, StartedAt: not null, FinishedAt: not null }));
        Assert.Equal(["csv", "text", "zip"], runs.Select(r => r.Report!.TypeId).Order());
        Assert.All(runs, r => Assert.Equal((ScanOutcome.Clean, "ClamAV", s.ScannerId), (Assert.Single(r.Scans).Outcome, r.Scans[0].ScannerName, r.Scans[0].ScannerId)));
        Assert.All(await s.Server.Db.ReadAsync(r => s.Shipments.FilesAsync(r, id)), f => Assert.Equal(Verdict.Allowed, f.Verdict));
        Assert.True(await s.CurrentAsync(id));
        Assert.False(await s.CurrentAsync("gibt-es-nicht"));
        // Nach der Prüfung bleibt nichts liegen, weder Klartext noch Name
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(s.Server.Options.DataFolder, "tmp", "pruefung")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(s.Server.Options.DataFolder, "tmp", "scanner")));
    }

    [DbTheory]
    public async Task A_finding_and_a_broken_rule_reject_the_whole_shipment(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind, new RouteInput { AllowUnchecked = true });
        var threat = await s.SubmitAsync(("rezept.csv", Encoding.UTF8.GetBytes(Recipe)), ("werkzeug.zip", Zip(("tief.zip", Zip(("probe.txt", ClamdReplica.Eicar()))))));
        var found = await s.UntilAsync(threat, ShipmentState.Rejected);
        Assert.Equal(("inspection.reason.threat", "werkzeug.zip", "ClamAV", "Eicar-Test-Signature"), (found.StateReason!.Key, found.StateReason.Args["file"], found.StateReason.Args["scanner"], found.StateReason.Args["threat"]));
        Assert.False(await s.CurrentAsync(threat));

        // Der Nachbau öffnet nur ZIP. Was die Prüfung aus einem GZ holt, bekommt er trotzdem zu sehen
        var hidden = await s.UntilAsync(await s.SubmitAsync(("probe.txt.gz", Gzip(ClamdReplica.Eicar()))), ShipmentState.Rejected);
        Assert.Equal(("inspection.reason.threat", "probe.txt.gz"), (hidden.StateReason!.Key, hidden.StateReason.Args["file"]));
        var scan = Assert.Single(Assert.Single(await s.RunsAsync(hidden.Id)).Scans);
        Assert.Equal((ScanOutcome.Infected, "Eicar-Test-Signature"), (scan.Outcome, scan.Threat));

        // Eine falsche Endung sperrt, auch wenn der Scanner nichts findet
        var wrong = await s.UntilAsync(await s.SubmitAsync(("rezept.csv", Zip(("a.txt", [65, 66])))), ShipmentState.Rejected);
        Assert.Equal("inspection.reason.rule", wrong.StateReason!.Key);
        Assert.StartsWith("findings.", Assert.IsType<LocalizedText>(wrong.StateReason.Args["reason"]).Key, StringComparison.Ordinal);
    }

    [Fact]
    public async Task What_cannot_be_checked_is_held_for_a_person()
    {
        await using var s = await InspectionServer.StartAsync();
        var unknown = await s.UntilAsync(await s.SubmitAsync(("steuerung.xyz", [1, 0, 2, 0, 3, 0, 4, 0, 5, 250, 251, 252])), ShipmentState.Held);
        Assert.Equal((HoldKind.Content, "inspection.reason.unable"), (unknown.StateReason!.Hold, unknown.StateReason.Key));

        // Größer, als der Scanner nachweislich liest
        var large = await s.UntilAsync(await s.SubmitAsync(("messung.txt", Encoding.ASCII.GetBytes(new string('7', 1_100_000)))), ShipmentState.Held);
        Assert.Equal((HoldKind.Content, "inspection.reason.unableScanner", "scanners.reason.too-large"), (large.StateReason!.Hold, large.StateReason.Key, ((LocalizedText)large.StateReason.Args["reason"]!).Key));
        Assert.True(await s.CurrentAsync(large.Id)); // „nicht prüfbar“ ist ein Ergebnis; ob es durchdarf, entscheidet die Freigabe

        // Verpackt darf dasselbe nicht am Scanner vorbeikommen
        var packed = await s.UntilAsync(await s.SubmitAsync(("messung.zip", Zip(("innen.zip", Zip(("messung.txt", Encoding.ASCII.GetBytes(new string('7', 1_100_000)))))))), ShipmentState.Held);
        Assert.Equal((HoldKind.Content, "findings.limit.entrySize.text"), (packed.StateReason!.Hold, ((LocalizedText)packed.StateReason.Args["reason"]!).Key));
    }

    [Theory]
    [InlineData(ClamdMood.Off)]
    [InlineData(ClamdMood.Hanging)]
    [InlineData(ClamdMood.Cut)]
    [InlineData(ClamdMood.Stale)]
    [InlineData(ClamdMood.Nonsense)]
    public async Task Without_a_reliable_answer_nothing_becomes_available_and_the_server_tries_again(ClamdMood mood)
    {
        await using var s = await InspectionServer.StartAsync(route: new RouteInput { Approval = RouteApproval.WhenNotice, AllowUnchecked = true }, config: new ScannerConfig { TimeoutSeconds = 2 });
        s.Clamd.Mood = mood;
        if (mood == ClamdMood.Stale) await s.UntilReadyAsync(false); // eine gute Auskunft gilt noch 15 Sekunden

        var id = await s.SubmitAsync("rezept.csv", Recipe);
        var held = await s.UntilAsync(id, ShipmentState.Held);
        Assert.Equal((HoldKind.Technical, "inspection.reason.scanner"), (held.StateReason!.Hold, held.StateReason.Key));
        Assert.True((await s.RunsAsync(id))[^1] is { State: InspectionState.Failed, Verdict: Verdict.Unchecked, Scans: [{ Outcome: ScanOutcome.Unchecked, Reason: not null }] });
        Assert.False(await s.CurrentAsync(id));
        Assert.DoesNotContain(await s.Server.Db.ReadAsync(r => s.Shipments.EventsAsync(r, id)), e => e.Kind is "available" or "awaitingApproval");

        s.Clamd.Mood = ClamdMood.Careful;
        await s.UntilAsync(id, ShipmentState.Available); // „nur bei Auffälligkeiten“: ohne jemanden zu fragen
        Assert.Contains(await s.RunsAsync(id), r => r is { Cause: InspectionCause.Retry, State: InspectionState.Done });
    }

    [Fact]
    public async Task A_scanner_that_finds_nothing_at_all_never_becomes_ready()
    {
        await using var s = await InspectionServer.StartAsync();
        var id = await s.UntilAsync(await s.SubmitAsync("rezept.csv", Recipe), ShipmentState.AwaitingApproval);
        s.Clamd.Mood = ClamdMood.Blind;
        await s.RenewSignaturesAsync();
        await s.UntilReadyAsync(false);
        var scanner = Assert.Single(await s.Server.Db.ReadAsync(r => s.Server.Get<IInspections>().ScannersAsync(r)));
        Assert.Equal((false, "scanners.reason.self-test-missed"), (scanner.Ready, scanner.Reason));
        var held = await s.UntilAsync(await s.SubmitAsync("rezept.csv", Recipe), ShipmentState.Held);
        Assert.Equal(HoldKind.Technical, held.StateReason!.Hold);
        Assert.Equal(ShipmentState.AwaitingApproval, s.Shipment(id.Id).State);

        // Der Ausfall steht einmal als offenes Ereignis da und erledigt sich von selbst
        Task<IReadOnlyList<string>> EventsAsync() => s.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT status FROM operational_events WHERE type = 'scanner.failed'"));
        Assert.Equal(["open"], await EventsAsync());
        s.Clamd.Mood = ClamdMood.Careful;
        await s.UntilReadyAsync(true);
        Assert.Equal(["resolved"], await EventsAsync());
    }

    [DbTheory]
    public async Task New_signatures_check_waiting_and_collected_shipments_again_and_a_late_finding_stops_them(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind, new RouteInput { Approval = RouteApproval.WhenNotice });
        var (good, bad, collected, erased) = (await s.SubmitAsync("gut.csv", Recipe), await s.SubmitAsync("schlecht.csv", Recipe + "9;Zucker\n"), await s.SubmitAsync("abgeholt.csv", Recipe + "9;Zucker\n"), await s.SubmitAsync("weg.csv", Recipe + "9;Zucker\n"));
        foreach (var id in new[] { good, bad, collected, erased }) await s.UntilAsync(id, ShipmentState.Available);
        await s.Server.Db.WriteAsync(async tx =>
        {
            foreach (var id in new[] { collected, erased }) await s.Shipments.MoveAsync(tx, id, ShipmentState.Available, ShipmentState.Collected, Actor.System());
            await s.Server.Get<FakeVault>().EraseAsync(tx, (await s.Shipments.FilesAsync(tx, erased))[0].BlobId);
        });

        s.Clamd.Marks = ["Zucker"];
        await s.RenewSignaturesAsync();

        var late = await s.UntilAsync(bad, ShipmentState.Rejected);
        Assert.Equal("inspection.reason.threat", late.StateReason!.Key);
        await s.UntilAsync(collected, ShipmentState.Rejected);
        await InspectionServer.WaitAsync(() => s.CurrentAsync(good), () => "Die gute Sendung wurde nicht erneuert.");
        Assert.Equal(ShipmentState.Available, s.Shipment(good).State);
        Assert.Equal([InspectionCause.NewSignatures, InspectionCause.Submitted], (await s.RunsAsync(good)).Select(r => r.Cause));
        Assert.Equal((ShipmentState.Collected, 1), (s.Shipment(erased).State, (await s.RunsAsync(erased)).Count)); // was nicht mehr da ist, kann niemand prüfen
    }

    [DbTheory]
    public async Task Work_of_a_crashed_server_is_taken_over_and_a_deadly_file_does_not_loop(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind);
        var (left, deadly) = (await s.SubmitAsync("rezept.csv", Recipe), await s.SubmitAsync("absturz.csv", Recipe));
        await s.UntilAsync(left, ShipmentState.AwaitingApproval);
        await s.UntilAsync(deadly, ShipmentState.AwaitingApproval);
        var now = s.Server.Time.GetUtcNow();

        // So sieht die Datenbank nach einem harten Ende aus: beansprucht, aber der Anspruch ist abgelaufen
        await s.Server.Db.WriteAsync(async tx =>
        {
            foreach (var (id, attempts) in new[] { (left, 1), (deadly, 3) })
            {
                await s.Shipments.MoveAsync(tx, id, ShipmentState.AwaitingApproval, ShipmentState.Checking, Actor.System());
                await tx.ExecuteAsync("DELETE FROM inspection_scans WHERE inspection_id IN (SELECT id FROM inspections WHERE shipment_id = @id)", new { id });
                await tx.ExecuteAsync("UPDATE inspections SET state = 'running', attempts = @attempts, verdict = NULL, report = NULL, next_at = @past WHERE shipment_id = @id", new { id, attempts, past = now.AddMinutes(-1) });
            }
        });

        await s.UntilAsync(left, ShipmentState.AwaitingApproval);
        // Beim vierten Mal rührt der Server sie nicht mehr an, sondern hält an; der nächste Versuch beginnt später und mit neuer Zählung
        await InspectionServer.WaitAsync(async () => (await s.RunsAsync(deadly)).Any(r => r is { State: InspectionState.Failed, Report.Findings: [{ Id: FindingIds.InspectionCrashed }] }), () => "Die Datei wurde nicht aussortiert.");
        Assert.Contains(await s.Server.Db.ReadAsync(r => s.Shipments.EventsAsync(r, deadly)), e => e.Kind == "held");
        await s.UntilAsync(deadly, ShipmentState.AwaitingApproval);
    }

    [Fact]
    public async Task An_inspector_can_ask_for_another_check_and_nobody_else()
    {
        await using var s = await InspectionServer.StartAsync(route: new RouteInput { Policy = new RoutePolicy { AllowedTypes = ["pdf"] } });
        async Task<TestClient> PersonAsync(string role, Side side)
        {
            await s.Server.CreatePersonAsync(role, [side], await s.Server.BuiltInRoleAsync(role));
            return await s.Server.SignInAsync(role, side: side);
        }
        var (inspector, approver, sender) = (await PersonAsync(BuiltInRoles.Inspector, Side.Plant), await PersonAsync(BuiltInRoles.Approver, Side.Plant), await PersonAsync(BuiltInRoles.Sender, Side.Office));
        var id = await s.SubmitAsync("rezept.csv", Recipe);
        await s.UntilAsync(id, ShipmentState.Rejected);

        await approver.PostAsync($"/shipments/{id}/recheck").Fails(CommonErrors.Forbidden);
        await sender.PostAsync($"/shipments/{id}/recheck").Fails(CommonErrors.Forbidden);
        await inspector.PostAsync($"/shipments/{Ids.New()}/recheck").Fails(CommonErrors.NotFound);

        await s.Server.Get<RouteService>().UpdateAsync(s.Server.System, s.Route.Id, new RouteInput { Policy = new RoutePolicy { AllowedTypes = ["csv"] } }, s.Route.Version);
        await inspector.PostAsync($"/shipments/{id}/recheck").Ok();
        await s.UntilAsync(id, ShipmentState.AwaitingApproval);
        Assert.Equal([InspectionCause.Recheck, InspectionCause.Submitted], (await s.RunsAsync(id)).Select(r => r.Cause));

        // Bereitliegendes behält seinen Platz
        await s.Server.Get<FakeApprovals>().ApproveAsync(id, Actor.System());
        await inspector.PostAsync($"/shipments/{id}/recheck").Ok();
        await InspectionServer.WaitAsync(async () => (await s.RunsAsync(id)) is { Count: 3 } runs && runs[0].State == InspectionState.Done, () => "Keine dritte Prüfung.");
        Assert.Equal(ShipmentState.Available, s.Shipment(id).State);
    }

    [Fact]
    public async Task Own_file_types_and_the_rules_of_the_route_reach_the_inspection()
    {
        await using var s = await InspectionServer.StartAsync();
        var type = await s.Server.Get<FileTypeService>().CreateAsync(s.Server.System, new FileTypeInput { Name = "Steuerungsprojekt", Extensions = new Optional<IReadOnlyList<string>>([".xyz"], true), Magic = "50 52 4A 01" });
        await s.Server.Get<RouteService>().UpdateAsync(s.Server.System, s.Route.Id, new RouteInput { Policy = new RoutePolicy { AllowedTypes = [type.Id] } }, s.Route.Version);

        var id = await s.SubmitAsync(("linie2.xyz", [0x50, 0x52, 0x4A, 0x01, 0, 0, 1, 2, 3, 200, 201]));
        await s.UntilAsync(id, ShipmentState.AwaitingApproval);
        Assert.Equal((type.Id, Verdict.Notice), ((await s.RunsAsync(id))[0].Report!.TypeId, (await s.RunsAsync(id))[0].Verdict));
        await s.UntilAsync(await s.SubmitAsync(("linie2.xyz", [9, 9, 9, 9, 0, 0, 1])), ShipmentState.Rejected);
        await s.UntilAsync(await s.SubmitAsync("rezept.csv", Recipe), ShipmentState.Rejected);
    }

    [Fact]
    public async Task After_a_restore_everything_under_way_is_checked_again()
    {
        await using var s = await InspectionServer.StartAsync();
        var id = await s.SubmitAsync("rezept.csv", Recipe);
        await s.UntilAsync(id, ShipmentState.AwaitingApproval);
        await s.Server.Db.WriteAsync(async tx =>
        {
            // Die Zeile braucht der Nachbau nicht, das Aufräumen aber schon
            await tx.ExecuteAsync(
                "INSERT INTO shipments (id, number, route_id, sender_id, sender, subject, purpose, state, state_since, created_at, version) VALUES (@id, 1, @route, '', '', '', '', 'awaitingApproval', 0, 0, 1)", new { id, route = s.Route.Id });
            await new InspectionRestore(s.Server.Get<Clock>()).RunAsync(tx, default);
            await s.Shipments.MoveAsync(tx, id, ShipmentState.AwaitingApproval, ShipmentState.Held, Actor.System(), new ShipmentReason("shipments.reason.restored") { Hold = HoldKind.Technical });
        });
        await s.RenewSignaturesAsync();
        await s.UntilAsync(id, ShipmentState.AwaitingApproval);
        Assert.Equal([InspectionCause.Restored, InspectionCause.Submitted], (await s.RunsAsync(id)).Select(r => r.Cause));
    }

    [Fact]
    public async Task Example_data_are_inspected_at_once_whatever_time_the_clock_shows()
    {
        await using var s = await InspectionServer.StartAsync();
        var (queue, pool) = (s.Server.Get<InspectionQueue>(), s.Server.Get<ScannerPool>());
        await queue.StopAsync(default);
        await pool.StopAsync(default);
        for (var day = 0; day < 3; day++)
        {
            var id = await s.SubmitAsync("rezept.csv", Recipe);
            await queue.DrainAsync(ownFiles: true);
            Assert.Equal(ShipmentState.AwaitingApproval, s.Shipment(id).State); // ohne zu warten
            Assert.True(await s.CurrentAsync(id));
            s.Server.Time.Advance(TimeSpan.FromDays(5));
        }
    }

    [Fact]
    public async Task A_missing_file_is_held_and_not_judged()
    {
        await using var s = await InspectionServer.StartAsync();
        var shipment = s.Shipments.Put(s.Route.Id, ShipmentState.Checking, Actor.System().ToRef(), ("weg.csv", [65]));
        await s.Server.Db.WriteAsync(async tx =>
        {
            await s.Server.Get<IVault>().EraseAsync(tx, (await s.Shipments.FilesAsync(tx, shipment.Id))[0].BlobId);
            await s.Server.Get<IInspections>().EnqueueAsync(tx, shipment.Id, InspectionCause.Submitted);
        });
        var held = await s.UntilAsync(shipment.Id, ShipmentState.Held);
        Assert.Equal((HoldKind.Technical, "findings.inspection.readFailed.text"), (held.StateReason!.Hold, ((LocalizedText)held.StateReason.Args["reason"]!).Key));
    }

    private static byte[] Gzip(byte[] content)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true)) gzip.Write(content);
        return buffer.ToArray();
    }

    internal static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        }
        return buffer.ToArray();
    }
}
