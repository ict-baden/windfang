// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.HttpResults;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Api;

/// <summary>Systemverlauf.</summary>
internal sealed class AuditApi : IApiModule
{
    private static readonly string[] Columns = ["number", "at", "area", "action", "result", "actor", "actorKind", "address", "targetType", "target", "changes", "details", "node"];

    public void Map(IEndpointRouteBuilder api)
    {
        var audit = api.MapGroup("/audit").WithTags("Audit log").On(Side.Management).Require(Permissions.AuditView);
        audit.MapGet("", (IAccess access, AuditService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List audit entries, newest first");
        audit.MapGet("/{number:long}", async (long number, IAccess access, AuditService service, CancellationToken ct) =>
        {
            var detail = await service.GetAsync(access, number, ct);
            // Eintrag und Prüfsummen in einem Objekt
            var item = JsonSerializer.SerializeToNode(detail.Item, WindfangJson.Api)!.AsObject();
            item["hash"] = detail.Hash;
            item["previousHash"] = detail.PreviousHash;
            return item;
        }).WithSummary("Get an audit entry with its checksums");
        audit.MapGet("/facets", (IAccess access, AuditService service, CancellationToken ct) => service.FacetsAsync(access, ct)).WithSummary("Areas, actions and target types that occur");
        audit.MapPost("/verify", (IAccess access, AuditService service, CancellationToken ct) => service.VerifyAsync(access, ct)).WithSummary("Verify the chain of checksums");
        audit.MapGet("/export", ExportAsync).Require(Permissions.AuditExport).WithSummary("Export audit entries as CSV, XLSX or JSON lines");
    }

    private static async Task<EmptyHttpResult> ExportAsync(HttpContext context, IAccess access, AuditService service, ISettings settings, ITexts texts, Clock clock, CancellationToken ct, string format = "csv")
    {
        if (format is not ("csv" or "jsonl")) throw ListRequest.BadParameter("format");
        var query = ListRequest.Read(context, "format", "language").Query;
        var name = $"audit-{clock.Now:yyyy-MM-dd}.{format}";
        if (format == "jsonl")
        {
            var lines = ExportStream.Start(context, name, "application/x-ndjson; charset=utf-8");
            await service.ExportAsync(access, query, format, async item => await lines.WriteAsync(JsonSerializer.Serialize(item, WindfangJson.Api) + "\n"), ct);
            await lines.FlushAsync();
            return TypedResults.Empty;
        }
        var language = await ExportStream.LanguageAsync(context, settings);
        var separator = Csv.Separator(language);
        var file = ExportStream.Start(context, name, "text/csv; charset=utf-8");
        await file.WriteAsync(Csv.ByteOrderMark + Csv.Line(separator, Columns.Select(c => texts.Get(language, $"audit.column.{c}"))));
        await service.ExportAsync(access, query, format, async item => await file.WriteAsync(Csv.Line(separator,
            item.Number, item.At, Text("audit.area.", item.Area), Text("audit.action.", item.Action), Text("audit.result.", item.Result), item.Actor.Name, Text("audit.actorKind.", EnumText.Of(item.Actor.Kind)),
            item.Actor.Address, item.Target is null ? null : Text("audit.target.", item.Target.Type), item.Target?.Name, Json(item.Changes), Json(item.Details), item.Node)), ct);
        await file.FlushAsync();
        return TypedResults.Empty;

        // Unübersetzte Vorgänge neuerer Module bleiben als ihr fester Name lesbar.
        string Text(string prefix, string value) => texts.Has(prefix + value) ? texts.Get(language, prefix + value) : value;
    }

    private static string? Json(JsonNode node) => node is JsonArray { Count: 0 } or JsonObject { Count: 0 } ? null : node.ToJsonString(WindfangJson.Column);
}
