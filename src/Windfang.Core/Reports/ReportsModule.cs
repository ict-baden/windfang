// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;

namespace Windfang.Core.Reports;

/// <summary>Modul <c>reports</c>: Nachweis, Kennzahlen, CSV und XLSX.</summary>
public sealed class ReportsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "reports";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<EvidenceService>();
        services.AddSingleton<IEvidence>(s => s.GetRequiredService<EvidenceService>());
    }
}
