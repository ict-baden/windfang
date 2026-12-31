// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Shipments;

/// <summary>Modul <c>shipments</c>: Sendungen, Zustände, Zeitleiste, Abholung.</summary>
public sealed class ShipmentsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "shipments";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<ShipmentNotifier>();
        services.AddSingleton<ShipmentFlow>();
        services.AddSingleton<IShipmentFlow>(sp => sp.GetRequiredService<ShipmentFlow>());
        services.AddSingleton<ShipmentService>();
        services.AddSingleton<IShipments>(sp => sp.GetRequiredService<ShipmentService>());
        services.AddSingleton<PickupService>();
        services.AddSingleton<IPickups>(sp => sp.GetRequiredService<PickupService>());
        services.AddScheduledTask<ShipmentCleanupTask>();
        services.AddRestoreCleanup<ShipmentRestoreCleanup>();
        services.AddSingleton<Vault.IVaultLoss, ShipmentRestoreCleanup>();
        services.AddStartupStep<RestoredShipmentsStep>();
        services.AddMetricSource<ShipmentMetrics>();
        services.AddEventTopic(ShipmentTopics.Shipments);
        services.AddEventTypes(ShipmentEvents.All);
        services.AddSettings(new SettingsSection<ShipmentRetentionSettings>("shipments.retention", Permissions.OperationsSettings)
            .Integer(s => s.WaitingDays, 1, 365, "days").Integer(s => s.CollectedDays, 0, 3650, "days").Integer(s => s.DiscardedDays, 0, 365, "days").Integer(s => s.DraftDays, 1, 365, "days"));
    }
}
