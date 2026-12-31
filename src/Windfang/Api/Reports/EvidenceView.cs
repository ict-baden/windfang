// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Inspection;
using Windfang.Core.Reports;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Api;

/// <summary>
/// Nachweis zu einer Sendung in der API: Seite „Freigeben“, Begleitzettel und Nachweis lesen dasselbe. Kennungen im Tresor stehen nicht darin, Adressen nur für die Verwaltung.
/// </summary>
internal sealed record EvidenceView
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Nummer.</summary>
    public required string Number { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

    /// <summary>Zweck.</summary>
    public required string Purpose { get; init; }

    /// <summary>Strecke.</summary>
    public required NamedRef Route { get; init; }

    /// <summary>Von.</summary>
    public required Side From { get; init; }

    /// <summary>Nach.</summary>
    public required Side To { get; init; }

    /// <summary>Wer abgegeben hat.</summary>
    public required PrincipalRef Sender { get; init; }

    /// <summary>Zustand.</summary>
    public required ShipmentState State { get; init; }

    /// <summary>Grund des Zustands.</summary>
    public ShipmentReason? StateReason { get; init; }

    /// <summary>Wie sie durchgekommen ist; nur bei Bereitliegendem und Abgeholtem.</summary>
    public ReleaseForm? Release { get; init; }

    /// <summary>Seit wann.</summary>
    public required DateTimeOffset StateSince { get; init; }

    /// <summary>Abgeschickt.</summary>
    public DateTimeOffset? SubmittedAt { get; init; }

    /// <summary>Bereit bis.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Prüfsumme über alles, wofür Prüfung und Freigabe gelten.</summary>
    public string? ManifestSha256 { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }

    /// <summary>Dateien nach Stelle.</summary>
    public required IReadOnlyList<EvidenceFileView> Files { get; init; }

    /// <summary>Entscheidungen nach Zeit.</summary>
    public required IReadOnlyList<DecisionInfo> Decisions { get; init; }

    /// <summary>Abholungen nach Zeit.</summary>
    public required IReadOnlyList<EvidencePickup> Pickups { get; init; }

    public static EvidenceView Of(ShipmentEvidence e, bool addresses) => new()
    {
        Id = e.Shipment.Id, Number = e.Shipment.Number, Subject = e.Shipment.Subject, Purpose = e.Shipment.Purpose, Route = new NamedRef(e.Shipment.RouteId, e.RouteName), From = e.From, To = e.To, Sender = e.Shipment.Sender, State = e.Shipment.State,
        StateReason = e.Shipment.StateReason, StateSince = e.Shipment.StateSince, SubmittedAt = e.Shipment.SubmittedAt, ExpiresAt = e.Shipment.ExpiresAt, ManifestSha256 = e.Shipment.ManifestSha256, Version = e.Shipment.Version,
        Release = e.Shipment.State is ShipmentState.Available or ShipmentState.Collected ? ReleaseForms.Of(e.Decisions.Select(d => (d.Kind, d.Person.Kind)), e.Files.Select(f => f.Verdict), e.Excepted) : null,
        Files = [.. e.Files.OrderBy(f => f.Position).Select(f => EvidenceFileView.Of(f, e.Inspections))], Decisions = e.Decisions, Pickups = addresses ? e.Pickups : [.. e.Pickups.Select(p => p with { Address = null })],
    };
}

/// <summary>Datei im Nachweis.</summary>
internal sealed record EvidenceFileView(int Position, string Name, long Size, string? Sha256, string? VendorSha256, string? TypeId, Verdict? Verdict, int Runs, EvidenceCheckView? Check)
{
    public static EvidenceFileView Of(ShipmentFileInfo file, IReadOnlyList<InspectionInfo> runs)
    {
        var own = runs.Where(r => r.FileId == file.Id).ToList();
        return new EvidenceFileView(file.Position, file.Name, file.Size, file.Sha256, file.VendorSha256, file.TypeId, file.Verdict, own.Count, own.MaxBy(r => r.Run) is { } last ? EvidenceCheckView.Of(last) : null);
    }
}

/// <summary>Letzter Lauf der Prüfung an einer Datei.</summary>
internal sealed record EvidenceCheckView(InspectionCause Cause, InspectionState State, Verdict? Verdict, DateTimeOffset? FinishedAt, bool Complete, string? RulesVersion, IReadOnlyList<Finding> Findings, IReadOnlyList<ScanInfo> Scans)
{
    public static EvidenceCheckView Of(InspectionInfo run) => new(run.Cause, run.State, run.Verdict, run.FinishedAt, run.Report?.Complete ?? false, run.Report?.RulesVersion, run.Report?.Findings ?? [], run.Scans);
}
