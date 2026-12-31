// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Inspection;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Core.Shipments;

/// <summary>Sendung in Listen.</summary>
public record ShipmentSummary
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Nummer, z. B. <c>W-2041</c>.</summary>
    public required string Number { get; init; }

    /// <summary>Strecke.</summary>
    public required string RouteId { get; init; }

    /// <summary>Name der Strecke.</summary>
    public required string RouteName { get; init; }

    /// <summary>Seite, auf der abgegeben wird.</summary>
    public required Side From { get; init; }

    /// <summary>Seite, auf der abgeholt wird.</summary>
    public required Side To { get; init; }

    /// <summary>Absender.</summary>
    public required PrincipalRef Sender { get; init; }

    /// <summary>Selbst abgegeben.</summary>
    public required bool Own { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

    /// <summary>Zweck.</summary>
    public required string Purpose { get; init; }

    /// <summary>Zustand.</summary>
    public required ShipmentState State { get; init; }

    /// <summary>Grund des Zustands.</summary>
    public ShipmentReason? StateReason { get; init; }

    /// <summary>Seit wann dieser Zustand gilt.</summary>
    public required DateTimeOffset StateSince { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Abgeschickt.</summary>
    public DateTimeOffset? SubmittedAt { get; init; }

    /// <summary>Bis dahin muss entschieden oder abgeholt sein.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Ab dann wird der Inhalt gelöscht.</summary>
    public DateTimeOffset? EraseAt { get; init; }

    /// <summary>Zahl der Dateien.</summary>
    public required int FileCount { get; init; }

    /// <summary>Größe aller Dateien.</summary>
    public required long Size { get; init; }

    /// <summary>Schlechtestes Urteil; <c>null</c>, solange eines fehlt und nichts gesperrt ist.</summary>
    public Verdict? Verdict { get; init; }

    /// <summary>Wie sie durchgekommen ist; nur bei Bereitliegendem und Abgeholtem.</summary>
    public ReleaseForm? Release { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Eine Sendung mit allem, was die Einzelansicht zeigt.</summary>
public sealed record ShipmentDetail : ShipmentSummary
{
    [SetsRequiredMembers]
    internal ShipmentDetail(ShipmentSummary summary) : base(summary)
    {
    }

    /// <summary>Prüfsumme über Strecke, Absender, Betreff, Zweck und Dateien, für die Prüfung und Freigabe gelten.</summary>
    public string? ManifestSha256 { get; init; }

    /// <summary>Dateien.</summary>
    public IReadOnlyList<ShipmentFileView> Files { get; init; } = [];

    /// <summary>Zeitleiste.</summary>
    public IReadOnlyList<ShipmentEvent> Events { get; init; } = [];

    /// <summary>Läufe der Prüfung, je Datei der neueste zuerst.</summary>
    public IReadOnlyList<InspectionInfo> Inspections { get; init; } = [];

    /// <summary>Entscheidungen.</summary>
    public IReadOnlyList<DecisionInfo> Decisions { get; init; } = [];

    /// <summary>Abholungen.</summary>
    public IReadOnlyList<PickupView> Pickups { get; init; } = [];

    /// <summary>Was der Angemeldete gerade entscheiden darf.</summary>
    public DecisionOptions? Options { get; init; }

    /// <summary>Der Angemeldete darf sie jetzt zurückziehen.</summary>
    public bool CanRecall { get; init; }

    /// <summary>Der Angemeldete darf hier abholen, und sie liegt bereit. Ob sie herausgegeben wird, entscheidet beim Abholen die Freigabestelle.</summary>
    public bool CanCollect { get; init; }
}

/// <summary>Datei einer Sendung.</summary>
public sealed record ShipmentFileView
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Stelle, ab 1; so heißt sie in der API.</summary>
    public required int Position { get; init; }

    /// <summary>Name, wie ihn der Absender angab. Nur Text.</summary>
    public required string Name { get; init; }

    /// <summary>Größe.</summary>
    public required long Size { get; init; }

    /// <summary>So viel ist angekommen; hier geht das Hochladen weiter.</summary>
    public required long Received { get; init; }

    /// <summary>Zustand des Inhalts; <c>erased</c>: gelöscht, Prüfsumme und Befund bleiben.</summary>
    public required BlobState Content { get; init; }

    /// <summary>Prüfsumme.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Prüfsumme des Herstellers.</summary>
    public string? VendorSha256 { get; init; }

    /// <summary>Beide Prüfsummen stimmen überein; <c>null</c>, solange eine fehlt.</summary>
    public bool? VendorMatches { get; init; }

    /// <summary>Erkannter Typ.</summary>
    public string? TypeId { get; init; }

    /// <summary>Urteil der letzten vollständigen Prüfung.</summary>
    public Verdict? Verdict { get; init; }

    internal static ShipmentFileView Of(ShipmentFileInfo file, BlobState content, long received) => new()
    {
        Id = file.Id, Position = file.Position, Name = file.Name, Size = file.Size, Received = received, Content = content, Sha256 = file.Sha256, VendorSha256 = file.VendorSha256,
        VendorMatches = file.Sha256 is null || file.VendorSha256 is null ? null : file.Sha256 == file.VendorSha256, TypeId = file.TypeId, Verdict = file.Verdict,
    };
}

/// <summary>Abholung in der Einzelansicht.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="At">Begonnen.</param>
/// <param name="By">Wer.</param>
/// <param name="Form">Einzelne Dateien oder Paket.</param>
/// <param name="Files">Zahl der Dateien.</param>
/// <param name="Complete">Davon vollständig gesendet.</param>
/// <param name="Confirmed">Davon vom Empfänger bestätigt.</param>
public sealed record PickupView(string Id, DateTimeOffset At, PrincipalRef By, PickupForm Form, int Files, int Complete, int Confirmed);

/// <summary>Was zum Abholen bereitliegt.</summary>
public sealed record PickupCard : ShipmentSummary
{
    [SetsRequiredMembers]
    internal PickupCard(ShipmentSummary summary) : base(summary)
    {
    }

    /// <summary>Dateien.</summary>
    public IReadOnlyList<ShipmentFileView> Files { get; init; } = [];
}

/// <summary>Stand eines Uploads.</summary>
/// <param name="State">Zustand des Inhalts.</param>
/// <param name="Size">Angekündigte Größe.</param>
/// <param name="Received">So viel ist fest gespeichert; hier geht es weiter.</param>
/// <param name="Sha256">Prüfsumme der ganzen Datei, sobald sie vollständig ist.</param>
public sealed record UploadStatus(BlobState State, long Size, long Received, string? Sha256)
{
    internal static UploadStatus Of(VaultBlob blob) => new(blob.State, blob.Size, blob.Received, blob.Sha256);
}

/// <summary>Fristen für Sendungen (Einstellung <c>shipments.retention</c>). Wie lange Freigegebenes bereitliegt, steht an der Strecke.</summary>
public sealed record ShipmentRetentionSettings
{
    /// <summary>So viele Tage nach dem Abschicken verfällt, worüber niemand entschieden hat.</summary>
    public int WaitingDays { get; init; } = 30;

    /// <summary>So viele Tage bleibt der Inhalt nach der Abholung, damit ihn neue Signaturen noch prüfen können.</summary>
    public int CollectedDays { get; init; } = 30;

    /// <summary>So viele Tage bleibt der Inhalt von Abgelehntem, Gesperrtem, Zurückgezogenem und Abgelaufenem.</summary>
    public int DiscardedDays { get; init; } = 7;

    /// <summary>Nach so vielen Tagen ohne Änderung verschwindet ein Entwurf.</summary>
    public int DraftDays { get; init; } = 7;
}
