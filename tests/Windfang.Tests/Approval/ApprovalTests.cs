// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Commands;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Package;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;
using Windfang.Tests.Operations;

namespace Windfang.Tests.Approval;

/// <summary>Entscheidungen am ganzen Server: Datenbank, Rechte, Nachrichten, Freigabestelle.</summary>
public sealed class ApprovalTests
{
    [DbTheory]
    public async Task An_approval_makes_a_shipment_collectable_and_tells_everybody_concerned(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        await MailServerAsync(gate);
        var sent = await gate.SendAsync();
        Assert.Equal(ShipmentState.AwaitingApproval, sent.State);
        Assert.Equal(["waiting: frank, greta @plant #/freigeben/" + sent.Id], await MailsAsync(gate));
        Assert.Equal(ReleaseRefusal.NotAvailable, (await gate.CheckAsync(sent.Id)).Refusal);

        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version - 1)).Throws(ApprovalErrors.Outdated);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("paul"), sent.Id, new DecisionInput(sent.Version)).Throws(CommonErrors.NotFound); // für ihn gibt es sie noch nicht
        await gate.Approvals.ApproveAsync(await gate.AsAsync("viktor"), sent.Id, new DecisionInput(sent.Version)).Throws(CommonErrors.Forbidden);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank", Side.Office), sent.Id, new DecisionInput(sent.Version)).Throws(CommonErrors.Forbidden); // im Büro entscheidet diese Strecke nicht
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version, "  Mit Lena besprochen. "));

        var ready = await gate.Shipments.NowAsync(sent.Id);
        Assert.Equal((ShipmentState.Available, "approval.state.approved", "Mit Lena besprochen."), (ready.State, ready.StateReason!.Key, ready.StateReason.Comment));
        var decision = Assert.Single(await gate.DecisionsAsync(sent.Id));
        Assert.Equal((DecisionKind.Approved, gate["frank"], (PrincipalRef?)null, Side.Plant, false, sent.ManifestSha256!), (decision.Kind, decision.Person, decision.OnBehalfOf, decision.Side, decision.Own, decision.ManifestSha256));
        Assert.Equal(["available: nora, paul @plant #/abholen", "released: lena @office #/sendungen/" + sent.Id], (await MailsAsync(gate)).Skip(1).Order());
        Assert.Contains("approval.approved", await AuditAsync(gate));
        await gate.Approvals.ApproveAsync(await gate.AsAsync("greta"), sent.Id, new DecisionInput(ready.Version)).Throws(ShipmentsErrors.State);

        var ticket = (await gate.CheckAsync(sent.Id)).Require();
        Assert.Equal((sent.Number, gate["paul"].Id, Side.Plant, "rezept.csv"), (ticket.Number, ticket.Actor.Id, ticket.Side, Assert.Single(ticket.Files).Name));
        await using var content = await gate.Server.Get<IVault>().OpenForPickupAsync(ticket, ticket.Files[0].FileId);
        Assert.Equal(ReleaseRefusal.NotFound, (await gate.CheckAsync(sent.Id, "paul", Side.Office)).Refusal); // falsche Seite
        Assert.Equal(ReleaseRefusal.NotFound, (await gate.CheckAsync(sent.Id, "frank")).Refusal); // freigeben heißt nicht abholen
    }

    [DbTheory]
    public async Task Nobody_approves_their_own_not_even_an_administrator_or_a_program(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        // Eine Rolle mit jedem Recht an der Strecke, dazu Administrator: Mehr kann ein Konto nicht haben.
        var everything = (await gate.Server.Get<RoleService>().CreateAsync(gate.Server.System, new RoleInput { Name = "Alles" })).Id;
        await gate.Server.GrantAsync(gate.Route.Id, everything, [.. Enum.GetValues<RouteRight>()]);
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { EmergencyAllowed = true, AllowUnchecked = true });
        var boss = await gate.AddAsync("boss", Side.Plant, everything, await gate.Server.BuiltInRoleAsync(BuiltInRoles.Administrator));
        var own = await gate.Shipments.SendAsync(gate.Route.Id, boss);
        var access = await gate.AsAsync("boss");
        Assert.True(access.HasOnRoute(gate.Route.Id, RouteRight.Approve));
        await gate.Approvals.ApproveAsync(access, own.Id, new DecisionInput(own.Version)).Throws(ApprovalErrors.OwnShipment);
        await gate.Approvals.EmergencyAsync(access, own.Id, new DecisionInput(own.Version, "Eilt"), new ReauthenticationProof(WindfangFixture.Password, null)).Throws(ApprovalErrors.OwnShipment);
        Assert.Equal((false, false, "approval.ownShipment"), (await gate.OptionsAsync("boss", own.Id)) is var o ? (o.Approve, o.Emergency, o.Reason) : default);
        gate.Inspections.Judge = _ => Verdict.Unchecked;
        var held = await gate.Shipments.SendAsync(gate.Route.Id, boss);
        await gate.Approvals.ExceptAsync(access, held.Id, new DecisionInput(held.Version, "Bekannt")).Throws(ApprovalErrors.OwnShipment);

        // Ein Programm mit derselben Rolle: abgeben und abholen ja, entscheiden nie.
        var client = await gate.Server.Get<ApiClientService>().CreateAsync(gate.Server.System, new ApiClientInput { Name = "Programm", Side = Side.Plant, RoleIds = new Optional<IReadOnlyList<string>>([everything], true) });
        var program = (await gate.Server.Get<IAccessFactory>().ForApiClientAsync(client.Client.Id))!;
        Assert.True(program.HasOnRoute(gate.Route.Id, RouteRight.Collect));
        foreach (var decide in new Func<IAccess, string, DecisionInput, CancellationToken, Task<ShipmentInfo>>[] { gate.Approvals.ApproveAsync, gate.Approvals.DeclineAsync, gate.Approvals.ExceptAsync, gate.Approvals.AcknowledgeAsync })
        {
            await decide(program, own.Id, new DecisionInput(own.Version, "x"), default).Throws(CommonErrors.Forbidden);
        }
        // Der Server selbst und die Verwaltung haben hier keine Entscheidungen.
        await gate.Approvals.ApproveAsync(gate.Server.System, own.Id, new DecisionInput(own.Version)).Throws(CommonErrors.Forbidden);
        await gate.Approvals.ApproveAsync((await gate.Server.Get<IAccessFactory>().ForUserAsync(gate.Server.AdminId, Side.Management))!, own.Id, new DecisionInput(own.Version)).Throws(CommonErrors.NotFound);
        Assert.Empty(await gate.DecisionsAsync(own.Id));
        Assert.Equal(ShipmentState.AwaitingApproval, (await gate.Shipments.NowAsync(own.Id)).State);

        // Erlaubt es die Strecke, steht es dauerhaft an der Entscheidung.
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { OwnAllowed = true });
        await gate.Approvals.ApproveAsync(access, own.Id, new DecisionInput(own.Version));
        Assert.True(Assert.Single(await gate.DecisionsAsync(own.Id)).Own);
        Assert.NotNull((await gate.CheckAsync(own.Id)).Ticket);
    }

    [DbTheory]
    public async Task A_decline_ends_the_shipment_and_needs_a_reason(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        await MailServerAsync(gate);
        var sent = await gate.SendAsync();
        var error = await gate.Approvals.DeclineAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version, "  ")).Throws(CommonErrors.Invalid);
        Assert.Equal("common.required", error.Fields!["reason"].Single().Key);
        await gate.Approvals.DeclineAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version, "Falsche Linie"));
        Assert.Equal(ShipmentState.Declined, (await gate.Shipments.NowAsync(sent.Id)).State);
        Assert.Equal(["waiting: frank, greta @plant #/freigeben/" + sent.Id, "declined: lena @office #/sendungen/" + sent.Id], await MailsAsync(gate));
        Assert.Equal(ReleaseRefusal.NotAvailable, (await gate.CheckAsync(sent.Id)).Refusal);
    }

    /// <summary>Wer an einer Strecke mehrere Rollen hat, bekommt je Vorgang trotzdem nur eine Mail: die, bei der er etwas tun kann.</summary>
    [Fact]
    public async Task Nobody_gets_two_mails_about_the_same_event()
    {
        await using var gate = await Gate.OpenAsync(route: r => r with { EmergencyAllowed = true, OfficeDecides = true });
        await MailServerAsync(gate);
        // olga gibt ab, prüft, gibt frei und holt ab
        var roles = new List<string>();
        foreach (var role in new[] { BuiltInRoles.Sender, BuiltInRoles.Inspector, BuiltInRoles.Approver, BuiltInRoles.Collector }) roles.Add(await gate.Server.BuiltInRoleAsync(role));
        var olga = await gate.AddAsync("olga", Side.Plant, [.. roles]);
        var seen = 0;
        async Task<string> OlgaAsync()
        {
            var mails = await MailsAsync(gate);
            var hers = mails.Skip(seen).Where(m => m.Contains("olga", StringComparison.Ordinal)).Select(m => m.Split(':')[0]).ToList();
            seen = mails.Count;
            return string.Join(' ', hers);
        }

        var own = await gate.Shipments.SendAsync(gate.Route.Id, olga);
        Assert.Equal("", await OlgaAsync()); // Eigenes gibt sie nicht frei, also wartet sie auch nicht auf sich
        await gate.Approvals.EmergencyAsync(await gate.AsAsync("nora"), own.Id, new DecisionInput(own.Version, "Linie steht"), new ReauthenticationProof(WindfangFixture.Password, null));
        Assert.Equal("emergency", await OlgaAsync());
        await gate.Server.Db.WriteAsync(tx => gate.Shipments.MoveAsync(tx, own.Id, ShipmentState.Available, ShipmentState.Rejected, Actor.System(), new ShipmentReason("shipments.reason.blocked")));
        Assert.Equal("lateFinding", await OlgaAsync());
        gate.Inspections.Judge = _ => Verdict.Unchecked;
        await gate.Shipments.SendAsync(gate.Route.Id, olga);
        Assert.Equal("decide", await OlgaAsync());
        gate.Inspections.Judge = _ => Verdict.Allowed;
        var normal = await gate.Shipments.SendAsync(gate.Route.Id, olga);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), normal.Id, new DecisionInput(normal.Version));
        Assert.Equal("available", await OlgaAsync());
    }

    /// <summary>Nach einer Ausnahme, einer Notfreigabe oder ohne Freigabe durch einen Menschen steht nirgends „geprüft und freigegeben“: Mail, Begleitzettel und <c>verify</c> sagen dasselbe.</summary>
    [Fact]
    public async Task Everybody_reads_how_a_shipment_was_really_released()
    {
        await using var smtp = new FakeSmtp();
        await using var gate = await Gate.OpenAsync(route: r => r with { AllowUnchecked = true, EmergencyAllowed = true });
        await gate.Server.ChangeAsync<MailSettings>(s => s with { Host = "127.0.0.1", Port = smtp.Port, Security = MailSecurity.None, SenderAddress = "windfang@werk.example" });
        await gate.Server.ChangeAsync<GeneralSettings>(s => s with { OfficeUrl = "https://buero.werk.example", PlantUrl = "https://anlage.werk.example" });
        async Task<string> MailAsync(string to, string number, string word)
        {
            string? text = null;
            await MailTests.UntilAsync(() => (text = smtp.Received.Where(m => m.To == to + "@werk.example" && m.Message.Subject!.Contains(number, StringComparison.Ordinal)).Select(m => m.Message.Subject + "\n" + m.Message.TextBody)
                .FirstOrDefault(t => t.Contains(word, StringComparison.Ordinal))) is not null);
            return text!;
        }
        // Einzelansicht und Abholseite lesen dieselbe Angabe, bereit wie abgeholt.
        async Task ShownAsync(string id, ReleaseForm expected)
        {
            var paul = await gate.AsAsync("paul");
            foreach (var state in new[] { "available", "collected" })
            {
                await gate.Shipments.ForceAsync(id, "state", state);
                Assert.Equal(expected, (await gate.Server.Get<ShipmentService>().PickupAsync(paul, new ListQuery())).Items.Single(s => s.Id == id).Release);
                Assert.Equal(expected, (await gate.Server.Get<ShipmentService>().DetailAsync(paul, id)).Release);
            }
        }
        async Task<string> PackageAsync(string id)
        {
            using var package = new MemoryStream();
            await gate.Server.Get<PackageService>().WriteAsync((await gate.CheckAsync(id)).Require(), package);
            using var zip = new System.IO.Compression.ZipArchive(package);
            using var slip = new StreamReader(zip.GetEntry("slip.html")!.Open());
            var file = Path.Combine(gate.Server.Options.DataFolder, id + ".zip");
            await File.WriteAllBytesAsync(file, package.ToArray());
            using var console = new StringWriter();
            PackageSummary.Write(await new PackageReaderCheck().CheckAsync(file, null, default), gate.Server.Get<ITexts>(), false, console);
            return await slip.ReadToEndAsync() + console;
        }

        // Ausnahme: ivo gibt weiter, frank gibt frei
        gate.Inspections.Judge = f => f.Name == "x.bin" ? Verdict.Unchecked : Verdict.Allowed;
        var held = await gate.SendAsync(("a.csv", "1"), ("x.bin", "2"));
        var waiting = await gate.Approvals.ExceptAsync(await gate.AsAsync("ivo"), held.Id, new DecisionInput(held.Version, "Vom Hersteller"));
        var asked = await MailAsync("frank", held.Number, "Freigabe");
        Assert.Contains("x.bin", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("a.csv", asked, StringComparison.Ordinal);
        Assert.DoesNotContain("ist geprüft", asked, StringComparison.Ordinal);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), held.Id, new DecisionInput(waiting.Version));
        foreach (var (to, text) in new[] { ("paul", await MailAsync("paul", held.Number, "bereit")), ("lena", await MailAsync("lena", held.Number, "bereit")), ("Paket", await PackageAsync(held.Id)) })
        {
            Assert.True(text.Contains("Nicht alles darin ließ sich prüfen", StringComparison.Ordinal), to + ": " + text);
            Assert.Contains("x.bin", text, StringComparison.Ordinal);
            Assert.DoesNotContain("geprüft und freigegeben", text, StringComparison.OrdinalIgnoreCase);
        }

        await ShownAsync(held.Id, ReleaseForm.Exception);

        // Notfreigabe: geprüft, aber niemand hat freigegeben
        gate.Inspections.Judge = _ => Verdict.Allowed;
        var urgent = await gate.SendAsync();
        await gate.Approvals.EmergencyAsync(await gate.AsAsync("nora"), urgent.Id, new DecisionInput(urgent.Version, "Linie steht"), new ReauthenticationProof(WindfangFixture.Password, null));
        foreach (var text in new[] { await MailAsync("paul", urgent.Number, "bereit"), await MailAsync("lena", urgent.Number, "bereit"), await PackageAsync(urgent.Id) })
        {
            Assert.Contains("Notfreigabe", text, StringComparison.Ordinal);
            Assert.DoesNotContain("geprüft und freigegeben", text, StringComparison.OrdinalIgnoreCase);
        }

        await ShownAsync(urgent.Id, ReleaseForm.Emergency);

        // Automatisch: Es fiel nichts auf, und die Strecke verlangt dann keine Freigabe
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { Approval = RouteApproval.WhenNotice });
        var automatic = await gate.SendAsync();
        foreach (var text in new[] { await MailAsync("paul", automatic.Number, "bereit"), await MailAsync("lena", automatic.Number, "bereit"), await PackageAsync(automatic.Id) })
        {
            Assert.Contains("keine Freigabe", text, StringComparison.Ordinal);
            Assert.DoesNotContain("freigegeben", text, StringComparison.OrdinalIgnoreCase);
        }

        await ShownAsync(automatic.Id, ReleaseForm.Automatic);
        // Sagt eine spätere Prüfung an Abgeholtem etwas anderes, deckt die alte Freigabe das nicht.
        await gate.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipment_files SET verdict = 'unchecked' WHERE shipment_id = @Id", new { automatic.Id }));
        await ShownAsync(automatic.Id, ReleaseForm.Outdated);

        // Und wo beides stimmt, darf es auch dastehen
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { Approval = RouteApproval.Always });
        var normal = await gate.SendAsync();
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), normal.Id, new DecisionInput(normal.Version));
        foreach (var text in new[] { await MailAsync("paul", normal.Number, "bereit"), await MailAsync("lena", normal.Number, "bereit"), await PackageAsync(normal.Id) }) Assert.Contains("geprüft und freigegeben", text, StringComparison.OrdinalIgnoreCase);
        await ShownAsync(normal.Id, ReleaseForm.Approved);
    }

    /// <summary>Hat ein Programm abgeholt, weiß der Server nicht, wer mit den Dateien arbeitet: Dann erfahren es alle, die an der Strecke abholen dürfen.</summary>
    [Fact]
    public async Task A_late_finding_reaches_the_people_behind_a_program()
    {
        await using var gate = await Gate.OpenAsync();
        await MailServerAsync(gate);
        var collector = await gate.Server.BuiltInRoleAsync(BuiltInRoles.Collector);
        var client = await gate.Server.Get<ApiClientService>().CreateAsync(gate.Server.System, new ApiClientInput { Name = "Zeitplan", Side = Side.Plant, RoleIds = new Optional<IReadOnlyList<string>>([collector], true) });
        async Task<string> LateAsync(IAccess by)
        {
            var sent = await gate.SendAsync();
            await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
            await gate.Server.Db.WriteAsync(async tx => await gate.Shipments.BeginAsync(tx, (await gate.Server.Get<IReleaseGate>().CheckAsync(tx, by, sent.Id)).Require(), PickupForm.Files));
            await gate.Server.Db.WriteAsync(tx => gate.Shipments.MoveAsync(tx, sent.Id, ShipmentState.Available, ShipmentState.Rejected, Actor.System(), new ShipmentReason("shipments.reason.blocked")));
            return string.Join("; ", (await MailsAsync(gate)).Where(m => m.StartsWith("lateFinding", StringComparison.Ordinal) && m.Contains(" @plant #/sendungen/" + sent.Id, StringComparison.Ordinal)).Select(m => m.Split('@')[0].Trim()));
        }
        Assert.Contains("lateFinding: nora, paul", await LateAsync((await gate.Server.Get<IAccessFactory>().ForApiClientAsync(client.Client.Id))!), StringComparison.Ordinal);
        Assert.DoesNotContain("nora", await LateAsync(await gate.AsAsync("paul")), StringComparison.Ordinal); // wer selbst abgeholt hat, ist bekannt
    }

    /// <summary>Lag etwas ohne menschliche Freigabe bereit und bemerkt eine spätere Prüfung doch etwas, wartet es auf jemanden, statt unabholbar bereitzuliegen.</summary>
    [DbTheory]
    public async Task A_later_notice_sends_an_automatic_release_back_for_approval(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind, r => r with { Approval = RouteApproval.WhenNotice });
        await MailServerAsync(gate);
        var (automatic, asked) = (await gate.SendAsync(), await gate.SendAsync());
        Assert.Equal((ShipmentState.Available, "approval.state.automatic"), (automatic.State, automatic.StateReason!.Key));
        Task AgainAsync(string id) => gate.Server.Db.WriteAsync(tx => gate.Server.Get<IInspections>().EnqueueAsync(tx, id, InspectionCause.NewSignatures));
        await AgainAsync(automatic.Id);
        Assert.Equal(ShipmentState.Available, (await gate.Shipments.NowAsync(automatic.Id)).State); // weiter unauffällig: nichts ändert sich

        gate.Inspections.Judge = _ => Verdict.Notice;
        await AgainAsync(automatic.Id);
        var waiting = await gate.Shipments.NowAsync(automatic.Id);
        Assert.Equal((ShipmentState.AwaitingApproval, "approval.state.noticed"), (waiting.State, waiting.StateReason!.Key));
        Assert.Equal(ReleaseRefusal.NotAvailable, (await gate.CheckAsync(automatic.Id)).Refusal);
        Assert.Equal("waiting: frank, greta @plant #/freigeben/" + automatic.Id, (await MailsAsync(gate))[^1]);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), automatic.Id, new DecisionInput(waiting.Version));
        await AgainAsync(automatic.Id);
        Assert.Equal(ShipmentState.Available, (await gate.Shipments.NowAsync(automatic.Id)).State); // ein Mensch hat den Hinweis gesehen
        Assert.NotNull((await gate.CheckAsync(automatic.Id)).Ticket);
        Assert.Equal(ShipmentState.Available, (await gate.Shipments.NowAsync(asked.Id)).State);
    }

    [DbTheory]
    public async Task Unchecked_files_pass_only_with_an_exception_and_a_second_person(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        gate.Inspections.Judge = _ => Verdict.Unchecked;
        var held = await gate.SendAsync(("projekt.zap", "PK"));
        Assert.Equal((ShipmentState.Held, HoldKind.Content), (held.State, held.StateReason!.Hold));
        var ivo = await gate.AsAsync("ivo");
        await gate.Approvals.ExceptAsync(ivo, held.Id, new DecisionInput(held.Version, "Vom Hersteller")).Throws(ApprovalErrors.ExceptionNotAllowed);
        Assert.Equal("approval.exceptionNotAllowed", (await gate.OptionsAsync("ivo", held.Id)).Reason);
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { AllowUnchecked = true });
        await gate.Approvals.ExceptAsync(await gate.AsAsync("frank"), held.Id, new DecisionInput(held.Version, "Vom Hersteller")).Throws(CommonErrors.Forbidden); // freigeben ist nicht prüfen

        var waiting = await gate.Approvals.ExceptAsync(ivo, held.Id, new DecisionInput(held.Version, "Vom Hersteller"));
        Assert.Equal(ShipmentState.AwaitingApproval, waiting.State);
        Assert.Equal(ReleaseRefusal.NotAvailable, (await gate.CheckAsync(held.Id)).Refusal);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), held.Id, new DecisionInput(waiting.Version));
        Assert.Equal([DecisionKind.Exception, DecisionKind.Approved], (await gate.DecisionsAsync(held.Id)).Select(d => d.Kind));
        Assert.NotNull((await gate.CheckAsync(held.Id)).Ticket);

        // Wer beides darf, erledigt beides auf einmal; mit dem Absender sind es zwei Personen.
        await gate.AddAsync("ida", Side.Plant, await gate.Server.BuiltInRoleAsync(BuiltInRoles.Inspector), await gate.Server.BuiltInRoleAsync(BuiltInRoles.Approver));
        var second = await gate.SendAsync(("projekt.zap", "PK2"));
        Assert.Equal(ShipmentState.Available, (await gate.Approvals.ExceptAsync(await gate.AsAsync("ida"), second.Id, new DecisionInput(second.Version, "Vom Hersteller"))).State);
        Assert.Equal(["ida", "ida"], (await gate.DecisionsAsync(second.Id)).Select(d => d.Person.Name.Split(' ')[^1]));

        // Fehlt der Scanner, geht nichts vorbei, auch nicht mit allen Rechten.
        gate.Inspections.ScannerMissing = true;
        var technical = await gate.SendAsync();
        await gate.Approvals.ExceptAsync(await gate.AsAsync("ida"), technical.Id, new DecisionInput(technical.Version, "Trotzdem")).Throws(ApprovalErrors.TechnicalHold);
        // Ein Fund wird durch keine Entscheidung zu etwas anderem.
        (gate.Inspections.ScannerMissing, gate.Inspections.Judge) = (false, _ => Verdict.Blocked);
        var blocked = await gate.SendAsync();
        foreach (var decide in new Func<IAccess, string, DecisionInput, CancellationToken, Task<ShipmentInfo>>[] { gate.Approvals.ApproveAsync, gate.Approvals.ExceptAsync, gate.Approvals.DeclineAsync })
        {
            await decide(await gate.AsAsync("ida"), blocked.Id, new DecisionInput(blocked.Version, "x"), default).Throws(ShipmentsErrors.State);
        }
    }

    [DbTheory]
    public async Task An_emergency_release_replaces_the_approval_but_never_the_inspection(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        await MailServerAsync(gate);
        var sent = await gate.SendAsync();
        var nora = await gate.AsAsync("nora");
        var proof = new ReauthenticationProof(WindfangFixture.Password, null);
        await gate.Approvals.EmergencyAsync(nora, sent.Id, new DecisionInput(sent.Version, "Linie steht"), proof).Throws(ApprovalErrors.EmergencyNotAllowed);
        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { EmergencyAllowed = true, AllowUnchecked = true });
        await gate.Approvals.EmergencyAsync(nora, sent.Id, new DecisionInput(sent.Version), proof).Throws(CommonErrors.Invalid);
        await gate.Approvals.EmergencyAsync(nora, sent.Id, new DecisionInput(sent.Version, "Linie steht"), new ReauthenticationProof("falsch", null)).Throws(SecurityErrors.InvalidCredentials);
        await gate.Approvals.EmergencyAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version, "Linie steht"), proof).Throws(CommonErrors.Forbidden);

        // Was nicht fertig geprüft, angehalten oder gesperrt ist, bleibt, wo es ist.
        foreach (var (judge, missing, paused) in new[] { (Verdict.Unchecked, false, false), (Verdict.Blocked, false, false), (Verdict.Allowed, true, false), (Verdict.Allowed, false, true) })
        {
            (gate.Inspections.Judge, gate.Inspections.ScannerMissing, gate.Inspections.Paused) = (_ => judge, missing, paused);
            var stopped = await gate.SendAsync();
            await gate.Approvals.EmergencyAsync(nora, stopped.Id, new DecisionInput(stopped.Version, "Linie steht"), proof).Throws(ShipmentsErrors.State);
            Assert.Null((await gate.CheckAsync(stopped.Id, "nora")).Ticket);
        }

        await gate.Approvals.EmergencyAsync(nora, sent.Id, new DecisionInput(sent.Version, "Linie steht"), proof);
        Assert.NotNull((await gate.CheckAsync(sent.Id)).Ticket);
        gate.Inspections.Current = false; // auch hier zählt der Stand der Signaturen
        Assert.Equal(ReleaseRefusal.Outdated, (await gate.CheckAsync(sent.Id)).Refusal);
        gate.Inspections.Current = true;
        Assert.Equal(["emergency: frank, greta @plant #/freigeben/" + sent.Id, "available: paul @plant #/abholen", "released: lena @office #/sendungen/" + sent.Id], (await MailsAsync(gate)).TakeLast(3));
        Assert.Contains("emergency", gate.Shipments.Notes.Where(n => n.ShipmentId == sent.Id).Select(n => n.Kind));

        async Task<string[]> NoticesAsync(string name) => [.. (await gate.Server.Get<NoticeService>().GetAsync(new NoticeContext(await gate.AsAsync(name), false))).Select(n => n.Key!)];
        Assert.Contains("approval.notice.emergency", await NoticesAsync("frank"));
        Assert.DoesNotContain("approval.notice.emergency", await NoticesAsync("paul"));
        Assert.Contains(await gate.Server.Get<NoticeService>().GetAsync(new NoticeContext(gate.Server.System, false)), n => n.Key == "approval.notice.emergency");

        await gate.Approvals.AcknowledgeAsync(nora, sent.Id, new DecisionInput(0)).Throws(CommonErrors.Forbidden);
        await gate.Approvals.AcknowledgeAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(0, "Gesehen"));
        await gate.Approvals.AcknowledgeAsync(await gate.AsAsync("greta"), sent.Id, new DecisionInput(0)).Throws(ApprovalErrors.AlreadyAcknowledged);
        Assert.Equal([DecisionKind.Emergency, DecisionKind.Acknowledged], (await gate.DecisionsAsync(sent.Id)).Select(d => d.Kind));
        Assert.DoesNotContain("approval.notice.emergency", await NoticesAsync("frank"));
        Assert.Equal(ShipmentState.Available, (await gate.Shipments.NowAsync(sent.Id)).State);
    }

    /// <summary>Welche Entscheidung die letzte ist, hängt nicht an der Uhr: Eine Notfreigabe von „übermorgen“ lässt sich heute zur Kenntnis nehmen.</summary>
    [Fact]
    public async Task An_emergency_release_with_a_later_date_can_be_acknowledged()
    {
        await using var gate = await Gate.OpenAsync(route: r => r with { EmergencyAllowed = true });
        var sent = await gate.SendAsync();
        gate.Server.Time.Advance(TimeSpan.FromDays(2));
        await gate.Approvals.EmergencyAsync(await gate.AsAsync("nora"), sent.Id, new DecisionInput(sent.Version, "Linie steht"), new ReauthenticationProof(WindfangFixture.Password, null));
        gate.Server.Time.Advance(TimeSpan.FromDays(-2));
        await gate.Approvals.AcknowledgeAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(0, "Gesehen"));
        Assert.Equal([DecisionKind.Emergency, DecisionKind.Acknowledged], (await gate.DecisionsAsync(sent.Id)).Select(d => d.Kind));
        Assert.DoesNotContain(await gate.Server.Get<NoticeService>().GetAsync(new NoticeContext(gate.Server.System, false)), n => n.Key == "approval.notice.emergency");
    }

    [DbTheory]
    public async Task A_route_that_asks_only_on_remarks_skips_nothing_else(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind, r => r with { Approval = RouteApproval.WhenNotice });
        var fine = await gate.SendAsync(("a.csv", "1"), ("b.csv", "2"));
        Assert.Equal((ShipmentState.Available, "approval.state.automatic"), (fine.State, fine.StateReason!.Key));
        Assert.Equal(ActorKind.System, Assert.Single(await gate.DecisionsAsync(fine.Id)).Person.Kind);
        Assert.NotNull((await gate.CheckAsync(fine.Id)).Ticket);

        gate.Inspections.Judge = f => f.Name == "b.csv" ? Verdict.Notice : Verdict.Allowed;
        var remark = await gate.SendAsync(("a.csv", "1"), ("b.csv", "2"));
        Assert.Equal(ShipmentState.AwaitingApproval, remark.State);
        Assert.Empty(await gate.DecisionsAsync(remark.Id));

        // Fällt bei einer späteren Prüfung doch etwas auf, trägt die Freigabe ohne Menschen nicht mehr.
        await gate.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipment_files SET verdict = 'notice' WHERE shipment_id = @Id AND position = 1", new { fine.Id }));
        Assert.Equal(ReleaseRefusal.NotApproved, (await gate.CheckAsync(fine.Id)).Refusal);
    }

    /// <summary>Abnahme 8: jeder Zustand und jede fehlende Voraussetzung für sich. Nur wenn alles stimmt, gibt es einen Schein, und ohne ihn öffnet der Tresor nichts.</summary>
    [DbTheory]
    public async Task The_gate_issues_a_ticket_only_when_everything_is_right_at_once(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        var sent = await gate.SendAsync();
        foreach (var state in Enum.GetValues<ShipmentState>())
        {
            await gate.Shipments.ForceAsync(sent.Id, "state", EnumText.Of(state));
            await gate.Shipments.ForceAsync(sent.Id, "expires_at", gate.Server.Time.GetUtcNow().AddDays(1));
            Assert.Null((await gate.CheckAsync(sent.Id)).Ticket); // in keinem Zustand ohne Freigabe, auch wenn „bereit“ dransteht
        }
        await gate.Shipments.ForceAsync(sent.Id, "state", "awaitingApproval");
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        foreach (var state in Enum.GetValues<ShipmentState>())
        {
            await gate.Shipments.ForceAsync(sent.Id, "state", EnumText.Of(state));
            Assert.Equal(state is ShipmentState.Available or ShipmentState.Collected, (await gate.CheckAsync(sent.Id)).Ticket is not null);
        }
        await gate.Shipments.ForceAsync(sent.Id, "state", "available");
        var good = (await gate.CheckAsync(sent.Id)).Require();

        async Task Refused(ReleaseRefusal expected, string change, string undo)
        {
            await gate.Server.Db.WriteAsync(tx => tx.ExecuteAsync(change, new { sent.Id, now = gate.Server.Time.GetUtcNow() }));
            Assert.Equal((expected, true), (await gate.CheckAsync(sent.Id)) is var result ? (result.Refusal!.Value, result.Ticket is null) : default);
            await gate.Server.Db.WriteAsync(tx => tx.ExecuteAsync(undo, new { sent.Id, later = gate.Server.Time.GetUtcNow().AddDays(3) }));
            Assert.NotNull((await gate.CheckAsync(sent.Id)).Ticket);
        }
        await Refused(ReleaseRefusal.Expired, "UPDATE shipments SET expires_at = @now WHERE id = @Id", "UPDATE shipments SET expires_at = @later WHERE id = @Id");
        await Refused(ReleaseRefusal.Expired, "UPDATE shipments SET expires_at = NULL WHERE id = @Id", "UPDATE shipments SET expires_at = @later WHERE id = @Id");
        await Refused(ReleaseRefusal.Expired, "UPDATE shipments SET erase_at = @now WHERE id = @Id", "UPDATE shipments SET erase_at = NULL WHERE id = @Id");
        await Refused(ReleaseRefusal.NotApproved, "UPDATE shipments SET purpose = 'anders' WHERE id = @Id", "UPDATE shipments SET purpose = 'Umstellung der Linie' WHERE id = @Id");
        await Refused(ReleaseRefusal.NotApproved, "UPDATE shipment_files SET name = 'anders.csv' WHERE shipment_id = @Id", "UPDATE shipment_files SET name = 'rezept.csv' WHERE shipment_id = @Id");
        await Refused(ReleaseRefusal.NotApproved, "UPDATE shipment_files SET size = size + 1 WHERE shipment_id = @Id", "UPDATE shipment_files SET size = size - 1 WHERE shipment_id = @Id");
        foreach (var verdict in new[] { "'blocked'", "'unchecked'", "NULL" }) await Refused(ReleaseRefusal.NotApproved, $"UPDATE shipment_files SET verdict = {verdict} WHERE shipment_id = @Id", "UPDATE shipment_files SET verdict = 'allowed' WHERE shipment_id = @Id");
        await Refused(ReleaseRefusal.NotApproved, "UPDATE approval_decisions SET manifest_sha256 = 'x' || manifest_sha256 WHERE shipment_id = @Id", "UPDATE approval_decisions SET manifest_sha256 = SUBSTR(manifest_sha256, 2) WHERE shipment_id = @Id");
        foreach (var decision in new[] { "declined", "exception", "acknowledged" }) await Refused(ReleaseRefusal.NotApproved, $"UPDATE approval_decisions SET kind = '{decision}' WHERE shipment_id = @Id", "UPDATE approval_decisions SET kind = 'approved' WHERE shipment_id = @Id");
        foreach (var other in new[] { gate.Sender, new PrincipalRef("api", "Programm", ActorKind.ApiClient) })
        {
            await Refused(ReleaseRefusal.NotApproved, $"UPDATE approval_decisions SET person = '{other.ToColumn()}' WHERE shipment_id = @Id", $"UPDATE approval_decisions SET person = '{gate["frank"].ToColumn()}' WHERE shipment_id = @Id");
        }
        await Refused(ReleaseRefusal.NotApproved, $"UPDATE approval_decisions SET on_behalf_of = '{gate.Sender.ToColumn()}' WHERE shipment_id = @Id", "UPDATE approval_decisions SET on_behalf_of = NULL WHERE shipment_id = @Id");

        // Niemand sonst bekommt einen Schein: ohne Recht, auf anderen Seiten, als Verwaltung oder als Server.
        foreach (var name in new[] { "lena", "frank", "ivo", "viktor" }) foreach (var side in new[] { Side.Office, Side.Plant }) Assert.Equal(ReleaseRefusal.NotFound, (await gate.CheckAsync(sent.Id, name, side)).Refusal);
        foreach (var access in new[] { gate.Server.System, (await gate.Server.Get<IAccessFactory>().ForUserAsync(gate.Server.AdminId, Side.Management))! })
            Assert.Equal(ReleaseRefusal.NotFound, (await gate.Server.Db.ReadAsync(r => gate.Server.Get<IReleaseGate>().CheckAsync(r, access, sent.Id))).Refusal);
        Assert.Equal(ReleaseRefusal.NotFound, (await gate.CheckAsync("gibt-es-nicht")).Refusal);

        gate.Server.Time.Advance(ReleaseTicket.Validity);
        await gate.Server.Get<IVault>().OpenForPickupAsync(good, good.Files[0].FileId).Throws(ApprovalErrors.NotReleased);
    }

    [DbTheory]
    public async Task Collecting_with_old_signatures_starts_a_new_inspection_instead_of_just_refusing(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        var sent = await gate.SendAsync();
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        gate.Inspections.Current = false;
        var desk = gate.Server.Get<ReleaseDesk>();
        await desk.RequireAsync(await gate.AsAsync("paul"), sent.Id).Throws(ApprovalErrors.Reinspecting);
        Assert.Equal((sent.Id, InspectionCause.NewSignatures), gate.Inspections.Enqueued[^1]);
        var count = gate.Inspections.Enqueued.Count;
        await desk.RequireAsync(await gate.AsAsync("frank"), sent.Id).Throws(CommonErrors.NotFound); // wer nicht abholen darf, löst auch nichts aus
        Assert.Equal(count, gate.Inspections.Enqueued.Count);
        gate.Inspections.Current = true;
        Assert.Equal(sent.Id, (await desk.RequireAsync(await gate.AsAsync("paul"), sent.Id)).ShipmentId);
    }

    [DbTheory]
    public async Task Deputies_approve_for_a_while_and_both_names_stay(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        await MailServerAsync(gate);
        var deputies = gate.Server.Get<DeputyService>();
        var (frank, paul) = (await gate.AsAsync("frank"), gate["paul"]);
        var now = gate.Server.Time.GetUtcNow();
        Assert.Equal("Name paul", Assert.Single(await deputies.CandidatesAsync(frank, "paul")).Name);
        Assert.Empty(await deputies.CandidatesAsync(frank, "p"));
        Assert.Empty(await deputies.CandidatesAsync(frank, "%%"));
        await deputies.CreateAsync(await gate.AsAsync("paul"), new DeputyInput(gate["viktor"].Id, null, now.AddDays(1))).Throws(CommonErrors.Forbidden);
        foreach (var (input, field) in new[]
        {
            (new DeputyInput(gate["frank"].Id, null, now.AddDays(1)), "deputyId"), (new DeputyInput(gate.Server.AdminId, null, now.AddDays(1)), "deputyId"), (new DeputyInput(null, null, now.AddDays(1)), "deputyId"),
            (new DeputyInput(paul.Id, null, null), "endsAt"), (new DeputyInput(paul.Id, null, now.AddDays(-1)), "endsAt"), (new DeputyInput(paul.Id, now.AddDays(3), now.AddDays(2)), "endsAt"), (new DeputyInput(paul.Id, null, now.AddDays(400)), "endsAt"),
        }) Assert.True((await deputies.CreateAsync(frank, input).Throws(CommonErrors.Invalid)).Fields!.ContainsKey(field));

        var sent = await gate.SendAsync();
        await deputies.CreateAsync(frank, new DeputyInput(paul.Id, null, now.AddDays(2)));
        Assert.Contains("deputy: paul @plant #/freigeben", await MailsAsync(gate));
        var access = await gate.AsAsync("paul");
        Assert.True(access.HasOnRoute(gate.Route.Id, RouteRight.Approve));
        await deputies.CreateAsync(access, new DeputyInput(gate["viktor"].Id, null, now.AddDays(1))).Throws(CommonErrors.Forbidden); // nicht weiterreichen
        var second = await gate.SendAsync();
        Assert.Contains($"waiting: frank, greta, paul @plant #/freigeben/{second.Id}", await MailsAsync(gate)); // auch die Vertretung erfährt es
        await gate.Approvals.ApproveAsync(access, sent.Id, new DecisionInput(sent.Version));
        Assert.Equal((paul, gate["frank"]), (await gate.DecisionsAsync(sent.Id)).Single() is var d ? (d.Person, d.OnBehalfOf!) : default);
        Assert.Equal("approval.state.approvedFor", (await gate.Shipments.NowAsync(sent.Id)).StateReason!.Key);

        // Beenden kann auch, wer vertritt; danach gilt es sofort nicht mehr.
        gate.Server.Time.Advance(TimeSpan.FromMinutes(1));
        var running = Assert.Single(await deputies.ListAsync(access));
        Assert.True(running.Active);
        await deputies.EndAsync(await gate.AsAsync("greta"), running.Id).Throws(CommonErrors.NotFound);
        await deputies.EndAsync(access, running.Id);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("paul"), second.Id, new DecisionInput(second.Version)).Throws(CommonErrors.NotFound);

        // Der Absender als Vertretener: Sein Recht hilft der Vertretung bei seinen eigenen Sendungen nicht.
        var own = await gate.Shipments.SendAsync(gate.Route.Id, gate["greta"]);
        await deputies.CreateAsync(await gate.AsAsync("greta"), new DeputyInput(paul.Id, null, gate.Server.Time.GetUtcNow().AddDays(1)));
        await gate.Approvals.ApproveAsync(await gate.AsAsync("paul"), own.Id, new DecisionInput(own.Version)).Throws(ApprovalErrors.OwnShipment);
        gate.Server.Time.Advance(TimeSpan.FromDays(2));
        Assert.False((await gate.AsAsync("paul")).HasOnRoute(gate.Route.Id, RouteRight.Approve)); // abgelaufen
    }

    [DbTheory]
    public async Task The_page_shows_what_waits_and_everything_for_the_decision(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind, r => r with { AllowUnchecked = true });
        gate.Inspections.Judge = f => f.Name.EndsWith(".zap", StringComparison.Ordinal) ? Verdict.Unchecked : Verdict.Allowed;
        var waiting = await gate.SendAsync(("a.csv", "1"), ("b.csv", "22"));
        var held = await gate.SendAsync(("p.zap", "PK"));
        var other = await gate.Server.Get<FakeRoutes>().AddAsync(gate.Server, "Andere");
        foreach (var role in new[] { BuiltInRoles.Approver, BuiltInRoles.Inspector }) await gate.Server.GrantAsync(other.Id, await gate.Server.BuiltInRoleAsync(role));
        await gate.Shipments.SendAsync(other.Id, gate.Sender);

        var frank = await gate.Server.SignInAsync("frank", side: Side.Plant);
        var list = (await frank.GetAsync("/approval").Ok())["items"]!.AsArray();
        Assert.Equal([(waiting.Number, "approve"), (held.Number, "watch")], list.Select(i => ((string)i!["number"]!, (string)i["task"]!)));
        Assert.Equal((2, 3L), ((int)list[0]!["files"]!, (long)list[0]!["bytes"]!));
        var ivo = await gate.Server.SignInAsync("ivo", side: Side.Plant);
        Assert.Equal([held.Number, waiting.Number], (await ivo.GetAsync("/approval").Ok())["items"]!.AsArray().Select(i => (string)i!["number"]!));
        await (await gate.Server.SignInAsync("paul", side: Side.Plant)).GetAsync("/approval").Fails(CommonErrors.Forbidden);

        var view = await frank.GetAsync($"/approval/{waiting.Id}").Ok();
        Assert.Equal((true, true, true), ((bool)view["options"]!["approve"]!, (bool)view["options"]!["decline"]!, (bool)view["current"]!));
        Assert.Equal(["a.csv", "b.csv"], view["evidence"]!["files"]!.AsArray().Select(f => (string)f!["name"]!));
        Assert.Equal("Testscanner", (string)view["evidence"]!["files"]![0]!["check"]!["scans"]![0]!["scannerName"]!);
        Assert.DoesNotContain("blob", view.Text, StringComparison.OrdinalIgnoreCase);
        await frank.GetAsync($"/approval/{Ids.New()}").Fails(CommonErrors.NotFound);
        await (await gate.Server.SignInAsync("frank", side: Side.Office)).GetAsync($"/approval/{waiting.Id}").Fails(CommonErrors.Forbidden); // die Strecke lässt im Büro nicht entscheiden

        await frank.PostAsync($"/shipments/{waiting.Id}/approve", new { reason = "Gut" }).Fails(CommonErrors.VersionRequired);
        Assert.Equal("available", (string)(await frank.PostAsync($"/shipments/{waiting.Id}/approve", new { reason = "Gut", version = waiting.Version }).Ok())["state"]!);
        await ivo.PostAsync($"/shipments/{held.Id}/exception", new { version = held.Version }).Fails(CommonErrors.Invalid);
        await ivo.PostAsync($"/shipments/{held.Id}/exception", new { version = held.Version, reason = "Projekt vom Hersteller" }).Ok();
        Assert.Equal("approve", (string)(await frank.GetAsync("/approval").Ok())["items"]![0]!["task"]!);

        gate.Server.Get<FakeRoutes>().Change(gate.Route.Id, r => r with { EmergencyAllowed = true });
        var nora = await gate.Server.SignInAsync("nora", side: Side.Plant);
        var version = (await gate.Shipments.NowAsync(held.Id)).Version;
        await nora.PostAsync($"/shipments/{held.Id}/emergency", new { version, reason = "Linie steht", password = "falsch" }).Fails(SecurityErrors.InvalidCredentials);
        await nora.PostAsync($"/shipments/{held.Id}/emergency", new { version, reason = "Linie steht", password = WindfangFixture.Password }).Ok();
        Assert.Equal("acknowledge", (string)(await frank.GetAsync("/approval").Ok())["items"]![0]!["task"]!);
        await frank.PostAsync($"/shipments/{held.Id}/acknowledge", new { }).Ok();
        Assert.Empty((await frank.GetAsync("/approval").Ok())["items"]!.AsArray());
    }

    private static Task MailServerAsync(Gate gate) => gate.Server.ChangeAsync<MailSettings>(s => s with { Host = "127.0.0.1", SenderAddress = "windfang@werk.example" });

    /// <summary>Eingereihte Mails: Anlass, Empfänger, Seite und Ziel des Verweises.</summary>
    private static async Task<IReadOnlyList<string>> MailsAsync(Gate gate)
    {
        var names = (await gate.Server.Db.ReadAsync(r => r.QueryAsync<Name>("SELECT id, user_name FROM security_users"))).ToDictionary(n => n.Id, n => n.UserName);
        var rows = await gate.Server.Db.ReadAsync(r => r.QueryAsync<Mail>("SELECT * FROM mails ORDER BY id"));
        return [.. rows.Select(m => $"{m.SubjectKey.Split('.')[2]}: {string.Join(", ", WindfangJson.Read<List<MailRecipient>>(m.Recipients)!.Select(t => names[t.UserId!]).Order())} @{m.LinkSide} {m.Link}")];
    }

    private static async Task<string> AuditAsync(Gate gate) => string.Join(' ', await gate.Server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log")));

    private sealed class Mail
    {
        public string SubjectKey { get; set; } = "";
        public string Recipients { get; set; } = "";
        public string? Link { get; set; }
        public string? LinkSide { get; set; }
    }

    private sealed class Name
    {
        public string Id { get; set; } = "";
        public string UserName { get; set; } = "";
    }
}
