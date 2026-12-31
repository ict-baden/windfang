// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Operations;

namespace Windfang.Core.Package;

/// <summary>Modul <c>package</c>: signiertes Paket und Begleitzettel.</summary>
public sealed class PackageModule : IModule
{
    /// <inheritdoc/>
    public string Name => "package";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<PackageService>();
        services.AddSingleton<IPackages>(s => s.GetRequiredService<PackageService>());
        services.AddSecretColumn("package_identity", "secret");
    }
}
