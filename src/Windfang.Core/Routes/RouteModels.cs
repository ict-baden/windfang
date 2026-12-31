// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Types;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Regeln der Prüfung, wie die Verwaltung sie zeigt und ändert. Größen in MB, Zeiten in Minuten.</summary>
public sealed record RoutePolicy
{
    /// <summary>Erlaubte Typen, eingebaute und eigene; leer erlaubt alles, was die Prüfung erkennt.</summary>
    public IReadOnlyList<string> AllowedTypes { get; init; } = [];

    /// <summary>Programme zulassen.</summary>
    public bool AllowExecutables { get; init; }

    /// <summary>Makros und aktive Inhalte sind ein Hinweis statt einer Sperre.</summary>
    public bool AllowActiveContent { get; init; }

    /// <summary>SHA-256 vertrauter Zertifikate, 64 Hex-Zeichen.</summary>
    public IReadOnlyList<string> TrustedCertificates { get; init; } = [];

    /// <summary>Größte Verschachtelung von Archiven.</summary>
    public int MaxDepth { get; init; } = 5;

    /// <summary>Meiste Einträge.</summary>
    public int MaxEntries { get; init; } = 10_000;

    /// <summary>Meiste entpackte Daten in MB.</summary>
    public int MaxExpandedMegabytes { get; init; } = 4096;

    /// <summary>Größtes Verhältnis entpackt zu gepackt.</summary>
    public int MaxRatio { get; init; } = 200;

    /// <summary>Längste Prüfung einer Datei ohne Virenscanner.</summary>
    public int TimeoutMinutes { get; init; } = 10;

    internal static RoutePolicy From(InspectionPolicy policy) => new()
    {
        AllowedTypes = policy.AllowedTypes, AllowExecutables = policy.AllowExecutables, AllowActiveContent = policy.AllowActiveContent, TrustedCertificates = policy.TrustedCertificates, MaxDepth = policy.MaxDepth,
        MaxEntries = policy.MaxEntries, MaxExpandedMegabytes = (int)(policy.MaxExpandedBytes >> 20), MaxRatio = policy.MaxRatio, TimeoutMinutes = Math.Max(1, (int)policy.Timeout.TotalMinutes),
    };

    internal InspectionPolicy ToInspection() => new()
    {
        AllowedTypes = AllowedTypes, AllowExecutables = AllowExecutables, AllowActiveContent = AllowActiveContent, TrustedCertificates = TrustedCertificates, MaxDepth = MaxDepth, MaxEntries = MaxEntries,
        MaxExpandedBytes = (long)MaxExpandedMegabytes << 20, MaxRatio = MaxRatio, Timeout = TimeSpan.FromMinutes(TimeoutMinutes),
    };
}

/// <summary>Strecke für die Verwaltung.</summary>
public sealed record RouteItem
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Wofür sie da ist.</summary>
    public string? Description { get; init; }

    /// <summary>Seite, auf der abgegeben wird.</summary>
    public required Side From { get; init; }

    /// <summary>Seite, auf der abgeholt wird.</summary>
    public required Side To { get; init; }

    /// <summary>Wann eine Freigabe nötig ist.</summary>
    public required RouteApproval Approval { get; init; }

    /// <summary>Wer abgibt, darf selbst freigeben.</summary>
    public required bool OwnAllowed { get; init; }

    /// <summary>Nicht Prüfbares darf ein Prüfer weitergeben.</summary>
    public required bool AllowUnchecked { get; init; }

    /// <summary>Notfreigabe möglich.</summary>
    public required bool EmergencyAllowed { get; init; }

    /// <summary>Auch das Büro entscheidet.</summary>
    public required bool OfficeDecides { get; init; }

    /// <summary>Regeln der Prüfung.</summary>
    public required RoutePolicy Policy { get; init; }

    /// <summary>Größte Sendung in MB; <c>null</c> ohne Grenze.</summary>
    public int? MaxMegabytes { get; init; }

    /// <summary>So viele Tage liegt Freigegebenes bereit.</summary>
    public required int AvailableDays { get; init; }

    /// <summary>Zustand.</summary>
    public required RouteState State { get; init; }

    /// <summary>Auf ihr war schon etwas unterwegs; Richtung und Bestand sind fest.</summary>
    public required bool HasShipments { get; init; }

    /// <summary>Sendungen, die noch nicht angekommen oder beendet sind.</summary>
    public required int OpenShipments { get; init; }

    /// <summary>Nötige Rechte, die noch keine Rolle mit Mitgliedern hat.</summary>
    public required IReadOnlyList<RouteRight> Missing { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Strecke; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record RouteInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Wofür sie da ist.</summary>
    public Optional<string?> Description { get; init; }

    /// <summary>Seite, auf der abgegeben wird; die andere folgt daraus.</summary>
    public Optional<Side> From { get; init; }

    /// <summary>Wann eine Freigabe nötig ist.</summary>
    public Optional<RouteApproval> Approval { get; init; }

    /// <summary>Wer abgibt, darf selbst freigeben.</summary>
    public Optional<bool> OwnAllowed { get; init; }

    /// <summary>Nicht Prüfbares darf ein Prüfer weitergeben.</summary>
    public Optional<bool> AllowUnchecked { get; init; }

    /// <summary>Notfreigabe möglich.</summary>
    public Optional<bool> EmergencyAllowed { get; init; }

    /// <summary>Auch das Büro entscheidet.</summary>
    public Optional<bool> OfficeDecides { get; init; }

    /// <summary>Regeln der Prüfung, immer vollständig.</summary>
    public Optional<RoutePolicy> Policy { get; init; }

    /// <summary>Größte Sendung in MB.</summary>
    public Optional<int?> MaxMegabytes { get; init; }

    /// <summary>So viele Tage liegt Freigegebenes bereit.</summary>
    public Optional<int> AvailableDays { get; init; }

    /// <summary>Zustand. Eine neue Strecke ist ein Entwurf, wenn hier nichts anderes steht.</summary>
    public Optional<RouteState> State { get; init; }

    /// <summary>Nur beim Anlegen: Rechte der Rollen. Später über <c>/routes/{id}/roles</c>.</summary>
    public IReadOnlyList<RouteRoleInput>? Roles { get; init; }
}

/// <summary>Womit eine neue Strecke beginnt.</summary>
/// <param name="Roles">Alle Rollen mit den Rechten, die sie üblicherweise bekommen.</param>
/// <param name="ScannerReady">Alle Pflicht-Scanner sind bereit; sonst bleibt die Strecke zuerst ein Entwurf.</param>
public sealed record RouteTemplate(IReadOnlyList<RouteRole> Roles, bool ScannerReady);

/// <summary>Dateityp, den jemand auf einer Strecke abgeben darf.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Name eines eigenen Typs; bei eingebauten <c>null</c>, ihr Name steht unter <c>findings.type.&lt;id&gt;</c>.</param>
/// <param name="Extensions">Übliche Endungen.</param>
public sealed record RouteFileType(string Id, string? Name, IReadOnlyList<string> Extensions);

/// <summary>Strecke aus Sicht dessen, der sie auf seiner Seite benutzt: was er darf und was dort gilt.</summary>
public sealed record MyRoute
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Wofür sie da ist.</summary>
    public string? Description { get; init; }

    /// <summary>Seite, auf der abgegeben wird.</summary>
    public required Side From { get; init; }

    /// <summary>Seite, auf der abgeholt wird.</summary>
    public required Side To { get; init; }

    /// <summary>Zustand: <c>active</c> oder <c>paused</c>.</summary>
    public required RouteState State { get; init; }

    /// <summary>Eigene Rechte daran auf dieser Seite.</summary>
    public required IReadOnlyList<RouteRight> Rights { get; init; }

    /// <summary>Erlaubte Typen; leer heißt alles, was die Prüfung erkennt.</summary>
    public required IReadOnlyList<RouteFileType> AllowedTypes { get; init; }

    /// <summary>Programme sind zugelassen.</summary>
    public required bool AllowExecutables { get; init; }

    /// <summary>Makros und aktive Inhalte sind zugelassen, mit Hinweis.</summary>
    public required bool AllowActiveContent { get; init; }

    /// <summary>Größte Sendung in Byte.</summary>
    public long? MaxBytes { get; init; }

    /// <summary>Wann eine Freigabe nötig ist.</summary>
    public required RouteApproval Approval { get; init; }

    /// <summary>Wer abgibt, darf selbst freigeben.</summary>
    public required bool OwnAllowed { get; init; }

    /// <summary>Nicht Prüfbares darf ein Prüfer weitergeben.</summary>
    public required bool AllowUnchecked { get; init; }

    /// <summary>Notfreigabe möglich.</summary>
    public required bool EmergencyAllowed { get; init; }

    /// <summary>So viele Tage liegt Freigegebenes bereit.</summary>
    public required int AvailableDays { get; init; }
}

/// <summary>Zeile der Tabelle <c>routes</c>.</summary>
internal sealed record RouteRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string FromSide { get; set; } = "";
    public string ToSide { get; set; } = "";
    public string Approval { get; set; } = "";
    public bool OwnAllowed { get; set; }
    public bool AllowUnchecked { get; set; }
    public bool EmergencyAllowed { get; set; }
    public bool OfficeDecides { get; set; }
    public string Policy { get; set; } = "";
    public long? MaxBytes { get; set; }
    public int AvailableDays { get; set; }
    public string State { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public RouteInfo ToInfo() => new()
    {
        Id = Id, Name = Name, Description = Description, From = EnumText.Parse<Side>(FromSide), To = EnumText.Parse<Side>(ToSide), Approval = EnumText.Parse<RouteApproval>(Approval), OwnAllowed = OwnAllowed,
        AllowUnchecked = AllowUnchecked, EmergencyAllowed = EmergencyAllowed, OfficeDecides = OfficeDecides, Policy = WindfangJson.Read<InspectionPolicy>(Policy) ?? new InspectionPolicy(), MaxBytes = MaxBytes,
        AvailableDays = AvailableDays, State = EnumText.Parse<RouteState>(State), Version = Version,
    };
}

/// <summary>Zeile der Tabelle <c>file_types</c>.</summary>
internal sealed record FileTypeRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Extensions { get; set; } = "[]";
    public string Magic { get; set; } = "";
    public string? Container { get; set; }
    public long? MinBytes { get; set; }
    public long? MaxBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public CustomFileType ToCustom() => new(Id, Name, WindfangJson.ReadList(Extensions), Magic, Container, MinBytes, MaxBytes);

    public static async Task<IReadOnlyList<CustomFileType>> AllAsync(DbSession session) => [.. (await session.QueryAsync<FileTypeRow>("SELECT * FROM file_types ORDER BY name_key, id")).Select(r => r.ToCustom())];

    /// <summary>Kennung eines eingebauten Typs, der sich auf einer Strecke erlauben lässt.</summary>
    public static bool IsBuiltIn(string id) => FileTypes.Find(id) is not null;
}
