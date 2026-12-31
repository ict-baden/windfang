// SPDX-License-Identifier: MIT
using Windfang.Core.Approval;
using Windfang.Core.Inspection;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Core.Reports;

/// <summary>Eine Abholung im Nachweis.</summary>
public sealed record EvidencePickup(DateTimeOffset At, PrincipalRef Actor, string? Address, PickupForm Form, int Files, int Complete, int Confirmed);

/// <summary>Nachweis zu einer Sendung: wer, was, wohin, wie geprüft, wer entschieden hat, wer abgeholt hat.</summary>
public sealed record ShipmentEvidence
{
    /// <summary>Sendung.</summary>
    public required ShipmentInfo Shipment { get; init; }

    /// <summary>Name der Strecke.</summary>
    public required string RouteName { get; init; }

    /// <summary>Von.</summary>
    public required Side From { get; init; }

    /// <summary>Nach.</summary>
    public required Side To { get; init; }

    /// <summary>Dateien.</summary>
    public required IReadOnlyList<ShipmentFileInfo> Files { get; init; }

    /// <summary>Läufe der Prüfung.</summary>
    public required IReadOnlyList<InspectionInfo> Inspections { get; init; }

    /// <summary>Entscheidungen.</summary>
    public required IReadOnlyList<DecisionInfo> Decisions { get; init; }

    /// <summary>Was sich nicht prüfen ließ, hat jemand mit einer Ausnahme weitergegeben, die für den heutigen Befund gilt (<see cref="IApprovals.IsExceptedAsync"/>).</summary>
    public required bool Excepted { get; init; }

    /// <summary>Abholungen.</summary>
    public required IReadOnlyList<EvidencePickup> Pickups { get; init; }

    /// <summary>Zeitleiste.</summary>
    public required IReadOnlyList<ShipmentEvent> Events { get; init; }
}

/// <summary>Zeitraum und Strecke eines Nachweises.</summary>
/// <param name="From">Ab.</param>
/// <param name="Until">Bis vor.</param>
/// <param name="RouteId">Nur diese Strecke.</param>
public sealed record EvidencePeriod(DateTimeOffset From, DateTimeOffset Until, string? RouteId = null);

/// <summary>Kennzahlen eines Zeitraums.</summary>
public sealed record EvidenceSummary
{
    /// <summary>Abgeschickte Sendungen.</summary>
    public required int Shipments { get; init; }

    /// <summary>Ihre Dateien.</summary>
    public required int Files { get; init; }

    /// <summary>Ihre Größe.</summary>
    public required long Bytes { get; init; }

    /// <summary>Davon je heutigem Zustand.</summary>
    public required IReadOnlyDictionary<ShipmentState, int> States { get; init; }

    /// <summary>Sendungen mit Fund eines Virenscanners.</summary>
    public required int Threats { get; init; }

    /// <summary>Ausnahmen.</summary>
    public required int Exceptions { get; init; }

    /// <summary>Notfreigaben.</summary>
    public required int Emergencies { get; init; }

    /// <summary>Notfreigaben, die noch niemand zur Kenntnis genommen hat.</summary>
    public required int Unacknowledged { get; init; }
}

/// <summary>Nachweis. Er liest Tabellen anderer Module und ändert nichts, deshalb hat das Modul <c>reports</c> keine eigenen.</summary>
public interface IEvidence
{
    /// <summary>Nachweis zu einer Sendung, die der Handelnde sehen darf (<see cref="IShipments.RequireAsync"/>).</summary>
    Task<ShipmentEvidence> ShipmentAsync(IAccess access, string shipmentId, CancellationToken ct = default);

    /// <summary>Kennzahlen eines Zeitraums (Recht <c>reports.view</c>).</summary>
    Task<EvidenceSummary> SummaryAsync(IAccess access, EvidencePeriod period, CancellationToken ct = default);

    /// <summary>Alle Sendungen eines Zeitraums, älteste zuerst, eine nach der anderen aus der Datenbank (Recht <c>reports.view</c>).</summary>
    IAsyncEnumerable<ShipmentEvidence> PeriodAsync(IAccess access, EvidencePeriod period, CancellationToken ct = default);
}

/// <summary>Fehler des Moduls <c>reports</c> (6500–6999).</summary>
public static class ReportsErrors
{
    /// <summary>Der Zeitraum ist leer oder zu lang. Wert in Tagen: <c>max</c>.</summary>
    public static readonly ErrorCode PeriodInvalid = new(422, "WFG-6501", "reports.periodInvalid");
}
