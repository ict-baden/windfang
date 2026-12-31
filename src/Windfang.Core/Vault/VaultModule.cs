// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Windfang.Core.Operations;

namespace Windfang.Core.Vault;

/// <summary>Modul <c>vault</c>: verschlüsselte Ablage.</summary>
public sealed class VaultModule : IModule
{
    /// <inheritdoc/>
    public string Name => "vault";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.TryAddSingleton(new VaultLimits());
        services.AddSingleton<PromisedSpace>();
        services.TryAddSingleton<InspectionVolume>();
        services.AddSingleton<VaultFiles>();
        services.AddSingleton<VaultFolder>();
        services.AddSingleton<VaultService>();
        services.AddSingleton<IVault>(sp => sp.GetRequiredService<VaultService>());
        services.AddStartupStep<VaultFolderStep>();
        services.AddScheduledTask<VaultCleanupTask>();
        services.AddRestoreCleanup<VaultRestoreCleanup>();
        services.AddNoticeSource<VaultNotices>();
        services.AddMetricSource<VaultMetrics>();
        services.AddEventTypes(VaultEvents.Corrupt);
    }
}
