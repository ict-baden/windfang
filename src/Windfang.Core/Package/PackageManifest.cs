// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Serialization;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Security;

namespace Windfang.Core.Package;

/// <summary>
/// Inhalt von <c>windfang.json</c>: alles, was das Paket über sich sagt. Unterschrieben sind genau diese Bytes, und aus ihnen folgt jedes weitere Byte des Pakets. Beschreibung:
/// docs/package-format.md. Eigene Typen statt der aus den Modulen, damit eine Änderung dort nicht unbemerkt das Format ändert.
/// </summary>
public sealed record PackageManifest
{
    /// <summary>Kennung des Formats.</summary>
    public const string FormatName = "windfang-package";

    /// <summary>Fassung des Formats, die dieses Programm schreibt und liest.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Immer <see cref="FormatName"/>.</summary>
    public required string Format { get; init; }

    /// <summary>Fassung des Formats.</summary>
    public required int Version { get; init; }

    /// <summary>Wann das Paket ausgegeben wurde.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Server, der es unterschrieben hat.</summary>
    public required PackageServer Server { get; init; }

    /// <summary>Sendung.</summary>
    public required PackageShipment Shipment { get; init; }

    /// <summary>Wer das Paket abgeholt hat.</summary>
    public required PackagePerson CollectedBy { get; init; }

    /// <summary>Lesbarer Begleitzettel im Paket.</summary>
    public required PackagePart Slip { get; init; }

    /// <summary>Dateien nach Stelle.</summary>
    public required IReadOnlyList<PackageFile> Files { get; init; }

    /// <summary>Entscheidungen nach Zeit.</summary>
    public required IReadOnlyList<PackageDecision> Decisions { get; init; }

    /// <summary>Wie die Sendung durchgekommen ist. Folgt aus Entscheidungen und Urteilen und steht deshalb nicht noch einmal im Paket.</summary>
    [JsonIgnore]
    public ReleaseForm Release => ReleaseForms.Of(Decisions.Select(d => (d.Kind, d.Person.Kind)), Files.Select(f => f.Verdict));
}

/// <summary>Server, der ein Paket unterschrieben hat.</summary>
/// <param name="Name">Name der Installation. Er ist nur eine Angabe; erkennen lässt sich der Server allein am Fingerabdruck.</param>
/// <param name="Fingerprint">Fingerabdruck des Schlüssels.</param>
/// <param name="PublicKey">Öffentlicher Schlüssel (PEM).</param>
public sealed record PackageServer(string Name, string Fingerprint, string PublicKey);

/// <summary>Person oder Programm mit dem Namen von damals.</summary>
public sealed record PackagePerson(string? Id, string Name, ActorKind Kind)
{
    internal static PackagePerson Of(PrincipalRef person) => new(person.Id, person.Name, person.Kind);
}

/// <summary>Strecke.</summary>
public sealed record PackageRoute(string Id, string Name, Side From, Side To);

/// <summary>Angaben zur Sendung. Zusammen mit den Dateien ergeben sie <paramref name="ManifestSha256"/>, wofür Prüfung und Freigabe gelten.</summary>
public sealed record PackageShipment(string Id, string Number, string Subject, string Purpose, PackageRoute Route, PackagePerson Sender, DateTimeOffset? SubmittedAt, string ManifestSha256);

/// <summary>Ein Teil des Pakets mit seinen Prüfsummen.</summary>
public sealed record PackagePart(string Path, long Size, string Sha256, string Crc32);

/// <summary>Datei im Paket.</summary>
public sealed record PackageFile
{
    /// <summary>Stelle in der Sendung, ab 1.</summary>
    public required int Position { get; init; }

    /// <summary>Weg im Paket (<see cref="PackageNames.PathOf"/>).</summary>
    public required string Path { get; init; }

    /// <summary>Name, wie ihn der Absender angab. Nur Text.</summary>
    public required string Name { get; init; }

    /// <summary>Größe in Byte.</summary>
    public required long Size { get; init; }

    /// <summary>SHA-256.</summary>
    public required string Sha256 { get; init; }

    /// <summary>CRC-32, wie es im ZIP steht.</summary>
    public required string Crc32 { get; init; }

    /// <summary>Prüfsumme des Herstellers, wie der Absender sie angab.</summary>
    public required string? VendorSha256 { get; init; }

    /// <summary>Erkannter Typ.</summary>
    public required string? TypeId { get; init; }

    /// <summary>Urteil.</summary>
    public required Verdict? Verdict { get; init; }

    /// <summary>Letzte Prüfung.</summary>
    public required PackageCheck? Check { get; init; }
}

/// <summary>Prüfung einer Datei.</summary>
public sealed record PackageCheck(DateTimeOffset? FinishedAt, string? RulesVersion, bool Complete, IReadOnlyList<PackageFinding> Findings, IReadOnlyList<PackageScan> Scans);

/// <summary>Befund; Kennungen wie in der Prüf-Engine.</summary>
public sealed record PackageFinding(string Id, Verdict Verdict, string Path, IReadOnlyDictionary<string, string> Values);

/// <summary>Antwort eines Virenscanners.</summary>
public sealed record PackageScan(string Scanner, ScanOutcome Outcome, string? Threat, string? Reason, string? Engine, DateTimeOffset? SignaturesAt);

/// <summary>Entscheidung.</summary>
public sealed record PackageDecision(DateTimeOffset At, PackagePerson Person, PackagePerson? OnBehalfOf, DecisionKind Kind, string? Reason, bool Own);

/// <summary>Lesen und Schreiben von <c>windfang.json</c>.</summary>
internal static class PackageJson
{
    /// <summary>Mehr Text hat kein Paket dieses Programms, und mehr liest es nicht.</summary>
    public const int MaxBytes = 32 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = Create();

    public static byte[] Write(PackageManifest manifest) => JsonSerializer.SerializeToUtf8Bytes(manifest, Options);

    /// <summary>Liest streng: keine unbekannten, doppelten oder fehlenden Felder.</summary>
    public static PackageManifest? Read(ReadOnlySpan<byte> json) => JsonSerializer.Deserialize<PackageManifest>(json, Options);

    private static JsonSerializerOptions Create()
    {
        var options = WindfangJson.Configure(new JsonSerializerOptions
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, NumberHandling = JsonNumberHandling.Strict, AllowDuplicateProperties = false, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 16,
        });
        options.MaxDepth = 16;
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
