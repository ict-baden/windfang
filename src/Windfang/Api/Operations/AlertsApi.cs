// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Api;

/// <summary>Alarmregeln und ihr Verlauf, Webhooks, Mailversand.</summary>
internal sealed class AlertsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        MapRules(api.MapGroup("/alert-rules").WithTags("Alerts").On(Side.Management).Require(Permissions.OperationsAlerts));
        MapWebhooks(api.MapGroup("/webhooks").WithTags("Alerts").On(Side.Management).Require(Permissions.OperationsAlerts));

        var alerts = api.MapGroup("/alerts").WithTags("Alerts").On(Side.Management).Require(Permissions.OperationsAlertsView);
        alerts.MapGet("", (IAccess access, AlertHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List alerts that were sent, newest first");
        alerts.MapGet("/export", (HttpContext context, IAccess access, AlertHistory service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "alerts", Columns, (query, format, write) => service.ExportAsync(access, query, format, write, ct))).WithSummary("Export alerts as CSV, XLSX or JSON lines");
        alerts.MapGet("/{id}", (string id, IAccess access, AlertHistory service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get an alert with its deliveries");

        var mails = api.MapGroup("/mails").WithTags("Mail").On(Side.Management).Require(Permissions.OperationsMail);
        mails.MapGet("", (IAccess access, MailService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List mails and how far their delivery is");
        mails.MapPost("/{id}/retry", async (string id, IAccess access, MailService service, CancellationToken ct) =>
        {
            await service.RetryAsync(access, id, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Try a failed mail again");
        mails.MapPost("/test", async (MailTest input, HttpContext context, IAccess access, MailService service, ISettings settings, CancellationToken ct) =>
        {
            await service.TestAsync(access, input, ExportStream.RequestLanguage(context) ?? (await settings.GetAsync<GeneralSettings>(ct)).DefaultLanguage, ct);
            return TypedResults.NoContent();
        }).WithSummary("Send a test mail with the given settings, saved or not");
    }

    private static void MapRules(RouteGroupBuilder rules)
    {
        rules.MapGet("", (IAccess access, AlertRules service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).Require(Permissions.OperationsAlertsView).WithSummary("List alert rules");
        rules.MapGet("/options", (IAccess access, AlertRules service, CancellationToken ct) => service.OptionsAsync(access, ct)).Require(Permissions.OperationsAlertsView).WithSummary("Event types, placeholders and the standard text");
        rules.MapGet("/{id}", async (string id, HttpContext context, IAccess access, AlertRules service, CancellationToken ct) =>
        {
            var rule = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, rule, rule.Version);
        }).Require(Permissions.OperationsAlertsView).WithSummary("Get an alert rule");
        rules.MapPost("", async (AlertRuleInput input, HttpContext context, IAccess access, AlertRules service, CancellationToken ct) =>
        {
            var rule = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/alert-rules/{rule.Id}", rule, rule.Version);
        }).WithSummary("Create an alert rule");
        rules.MapPut("/{id}", async (string id, AlertRuleInput input, HttpContext context, IAccess access, AlertRules service, CancellationToken ct) =>
        {
            var rule = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, rule, rule.Version);
        }).WithSummary("Change an alert rule");
        rules.MapDelete("/{id}", async (string id, IAccess access, AlertRules service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an alert rule; its past alerts stay");
        rules.MapPost("/{id}/test", async (string id, IAccess access, AlertRules service, CancellationToken ct) => new CreatedAlert(await service.TestAsync(access, id, ct))).WithSummary("Send a test alert to everyone the rule names");
        rules.MapPost("/bulk", (BulkRequest input, IAccess access, AlertRules service, CancellationToken ct) =>
        {
            var (action, ids) = input.Checked();
            return action switch
            {
                "enable" => BulkResult.RunAsync(ids, id => service.SetEnabledAsync(access, id, true, ct)),
                "disable" => BulkResult.RunAsync(ids, id => service.SetEnabledAsync(access, id, false, ct)),
                "delete" => BulkResult.RunAsync(ids, id => service.DeleteAsync(access, id, ct)),
                _ => throw ListRequest.BadParameter("action"),
            };
        }).WithSummary("Enable, disable or delete several rules");
    }

    private static void MapWebhooks(RouteGroupBuilder webhooks)
    {
        webhooks.MapGet("", async (IAccess access, WebhookService service, CancellationToken ct) => new ItemList<WebhookItem>(await service.ListAsync(access, ct))).Require(Permissions.OperationsAlertsView).WithSummary("List webhook targets");
        webhooks.MapPost("", async (WebhookInput input, HttpContext context, IAccess access, WebhookService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/webhooks/{created.Webhook.Id}", created, created.Webhook.Version);
        }).WithSummary("Create a webhook target; the only time its secret is shown");
        webhooks.MapPut("/{id}", async (string id, WebhookInput input, HttpContext context, IAccess access, WebhookService service, CancellationToken ct) =>
        {
            var webhook = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, webhook, webhook.Version);
        }).WithSummary("Change a webhook target");
        webhooks.MapPost("/{id}/secret", (string id, IAccess access, WebhookService service, CancellationToken ct) => service.RenewSecretAsync(access, id, ct)).WithSummary("Create a new secret; the old one stops working at once");
        webhooks.MapDelete("/{id}", async (string id, IAccess access, WebhookService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a webhook target");
    }

    private static IReadOnlyList<ExportColumn<AlertItem>> Columns(ExportTexts texts) =>
    [
        new("events.column.at", a => a.At), new("events.column.severity", a => texts.Of("events.severity.", EnumText.Of(a.Severity))), new("alerts.column.kind", a => texts.Of("alerts.kind.", EnumText.Of(a.Kind))),
        new("alerts.column.rule", a => a.Rule.Name), new("events.column.message", a => texts.Get(a.Message.Key, a.Message.Args)), new("alerts.column.delivery", a => texts.Of("alerts.delivery.", EnumText.Of(a.Status))), new("alerts.column.suppressed", a => a.Suppressed), new("events.column.id", a => a.Id),
    ];
}

/// <summary>Kennung des ausgelösten Alarms.</summary>
internal sealed record CreatedAlert(string Id);
