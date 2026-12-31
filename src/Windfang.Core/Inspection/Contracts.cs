// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core.Data;

namespace Windfang.Core.Inspection;

/// <summary>Anlass einer Prüfung.</summary>
public enum InspectionCause
{
    /// <summary>Eben abgeschickt.</summary>
    Submitted,

    /// <summary>Jemand will es noch einmal wissen, z. B. nach geänderten Regeln.</summary>
    Recheck,

    /// <summary>Technisch angehalten; der Server versucht es wieder.</summary>
    Retry,

    /// <summary>Neue Signaturen: Bereitliegendes und noch vorhandenes Abgeholtes.</summary>
    NewSignatures,

    /// <summary>Sicherung zurückgespielt.</summary>
    Restored,
}

/// <summary>Stand einer Prüfung.</summary>
public enum InspectionState
{
    /// <summary>Wartet.</summary>
    Queued,

    /// <summary>Läuft.</summary>
    Running,

    /// <summary>Beendet, mit Urteil.</summary>
    Done,

    /// <summary>Ohne verlässliches Ergebnis beendet; zählt wie „nicht geprüft“.</summary>
    Failed,
}

/// <summary>Weg zu einem Virenscanner.</summary>
public enum ScannerKind
{
    /// <summary>ClamAV über <c>clamd</c>.</summary>
    ClamAv,

    /// <summary>Programm aus <see cref="WindfangOptions.ScannerCommands"/>.</summary>
    Command,

    /// <summary>ICAP.</summary>
    Icap,

    /// <summary>Microsoft Defender, experimentell.</summary>
    Defender,

    /// <summary>Nachgestellt; nur in der Demo.</summary>
    Demo,
}

/// <summary>Eingerichteter Scanner mit seinem letzten Zustand.</summary>
public sealed record ScannerInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Art.</summary>
    public required ScannerKind Kind { get; init; }

    /// <summary>Pflicht: Ohne sein ausdrückliches „sauber“ wird nichts bereit.</summary>
    public required bool Required { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Bereit nach Zustand, Selbsttest, Grenzprobe und Alter der Signaturen.</summary>
    public required bool Ready { get; init; }

    /// <summary>Warum nicht bereit, als Textschlüssel <c>scanners.reason.…</c>.</summary>
    public string? Reason { get; init; }

    /// <summary>Stand des Programms.</summary>
    public string? EngineVersion { get; init; }

    /// <summary>Alter der Signaturen; <c>null</c>, wenn der Scanner es nicht verrät.</summary>
    public DateTimeOffset? SignaturesAt { get; init; }

    /// <summary>Letzte Abfrage.</summary>
    public DateTimeOffset? CheckedAt { get; init; }
}

/// <summary>Antwort eines Scanners zu einer Datei. <paramref name="Reason"/> ist ein Textschlüssel <c>scanners.reason.…</c>.</summary>
public sealed record ScanInfo(string ScannerId, string ScannerName, ScanOutcome Outcome, string? Threat, string? Reason, string? EngineVersion, DateTimeOffset? SignaturesAt);

/// <summary>Ein Lauf der Prüfung an einer Datei. Jeder bleibt stehen.</summary>
public sealed record InspectionInfo
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Datei.</summary>
    public required string FileId { get; init; }

    /// <summary>Nummer des Laufs, ab 1.</summary>
    public required int Run { get; init; }

    /// <summary>Anlass.</summary>
    public required InspectionCause Cause { get; init; }

    /// <summary>Stand.</summary>
    public required InspectionState State { get; init; }

    /// <summary>Urteil über alles zusammen, auch die Scanner; <c>null</c>, solange es keines gibt.</summary>
    public Verdict? Verdict { get; init; }

    /// <summary>Befund der Prüf-Engine.</summary>
    public InspectionReport? Report { get; init; }

    /// <summary>Antworten der Scanner.</summary>
    public IReadOnlyList<ScanInfo> Scans { get; init; } = [];

    /// <summary>Beginn.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>Ende.</summary>
    public DateTimeOffset? FinishedAt { get; init; }
}

/// <summary>Prüfung von Sendungen.</summary>
public interface IInspections
{
    /// <summary>
    /// Reiht alle Dateien einer Sendung ein; sie ist oder kommt in derselben Transaktion nach <c>checking</c>, außer bei <see cref="InspectionCause.NewSignatures"/>: Da behält sie ihren
    /// Zustand, bis ein Fund sie sperrt oder die Prüfung schlechter ausgeht als vorher (<c>held</c>). Nach der Prüfung bewegt dieses Modul die Sendung weiter und ruft <see cref="Approval.IApprovals.InspectedAsync"/>.
    /// </summary>
    Task EnqueueAsync(DbTx tx, string shipmentId, InspectionCause cause);

    /// <summary>
    /// Jemand will Bereitliegendes oder Abgeholtes jetzt haben, und seine Prüfung ist nicht auf dem heutigen Stand: Was noch fehlt, kommt vor alles, was nur im Hintergrund erneuert wird. Was schon
    /// ansteht, rückt vor, statt ein zweites Mal eingereiht zu werden; was schon auf dem heutigen Stand ist, wird nicht noch einmal geprüft. Beliebig oft aufrufbar.
    /// </summary>
    Task RenewAsync(DbTx tx, string shipmentId);

    /// <summary>
    /// Der letzte Lauf jeder Datei ist vollständig, ohne Sperre und auf dem heutigen Stand der Signaturen aller Pflicht-Scanner. Im Zweifel <c>false</c>. „Nicht prüfbar“ zählt hier als
    /// vollständig: Ob es durchdarf, entscheidet die Freigabe.
    /// </summary>
    Task<bool> IsCurrentAsync(DbSession session, string shipmentId);

    /// <summary>Alle Läufe einer Sendung, je Datei der neueste zuerst, ohne Prüfung von Rechten.</summary>
    Task<IReadOnlyList<InspectionInfo>> RunsAsync(DbSession session, string shipmentId);

    /// <summary>Scanner mit ihrem letzten Zustand, ohne Prüfung von Rechten.</summary>
    Task<IReadOnlyList<ScannerInfo>> ScannersAsync(DbSession session);

    /// <summary>Es gibt mindestens einen Pflicht-Scanner, und alle sind bereit.</summary>
    Task<bool> IsReadyAsync(DbSession session);
}

/// <summary>Themen der Ereignisse dieses Moduls.</summary>
public static class InspectionTopics
{
    /// <summary>Zustand oder Einstellung eines Scanners hat sich geändert (Recht <c>scanners.view</c>).</summary>
    public const string Scanners = "scanners";
}

/// <summary>Fehler des Moduls <c>inspection</c> (5000–5499).</summary>
public static class InspectionErrors
{
    /// <summary>Der Scanner ist nicht bereit. Werte: <c>name</c>, <c>reason</c>.</summary>
    public static readonly ErrorCode ScannerNotReady = new(409, "WFG-5001", "inspection.scannerNotReady");

    /// <summary>Die Sendung wird schon geprüft.</summary>
    public static readonly ErrorCode Running = new(409, "WFG-5002", "inspection.running");

    /// <summary>Der letzte Pflicht-Scanner aktiver Strecken lässt sich nicht entfernen oder abschalten.</summary>
    public static readonly ErrorCode LastScanner = new(409, "WFG-5003", "inspection.lastScanner");

    /// <summary>Dieses Programm steht nicht in der Konfigurationsdatei. Wert: <c>id</c>.</summary>
    public static readonly ErrorCode CommandUnknown = new(422, "WFG-5004", "inspection.commandUnknown");

    /// <summary>Der Scanner wird gerade getestet.</summary>
    public static readonly ErrorCode TestRunning = new(409, "WFG-5005", "inspection.testRunning");
}
