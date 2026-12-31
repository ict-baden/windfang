// SPDX-License-Identifier: MIT
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Sammelt Endpunkte, ohne sie schon an einen Weg zu hängen.</summary>
internal sealed class EndpointCollector(IServiceProvider services) : IEndpointRouteBuilder
{
    public IServiceProvider ServiceProvider => services;

    public ICollection<EndpointDataSource> DataSources { get; } = [];

    public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(services);
}

/// <summary>Kopie eines Endpunkts für eine Seite; <paramref name="First"/> ist eine je Endpunkt, damit die Beschreibung der API jeden nur einmal nennt.</summary>
internal sealed record EndpointCopy(Side Side, bool First);

/// <summary>
/// Je Seite ein eigenes Routing mit nur ihren Endpunkten. Was auf eine andere Seite gehört, ist dort nicht verboten, sondern unbekannt: Es gibt 404 wie bei jeder erfundenen Adresse, auch
/// mit falscher Methode, ohne Anmeldung und vor der Einrichtung.
/// </summary>
internal sealed class SideRouting
{
    /// <summary>Alle Endpunkte, jeder einmal (Tests, Prüfung beim Start).</summary>
    public IReadOnlyList<RouteEndpoint> Endpoints { get; private set; } = [];

    /// <summary>Endpunkte einer Seite.</summary>
    public IEnumerable<RouteEndpoint> On(Side side) => Endpoints.Where(e => e.Metadata.GetMetadata<EndpointSides>()!.Sides.Contains(side));

    /// <summary>Prüft die Endpunkte und baut die drei Wege. Fehlt an einem die Seite oder das Recht, startet der Server nicht.</summary>
    public RequestDelegate Build(IServiceProvider services, Action<IEndpointRouteBuilder> map)
    {
        var collector = new EndpointCollector(services);
        map(collector);
        // Gruppen bauen ihre Endpunkte bei jedem Zugriff neu, mit allen erzeugten Aufrufen; hier entstehen sie einmal.
        Endpoints = [.. collector.DataSources.SelectMany(s => s.Endpoints).Cast<RouteEndpoint>()];
        EndpointCheck.Run(Endpoints);
        var ways = Sides.All.ToDictionary(side => side, side => Build(services, side));
        return context => ways[ListenerSide.Of(context)](context);
    }

    private RequestDelegate Build(IServiceProvider services, Side side)
    {
        var app = new ApplicationBuilder(services);
        app.UseRouting();
        app.UseMiddleware<RequestGate>();
        app.UseEndpoints(endpoints => endpoints.DataSources.Add(new DefaultEndpointDataSource(On(side).Select(e => Copy(e, side)))));
        return app.Build();
    }

    private static RouteEndpoint Copy(RouteEndpoint endpoint, Side side) =>
        new(endpoint.RequestDelegate!, endpoint.RoutePattern, endpoint.Order, new EndpointMetadataCollection([.. endpoint.Metadata, new EndpointCopy(side, endpoint.Metadata.GetMetadata<EndpointSides>()!.Sides[0] == side)]), endpoint.DisplayName);
}

/// <summary>Verweigert den Start, wenn ein Endpunkt seine Seite oder seinen Zugang nicht nennt oder ein unbekanntes Recht verlangt.</summary>
internal static class EndpointCheck
{
    /// <summary>Wirft mit allen Mängeln auf einmal.</summary>
    public static void Run(IEnumerable<RouteEndpoint> endpoints)
    {
        var known = Permissions.All.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var problems = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var sides = endpoint.Metadata.GetMetadata<EndpointSides>()?.Sides ?? [];
            if (sides.Count == 0) problems.Add($"{endpoint.DisplayName}: Seite fehlt");
            if (endpoint.Metadata.GetMetadata<EndpointAccess>() is not { } access)
            {
                problems.Add($"{endpoint.DisplayName}: Zugang fehlt");
                continue;
            }
            problems.AddRange(access.AnyOf.Where(p => !known.Contains(p)).Select(p => $"{endpoint.DisplayName}: Recht „{p}“ gibt es nicht"));
            // Allgemeine Rechte gelten nur in der Verwaltung, Abgeben, Entscheiden und Abholen gibt es dort nicht: Ein solcher Endpunkt wäre für niemanden erreichbar.
            if (access.AnyOf.Count > 0 && access.OnRoute.Count == 0 && sides.Any(s => s != Side.Management)) problems.Add($"{endpoint.DisplayName}: allgemeine Rechte gelten nur in der Verwaltung");
            if (access.OnRoute.Count > 0 && access.AnyOf.Count == 0 && sides.Contains(Side.Management) && !access.OnRoute.Contains(RouteRight.View)) problems.Add($"{endpoint.DisplayName}: dieses Recht an Strecken gilt nicht in der Verwaltung");
        }
        if (problems.Count > 0) throw new InvalidOperationException("Endpunkte sind nicht vollständig angegeben: " + string.Join("; ", problems));
    }
}
