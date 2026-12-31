// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Hosting;
using Windfang.Tests.Fakes;
using Windfang.Tests.Vault;

namespace Windfang.Tests.Shipments;

/// <summary>Zustände, Fristen, Abholungen, Benachrichtigungen und das Zurückspielen einer Sicherung.</summary>
public sealed class ShipmentTests
{
    /// <summary>Wege in jeden Zustand, vom frisch geprüften und wartenden aus.</summary>
    private static readonly Dictionary<ShipmentState, ShipmentState[]> Ways = new()
    {
        [ShipmentState.AwaitingApproval] = [], [ShipmentState.Checking] = [ShipmentState.Checking], [ShipmentState.Held] = [ShipmentState.Held], [ShipmentState.Available] = [ShipmentState.Available],
        [ShipmentState.Collected] = [ShipmentState.Available, ShipmentState.Collected], [ShipmentState.Rejected] = [ShipmentState.Available, ShipmentState.Rejected], [ShipmentState.Declined] = [ShipmentState.Declined],
        [ShipmentState.Expired] = [ShipmentState.Expired], [ShipmentState.Recalled] = [ShipmentState.Recalled],
    };

    /// <summary>Abnahme 8: alle Zustände, alle Übergänge. Heraus kommt etwas nur aus „bereit“ und „abgeholt“, und nur mit gültiger Prüfung und Freigabe.</summary>
    [DbTheory]
    public async Task Every_state_allows_exactly_its_transitions_and_only_released_content_leaves(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        async Task<string> InAsync(ShipmentState state)
        {
            if (state == ShipmentState.Draft) return (await server.DraftAsync(("a.csv", [1, 2, 3]))).Id;
            var id = (await server.SendAsync()).Id;
            var from = ShipmentState.AwaitingApproval;
            foreach (var to in Ways[state]) from = (await server.MoveAsync(id, from, to)).State;
            return id;
        }
        var states = Enum.GetValues<ShipmentState>();
        foreach (var from in states)
        {
            var id = await InAsync(from);
            var before = await server.GetAsync(id);
            Assert.Equal(from, before.State);
            // Auch „bereit“ allein genügt nicht: Die Freigabe fehlt hier überall.
            await server.Pickups.OpenAsync(server.Collector, id, 1).Throws(ApprovalErrors.NotReleased);
            foreach (var to in states)
            {
                if (ShipmentTransitions.Allows(from, to))
                {
                    var other = await InAsync(from);
                    Assert.Equal(to, (await server.MoveAsync(other, from, to)).State);
                    continue;
                }
                Assert.Equal(EnumText.Of(from), (await server.MoveAsync(id, from, to).Throws(ShipmentsErrors.State)).Args["state"]);
            }
            foreach (var wrong in states.Where(s => s != from)) await server.MoveAsync(id, wrong, ShipmentTransitions.After(wrong).FirstOrDefault()).Throws(ShipmentsErrors.State);
            Assert.Equal(WindfangJson.Write(before), WindfangJson.Write(await server.GetAsync(id))); // kein abgewiesener Versuch hinterlässt etwas
        }

        // Freigegeben: Jetzt geht es, aber nur mit frischer Prüfung, nur für den Abholer, nur auf seiner Seite, nur bis zur Frist.
        var ready = await server.ReleaseAsync();
        Assert.Equal("Menge;Zutat\n5;Hefe\n", Encoding.UTF8.GetString((await server.CollectAsync(server.Collector, ready.Id, 1)).Content));
        foreach (var access in new[] { server.Sender, server.Approver }) await server.Pickups.OpenAsync(access, ready.Id, 1).Throws(CommonErrors.NotFound);
        var admin = (await server.Fixture.Get<IAccessFactory>().ForUserAsync(server.Fixture.AdminId, Side.Management))!;
        await server.Pickups.OpenAsync(admin, ready.Id, 1).Throws(CommonErrors.NotFound);
        await server.Pickups.OpenAsync(server.Fixture.System, ready.Id, 1).Throws(CommonErrors.NotFound);
        Assert.Equal(ShipmentState.Collected, (await server.GetAsync(ready.Id)).State);
        await server.CollectAsync(server.Collector, ready.Id, 1); // solange die Frist läuft, auch noch einmal
        server.Fixture.Time.Advance(TimeSpan.FromDays(14));
        await server.Pickups.OpenAsync(server.Collector, ready.Id, 1).Throws(ApprovalErrors.Expired);
    }

    [DbTheory]
    public async Task Handing_in_fixes_the_contents_and_needs_everything_complete(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind, r => r with { MaxBytes = 3L << 20 });
        var shipments = server.Shipments;
        var draft = await server.DraftAsync();
        await shipments.SubmitAsync(server.Sender, draft.Id).Throws(ShipmentsErrors.Empty);
        var file = await shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("a.csv", 3, VaultTests.Sha([9])));
        Assert.Equal(1, (await shipments.SubmitAsync(server.Sender, draft.Id).Throws(ShipmentsErrors.UploadPending)).Args["count"]);
        await shipments.AppendAsync(server.Sender, draft.Id, 1, 0, new byte[] { 1, 2, 3 }, VaultTests.Sha([1, 2, 3]));
        Assert.Equal("a.csv", (await shipments.SubmitAsync(server.Sender, draft.Id).Throws(ShipmentsErrors.VendorMismatch)).Args["name"]);
        Assert.False((await shipments.DetailAsync(server.Sender, draft.Id)).Files.Single().VendorMatches);
        await shipments.UpdateFileAsync(server.Sender, draft.Id, 1, VaultTests.Sha([1, 2, 3]).ToUpperInvariant()); // vertippt; ohne neues Hochladen berichtigt
        Assert.Equal(3L, (await shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("gross.bin", 3L << 20)).Throws(ShipmentsErrors.TooLarge)).Args["max"]);

        // Leere Datei, entfernte Datei, gleiche Namen
        Assert.NotNull((await shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("leer.txt", 0))).Sha256);
        await shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("A.CSV", 1)).Throws(CommonErrors.NameTaken);
        await shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("weg.csv", 1));
        await shipments.RemoveFileAsync(server.Sender, draft.Id, 3);
        await shipments.AppendAsync(server.Sender, draft.Id, 3, 0, new byte[1], VaultTests.Sha([0])).Throws(CommonErrors.NotFound);

        var updated = await shipments.UpdateAsync(server.Sender, draft.Id, new ShipmentDraft { Subject = "Neu", Purpose = "Zweck" }, 1);
        await shipments.UpdateAsync(server.Sender, draft.Id, new ShipmentDraft { Subject = "Neuer", Purpose = "Zweck" }, 1).Throws(CommonErrors.Changed);
        server.Fixture.Get<FakeRoutes>().Change(server.Route.Id, r => r with { State = RouteState.Paused });
        await shipments.SubmitAsync(server.Sender, draft.Id).Throws(RoutesErrors.NotActive);
        await shipments.CreateAsync(server.Sender, new ShipmentDraft { RouteId = server.Route.Id, Subject = "x", Purpose = "y" }).Throws(RoutesErrors.NotActive);
        server.Fixture.Get<FakeRoutes>().Change(server.Route.Id, r => r with { State = RouteState.Active });

        // Ausfall zwischen dem letzten Stück und dem Vermerk an der Sendung: Das Abschicken holt es nach.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipment_files SET sha256 = NULL WHERE id = @Id", new { file.Id }));
        var sent = await shipments.SubmitAsync(server.Sender, draft.Id);
        Assert.Equal((ShipmentState.AwaitingApproval, "Neu", updated.Number), (sent.State, sent.Subject, sent.Number));
        Assert.Equal(ShipmentManifest.Sha256(sent, await server.Db.ReadAsync(r => shipments.FilesAsync(r, sent.Id))), sent.ManifestSha256);
        Assert.Equal((InspectionCause.Submitted, sent.Id), (server.Inspections.Enqueued.Single().Cause, server.Inspections.Enqueued.Single().ShipmentId));
        await shipments.AppendAsync(server.Sender, sent.Id, 1, 3, new byte[1], VaultTests.Sha([0])).Throws(ShipmentsErrors.Frozen);
        await shipments.SubmitAsync(server.Sender, sent.Id).Throws(ShipmentsErrors.Frozen);
    }

    [Fact]
    public async Task A_shipment_has_room_for_a_limited_number_of_files()
    {
        await using var server = await ShipmentServer.StartAsync();
        var draft = await server.DraftAsync();
        for (var i = 0; i < ShipmentService.MaxFiles; i++) await server.Shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput($"{i}.csv", 1));
        Assert.Equal(ShipmentService.MaxFiles, (await server.Shipments.AddFileAsync(server.Sender, draft.Id, new ShipmentFileInput("x.csv", 1)).Throws(ShipmentsErrors.TooManyFiles)).Args["max"]);
        await server.Shipments.DiscardAsync(server.Sender, draft.Id);
        Assert.Equal(0, (await server.Fixture.Get<IVault>().SpaceAsync()).AnnouncedBytes);
        Assert.Equal("W-1002", (await server.DraftAsync()).Number); // eine Nummer wird nie ein zweites Mal vergeben
    }

    [DbTheory]
    public async Task Many_drafts_at_once_get_numbers_of_their_own(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        var drafts = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => server.DraftAsync(("a.csv", [1]))));
        Assert.Equal(Enumerable.Range(1001, 20).Select(n => $"W-{n}"), drafts.Select(d => d.Number).Order());
    }

    [Fact]
    public async Task Senders_recall_their_own_and_approvers_what_is_available()
    {
        await using var server = await ShipmentServer.StartAsync();
        var shipments = server.Shipments;
        var waiting = await server.SendAsync();
        await shipments.RecallAsync(server.Approver, waiting.Id, null).Throws(ShipmentsErrors.State);
        Assert.False((await shipments.DetailAsync(server.Approver, waiting.Id)).CanRecall);
        Assert.True((await shipments.DetailAsync(server.Sender, waiting.Id)).CanRecall);
        var recalled = await shipments.RecallAsync(server.Sender, waiting.Id, " falsche Fassung ");
        Assert.Equal((ShipmentState.Recalled, "falsche Fassung"), (recalled.State, recalled.StateReason!.Comment));
        var ready = await server.ReleaseAsync();
        await shipments.RecallAsync(server.Collector, ready.Id, null).Throws(CommonErrors.Forbidden);
        Assert.Equal(ShipmentState.Recalled, (await shipments.RecallAsync(server.Approver, ready.Id, null)).State);
        await server.Pickups.OpenAsync(server.Collector, ready.Id, 1).Throws(ApprovalErrors.NotReleased);
        await shipments.RecallAsync(server.Sender, ready.Id, null).Throws(ShipmentsErrors.State);
        await shipments.RecallAsync(server.Sender, (await server.DraftAsync()).Id, null).Throws(ShipmentsErrors.State); // Entwürfe verwirft man
        await shipments.RecallAsync(server.Sender, ready.Id, new string('x', 1001)).Throws(CommonErrors.Invalid);
    }

    [DbTheory]
    public async Task Time_limits_close_shipments_and_erase_contents_but_keep_the_evidence(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind, r => r with { AvailableDays = 3 });
        var fixture = server.Fixture;
        var folder = Path.Combine(fixture.Options.DataFolder, "tresor");
        var (waiting, ready, collected, draft) = (await server.SendAsync(), await server.ReleaseAsync(), await server.ReleaseAsync(), await server.DraftAsync(("entwurf.csv", [1])));
        await server.CollectAsync(server.Collector, collected.Id, 1);
        Assert.Equal(4, Directory.GetFiles(folder, "*.tresor").Length);
        async Task<string> StatesAsync()
        {
            await fixture.RunAsync("shipments.cleanup");
            return string.Join(' ', await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT state FROM shipments ORDER BY number"))) + " " + Directory.GetFiles(folder, "*.tresor").Length;
        }
        fixture.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal("awaitingApproval available collected draft 4", await StatesAsync());
        fixture.Time.Advance(TimeSpan.FromDays(1)); // die Bereitstellung endet
        Assert.Equal("awaitingApproval expired collected draft 4", await StatesAsync());
        fixture.Time.Advance(TimeSpan.FromDays(4)); // sieben Tage ohne Arbeit am Entwurf
        Assert.Equal("awaitingApproval expired collected 3", await StatesAsync());
        fixture.Time.Advance(TimeSpan.FromDays(3)); // sieben Tage nach dem Ablauf
        Assert.Equal("awaitingApproval expired collected 2", await StatesAsync());
        fixture.Time.Advance(TimeSpan.FromDays(20)); // dreißig Tage nach Abschicken und Abholen
        Assert.Equal("expired expired collected 1", await StatesAsync());
        fixture.Time.Advance(TimeSpan.FromDays(7));
        Assert.Equal("expired expired collected 0", await StatesAsync());
        Assert.Equal("expired expired collected 0", await StatesAsync()); // danach geschieht nichts mehr

        var detail = await server.Shipments.DetailAsync(server.Sender, collected.Id);
        var file = detail.Files.Single();
        Assert.Equal((BlobState.Erased, VaultTests.Sha("Menge;Zutat\n5;Hefe\n"u8), Verdict.Allowed), (file.Content, file.Sha256, file.Verdict));
        Assert.Equal("erased", detail.Events[^1].Kind);
        Assert.Single(detail.Decisions);
        Assert.Equal("shipments.reason.expired", (await server.GetAsync(waiting.Id)).StateReason!.Key);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(wrapped_key) FROM vault_blobs")));
        Assert.Null(await server.Db.ReadAsync(r => server.Shipments.GetAsync(r, draft.Id)));
        // Was weg ist, lässt sich auch nicht mehr prüfen.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipments SET state = 'rejected' WHERE id = @Id", new { ready.Id }));
        await server.MoveAsync(ready.Id, ShipmentState.Rejected, ShipmentState.Checking).Throws(VaultErrors.Erased);
        Assert.True((await fixture.Get<AuditChain>().VerifyAsync()).Ok);
    }

    [Fact]
    public async Task Checking_again_neither_extends_the_time_nor_lets_the_contents_vanish()
    {
        await using var server = await ShipmentServer.StartAsync();
        var ready = await server.ReleaseAsync();
        server.Fixture.Time.Advance(TimeSpan.FromDays(5));
        var held = await server.MoveAsync(ready.Id, ShipmentState.Available, ShipmentState.Held);
        Assert.Equal((HoldKind.Technical, ready.ExpiresAt), (held.StateReason!.Hold, held.ExpiresAt)); // ohne Angabe technisch
        Assert.Equal(ready.ExpiresAt, (await server.MoveAsync(ready.Id, ShipmentState.Held, ShipmentState.Checking)).ExpiresAt);
        var rejected = await server.MoveAsync(ready.Id, ShipmentState.Checking, ShipmentState.Rejected);
        Assert.Equal((server.Fixture.Time.GetUtcNow().AddDays(7), null), (rejected.EraseAt!.Value, rejected.ExpiresAt), (a, b) => (a.Item1 - b.Item1).Duration() < TimeSpan.FromMinutes(1) && a.Item2 == b.Item2);
        var again = await server.MoveAsync(ready.Id, ShipmentState.Rejected, ShipmentState.Checking); // Fehlalarm: Regel geändert, erneut prüfen
        Assert.Null(again.EraseAt);
        Assert.True(again.ExpiresAt > server.Fixture.Time.GetUtcNow().AddDays(29));
    }

    [Fact]
    public async Task Interrupted_downloads_count_as_one_pickup_and_only_whole_files_as_collected()
    {
        await using var server = await ShipmentServer.StartAsync();
        var content = RandomNumberGenerator.GetBytes(400_000);
        var ready = await server.ReleaseAsync(("a.bin", content), ("b.bin", [1]));
        async Task<(long Bytes, bool Complete)[]> RowsAsync() => [.. (await server.Db.ReadAsync(r => r.QueryAsync<PickupLine>("SELECT p.bytes, p.complete FROM pickup_files p JOIN shipment_files f ON f.id = p.file_id ORDER BY p.pickup_id, f.position"))).Select(l => (l.Bytes, l.Complete))];

        // Die Verbindung reißt nach dem ersten Puffer.
        string pickup;
        await using (var delivery = await server.Pickups.OpenAsync(server.Collector, ready.Id, 1))
        {
            await delivery.BeginAsync(0, default);
            pickup = delivery.PickupId;
            await Assert.ThrowsAsync<IOException>(() => delivery.SendAsync(0, content.Length, new Interrupted(writes: 1), default));
        }
        var sent = (await RowsAsync())[0].Bytes;
        Assert.InRange(sent, 1, content.Length - 1);
        Assert.Equal((pickup, content[100_000..200_000]), await server.CollectAsync(server.Collector, ready.Id, 1, 100_000, 100_000), (a, b) => a.Item1 == b.Item1 && a.Item2.SequenceEqual(b.Item2));
        await server.CollectAsync(server.Collector, ready.Id, 1, 390_000); // hinter einer Lücke zählt es nicht
        Assert.False((await RowsAsync())[0].Complete);
        await server.CollectAsync(server.Collector, ready.Id, 1, 200_000);
        Assert.Equal([(400_000, true), (0, false)], await RowsAsync());
        Assert.Equal(ShipmentState.Available, (await server.GetAsync(ready.Id)).State);
        Assert.Equal(pickup, (await server.CollectAsync(server.Collector, ready.Id, 2)).PickupId);
        Assert.Equal(ShipmentState.Collected, (await server.GetAsync(ready.Id)).State);
        Assert.NotEqual(pickup, (await server.CollectAsync(server.Collector, ready.Id, 1)).PickupId); // noch einmal von vorn ist eine neue Abholung
        Assert.Equal(2, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'shipment.pickupStarted'")));

        // Bestätigen kann nur, wer abgeholt hat.
        var other = await server.PersonAsync(BuiltInRoles.Collector, Side.Plant, "-2");
        var file = (await server.Db.ReadAsync(r => server.Shipments.FilesAsync(r, ready.Id)))[0];
        await server.Pickups.ConfirmAsync(other, pickup, file.Id, file.Sha256!).Throws(CommonErrors.NotFound);
        await server.Pickups.ConfirmAsync(server.Collector, pickup, "x", file.Sha256!).Throws(CommonErrors.NotFound);
    }

    [Fact]
    public async Task A_finding_stops_even_a_running_download()
    {
        await using var server = await ShipmentServer.StartAsync();
        var content = new byte[PickupService.Segment + 1000];
        var ready = await server.ReleaseAsync(("gross.bin", content));
        await using var delivery = await server.Pickups.OpenAsync(server.Collector, ready.Id, 1);
        await delivery.BeginAsync(0, default);
        var target = new Interrupted(int.MaxValue, first: () => server.MoveAsync(ready.Id, ShipmentState.Available, ShipmentState.Rejected));
        await delivery.SendAsync(0, content.Length, target, default).Throws(ApprovalErrors.NotReleased);
        Assert.Equal(PickupService.Segment, target.Written);
        Assert.Equal(ShipmentState.Rejected, (await server.GetAsync(ready.Id)).State);
    }

    [Fact]
    public async Task Locking_the_account_stops_a_running_download()
    {
        await using var server = await ShipmentServer.StartAsync();
        var content = new byte[PickupService.Segment + 1000];
        var ready = await server.ReleaseAsync(("gross.bin", content));
        await using var delivery = await server.Pickups.OpenAsync(server.Collector, ready.Id, 1);
        await delivery.BeginAsync(0, default);
        var target = new Interrupted(int.MaxValue, first: () => server.Fixture.Get<UserService>().BulkAsync(server.Fixture.System, "lock", [server.Collector.Actor.Id!]));
        await delivery.SendAsync(0, content.Length, target, default).Throws(ApprovalErrors.NotReleased);
        Assert.Equal(PickupService.Segment, target.Written);
        Assert.Equal(ShipmentState.Available, (await server.GetAsync(ready.Id)).State);
    }

    [Fact]
    public async Task Collecting_with_outdated_signatures_starts_the_check_once()
    {
        await using var server = await ShipmentServer.StartAsync();
        var ready = await server.ReleaseAsync();
        server.Inspections.Current = false;
        await server.Pickups.OpenAsync(server.Collector, ready.Id, 1).Throws(ApprovalErrors.Reinspecting);
        Assert.Equal([InspectionCause.Submitted, InspectionCause.NewSignatures], server.Inspections.Enqueued.Select(e => e.Cause));
        Assert.Equal(ShipmentState.Available, (await server.GetAsync(ready.Id)).State);
        server.Inspections.Current = true;
        await server.CollectAsync(server.Collector, ready.Id, 1);
    }

    [DbTheory]
    public async Task People_and_alert_rules_learn_what_happened(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        await server.Fixture.ChangeAsync<MailSettings>(m => m with { Host = "127.0.0.1", Port = 1, Security = MailSecurity.None, SenderAddress = "windfang@example.com" });
        var inspector = await server.PersonAsync(BuiltInRoles.Inspector, Side.Plant);
        var names = new Dictionary<string, string> { [server.Sender.Actor.Id!] = "Absender", [server.Approver.Actor.Id!] = "Freigeber", [server.Collector.Actor.Id!] = "Abholer", [inspector.Actor.Id!] = "Prüfer" };
        var seen = 0;
        async Task<string> MailsAsync()
        {
            var all = await server.Db.ReadAsync(r => r.QueryAsync<MailLine>("SELECT subject_key, recipients, link_side, args FROM mails ORDER BY id"));
            var lines = all.Skip(seen).Select(m => $"{m.SubjectKey.Split('.')[2]} {m.LinkSide} {string.Join('+', WindfangJson.Read<List<MailRecipient>>(m.Recipients)!.Select(r => names[r.UserId!]))}").Order(StringComparer.Ordinal).ToList();
            seen = all.Count;
            return string.Join(", ", lines);
        }
        async Task<string> EventsAsync() => string.Join(' ', await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT type FROM operational_events WHERE source = 'shipments' ORDER BY id")));

        var ready = await server.ReleaseAsync();
        Assert.Equal("available plant Abholer, released office Absender", await MailsAsync());
        await server.CollectAsync(server.Collector, ready.Id, 1);
        Assert.Equal("", await MailsAsync());
        await server.MoveAsync(ready.Id, ShipmentState.Collected, ShipmentState.Rejected, new ShipmentReason("shipments.reason.blocked"));
        Assert.Equal("lateFinding office Absender, lateFinding plant Abholer, lateFinding plant Freigeber", await MailsAsync());
        Assert.NotNull(await server.Shipments.DetailAsync(server.Collector, ready.Id)); // wer sie geholt hat, sieht auch den Fund

        server.Inspections.Judge = _ => Verdict.Unchecked;
        await server.SendAsync();
        Assert.Equal("decide plant Prüfer, held office Absender", await MailsAsync());
        server.Inspections.Judge = _ => Verdict.Blocked;
        await server.SendAsync();
        Assert.Equal("rejected office Absender", await MailsAsync());
        server.Inspections.ScannerMissing = true;
        await server.SendAsync();
        Assert.Equal("", await MailsAsync()); // technisch: Der Server versucht es selbst wieder
        (server.Inspections.ScannerMissing, server.Inspections.Judge) = (false, _ => Verdict.Allowed);
        await server.Shipments.RecallAsync(server.Sender, (await server.SendAsync()).Id, null);
        Assert.Equal("", await MailsAsync()); // eigenes Tun ist keine Nachricht
        await server.Shipments.RecallAsync(server.Approver, (await server.ReleaseAsync()).Id, "Bitte noch einmal");
        Assert.Contains("recalled office Absender", await MailsAsync());
        Assert.Equal("shipment.lateFinding shipment.held shipment.rejected", await EventsAsync());

        // Die Texte lassen sich in jeder Sprache einsetzen.
        var mails = await server.Db.ReadAsync(r => r.QueryAsync<MailLine>("SELECT subject_key, recipients, link_side, args FROM mails ORDER BY id"));
        foreach (var language in ProductInfo.Languages)
        {
            foreach (var mail in mails)
            {
                var body = TextArgs.Get(server.Fixture.Get<ITexts>(), language, mail.SubjectKey.Replace(".subject", ".body", StringComparison.Ordinal), WindfangJson.Read<Dictionary<string, object?>>(mail.Args));
                Assert.Contains("Neue Sorte", body);
                Assert.Contains("Rezept 12", TextArgs.Get(server.Fixture.Get<ITexts>(), language, mail.SubjectKey, WindfangJson.Read<Dictionary<string, object?>>(mail.Args)));
                Assert.Matches("W-10[0-9]{2}", body);
                Assert.DoesNotContain("shipments.", body);
                Assert.DoesNotContain("{", body);
            }
        }
    }

    [Fact]
    public async Task A_restored_backup_revives_nothing_that_was_released_before()
    {
        await using var server = await ShipmentServer.StartAsync();
        var fixture = server.Fixture;
        server.Inspections.Paused = true;
        var checking = await server.Shipments.SubmitAsync(server.Sender, (await server.DraftAsync(("p.csv", [5]))).Id);
        server.Inspections.Paused = false;
        var (waiting, ready, gone, collected) = (await server.SendAsync(), await server.ReleaseAsync(), await server.ReleaseAsync(), await server.ReleaseAsync());
        await server.CollectAsync(server.Collector, collected.Id, 1);
        var draft = await server.DraftAsync(("bleibt.csv", [1]), ("weg.csv", [2]));
        var file = await fixture.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: false);

        // Danach geht das Leben weiter: Eine Sendung verschwindet samt Inhalt, eine Datei aus dem Entwurf, eine neue kommt dazu.
        await server.Shipments.RecallAsync(server.Sender, gone.Id, null);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipments SET erase_at = 0 WHERE id IN (@a, @b)", new { a = gone.Id, b = collected.Id }));
        await server.Shipments.RemoveFileAsync(server.Sender, draft.Id, 2);
        await fixture.RunAsync("shipments.cleanup");
        var later = await server.SendAsync();
        Assert.Equal("W-1007", later.Number);

        var routes = fixture.Get<FakeRoutes>();
        await fixture.StopAsync();
        await BackupService.RestoreAsync(file, new DataFolder(fixture.Options.DataFolder), ServerHost.Modules, fixture.Options, new Clock(fixture.Time));
        await fixture.RestartAsync(services: s =>
        {
            ShipmentServer.Replicas(s);
            Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IRoutes>(s, routes);
        });

        Assert.Equal([checking.Id, waiting.Id, ready.Id], server.Inspections.Enqueued.Select(e => e.ShipmentId));
        Assert.All(server.Inspections.Enqueued, e => Assert.Equal(InspectionCause.Restored, e.Cause));
        foreach (var id in new[] { checking.Id, waiting.Id, ready.Id }) Assert.Equal(ShipmentState.AwaitingApproval, (await server.GetAsync(id)).State); // geprüft, aber nicht wieder freigegeben
        Assert.Equal(["available", "held", "checking", "awaitingApproval"], (await server.Db.ReadAsync(r => server.Shipments.EventsAsync(r, ready.Id))).Select(e => e.Kind).TakeLast(4));
        Assert.Equal((ShipmentState.Expired, "shipments.reason.contentMissing"), await server.GetAsync(gone.Id) is var lost ? (lost.State, lost.StateReason!.Key) : default);
        Assert.Equal((ShipmentState.Collected, BlobState.Erased), await server.Shipments.DetailAsync(server.Sender, collected.Id) is var old ? (old.State, old.Files.Single().Content) : default);
        Assert.Equal("bleibt.csv", (await server.Shipments.DetailAsync(server.Sender, draft.Id)).Files.Single().Name);
        await server.Pickups.OpenAsync(server.Collector, ready.Id, 1).Throws(ApprovalErrors.NotReleased);

        // „W-1007“ steht schon auf einem Begleitzettel.
        Assert.Equal("W-2001", (await server.DraftAsync()).Number);
        // Die Datei der Sendung, die dieser Stand nicht kennt, bleibt vorerst liegen: Vielleicht wird er wieder zurückgenommen.
        await fixture.RunAsync("vault.cleanup");
        var known = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT id FROM vault_blobs"));
        Assert.Single(Directory.GetFiles(Path.Combine(fixture.Options.DataFolder, "tresor"), "*.tresor"), f => !known.Contains(Path.GetFileNameWithoutExtension(f)));
        Assert.True((await fixture.Get<AuditChain>().VerifyAsync()).Ok);
    }

    [DbTheory]
    public async Task Only_an_administrator_gives_up_a_lost_vault(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        var fixture = server.Fixture;
        var (waiting, ready, collected) = (await server.SendAsync(), await server.ReleaseAsync(), await server.ReleaseAsync());
        await server.CollectAsync(server.Collector, collected.Id, 1);
        var draft = await server.DraftAsync(("weg.csv", [2]));
        await fixture.ChangeAsync<MailSettings>(m => m with { Host = "127.0.0.1", Port = 1, Security = MailSecurity.None, SenderAddress = "windfang@example.com" });
        var admin = await fixture.SignInAsync();
        await admin.PostAsync("/vault/give-up", new { }).Fails(VaultErrors.FolderReady);

        var folder = Path.Combine(fixture.Options.DataFolder, "tresor");
        Directory.Move(folder, folder + "-weg");
        Assert.Equal(("missing", 4L, 4L), (await admin.GetAsync("/vault/folder").Ok()) is var info ? ((string)info["state"]!, (long)info["contents"]!, (long)info["missing"]!) : default);
        await (await fixture.SignInWithAsync(Permissions.OperationsSystem)).PostAsync("/vault/give-up", new { }).Fails(CommonErrors.Forbidden);
        Assert.Equal(ShipmentState.Available, (await server.GetAsync(ready.Id)).State);

        await admin.PostAsync("/vault/give-up", new { }).Ok();
        foreach (var id in new[] { waiting.Id, ready.Id }) Assert.Equal((ShipmentState.Expired, ShipmentReasons.ContentMissing), await server.GetAsync(id) is var ended ? (ended.State, ended.StateReason!.Key) : default);
        Assert.Equal(ShipmentState.Collected, (await server.GetAsync(collected.Id)).State);
        Assert.Empty((await server.Shipments.DetailAsync(server.Sender, draft.Id)).Files);
        Assert.Equal((0L, 1L, 2L), await server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(wrapped_key) FROM vault_blobs"),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'vault.givenUp'"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM mails WHERE subject_key = 'shipments.mail.lost.subject'"))));
        Assert.Equal(ShipmentState.AwaitingApproval, (await server.GetAsync((await server.SendAsync()).Id)).State); // es geht weiter

        // Taucht das alte Laufwerk wieder auf, ist es ein fremdes.
        Directory.Move(folder, folder + "-neu");
        Directory.Move(folder + "-weg", folder);
        Assert.Equal(VaultFolderState.Foreign, (await fixture.Get<VaultFolder>().InfoAsync(fixture.System)).State);
        Assert.True((await fixture.Get<AuditChain>().VerifyAsync()).Ok);
    }

    /// <summary>Abnahme 9: Außerhalb der Datenbank steht kein Name und nirgends Klartext.</summary>
    [Fact]
    public async Task The_disk_holds_neither_plain_content_nor_original_names()
    {
        await using var server = await ShipmentServer.StartAsync();
        const string Secret = "Streng-Geheime-Rezeptur-4711";
        const string Name = "Originalname-der-Datei";
        var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Secret + ";", 10_000)));
        var ready = await server.ReleaseAsync(($"{Name}.csv", content), ("zweite.csv", [1]));
        await server.CollectAsync(server.Collector, ready.Id, 1);
        await server.DraftAsync(($"{Name}-2.csv", content));
        await server.Fixture.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: false);
        await server.Fixture.StopAsync();
        var files = Directory.GetFiles(server.Fixture.Options.DataFolder, "*", SearchOption.AllDirectories);
        Assert.True(files.Length >= 4);
        foreach (var path in files)
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(path));
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain(Name, path);
            if (!Path.GetFileName(path).StartsWith(DatabaseOptions.SqliteFileName, StringComparison.Ordinal)) Assert.DoesNotContain(Name, text);
        }
    }

    [Fact]
    public async Task Measurements_count_shipments_and_space()
    {
        await using var server = await ShipmentServer.StartAsync();
        await server.ReleaseAsync(("a.csv", new byte[1000]));
        await server.SendAsync();
        var writer = new MetricWriter();
        foreach (var source in (IEnumerable<IMetricSource>)server.Fixture.Services.GetService(typeof(IEnumerable<IMetricSource>))!) await source.CollectAsync(writer, default);
        var text = writer.ToString();
        Assert.Contains("windfang_shipments{state=\"available\"} 1", text);
        Assert.Contains("windfang_shipments{state=\"draft\"} 0", text);
        Assert.Contains("windfang_vault_stored_bytes 1019", text);
    }

    private sealed class PickupLine
    {
        public long Bytes { get; set; }
        public bool Complete { get; set; }
    }

    private sealed class MailLine
    {
        public string SubjectKey { get; set; } = "";
        public string Recipients { get; set; } = "";
        public string LinkSide { get; set; } = "";
        public string Args { get; set; } = "";
    }

    /// <summary>Empfänger, der nach einigen Puffern auflegt oder beim ersten etwas geschehen lässt.</summary>
    private sealed class Interrupted(int writes, Func<Task>? first = null) : MemoryStream
    {
        private int _left = writes;

        public long Written { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left-- == 0) throw new IOException("aufgelegt");
            if (Written == 0 && first is not null) await first();
            Written += buffer.Length;
        }
    }
}
