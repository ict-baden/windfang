// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Api;

/// <summary>Freigeben, Ablehnen, Ausnahme, Notfreigabe, Kenntnisnahme und Vertretungen.</summary>
internal sealed class ApprovalApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var desk = api.MapGroup("/approval").WithTags("Approval").On(Side.Office, Side.Plant).Require(RouteRight.Approve, RouteRight.Inspect, RouteRight.Emergency);
        desk.MapGet("", async (IAccess access, ApprovalDesk service, CancellationToken ct) => new ItemList<DeskItem>(await service.ListAsync(access, ct))).WithSummary("What waits for a decision on the routes of the caller, oldest first");
        desk.MapGet("/{id}", async (string id, IAccess access, ApprovalDesk service, CancellationToken ct) => DeskView.Of(await service.GetAsync(access, id, ct))).WithSummary("Everything that belongs to one decision, and what the caller may do");

        var deputies = api.MapGroup("/approval/deputies").WithTags("Approval").On(Side.Office, Side.Plant).Require(RouteRight.Approve);
        deputies.MapGet("", async (IAccess access, DeputyService service, CancellationToken ct) => new ItemList<DeputyInfo>(await service.ListAsync(access, ct))).WithSummary("Present and future deputies of the caller, and whom the caller represents");
        deputies.MapPost("", async (DeputyInput input, IAccess access, DeputyService service, CancellationToken ct) =>
        {
            var created = await service.CreateAsync(access, input, ct);
            return TypedResults.Created($"/api/v1/approval/deputies/{created.Id}", created);
        }).WithSummary("Let somebody approve on behalf of the caller for a while");
        deputies.MapDelete("/{id}", async (string id, IAccess access, DeputyService service, CancellationToken ct) =>
        {
            await service.EndAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("End a deputyship at once");
        deputies.MapGet("/candidates", async (IAccess access, DeputyService service, CancellationToken ct, string? q = null) =>
            new ItemList<DeputyCandidate>([.. (await service.CandidatesAsync(access, q, ct)).Select(p => new DeputyCandidate(p.Id, p.Name, p.Detail))])).WithSummary("People who can become a deputy, by name");

        var shipments = api.MapGroup("/shipments/{id}").WithTags("Approval").On(Side.Office, Side.Plant);
        shipments.MapPost("/approve", (string id, DecisionBody body, HttpContext context, IAccess access, ApprovalService service, CancellationToken ct) => Done(service.ApproveAsync(access, id, body.Decision(context), ct)))
            .Require(RouteRight.Approve).WithSummary("Approve a shipment; nobody approves their own");
        shipments.MapPost("/decline", (string id, DecisionBody body, HttpContext context, IAccess access, ApprovalService service, CancellationToken ct) => Done(service.DeclineAsync(access, id, body.Decision(context), ct)))
            .Require(RouteRight.Approve, RouteRight.Inspect).WithSummary("Decline a waiting or held shipment; needs a reason");
        shipments.MapPost("/exception", (string id, DecisionBody body, HttpContext context, IAccess access, ApprovalService service, CancellationToken ct) => Done(service.ExceptAsync(access, id, body.Decision(context), ct)))
            .Require(RouteRight.Inspect).WithSummary("Pass on a shipment that could not be checked completely; needs a reason");
        shipments.MapPost("/emergency", (string id, DecisionBody body, HttpContext context, IAccess access, ApprovalService service, CancellationToken ct) =>
            Done(service.EmergencyAsync(access, id, body.Decision(context), new ReauthenticationProof(body.Password, ConfirmationCookie.Take(context)), ct)))
            .Require(RouteRight.Emergency).WithSummary("Release without waiting for the approval, never without the inspection; needs a reason and a confirmed identity");
        shipments.MapPost("/acknowledge", (string id, DecisionBody body, IAccess access, ApprovalService service, CancellationToken ct) => Done(service.AcknowledgeAsync(access, id, new DecisionInput(0, body.Reason), ct)))
            .Require(RouteRight.Approve).WithSummary("Acknowledge an emergency release afterwards");
    }

    private static async Task<DecidedShipment> Done(Task<ShipmentInfo> decision)
    {
        var shipment = await decision;
        return new DecidedShipment(shipment.Id, shipment.Number, shipment.State, shipment.Version);
    }
}

/// <summary>Entscheidung in der Anfrage.</summary>
internal sealed record DecisionBody
{
    /// <summary>Fassung der Sendung, über die entschieden wird (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Begründung.</summary>
    public string? Reason { get; init; }

    /// <summary>Kennwort, nur bei der Notfreigabe.</summary>
    public string? Password { get; init; }

    public DecisionInput Decision(HttpContext context) => new(Versions.Required(context, Version), Reason);
}

/// <summary>Sendung nach einer Entscheidung.</summary>
internal sealed record DecidedShipment(string Id, string Number, ShipmentState State, int Version);

/// <summary>Person, die vertreten kann.</summary>
internal sealed record DeputyCandidate(string Id, string Name, string? UserName);

/// <summary>Regeln der Strecke, die für die Entscheidung zählen.</summary>
internal sealed record DeskRules(string? Description, RouteApproval Approval, bool OwnAllowed, bool AllowUnchecked, bool EmergencyAllowed);

/// <summary>Alles für eine Entscheidung.</summary>
internal sealed record DeskView(EvidenceView Evidence, DeskRules Rules, DecisionOptions Options, bool Current, IReadOnlyList<PrincipalRef> DeputyFor, bool ReleasesToo)
{
    public static DeskView Of(DeskCase c) =>
        new(EvidenceView.Of(c.Evidence, addresses: false), new DeskRules(c.Route.Description, c.Route.Approval, c.Route.OwnAllowed, c.Route.AllowUnchecked, c.Route.EmergencyAllowed), c.Options, c.Current, c.DeputyFor, c.ReleasesToo);
}
