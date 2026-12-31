// SPDX-License-Identifier: MIT
using Windfang.Core.Approval;
using Windfang.Core.Data;

namespace Windfang.Core.Package;

/// <summary>Dieser Server als Absender signierter Pakete.</summary>
/// <param name="Name">Name der Installation.</param>
/// <param name="Fingerprint">Fingerabdruck zum Vergleichen am Telefon.</param>
/// <param name="PublicKey">Öffentlicher Schlüssel (PEM).</param>
/// <param name="CreatedAt">Schlüssel angelegt.</param>
public sealed record PackageIdentity(string Name, string Fingerprint, string PublicKey, DateTimeOffset CreatedAt);

/// <summary>Signiertes Paket für den Datenträger, das sich ohne Server prüfen lässt.</summary>
public interface IPackages
{
    /// <summary>
    /// Schreibt alle Dateien eines Scheins samt Begleitzettel und Signatur in den Strom; er muss nicht rückwärts lesbar sein. Unterwegs fragt das nicht mehr nach: Wer jemandem ein Paket sendet,
    /// nimmt <see cref="PreparedPackage.WriteAsync"/>.
    /// </summary>
    Task WriteAsync(ReleaseTicket ticket, Stream target, CancellationToken ct = default);

    /// <summary>Größe des Pakets in Byte, bevor es entsteht, für <c>Content-Length</c>.</summary>
    Task<long> SizeAsync(ReleaseTicket ticket, CancellationToken ct = default);

    /// <summary>Schlüssel dieses Servers; er entsteht beim ersten Gebrauch.</summary>
    Task<PackageIdentity> IdentityAsync(CancellationToken ct = default);
}

/// <summary>Fehler des Moduls <c>package</c> (6000–6499).</summary>
public static class PackageErrors
{
    /// <summary>Die Signatur stimmt nicht.</summary>
    public static readonly ErrorCode SignatureInvalid = new(422, "WFG-6001", "package.signatureInvalid");

    /// <summary>Kein Paket von Windfang oder eines aus einer neueren Version.</summary>
    public static readonly ErrorCode Unreadable = new(422, "WFG-6002", "package.unreadable");

    /// <summary>Teile fehlen. Wert: <c>missing</c>.</summary>
    public static readonly ErrorCode Incomplete = new(422, "WFG-6003", "package.incomplete");

    /// <summary>Eine Datei ist beschädigt oder verändert. Wert: <c>file</c>.</summary>
    public static readonly ErrorCode FileCorrupt = new(422, "WFG-6004", "package.fileCorrupt");

    /// <summary>Unversehrt, aber von einem anderen Server signiert als erwartet. Werte: <c>expected</c>, <c>actual</c> (Fingerabdrücke).</summary>
    public static readonly ErrorCode OtherSender = new(422, "WFG-6005", "package.otherSender");

    /// <summary>Außerhalb der Dateien verändert: Inhaltsverzeichnis, Kopfdaten oder angehängte Daten.</summary>
    public static readonly ErrorCode Altered = new(422, "WFG-6006", "package.altered");
}
