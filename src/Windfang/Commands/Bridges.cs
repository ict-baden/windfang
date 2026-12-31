// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Datei in einem geprüften Paket.</summary>
/// <param name="Name">Name.</param>
/// <param name="Size">Größe.</param>
/// <param name="Sha256">Prüfsumme (hexadezimal).</param>
/// <param name="Checked">Die Prüfung war vollständig. Sonst hat ein Mensch die Datei mit einer Ausnahme weitergegeben.</param>
internal sealed record CheckedFile(string Name, long Size, string Sha256, bool Checked);

/// <summary>Paket, dessen Signatur und Inhalt stimmen.</summary>
internal sealed record CheckedPackage
{
    /// <summary>Nummer der Sendung.</summary>
    public required string Number { get; init; }

    /// <summary>Betreff.</summary>
    public required string Subject { get; init; }

    /// <summary>Zweck.</summary>
    public required string Purpose { get; init; }

    /// <summary>Name der Strecke.</summary>
    public required string Route { get; init; }

    /// <summary>Wer abgegeben hat.</summary>
    public required string Sender { get; init; }

    /// <summary>Entscheidungen in Worten, z. B. „Freigegeben von Max Muster“.</summary>
    public required IReadOnlyList<string> Decisions { get; init; }

    /// <summary>Wie die Sendung durchgekommen ist, in demselben Sinn wie auf Abholkarte und Begleitzettel.</summary>
    public required Core.Approval.ReleaseForm Release { get; init; }

    /// <summary>Wann das Paket entstand.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Name, den sich der signierende Server gibt. Belegt ist nur der Fingerabdruck.</summary>
    public required string Server { get; init; }

    /// <summary>Fingerabdruck des signierenden Servers.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>Dateien.</summary>
    public required IReadOnlyList<CheckedFile> Files { get; init; }
}

/// <summary>Prüft ein signiertes Paket ohne Server. Schmale Stelle zum Modul <c>package</c>: Die Befehle kennen weder Format noch Signatur.</summary>
internal interface IPackageCheck
{
    /// <summary>Liest das ganze Paket.</summary>
    /// <param name="path">Datei.</param>
    /// <param name="fingerprint">Fingerabdruck, den der Absender haben muss; <c>null</c> nimmt jeden.</param>
    /// <param name="ct">Abbruch.</param>
    /// <exception cref="ApiException">Kein Paket, verändert, unvollständig oder von einem anderen Absender (<see cref="Core.Package.PackageErrors"/>).</exception>
    Task<CheckedPackage> CheckAsync(string path, string? fingerprint, CancellationToken ct);
}

/// <summary>Eine Probe an einem Scanner.</summary>
/// <param name="Name">In Worten, z. B. „Selbsttest“.</param>
/// <param name="Passed">Bestanden.</param>
/// <param name="Reason">Warum nicht, als Textschlüssel.</param>
/// <param name="Duration">Dauer.</param>
internal sealed record ScannerProbe(string Name, bool Passed, string? Reason, TimeSpan Duration);

/// <summary>Ergebnis aller Proben an einem Scanner.</summary>
internal sealed record ScannerProbes
{
    /// <summary>Stand danach.</summary>
    public required Core.Inspection.ScannerInfo Scanner { get; init; }

    /// <summary>Die Proben der Reihe nach.</summary>
    public required IReadOnlyList<ScannerProbe> Steps { get; init; }
}

/// <summary>Führt die Proben an eingerichteten Scannern aus. Schmale Stelle zum Modul <c>inspection</c>.</summary>
internal interface IScannerProbes
{
    /// <summary>Probt einen Scanner und hält das Ergebnis fest, wie „Jetzt testen“ in der Verwaltung.</summary>
    Task<ScannerProbes> RunAsync(string scannerId, CancellationToken ct);
}

/// <summary>Verbindet die Befehle mit den Modulen. Nur hier steht, welche Klasse eines Moduls dahintersteckt.</summary>
internal static class Bridges
{
    /// <summary>Prüfung signierter Pakete; braucht weder Datenordner noch Datenbank.</summary>
    public static IPackageCheck Packages() => new PackageReaderCheck();

    /// <summary>Proben an Scannern.</summary>
    public static IScannerProbes Scanners(IServiceProvider services) => ActivatorUtilities.CreateInstance<PoolProbes>(services);
}
