// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Reports;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Tests.Fakes;
using Windfang.Tests.Vault;

namespace Windfang.Tests.Inspection;

/// <summary>Abgeben, prüfen, freigeben und abholen mit allen echten Modulen; nur die Befunde der Dateiprüfung gibt der Test vor.</summary>
public sealed class WholeFlowTests
{
    [DbTheory]
    public async Task Every_step_reaches_each_person_once_and_a_later_notice_asks_for_an_approval(DatabaseKind kind)
    {
        var inspector = new FakeInspector();
        await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput { Approval = RouteApproval.WhenNotice }, inspector);
        var server = s.Server;
        await server.ChangeAsync<MailSettings>(m => m with { Host = "127.0.0.1", Port = 1, Security = MailSecurity.None, SenderAddress = "windfang@werk.example" });
        var (sender, approver, collector) = (await PersonAsync(BuiltInRoles.Sender, Side.Office), await PersonAsync(BuiltInRoles.Approver, Side.Plant), await PersonAsync(BuiltInRoles.Collector, Side.Plant));
        var names = new Dictionary<string, string> { [sender.Actor.Id!] = "Absender", [approver.Actor.Id!] = "Freigeber", [collector.Actor.Id!] = "Abholer" };
        var (shipments, pickups, seen) = (server.Get<ShipmentService>(), server.Get<PickupService>(), 0);

        var id = await SubmitAsync();
        await UntilAsync(ShipmentState.Available);
        Assert.Equal("available Abholer, released Absender", await MailsAsync());

        inspector.Findings = _ => [new Finding("name.mixedScripts", Verdict.Notice, "", new Dictionary<string, string>())];
        await s.RenewSignaturesAsync();
        var waiting = await UntilAsync(ShipmentState.AwaitingApproval);
        Assert.Equal("approval.state.noticed", waiting.StateReason!.Key);
        Assert.Equal("waiting Freigeber", await MailsAsync());
        await pickups.OpenAsync(collector, id, 1).Throws(ApprovalErrors.NotReleased);

        await server.Get<ApprovalService>().ApproveAsync(approver, id, new DecisionInput(waiting.Version));
        Assert.Equal("available Abholer, released Absender", await MailsAsync());
        await using (var delivery = await pickups.OpenAsync(collector, id, 1))
        {
            await delivery.BeginAsync(0, default);
            await delivery.SendAsync(0, delivery.File.Size, Stream.Null, default);
        }
        await UntilAsync(ShipmentState.Collected);

        s.Clamd.Marks = ["Zucker"];
        await s.RenewSignaturesAsync();
        await UntilAsync(ShipmentState.Rejected);
        Assert.Equal("lateFinding Abholer, lateFinding Absender, lateFinding Freigeber", await MailsAsync());
        Assert.Equal(["shipment.lateFinding"], await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type FROM operational_events WHERE severity = 'critical'")));

        // Ein Fund vor der Freigabe: ein Ereignis und eine Mail, sonst löste derselbe Vorgang zwei Alarme aus
        id = await SubmitAsync();
        await UntilAsync(ShipmentState.Rejected);
        Assert.Equal("rejected Absender", await MailsAsync());
        Assert.Equal(["shipment.threat"], await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type FROM operational_events WHERE subject_id = @id", new { id })));

        async Task<IAccess> PersonAsync(string role, Side side)
        {
            var user = await server.CreatePersonAsync(role, [side], await server.BuiltInRoleAsync(role));
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET email = @mail WHERE id = @Id", new { mail = role + "@werk.example", user.Id }));
            return (await server.Get<IAccessFactory>().ForUserAsync(user.Id, side))!;
        }

        async Task<string> SubmitAsync()
        {
            var content = Encoding.UTF8.GetBytes("Menge;Zutat\n5;Hefe\n9;Zucker\n");
            var draft = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = s.Route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
            var file = await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput("rezept.csv", content.Length));
            await shipments.AppendAsync(sender, draft.Id, file.Position, 0, content, VaultTests.Sha(content));
            return (await shipments.SubmitAsync(sender, draft.Id)).Id;
        }

        async Task<ShipmentInfo> UntilAsync(ShipmentState state)
        {
            ShipmentInfo? now = null;
            await InspectionServer.WaitAsync(async () => (now = await server.Db.ReadAsync(r => shipments.GetAsync(r, id)))!.State == state, () => $"Erwartet {state}, ist {now?.State} ({now?.StateReason?.Key})");
            return now!;
        }

        async Task<string> MailsAsync()
        {
            var all = await server.Db.ReadAsync(r => r.QueryAsync<Mail>("SELECT kind, subject_key, recipients FROM mails ORDER BY id"));
            var lines = all.Skip(seen).SelectMany(m => WindfangJson.Read<List<MailRecipient>>(m.Recipients)!.Select(r => $"{m.SubjectKey.Split('.')[2]} {names[r.UserId!]}")).Order(StringComparer.Ordinal).ToList();
            Assert.All(all, m => Assert.Equal("shipment", m.Kind));
            seen = all.Count;
            return string.Join(", ", lines);
        }
    }

    /// <summary>
    /// Eine Ausnahme gilt für die Datei und den Befund, über die jemand entschieden hat. Was sich erst später nicht prüfen lässt, wartet auf eine neue, und jede Prüfung erhöht die Fassung: Niemand
    /// gibt über einen Befund frei, den er nicht gesehen hat.
    /// </summary>
    [DbTheory]
    public async Task An_exception_covers_only_the_file_and_the_finding_it_was_given_for(DatabaseKind kind)
    {
        var inspector = new FakeInspector();
        await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput { AllowUnchecked = true }, inspector);
        var server = s.Server;
        var (shipments, approvals) = (server.Get<ShipmentService>(), server.Get<ApprovalService>());
        var (sender, ivo, frank, paul) = (await PersonAsync(BuiltInRoles.Sender, Side.Office), await PersonAsync(BuiltInRoles.Inspector, Side.Plant), await PersonAsync(BuiltInRoles.Approver, Side.Plant), await PersonAsync(BuiltInRoles.Collector, Side.Plant));
        var unable = new Dictionary<string, string> { ["a.csv"] = "archive.encrypted" };
        inspector.Findings = name => unable.TryGetValue(name, out var finding) ? [new Finding(finding, Verdict.Unchecked, "", new Dictionary<string, string>())] : [];

        var draft = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = s.Route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
        foreach (var name in new[] { "a.csv", "rezept.csv" })
        {
            var content = Encoding.UTF8.GetBytes("Menge;Zutat\n5;" + name);
            var file = await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput(name, content.Length));
            await shipments.AppendAsync(sender, draft.Id, file.Position, 0, content, VaultTests.Sha(content));
        }
        var id = (await shipments.SubmitAsync(sender, draft.Id)).Id;
        var held = await UntilAsync(ShipmentState.Held);
        var waiting = await approvals.ExceptAsync(ivo, id, new DecisionInput(held.Version, "a.csv ist bekannt"));
        Assert.Equal(ShipmentState.AwaitingApproval, waiting.State);

        // Dasselbe Ergebnis noch einmal: Die Ausnahme trägt weiter, aber freigeben muss, wer den neuen Lauf gesehen hat.
        await RenewAsync();
        var again = await NowAsync();
        Assert.Equal(ShipmentState.AwaitingApproval, again.State);
        Assert.True(again.Version > waiting.Version);
        await approvals.ApproveAsync(frank, id, new DecisionInput(waiting.Version)).Throws(ApprovalErrors.Outdated);

        // Eine andere Datei wird nicht prüfbar: Darüber hat niemand entschieden.
        unable["rezept.csv"] = "archive.encrypted";
        await RenewAsync();
        held = await NowAsync();
        Assert.Equal((ShipmentState.Held, HoldKind.Content), (held.State, held.StateReason!.Hold));
        await approvals.ApproveAsync(frank, id, new DecisionInput(held.Version)).Throws(ShipmentsErrors.State);
        waiting = await approvals.ExceptAsync(ivo, id, new DecisionInput(held.Version, "Beide sind bekannt"));
        await approvals.ApproveAsync(frank, id, new DecisionInput(waiting.Version));
        Assert.NotNull((await CheckAsync()).Ticket);

        // Auch Bereitliegendes bleibt mit demselben Befund liegen und wird mit einem anderen angehalten, selbst an derselben Datei.
        await RenewAsync();
        Assert.Equal(ShipmentState.Available, (await NowAsync()).State);
        Assert.NotNull((await CheckAsync()).Ticket);
        unable["a.csv"] = "type.unknown";
        await RenewAsync();
        Assert.Equal(ShipmentState.Held, (await NowAsync()).State);
        Assert.Null((await CheckAsync()).Ticket);

        async Task<IAccess> PersonAsync(string role, Side side) => (await server.Get<IAccessFactory>().ForUserAsync((await server.CreatePersonAsync(role, [side], await server.BuiltInRoleAsync(role))).Id, side))!;

        async Task<ShipmentInfo> NowAsync() => (await server.Db.ReadAsync(r => shipments.GetAsync(r, id)))!;

        Task<ReleaseResult> CheckAsync() => server.Db.ReadAsync(r => server.Get<IReleaseGate>().CheckAsync(r, paul, id));

        // Fertig ist die erneute Prüfung, wenn jede Datei einen weiteren abgeschlossenen Lauf hat; mit dem letzten bewegt sich in derselben Transaktion auch die Sendung.
        async Task RenewAsync()
        {
            var before = (await s.RunsAsync(id)).Count;
            await s.RenewSignaturesAsync();
            await InspectionServer.WaitAsync(async () => await s.RunsAsync(id) is var runs && runs.Count >= before + 2 && runs.All(r => r.State == InspectionState.Done), () => "Die Sendung wurde nicht erneut geprüft.");
        }

        async Task<ShipmentInfo> UntilAsync(ShipmentState state)
        {
            ShipmentInfo? now = null;
            await InspectionServer.WaitAsync(async () => (now = await NowAsync()).State == state, () => $"Erwartet {state}, ist {now?.State} ({now?.StateReason?.Key})");
            return now!;
        }
    }

    /// <summary>Ein Scanner, der nicht vorgeschrieben ist, hält nichts an, worüber schon entschieden ist, weder wenn er ausfällt noch wenn er zurückkommt, gleich wie es bei der Entscheidung war.</summary>
    [DbTheory]
    public async Task An_optional_scanner_that_comes_and_goes_holds_nothing_again(DatabaseKind kind)
    {
        foreach (var start in new[] { ClamdMood.Careful, ClamdMood.Off })
        {
            var inspector = new FakeInspector { Findings = _ => [new Finding("archive.encrypted", Verdict.Unchecked, "", new Dictionary<string, string>())] };
            await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput { AllowUnchecked = true }, inspector);
            await using var second = new ClamdReplica(() => s.Server.Time.GetUtcNow()) { Mood = start };
            var optional = (await s.Server.Get<ScannerService>().CreateAsync(s.Server.System, new ScannerInput
            {
                Name = "Zweiter", Kind = ScannerKind.ClamAv, Required = false, Settings = new ScannerConfig { TimeoutSeconds = 60, Address = second.Address, MaxMegabytes = 1 },
            })).Id;
            if (start == ClamdMood.Careful) await InspectionServer.WaitAsync(async () => (await s.Server.Db.ReadAsync(r => s.Server.Get<IInspections>().ScannersAsync(r))).Single(x => x.Id == optional).Ready, () => "Der zweite Scanner wurde nicht bereit.");
            var flow = await ReadyShipmentAsync(s, "a.csv");
            Assert.Equal(Expected(start), await OutcomeAsync());

            foreach (var mood in new[] { ClamdMood.Off, ClamdMood.Careful, ClamdMood.Off, ClamdMood.Careful })
            {
                second.Mood = mood;
                // Bis er selbst wieder als bereit gilt, können einige Läufe vergehen; auch die halten nichts an.
                await InspectionServer.WaitAsync(async () =>
                {
                    await flow.RenewAsync();
                    Assert.Equal(ShipmentState.Available, (await flow.NowAsync()).State);
                    Assert.NotNull((await flow.CheckAsync()).Ticket);
                    return await OutcomeAsync() == Expected(mood);
                }, () => $"Der zweite Scanner antwortet nicht mit {Expected(mood)}.");
            }

            // Findet er etwas, zählt das wie bei jedem anderen.
            second.Marks = ["Zucker"];
            await flow.RenewAsync();
            Assert.Equal(ShipmentState.Rejected, (await flow.NowAsync()).State);

            async Task<ScanOutcome> OutcomeAsync() => (await s.RunsAsync(flow.Id)).MaxBy(r => r.Run)!.Scans.Single(x => x.ScannerId == optional).Outcome;
        }

        static ScanOutcome Expected(ClamdMood mood) => mood == ClamdMood.Off ? ScanOutcome.Unchecked : ScanOutcome.Clean;
    }

    /// <summary>Bei Abgeholtem bleibt der Zustand nach einem neuen Befund stehen. Ein laufender Abruf endet trotzdem, sobald die Freigabestelle keinen neuen mehr zuließe.</summary>
    [DbTheory]
    public async Task A_running_second_download_ends_with_the_release(DatabaseKind kind)
    {
        foreach (var (finding, verdict) in new[] { ("archive.encrypted", Verdict.Unchecked), ("type.notAllowed", Verdict.Blocked) })
        {
            var inspector = new FakeInspector();
            await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput(), inspector);
            var pickups = s.Server.Get<PickupService>();
            var flow = await ReadyShipmentAsync(s, "a.csv", "rezept.csv");
            foreach (var position in new[] { 1, 2 }) await using (var first = await pickups.OpenAsync(flow.Collector, flow.Id, position)) await SendAsync(first);
            Assert.Equal(ShipmentState.Collected, (await flow.NowAsync()).State);

            await using var again = await pickups.OpenAsync(flow.Collector, flow.Id, 1);
            await again.BeginAsync(0, default);
            await flow.RenewAsync(); // derselbe Befund mit neuen Signaturen bricht nichts ab
            await pickups.RequireOngoingAsync(again.PickupId);
            inspector.Findings = name => name == "a.csv" ? [new Finding(finding, verdict, "", new Dictionary<string, string>())] : [];
            await flow.RenewAsync();
            Assert.Equal(ShipmentState.Collected, (await flow.NowAsync()).State);
            Assert.Null((await flow.CheckAsync()).Ticket);
            using var target = new MemoryStream();
            await again.SendAsync(0, again.File.Size, target, default).Throws(ApprovalErrors.NotReleased);
            Assert.Equal(0, target.Length);
        }
    }

    /// <summary>
    /// Wer nur einen Teil geholt hat, hat die Dateien auch dann, wenn die Sendung vor dem Fund noch einmal auf eine Freigabe wartete oder angehalten war. Der vorige Zustand ist dann „in Prüfung“,
    /// und trotzdem ist es ein später Fund.
    /// </summary>
    [DbTheory]
    public async Task A_finding_after_a_partial_pickup_is_late_whatever_happened_in_between(DatabaseKind kind)
    {
        foreach (var (verdict, between) in new[] { (Verdict.Notice, ShipmentState.AwaitingApproval), (Verdict.Unchecked, ShipmentState.Held) })
        {
            var inspector = new FakeInspector();
            await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput { Approval = RouteApproval.WhenNotice }, inspector);
            var server = s.Server;
            await server.ChangeAsync<MailSettings>(m => m with { Host = "127.0.0.1", Port = 1, Security = MailSecurity.None, SenderAddress = "windfang@werk.example" });
            var flow = await ReadyShipmentAsync(s, "a.csv", "rezept.csv");
            await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE security_users SET email = id || '@werk.example'"));
            await using (var delivery = await server.Get<PickupService>().OpenAsync(flow.Collector, flow.Id, 1)) await SendAsync(delivery);
            Assert.Equal(ShipmentState.Available, (await flow.NowAsync()).State);

            inspector.Findings = name => name == "rezept.csv" ? [new Finding(verdict == Verdict.Notice ? "name.mixedScripts" : "archive.encrypted", verdict, "", new Dictionary<string, string>())] : [];
            await flow.RenewAsync();
            Assert.Equal(between, (await flow.NowAsync()).State);
            var seen = (await MailsAsync()).Count;

            s.Clamd.Marks = ["Zucker"];
            if (between == ShipmentState.Held) await server.Get<InspectionService>().RecheckAsync(flow.People.Inspector, flow.Id);
            else await s.RenewSignaturesAsync();
            await InspectionServer.WaitAsync(async () => (await flow.NowAsync()).State == ShipmentState.Rejected, () => "Die Sendung wurde nicht gesperrt.");
            var mails = (await MailsAsync()).Skip(seen).ToList();
            Assert.All(mails, m => Assert.Equal("shipments.mail.lateFinding.subject", m.SubjectKey));
            var told = mails.SelectMany(m => WindfangJson.Read<List<MailRecipient>>(m.Recipients)!.Select(r => r.UserId)).Order(StringComparer.Ordinal);
            Assert.Equal(new[] { flow.People.Sender, flow.People.Approver, flow.Collector }.Select(p => p.Actor.Id).Order(StringComparer.Ordinal), told);
            Assert.Equal(["shipment.lateFinding critical"], await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type || ' ' || severity FROM operational_events WHERE type IN ('shipment.threat', 'shipment.rejected', 'shipment.lateFinding')")));

            Task<IReadOnlyList<Mail>> MailsAsync() => server.Db.ReadAsync(r => r.QueryAsync<Mail>("SELECT kind, subject_key, recipients FROM mails ORDER BY id"));
        }
    }

    /// <summary>Direkt nach neuen Signaturen steht alles Bereitliegende zur Prüfung an. Was jemand abholen will, kommt trotzdem gleich an die Reihe, und Abgeholtes erst nach allem Bereitliegenden.</summary>
    [DbTheory]
    public async Task Whoever_collects_is_served_before_the_renewal_of_everything_else(DatabaseKind kind)
    {
        var inspector = new GatedInspector();
        await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput(), inspector, InspectionServer.Quick with { Slots = 2 });
        var pickups = s.Server.Get<PickupService>();
        var people = await People.InviteAsync(s.Server);
        var flows = new Dictionary<string, ReadyShipment>();
        foreach (var name in new[] { "geholt1", "geholt2", "bereit1", "bereit2", "bereit3" })
        {
            var flow = flows[name] = await ReadyShipmentAsync(s, people, name + ".a", name + ".b");
            if (name.StartsWith("bereit", StringComparison.Ordinal)) continue;
            foreach (var position in new[] { 1, 2 }) await using (var delivery = await pickups.OpenAsync(flow.Collector, flow.Id, position)) await SendAsync(delivery);
            Assert.Equal(ShipmentState.Collected, (await flow.NowAsync()).State);
        }

        inspector.Seen.Clear();
        inspector.IsOpen = _ => false;
        await s.RenewSignaturesAsync();
        // Erneuern lässt einen Platz frei; mehr als eine Datei beginnt also nicht
        await InspectionServer.WaitAsync(() => Task.FromResult(!inspector.Seen.IsEmpty), () => "Die Erneuerung begann nicht.");
        inspector.Seen.TryPeek(out var first);
        var wanted = flows.Keys.Last(name => !first!.StartsWith(name, StringComparison.Ordinal));
        var target = flows[wanted];
        await pickups.OpenAsync(target.Collector, target.Id, 1).Throws(ApprovalErrors.Reinspecting);
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count >= 2), () => "Die gewünschte Sendung wartet hinter allem anderen.");
        inspector.IsOpen = name => name == wanted + ".a";
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count >= 3), () => "Die zweite Datei der gewünschten Sendung wartet hinter allem anderen.");
        Assert.Equal([first!, wanted + ".a", wanted + ".b"], inspector.Seen);

        // Wer noch einmal fragt, bekommt keine weitere Prüfung dessen, was schon läuft oder fertig ist.
        await pickups.OpenAsync(target.Collector, target.Id, 1).Throws(ApprovalErrors.Reinspecting);
        Assert.Equal(4, (await s.RunsAsync(target.Id)).Count);
        inspector.IsOpen = _ => true;
        await InspectionServer.WaitAsync(async () => (await target.CheckAsync()).Ticket is not null, () => "Die gewünschte Sendung ist nicht abholbar.");
        await InspectionServer.WaitAsync(() => Task.FromResult(inspector.Seen.Count == 10), () => "Es fehlen Prüfungen.");
        Assert.Equal(["geholt", "geholt", "geholt", "geholt"], inspector.Seen.Skip(6).Select(n => n[..6]));
    }

    /// <summary>
    /// Eine Ausnahme für eine Datei sagt nichts über eine andere, die sich erst später nicht prüfen lässt. Abgeholtes bleibt dann abgeholt, aber niemand liest, jemand habe es sich angesehen, und
    /// abzuholen ist es auch nicht mehr.
    /// </summary>
    [DbTheory]
    public async Task What_no_exception_covers_is_not_shown_as_passed_on_with_one(DatabaseKind kind)
    {
        var unable = new HashSet<string> { "a.csv" };
        var inspector = new FakeInspector { Findings = name => unable.Contains(name) ? [new Finding("archive.encrypted", Verdict.Unchecked, "", new Dictionary<string, string>())] : [] };
        await using var s = await InspectionServer.StartWholeAsync(kind, new RouteInput { AllowUnchecked = true }, inspector);
        var (pickups, shipments) = (s.Server.Get<PickupService>(), s.Server.Get<ShipmentService>());
        var flow = await ReadyShipmentAsync(s, "a.csv", "rezept.csv");
        await ShownAsync(ReleaseForm.Exception);
        foreach (var position in new[] { 1, 2 }) await using (var delivery = await pickups.OpenAsync(flow.Collector, flow.Id, position)) await SendAsync(delivery);
        await flow.RenewAsync(); // derselbe Befund: Die Ausnahme trägt weiter
        await ShownAsync(ReleaseForm.Exception);

        unable.Add("rezept.csv");
        await flow.RenewAsync();
        Assert.Equal(ShipmentState.Collected, (await flow.NowAsync()).State);
        Assert.Equal(ReleaseRefusal.NotApproved, (await flow.CheckAsync()).Refusal);
        await ShownAsync(ReleaseForm.Outdated);

        async Task ShownAsync(ReleaseForm expected)
        {
            Assert.Equal(expected, Assert.Single((await shipments.PickupAsync(flow.Collector, new ListQuery())).Items).Release);
            Assert.Equal(expected, Assert.Single((await shipments.ListAsync(flow.Collector, new ListQuery())).Items).Release);
            var detail = await shipments.DetailAsync(flow.Collector, flow.Id);
            Assert.Equal((expected, expected != ReleaseForm.Outdated), (detail.Release, detail.CanCollect));
            Assert.Equal(expected, EvidenceView.Of(await s.Server.Get<IEvidence>().ShipmentAsync(flow.Collector, flow.Id), addresses: false).Release);
        }
    }

    private static async Task SendAsync(PickupService.Delivery delivery)
    {
        await delivery.BeginAsync(0, default);
        await delivery.SendAsync(0, delivery.File.Size, Stream.Null, default);
    }

    /// <summary>Je Aufgabe eine Person.</summary>
    private sealed record People(IAccess Sender, IAccess Inspector, IAccess Approver, IAccess Collector)
    {
        public static async Task<People> InviteAsync(WindfangFixture server)
        {
            return new People(await PersonAsync(BuiltInRoles.Sender, Side.Office), await PersonAsync(BuiltInRoles.Inspector, Side.Plant), await PersonAsync(BuiltInRoles.Approver, Side.Plant), await PersonAsync(BuiltInRoles.Collector, Side.Plant));

            async Task<IAccess> PersonAsync(string role, Side side) => (await server.Get<IAccessFactory>().ForUserAsync((await server.CreatePersonAsync(role, [side], await server.BuiltInRoleAsync(role))).Id, side))!;
        }
    }

    private static async Task<ReadyShipment> ReadyShipmentAsync(InspectionServer s, params string[] names) => await ReadyShipmentAsync(s, await People.InviteAsync(s.Server), names);

    /// <summary>Eine freigegebene Sendung, die bereitliegt; was sich nicht prüfen ließ, ist mit einer Ausnahme weitergegeben.</summary>
    private static async Task<ReadyShipment> ReadyShipmentAsync(InspectionServer s, People people, params string[] names)
    {
        var server = s.Server;
        var (shipments, approvals) = (server.Get<ShipmentService>(), server.Get<ApprovalService>());
        var (sender, ivo, frank, _) = people;
        var draft = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = s.Route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
        foreach (var name in names)
        {
            var content = Encoding.UTF8.GetBytes("Menge;Zutat\n5;Zucker;" + name);
            var file = await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput(name, content.Length));
            await shipments.AppendAsync(sender, draft.Id, file.Position, 0, content, VaultTests.Sha(content));
        }
        var ready = new ReadyShipment(s, (await shipments.SubmitAsync(sender, draft.Id)).Id, names.Length, people);
        ShipmentInfo now = null!;
        await InspectionServer.WaitAsync(async () => (now = await ready.NowAsync()).State is ShipmentState.Held or ShipmentState.AwaitingApproval or ShipmentState.Available, () => $"Die Sendung ist {now.State}.");
        if (now.State == ShipmentState.Held) now = await approvals.ExceptAsync(ivo, ready.Id, new DecisionInput(now.Version, "Ist bekannt"));
        if (now.State == ShipmentState.AwaitingApproval) await approvals.ApproveAsync(frank, ready.Id, new DecisionInput(now.Version));
        return ready;
    }

    private sealed record ReadyShipment(InspectionServer Inspection, string Id, int Files, People People)
    {
        public IAccess Collector => People.Collector;

        public async Task<ShipmentInfo> NowAsync() => (await Inspection.Server.Db.ReadAsync(r => Inspection.Server.Get<ShipmentService>().GetAsync(r, Id)))!;

        public Task<ReleaseResult> CheckAsync() => Inspection.Server.Db.ReadAsync(r => Inspection.Server.Get<IReleaseGate>().CheckAsync(r, Collector, Id));

        /// <summary>Neue Signaturen; wartet, bis jede Datei einen weiteren abgeschlossenen Lauf hat.</summary>
        public async Task RenewAsync()
        {
            var before = (await Inspection.RunsAsync(Id)).Count;
            await Inspection.RenewSignaturesAsync();
            await InspectionServer.WaitAsync(async () => await Inspection.RunsAsync(Id) is var runs && runs.Count >= before + Files && runs.All(r => r.State == InspectionState.Done), () => "Die Sendung wurde nicht erneut geprüft.");
        }
    }

    private sealed class Mail
    {
        public string Kind { get; set; } = "";
        public string SubjectKey { get; set; } = "";
        public string Recipients { get; set; } = "";
    }
}
