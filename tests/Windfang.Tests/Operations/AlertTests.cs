// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Alarmregeln: Auslöser, Wiederholsperre, Entwarnung, Webhooks.</summary>
public sealed class AlertTests
{
    private static readonly EventSubject ComputerA = new("computer", "p1", "PC-01");

    private static object Rule(object definition, string name = "Regel", bool enabled = true) => new { name, enabled, definition };

    private static Task AppendAsync(WindfangFixture server, OperationalEvent entry) => server.Db.WriteAsync(tx => server.Get<IEventLog>().AppendAsync(tx, entry));

    private static OperationalEvent Failure(string type = "package.failed", EventSubject? subject = null) =>
        new("transfer", type, EventSeverity.Error) { Subject = subject ?? ComputerA, Error = new ErrorInfo("WFG-6001", "common.notFound"), Args = new Dictionary<string, object?> { ["name"] = "Werk" } };

    private static async Task<JsonArray> AlertsAsync(TestClient client, string query = "") => (await client.GetAsync($"/alerts?sort=at{query}").Ok())["items"]!.AsArray();

    [DbTheory]
    public async Task A_matching_event_alerts_once_per_cooldown(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp();
        await using var server = await WindfangFixture.StartAsync(kind);
        await MailTests.ConfigureAsync(server, smtp);
        var admin = await server.SignInAsync();
        var rule = await admin.PostAsync("/alert-rules", Rule(new
        {
            events = new { minSeverity = "error", types = new[] { "package.failed" } }, recipients = new object[] { new { address = "technik@werk.example" } },
            subject = "{subject}: {code} {detail}", body = "Meldung {message} an {server}", senderName = "Alarm", cooldownMinutes = 15,
        })).Ok(HttpStatusCode.Created);
        await AppendAsync(server, Failure());
        await AppendAsync(server, Failure());
        await AppendAsync(server, Failure(subject: new EventSubject("computer", "p2", "PC-02"))); // eigener Anlass
        await AppendAsync(server, Failure("scanner.failed"));
        await AppendAsync(server, Failure() with { Severity = EventSeverity.Warning });
        var alerts = await AlertsAsync(admin);
        Assert.Equal(2, alerts.Count);
        await MailTests.UntilAsync(() => smtp.Received.Count == 2);
        var mail = smtp.Received.Select(r => r.Message).Single(m => m.Subject!.StartsWith("PC-01", StringComparison.Ordinal));
        Assert.Equal(("PC-01: WFG-6001 –", "Alarm"), (mail.Subject, mail.From[0].Name));
        Assert.Contains(" an Test", mail.TextBody);

        server.Time.Advance(TimeSpan.FromMinutes(16));
        await AppendAsync(server, Failure());
        alerts = await AlertsAsync(admin);
        Assert.Equal([0, 0, 1], alerts.Select(a => (int)a!["suppressed"]!));
        var detail = await admin.GetAsync($"/alerts/{(string)alerts[0]!["id"]!}").Ok();
        Assert.Equal(("mail", "technik@werk.example", "sent"), ((string)detail["deliveries"]![0]!["channel"]!, (string)detail["deliveries"]![0]!["target"]!, (string)detail["deliveries"]![0]!["status"]!));
        Assert.Contains((string)alerts[0]!["id"]!, (await admin.GetAsync("/alerts/export?language=de&format=jsonl").Ok()).Text);
        Assert.Contains("Regel", (await admin.GetAsync("/alerts/export?language=de").Ok()).Text);

        // Ausgeschaltet bleibt still; die Vergangenheit bleibt auch nach dem Löschen lesbar.
        await admin.PostAsync("/alert-rules/bulk", new { action = "disable", ids = new[] { (string)rule["id"]!, Ids.New() } }).Ok();
        server.Time.Advance(TimeSpan.FromMinutes(16));
        await AppendAsync(server, Failure());
        Assert.Equal(3, (await AlertsAsync(admin)).Count);
        await admin.DeleteAsync($"/alert-rules/{(string)rule["id"]!}").Ok();
        Assert.Equal("Regel", (string)(await AlertsAsync(admin))[0]!["rule"]!["name"]!);

        await (await server.SignInWithAsync(Permissions.UsersView)).GetAsync("/alerts").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Recovery_is_reported_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/alert-rules", Rule(new { events = new { minSeverity = "error" }, recipients = new object[] { new { userId = server.AdminId } }, cooldownMinutes = 0 })).Ok();
        var offline = Failure("scanner.failed") with { ConditionKey = "scanner" };
        var ready = new OperationalEvent("inspection", "scanner.recovered", EventSeverity.Info) { ConditionKey = "scanner", Resolved = true };
        await AppendAsync(server, ready); // nichts gemeldet, also keine Entwarnung
        await AppendAsync(server, offline);
        await AppendAsync(server, ready);
        await AppendAsync(server, ready);
        Assert.Equal(["alert", "recovery"], (await AlertsAsync(admin)).Select(a => (string)a!["kind"]!));
    }

    [DbTheory]
    public async Task Storage_is_watched(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/alert-rules", Rule(new { storageBelowGigabytes = 5, recipients = new object[] { new { userId = server.AdminId } }, cooldownMinutes = 0 })).Ok();
        var watch = server.Get<IEnumerable<IScheduledTask>>().OfType<AlertWatchTask>().Single();
        long free = 100L << 30;
        watch.FreeBytes = () => free;
        await watch.RunAsync(default);
        Assert.Empty(await AlertsAsync(admin));
        free = 1L << 30;
        await watch.RunAsync(default);
        await watch.RunAsync(default); // derselbe Zustand meldet sich nicht zweimal
        Assert.Equal(["storage"], (await AlertsAsync(admin)).Select(a => (string)a!["cause"]!));
        free = 100L << 30;
        await watch.RunAsync(default);
        Assert.Equal(["storage"], (await AlertsAsync(admin, "&filter.kind=recovery")).Select(a => (string)a!["cause"]!));
    }

    [DbTheory]
    public async Task A_failing_task_alerts_and_recovers(DatabaseKind kind)
    {
        var task = new FailingTask();
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton<IScheduledTask>(task).AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(50) }));
        var admin = await server.SignInAsync();
        await admin.PostAsync("/alert-rules", Rule(new { taskFailed = true, recipients = new object[] { new { userId = server.AdminId } } })).Ok();
        task.Fails = true;
        await server.Get<TaskRunner>().RequestAsync(server.System, task.Name);
        await MailTests.UntilAsync(async () => (await AlertsAsync(admin)).Count == 1);
        Assert.Equal("task", (string)(await AlertsAsync(admin))[0]!["cause"]!);
        task.Fails = false;
        await MailTests.UntilAsync(async () => (await server.Get<TaskRunner>().ListAsync(server.System)).Single(t => t.Name == task.Name).State == "idle");
        await server.Get<TaskRunner>().RequestAsync(server.System, task.Name);
        await MailTests.UntilAsync(async () => (await AlertsAsync(admin)).Count == 2);
        Assert.Equal("resolved", (string)(await admin.GetAsync("/operations/events?filter.type=task.failed").Ok())["items"]![0]!["status"]!);
    }

    [DbTheory]
    public async Task Webhooks_are_signed_and_never_redirected(DatabaseKind kind)
    {
        await using var target = new FakeTarget();
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/webhooks", new { name = "Leitstand", url = target.Address }).Ok(HttpStatusCode.Created);
        var (id, secret) = ((string)created["webhook"]!["id"]!, (string)created["secret"]!);
        Assert.DoesNotContain(secret, (await admin.GetAsync("/webhooks").Ok()).Text);
        Assert.DoesNotContain(secret, await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT secret FROM webhooks")));
        await admin.PostAsync("/alert-rules", Rule(new { events = new { minSeverity = "error" }, webhookIds = new[] { id }, cooldownMinutes = 0 })).Ok();
        await AppendAsync(server, Failure() with { Actor = new PrincipalRef("u1", "Lena Lager", ActorKind.User) });
        await MailTests.UntilAsync(() => !target.Received.IsEmpty);
        var (signature, body) = target.Received.First();
        var parts = signature.Split(',').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        Assert.Equal(Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{parts["t"]}.{body}"))), parts["v1"]);
        Assert.Equal("PC-01", (string)JsonNode.Parse(body)!["subject"]!["name"]!);
        Assert.DoesNotContain("Lena", body);

        // Eine Weiterleitung ist eine Ablehnung und wird wiederholt, nicht verfolgt.
        target.Status = 302;
        await AppendAsync(server, Failure());
        await MailTests.UntilAsync(async () => await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM webhook_deliveries WHERE status = 'pending' AND attempts = 1")) == 1);
        Assert.Equal(2, target.Received.Count);
        target.Status = 200;
        server.Time.Advance(TimeSpan.FromMinutes(2));
        await MailTests.UntilAsync(async () =>
        {
            await server.Get<Outbox>().WebhooksAsync(default);
            return target.Received.Count == 3;
        });
        await admin.DeleteAsync($"/webhooks/{id}").Fails(CommonErrors.InUse);
        Assert.NotEqual(secret, (string)(await admin.PostAsync($"/webhooks/{id}/secret").Ok())["secret"]!);
        Assert.Contains("common.urlInvalid", (await admin.PostAsync("/webhooks", new { name = "x", url = "file:///etc/passwd" })).FieldErrors("url"));
    }

    [DbTheory]
    public async Task Rules_are_checked_and_can_be_tried(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp();
        await using var server = await WindfangFixture.StartAsync(kind);
        await MailTests.ConfigureAsync(server, smtp);
        var admin = await server.SignInAsync();
        var bad = await admin.PostAsync("/alert-rules", Rule(new { subject = "{gibtsnicht}", cooldownMinutes = -1, recipients = new object[] { new { address = "kein" } }, webhookIds = new[] { "x" } }, name: ""));
        foreach (var (field, key) in new[] { ("name", "common.required"), ("definition.triggers", "alerts.triggerRequired"), ("definition.subject", "alerts.placeholderUnknown"), ("definition.recipients", "alerts.recipientInvalid"), ("definition.webhookIds", "alerts.webhookUnknown") })
        {
            Assert.Contains(key, bad.FieldErrors(field));
        }
        var definition = new { events = new { }, recipients = new object[] { new { address = "a@werk.example" } }, cooldownMinutes = 60 };
        var rule = await admin.PostAsync("/alert-rules", Rule(definition)).Ok();
        await admin.PostAsync("/alert-rules", Rule(definition, "regel")).Fails(CommonErrors.NameTaken);
        await admin.PutAsync($"/alert-rules/{(string)rule["id"]!}", new { name = "Regel", definition, version = 7 }).Fails(CommonErrors.Changed);

        await admin.PostAsync($"/alert-rules/{(string)rule["id"]!}/test").Ok();
        await MailTests.UntilAsync(() => !smtp.Received.IsEmpty);
        Assert.Equal("test", (string)Assert.Single(await AlertsAsync(admin))!["kind"]!);
        Assert.Equal(0L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM alert_states")));
        var options = await admin.GetAsync("/alert-rules/options").Ok();
        Assert.Contains("{message}", (string)options["subject"]!);
        Assert.Contains("task.failed", options["types"]!.AsArray().Select(t => (string)t!));
        await (await server.SignInWithAsync(Permissions.OperationsAlertsView)).PostAsync("/alert-rules", Rule(definition, "x")).Fails(CommonErrors.Forbidden);
    }

    private sealed class FailingTask : IScheduledTask
    {
        public volatile bool Fails;

        public string Name => "test.fails";

        public TimeSpan Interval => TimeSpan.FromDays(30);

        public Task RunAsync(CancellationToken ct) => Fails ? throw new InvalidOperationException("Absicht") : Task.CompletedTask;
    }
}
