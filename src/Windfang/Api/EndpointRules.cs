// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Security;

namespace Windfang.Api;

/// <summary>
/// Endpunkte eines Moduls unter <c>/api/v1</c>. Klassen mit leerem Konstruktor im Host werden gefunden. Jeder Endpunkt nennt seine Seiten mit <see cref="EndpointRules.On{T}"/> und
/// seinen Zugang mit <c>Require</c>, <see cref="EndpointRules.SignedIn{T}"/> oder <see cref="EndpointRules.Anonymous{T}"/>; fehlt eines, startet der Server nicht.
/// </summary>
public interface IApiModule
{
    /// <summary>Meldet die Endpunkte an; <paramref name="api"/> ist die Gruppe <c>/api/v1</c>.</summary>
    void Map(IEndpointRouteBuilder api);
}

/// <summary>Seiten, auf denen es einen Endpunkt gibt; auf den anderen ist er unbekannt.</summary>
internal sealed record EndpointSides(IReadOnlyList<Side> Sides);

/// <summary>Zugang zu einem Endpunkt. Die Dienste in Core prüfen unabhängig davon noch einmal.</summary>
/// <param name="AllowAnonymous">Ohne Anmeldung erreichbar.</param>
/// <param name="AnyOf">Eines dieser allgemeinen Rechte genügt.</param>
/// <param name="OnRoute">Oder eines dieser Rechte an irgendeiner Strecke; an welcher, prüft der Dienst.</param>
internal sealed record EndpointAccess(bool AllowAnonymous, IReadOnlyList<string> AnyOf, IReadOnlyList<RouteRight> OnRoute)
{
    /// <summary>Jeder Angemeldete genügt.</summary>
    public bool AnySignedIn => AnyOf.Count == 0 && OnRoute.Count == 0;
}

/// <summary>Ausnahmen eines Endpunkts von den allgemeinen Regeln.</summary>
internal sealed record EndpointException(EndpointExceptionKind Kind);

/// <summary>Arten von Ausnahmen.</summary>
internal enum EndpointExceptionKind
{
    /// <summary>Auch vor der Einrichtung erreichbar.</summary>
    DuringSetup,

    /// <summary>Auch erreichbar, solange das Kennwort geändert werden muss.</summary>
    PasswordPending,

    /// <summary>Nimmt große Anfragen an (Hochladen).</summary>
    LargeBody,

    /// <summary>Rücksprung von einer fremden Seite: ohne Prüfung auf <c>X-Windfang</c>.</summary>
    CrossSite,
}

/// <summary>Angaben an Endpunkten.</summary>
public static class EndpointRules
{
    /// <summary>Seiten, auf denen es den Endpunkt gibt. Die Angabe am Endpunkt ersetzt die seiner Gruppe.</summary>
    public static T On<T>(this T builder, params Side[] sides) where T : IEndpointConventionBuilder
    {
        if (sides.Length == 0) throw new ArgumentException("Mindestens eine Seite nennen.", nameof(sides));
        return builder.WithMetadata(new EndpointSides([.. sides.Distinct().Order()]));
    }

    /// <summary>Den Endpunkt gibt es auf allen Seiten: Anmeldung, eigenes Konto, Angaben zum Server.</summary>
    public static T OnAllSides<T>(this T builder) where T : IEndpointConventionBuilder => builder.On([.. Sides.All]);

    /// <summary>
    /// Verlangt eines dieser Rechte an irgendeiner Strecke, so wie es auf der Seite der Anfrage gilt (<see cref="IAccess.HasOnRoute"/>). Ob es an der verlangten Strecke gilt, prüft der
    /// Dienst mit <see cref="Core.Routes.IRoutes.RequireAsync"/>.
    /// </summary>
    public static T Require<T>(this T builder, params RouteRight[] anyOf) where T : IEndpointConventionBuilder
    {
        if (anyOf.Length == 0) throw new ArgumentException("Mindestens ein Recht nennen.", nameof(anyOf));
        return builder.WithMetadata(new EndpointAccess(false, [], anyOf));
    }

    /// <summary>Verlangt eines dieser allgemeinen Rechte (<see cref="Permissions"/>); nur für die Verwaltung.</summary>
    public static T Require<T>(this T builder, params string[] anyOf) where T : IEndpointConventionBuilder
    {
        if (anyOf.Length == 0) throw new ArgumentException("Mindestens ein Recht nennen.", nameof(anyOf));
        return builder.WithMetadata(new EndpointAccess(false, anyOf, []));
    }

    /// <summary>Jeder Angemeldete.</summary>
    public static T SignedIn<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(false, [], []));

    /// <summary>Ohne Anmeldung. Nur für das, was die Anmeldeseite braucht.</summary>
    public static T Anonymous<T>(this T builder) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointAccess(true, [], []));

    /// <summary>Nimmt Anfragen bis <see cref="WindfangOptions.MaxRequestMegabytes"/> an; sonst gilt 1 MiB.</summary>
    public static T LargeBody<T>(this T builder) where T : IEndpointConventionBuilder => builder.Except(EndpointExceptionKind.LargeBody);

    internal static T Except<T>(this T builder, EndpointExceptionKind kind) where T : IEndpointConventionBuilder => builder.WithMetadata(new EndpointException(kind));

    internal static bool Allows(this Endpoint endpoint, EndpointExceptionKind kind) => endpoint.Metadata.GetOrderedMetadata<EndpointException>().Any(e => e.Kind == kind);
}
