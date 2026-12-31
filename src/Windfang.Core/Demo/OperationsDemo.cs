// SPDX-License-Identifier: MIT
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Demo;

/// <summary>Zwei Ereignisse und eine Alarmregel, damit die Seiten der Verwaltung zeigen, was dort steht.</summary>
public sealed class OperationsDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 900;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        var now = context.Get<Clock>().Now;
        var log = context.Get<IEventLog>();
        var task = new Dictionary<string, object?> { ["task"] = new { key = "tasks.operations.backup" } };
        await log.WriteAsync(new OperationalEvent("operations", "task.failed", EventSeverity.Error)
        {
            Args = task, Detail = context.Texts["alert.space"], ConditionKey = "demo.backup", OccurredAt = now.AddDays(-2),
        }, ct);
        await log.WriteAsync(new OperationalEvent("operations", "task.recovered", EventSeverity.Info) { Args = task, ConditionKey = "demo.backup", Resolved = true, OccurredAt = now.AddDays(-1) }, ct);
        await context.Get<AlertRules>().CreateAsync(await context.AsAsync(DemoAccounts.Administrator, Side.Management, ct), new AlertRuleInput
        {
            Name = context.Texts["alert"], Definition = new AlertDefinition { TaskFailed = true, StorageBelowGigabytes = 20, Recipients = [new MailRecipient { GroupId = context.GroupIds["it"] }] },
        }, ct);
    }
}
