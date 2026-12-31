// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.AspNetCore.Http.HttpResults;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Package;
using Windfang.Core.Reports;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Api;

/// <summary>Nachweis: Begleitzettel je Sendung, Zeitraum zum Ansehen, Drucken und als Tabelle.</summary>
internal sealed class ReportsApi : IApiModule
{
    private const int PageSize = 100;
    private static readonly string[] Period = ["from", "until", "route"];

    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/shipments/{id}/slip", async (string id, IAccess access, IEvidence evidence, CancellationToken ct) => EvidenceView.Of(await evidence.ShipmentAsync(access, id, ct), access.Side == Side.Management)).WithTags("Reports")
            .OnAllSides().Require(RouteRight.View, RouteRight.Send, RouteRight.Approve, RouteRight.Inspect, RouteRight.Collect, RouteRight.Emergency).WithSummary("Everything on the slip of a shipment: files, checks, decisions, pickups");

        var reports = api.MapGroup("/reports").WithTags("Reports").On(Side.Management).Require(Permissions.ReportsView);
        reports.MapGet("/routes", async (IAccess access, EvidenceService evidence, CancellationToken ct) => new ItemList<EvidenceRoute>(await evidence.RoutesAsync(access, ct))).WithSummary("Routes to choose from, retired ones included");
        reports.MapGet("/summary", (IAccess access, IEvidence evidence, CancellationToken ct, string? from = null, string? until = null, string? route = null) => evidence.SummaryAsync(access, Read(from, until, route), ct)).WithSummary("Key figures of a period of at most 366 days");
        reports.MapGet("/shipments", async (IAccess access, EvidenceService evidence, CancellationToken ct, string? from = null, string? until = null, string? route = null, string? cursor = null) =>
            (await evidence.PageAsync(access, Read(from, until, route), cursor, PageSize, ct)).Select(e => EvidenceView.Of(e, addresses: true))).WithSummary("Shipments submitted in a period, oldest first, 100 per page");
        reports.MapGet("/export", ExportAsync).WithSummary("Evidence of a period with one row per file, as CSV, XLSX or JSON lines");
    }

    private static EvidencePeriod Read(string? from, string? until, string? route) => new(Time("from", from), Time("until", until), string.IsNullOrEmpty(route) ? null : route);

    private static DateTimeOffset Time(string name, string? text) => Times.TryParse(text, out var time) ? time : throw ListRequest.BadParameter(name);

    private static async Task<EmptyHttpResult> ExportAsync(HttpContext context, IAccess access, EvidenceService evidence, IAuditLog audit, CancellationToken ct)
    {
        string? Value(string name) => context.Request.Query[name] is [{ Length: > 0 } text, ..] ? text : null;
        var period = Read(Value("from"), Value("until"), Value("route"));
        var route = period.RouteId is null ? null : (await evidence.RoutesAsync(access, ct)).FirstOrDefault(r => r.Id == period.RouteId)?.Name;
        await ExportFile.WriteAsync<EvidenceRow>(context, "evidence", Columns, async (_, format, write) =>
        {
            var count = 0;
            await foreach (var item in evidence.PeriodAsync(access, period, ct))
            {
                foreach (var row in EvidenceRow.Of(item))
                {
                    await write(row);
                    count++;
                }
            }
            await audit.WriteAsync(access.Actor, new AuditEntry("reports", "list.exported") { Details = new { list = "reports", format, count, from = period.From, to = period.Until, route } }, ct);
        }, Period);
        return TypedResults.Empty;
    }

    private static IReadOnlyList<ExportColumn<EvidenceRow>> Columns(ExportTexts texts)
    {
        string? Side(Side side) => texts.Of("ui.side.", EnumText.Of(side));
        string Finding(Finding f) => $"findings.{f.Id}.text" is var key && texts.Get(key, FindingTexts.Args(f.Values)) is var text && text != key ? text : f.Id;
        string? TypeName(EvidenceRow r) => texts.Of("findings.type.", r.TypeId) is var name && name != r.TypeId ? name : r.Findings.FirstOrDefault(f => f.Id == FindingIds.TypeCustom && f.Path.Length == 0)?.Values.GetValueOrDefault("name") ?? texts.Get("approval.file.ownType");
        string Time(DateTimeOffset? at) => at is { } time ? Times.Format(time) : "";
        return
        [
            new("reports.column.number", r => r.Number), new("reports.column.submitted", r => r.SubmittedAt), new("reports.column.route", r => r.Route), new("reports.column.from", r => Side(r.From)), new("reports.column.to", r => Side(r.To)),
            new("reports.column.sender", r => r.Sender), new("reports.column.subject", r => r.Subject), new("reports.column.purpose", r => r.Purpose), new("reports.column.state", r => texts.Of("reports.state.", EnumText.Of(r.State))),
            new("reports.column.file", r => r.File), new("reports.column.size", r => r.Size), new("reports.column.sha256", r => r.Sha256), new("reports.column.vendor", r => r.VendorSha256),
            new("reports.column.type", r => r.TypeId is null ? null : TypeName(r)), new("reports.column.verdict", r => r.Verdict is { } verdict ? texts.Of("reports.verdict.", EnumText.Of(verdict)) : null),
            new("reports.column.findings", r => string.Join(" | ", r.Findings.Select(f => (f.Path.Length > 0 ? f.Path + ": " : "") + Finding(f)))),
            new("reports.column.scans", r => string.Join(" | ", r.Scans.Select(s => $"{s.ScannerName}: {texts.Of("reports.scan.", EnumText.Of(s.Outcome))}{(s.Threat is null ? "" : $" ({s.Threat})")}"))),
            new("reports.column.checked", r => r.CheckedAt),
            new("reports.column.decisions", r => string.Join(" | ", r.Decisions.Select(d => $"{Time(d.At)} {texts.Of("reports.decision.", DecisionName(d))}: {d.Person.Name}{(d.OnBehalfOf is { } other ? $" ({texts.Get("slip.onBehalfOf", new Dictionary<string, object?> { ["person"] = other.Name })})" : "")}{(d.Own ? $" ({texts.Get("reports.own")})" : "")}{(d.Reason is null ? "" : $", {d.Reason}")}"))),
            new("reports.column.pickups", r => string.Join(" | ", r.Pickups.Select(p => $"{Time(p.At)} {p.Actor.Name}{(p.Address is null ? "" : $" ({p.Address})")}, {texts.Get("reports.pickup", new Dictionary<string, object?> { ["complete"] = p.Complete, ["confirmed"] = p.Confirmed, ["files"] = p.Files })}"))),
        ];
    }

    /// <summary>Was der Server ohne Menschen freigegeben hat, heißt auch so.</summary>
    private static string DecisionName(DecisionInfo decision) => decision is { Kind: DecisionKind.Approved, Person.Kind: ActorKind.System } ? "automatic" : EnumText.Of(decision.Kind);
}

/// <summary>Zeile des Nachweises: eine Datei mit den Angaben ihrer Sendung, damit sich jede Spalte filtern lässt.</summary>
internal sealed record EvidenceRow
{
    public required string Number { get; init; }
    public DateTimeOffset? SubmittedAt { get; init; }
    public required string Route { get; init; }
    public required Side From { get; init; }
    public required Side To { get; init; }
    public required string Sender { get; init; }
    public required string Subject { get; init; }
    public required string Purpose { get; init; }
    public required ShipmentState State { get; init; }
    public required string File { get; init; }
    public required long Size { get; init; }
    public string? Sha256 { get; init; }
    public string? VendorSha256 { get; init; }
    public string? TypeId { get; init; }
    public Verdict? Verdict { get; init; }
    public DateTimeOffset? CheckedAt { get; init; }
    public required IReadOnlyList<Finding> Findings { get; init; }
    public required IReadOnlyList<ScanInfo> Scans { get; init; }
    public required IReadOnlyList<DecisionInfo> Decisions { get; init; }
    public required IReadOnlyList<EvidencePickup> Pickups { get; init; }

    public static IEnumerable<EvidenceRow> Of(ShipmentEvidence e) => e.Files.OrderBy(f => f.Position).Select(f =>
    {
        var run = e.Inspections.Where(r => r.FileId == f.Id).MaxBy(r => r.Run);
        return new EvidenceRow
        {
            Number = e.Shipment.Number, SubmittedAt = e.Shipment.SubmittedAt, Route = e.RouteName, From = e.From, To = e.To, Sender = e.Shipment.Sender.Name, Subject = e.Shipment.Subject, Purpose = e.Shipment.Purpose, State = e.Shipment.State,
            File = f.Name, Size = f.Size, Sha256 = f.Sha256, VendorSha256 = f.VendorSha256, TypeId = f.TypeId, Verdict = f.Verdict, CheckedAt = run?.FinishedAt, Findings = run?.Report?.Findings ?? [], Scans = run?.Scans ?? [], Decisions = e.Decisions, Pickups = e.Pickups,
        };
    });
}
