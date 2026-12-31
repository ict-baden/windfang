// SPDX-License-Identifier: MIT
using System.Text;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Operations;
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

    private sealed class Mail
    {
        public string Kind { get; set; } = "";
        public string SubjectKey { get; set; } = "";
        public string Recipients { get; set; } = "";
    }
}
