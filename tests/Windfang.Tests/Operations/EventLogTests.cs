// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Betriebsereignisse: speichern, von selbst und von Hand erledigen, aufräumen.</summary>
public sealed class EventLogTests
{
    [DbTheory]
    public async Task Events_are_stored_resolved_and_exported(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var log = server.Get<IEventLog>();
        var failed = new OperationalEvent("inspection", "scanner.failed", EventSeverity.Error) { ConditionKey = "scanner", Detail = new string('x', 30_000) + "\0", Error = new ErrorInfo("WFG-1002", "common.unavailable") };
        var first = await log.WriteAsync(failed);
        var second = await log.WriteAsync(new OperationalEvent("computers", "computer.duplicate", EventSeverity.Warning) { Subject = new EventSubject("computer", "c1", "PC-01") });
        await log.WriteAsync(new OperationalEvent("inspection", "scanner.recovered", EventSeverity.Info) { ConditionKey = "scanner", Resolved = true });

        var admin = await server.SignInAsync();
        var items = (await admin.GetAsync("/operations/events?sort=at").Ok())["items"]!.AsArray();
        Assert.Equal(["resolved", "open", "closed"], items.Select(i => (string)i!["status"]!));
        Assert.Equal(20_000, ((string)items[0]!["detail"]!).Length);
        Assert.Equal(second, (string)Assert.Single((await admin.GetAsync("/operations/events?q=PC-01").Ok())["items"]!.AsArray())!["id"]!);

        var reader = await server.SignInWithAsync(Permissions.OperationsAlertsView);
        await reader.PostAsync($"/operations/events/{second}/resolve", new { comment = "x" }).Fails(CommonErrors.Forbidden);
        var done = await admin.PostAsync($"/operations/events/{second}/resolve", new { comment = "Kennung erneuert" }).Ok();
        Assert.Equal(("resolved", "Kennung erneuert", "Anna Admin"), ((string)done["status"]!, (string)done["resolvedComment"]!, (string)done["resolvedBy"]!["name"]!));
        Assert.Contains("PC-01", (await reader.GetAsync("/operations/events/export?language=de").Ok()).Text);
        await (await server.SignInWithAsync(Permissions.UsersView)).GetAsync("/operations/events").Fails(CommonErrors.Forbidden);

        server.Time.Advance(TimeSpan.FromDays(400));
        await server.RunAsync("operations.messages.cleanup");
        await (await server.SignInAsync()).GetAsync($"/operations/events/{first}").Fails(CommonErrors.NotFound);
    }
}
