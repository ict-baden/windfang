// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Wann eine geprüfte Sendung noch die Freigabe durch einen Menschen braucht.</summary>
public enum RouteApproval
{
    /// <summary>Immer.</summary>
    Always,

    /// <summary>Nur wenn die Prüfung mindestens eine Datei nicht als „erlaubt“ einstuft.</summary>
    WhenNotice,
}

/// <summary>Zustand einer Strecke.</summary>
public enum RouteState
{
    /// <summary>Entwurf: Der Assistent ist noch nicht fertig oder es fehlt ein bereiter Pflicht-Scanner.</summary>
    Draft,

    /// <summary>In Betrieb.</summary>
    Active,

    /// <summary>Angehalten: Neues nimmt sie nicht an, Laufendes geht weiter.</summary>
    Paused,

    /// <summary>Stillgelegt; bleibt für den Nachweis erhalten.</summary>
    Archived,
}

/// <summary>Eine Strecke von einer Seite zur anderen.</summary>
public sealed record RouteInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name, z. B. „Rezepte → Linie 2“.</summary>
    public required string Name { get; init; }

    /// <summary>Wofür sie da ist; steht beim Abgeben.</summary>
    public string? Description { get; init; }

    /// <summary>Seite, auf der abgegeben wird. Nie die Verwaltung.</summary>
    public required Side From { get; init; }

    /// <summary>Seite, auf der abgeholt wird; immer die andere.</summary>
    public required Side To { get; init; }

    /// <summary>Wann eine Freigabe nötig ist.</summary>
    public RouteApproval Approval { get; init; } = RouteApproval.Always;

    /// <summary>Wer abgibt, darf selbst freigeben. Oberfläche und Nachweis nennen das dauerhaft.</summary>
    public bool OwnAllowed { get; init; }

    /// <summary>Inhaltlich nicht prüfbare Sendungen darf jemand mit dem Recht <see cref="RouteRight.Inspect"/> weitergeben.</summary>
    public bool AllowUnchecked { get; init; }

    /// <summary>Notfreigabe möglich.</summary>
    public bool EmergencyAllowed { get; init; }

    /// <summary>Entscheiden geht auch auf der Büroseite, sonst nur auf der Anlagenseite.</summary>
    public bool OfficeDecides { get; init; }

    /// <summary>Regeln der Prüfung. Eigene Dateitypen stehen nicht darin; sie kommen bei der Prüfung aus <see cref="IRoutes.FileTypesAsync"/> dazu.</summary>
    public InspectionPolicy Policy { get; init; } = new();

    /// <summary>Größte Sendung in Byte; <c>null</c> ohne Grenze.</summary>
    public long? MaxBytes { get; init; }

    /// <summary>So viele Tage liegt Freigegebenes bereit.</summary>
    public int AvailableDays { get; init; } = 14;

    /// <summary>Zustand.</summary>
    public required RouteState State { get; init; }

    /// <summary>Fassung.</summary>
    public int Version { get; init; } = 1;
}

/// <summary>
/// Strecken für andere Module. Alle Methoden mit Sitzung lesen den Stand dieser Sitzung und gelten deshalb auch innerhalb einer Transaktion.
/// </summary>
public interface IRoutes
{
    /// <summary>Eine Strecke ohne Prüfung von Rechten, für Dienste; <c>null</c>, wenn es sie nicht gibt.</summary>
    Task<RouteInfo?> GetAsync(DbSession session, string routeId);

    /// <summary>
    /// Eine Strecke, an der der Handelnde auf seiner Seite dieses Recht hat (<see cref="IAccess.HasOnRoute"/>). Ohne irgendein Recht an ihr 404, mit einem anderen 403
    /// <c>common.forbidden</c> (<c>permission</c> = <c>route.send</c> …). Den Zustand prüft der Aufrufer.
    /// </summary>
    Task<RouteInfo> RequireAsync(DbSession session, IAccess access, string routeId, RouteRight right);

    /// <summary>Alle Strecken mit diesem Recht auf dieser Seite, nach Namen; ohne Entwürfe und Stillgelegte.</summary>
    Task<IReadOnlyList<RouteInfo>> ForAsync(IAccess access, RouteRight right, CancellationToken ct = default);

    /// <summary>Eigene Dateitypen des Betreibers für <see cref="InspectionPolicy.CustomTypes"/>.</summary>
    Task<IReadOnlyList<CustomFileType>> FileTypesAsync(DbSession session);
}

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class RouteTopics
{
    /// <summary>Strecken oder Dateitypen haben sich geändert (Recht <c>routes.view</c>).</summary>
    public const string Routes = "routes";
}

/// <summary>Fehler des Moduls <c>routes</c> (2000–2499).</summary>
public static class RoutesErrors
{
    /// <summary>Die Strecke nimmt gerade nichts an.</summary>
    public static readonly ErrorCode NotActive = new(409, "WFG-2001", "routes.notActive");

    /// <summary>Ohne bereiten Pflicht-Scanner wird keine Strecke aktiv.</summary>
    public static readonly ErrorCode NoScanner = new(409, "WFG-2002", "routes.noScanner");

    /// <summary>Es gibt schon Sendungen; Richtung und Bestand der Strecke sind fest.</summary>
    public static readonly ErrorCode HasShipments = new(409, "WFG-2003", "routes.hasShipments");

    /// <summary>Unterwegs sind noch Sendungen; stilllegen geht erst danach. Wert: <c>count</c>.</summary>
    public static readonly ErrorCode OpenShipments = new(409, "WFG-2004", "routes.openShipments");

    /// <summary>Strecken erlauben diesen Dateityp noch.</summary>
    public static readonly ErrorCode FileTypeInUse = new(409, "WFG-2010", "routes.fileTypeInUse");
}
