// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Modul <c>routes</c>: Strecken, Rechte der Rollen daran, eigene Dateitypen.</summary>
public sealed class RoutesModule : IModule
{
    /// <inheritdoc/>
    public string Name => "routes";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<RouteService>();
        services.AddSingleton<IRoutes>(s => s.GetRequiredService<RouteService>());
        services.AddSingleton<FileTypeService>();
        services.AddSingleton<FileTypeSuggester>();
        services.AddSetupStep<RouteStep>();
        services.AddEventTopic(RouteTopics.Routes, Permissions.RoutesView);
    }
}
