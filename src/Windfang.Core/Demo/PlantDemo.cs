// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Demo;

/// <summary>Die Geschichte des Beispielwerks über die echten Dienste von Strecken, Prüfung und Freigabe. Den Demo-Scanner richtet <see cref="InspectionDemo"/> vorher ein.</summary>
public sealed class PlantDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 100;

    /// <inheritdoc/>
    public Task SeedAsync(DemoContext context, CancellationToken ct) => new Story().SeedAsync(context, ct);

    private sealed class Story : PlantStory
    {
        protected override async Task<string> CreateRouteAsync(DemoContext context, DemoRoute route, CancellationToken ct)
        {
            var roles = (await context.Get<Db>().ReadAsync(r => r.QueryAsync<Role>("SELECT id, built_in FROM security_roles WHERE built_in IS NOT NULL"), ct)).ToDictionary(r => r.BuiltIn, r => r.Id, StringComparer.Ordinal);
            var created = await context.Get<RouteService>().CreateAsync(await context.AsAsync(DemoAccounts.Administrator, Side.Management, ct), new RouteInput
            {
                Name = context.Texts["route." + route.Key], Description = context.Texts[$"route.{route.Key}.text"], From = route.From, Approval = route.Approval, AllowUnchecked = route.AllowUnchecked, EmergencyAllowed = route.AllowEmergency,
                Policy = new RoutePolicy { AllowedTypes = route.Types }, MaxMegabytes = route.MaxMegabytes, AvailableDays = route.AvailableDays, State = RouteState.Active, Roles = [.. route.Rights.Select(r => new RouteRoleInput(roles[r.Key], r.Value))],
            }, ct);
            return created.Id;
        }

        protected override Task InspectAsync(DemoContext context, CancellationToken ct) => context.Get<InspectionQueue>().DrainAsync(ownFiles: true, ct);

        protected override async Task DecideAsync(DemoContext context, DecisionKind kind, IAccess access, string shipmentId, string? reason, CancellationToken ct)
        {
            var shipment = await context.Get<Db>().ReadAsync(r => context.Get<IShipments>().RequireAsync(r, access, shipmentId), ct);
            var (approvals, input) = (context.Get<ApprovalService>(), new DecisionInput(shipment.Version, reason));
            await (kind switch
            {
                DecisionKind.Approved => approvals.ApproveAsync(access, shipmentId, input, ct),
                DecisionKind.Declined => approvals.DeclineAsync(access, shipmentId, input, ct),
                DecisionKind.Exception => approvals.ExceptAsync(access, shipmentId, input, ct),
                DecisionKind.Emergency => approvals.EmergencyAsync(access, shipmentId, input, new ReauthenticationProof(DemoAccounts.Password, null), ct),
                DecisionKind.Acknowledged => approvals.AcknowledgeAsync(access, shipmentId, input, ct),
                _ => throw new ArgumentOutOfRangeException(nameof(kind)),
            });
        }

        protected override Task KeepDeadlinesAsync(DemoContext context, CancellationToken ct) => context.Services.GetServices<IScheduledTask>().OfType<ShipmentCleanupTask>().Single().RunAsync(ct);
    }

    private sealed class Role
    {
        public string Id { get; set; } = "";
        public string BuiltIn { get; set; } = "";
    }
}
