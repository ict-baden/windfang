// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IctBaden.Inspection;
using Windfang.Core.Shipments;

namespace Windfang.Core.Package;

/// <summary>Ein geprüftes Paket.</summary>
/// <param name="Manifest">Was das Paket über sich sagt; die Signatur deckt es.</param>
/// <param name="Fingerprint">Fingerabdruck des Servers, der unterschrieben hat, aus dem Schlüssel gerechnet. Wem er gehört, sagt nur ein Vergleich auf einem anderen Weg.</param>
/// <param name="Size">Größe des Pakets.</param>
public sealed record PackageReport(PackageManifest Manifest, string Fingerprint, long Size);

/// <summary>
/// Prüft ein Paket ohne Server und ohne Datenbank, in einem Durchgang und ohne etwas auf die Platte zu schreiben. Erst zählt die Signatur, dann wird aus dem Unterschriebenen gerechnet, wie das ganze
/// Paket aussehen muss, und jedes Byte damit verglichen. Es gibt deshalb keine Stelle, an der etwas Unbemerktes stehen könnte.
/// </summary>
public static class PackageReader
{
    private const int HeadBytes = 30;

    /// <summary>Prüft ein Paket von Anfang bis Ende.</summary>
    /// <param name="package">Das Paket, ab seinem ersten Byte; muss nicht spulen können.</param>
    /// <param name="expectedFingerprint">Fingerabdruck, den der Absender haben muss; <c>null</c> nimmt jeden. Ein Text, der keiner ist, passt zu niemandem.</param>
    /// <param name="ct">Abbruch.</param>
    /// <exception cref="ApiException"><see cref="PackageErrors"/>: kein Paket, falsche Signatur, anderer Absender, unvollständig, veränderte Datei oder sonst verändert.</exception>
    public static async Task<PackageReport> VerifyAsync(Stream package, string? expectedFingerprint = null, CancellationToken ct = default)
    {
        var source = new Source(package, ct);
        var (manifestHeader, json) = await PartAsync(source, PackageNames.Manifest, PackageJson.MaxBytes);
        CheckVersion(json);
        var (signatureHeader, signature) = await PartAsync(source, PackageNames.Signature, PackageKeys.SignatureBytes);

        var manifest = Parse(json);
        using var key = manifest is null ? null : PackageKeys.ReadPublic(manifest.Server.PublicKey);
        if (manifest is null || key is null || !PackageKeys.Verify(key, json, signature)) throw PackageErrors.SignatureInvalid.Error();
        var fingerprint = PackageKeys.Fingerprint(key.ExportSubjectPublicKeyInfo());
        if (manifest.Server.Fingerprint != fingerprint || !IsConsistent(manifest)) throw PackageErrors.Unreadable.Error();
        if (expectedFingerprint is not null && PackageKeys.Normalize(expectedFingerprint) != fingerprint) throw PackageErrors.OtherSender.With(("expected", expectedFingerprint), ("actual", fingerprint));

        var layout = Layout(manifest, json, signature);
        if (!manifestHeader.AsSpan().SequenceEqual(layout.LocalHeader(0)) || !signatureHeader.AsSpan().SequenceEqual(layout.LocalHeader(1))) throw PackageErrors.Altered.Error();
        await ContentAsync(source, layout.LocalHeader(2), PackageNames.Slip, manifest.Slip.Size, manifest.Slip.Sha256, manifest.Slip.Crc32, () => [PackageNames.Slip, .. manifest.Files.Select(f => f.Name)]);
        for (var i = 0; i < manifest.Files.Count; i++)
        {
            var (file, index) = (manifest.Files[i], i);
            await ContentAsync(source, layout.LocalHeader(3 + i), file.Name, file.Size, file.Sha256, file.Crc32, () => [.. manifest.Files.Skip(index).Select(f => f.Name)]);
        }
        var end = new byte[layout.End.Length];
        if (await source.FillAsync(end) < end.Length) throw PackageErrors.Incomplete.With(("missing", new LocalizedText("package.part.directory")));
        if (!end.AsSpan().SequenceEqual(layout.End) || await source.FillAsync(new byte[1]) > 0) throw PackageErrors.Altered.Error();
        return new PackageReport(manifest, fingerprint, layout.Size);
    }

    /// <summary>Aufbau, der sich aus einem Verzeichnis ergibt.</summary>
    internal static PackageLayout Layout(PackageManifest manifest, byte[] json, byte[] signature) => new(
    [
        new PackageEntry(PackageNames.Manifest, json.Length, PackageCrc.Of(json)), new PackageEntry(PackageNames.Signature, signature.Length, PackageCrc.Of(signature)),
        new PackageEntry(manifest.Slip.Path, manifest.Slip.Size, Crc(manifest.Slip.Crc32)), .. manifest.Files.Select(f => new PackageEntry(f.Path, f.Size, Crc(f.Crc32))),
    ], manifest.CreatedAt);

    /// <summary>Verzeichnis und Signatur stehen vorn. Bis die Signatur stimmt, gilt nichts davon; geprüft wird hier nur, was zum Lesen nötig ist.</summary>
    private static async Task<(byte[] Header, byte[] Content)> PartAsync(Source source, string name, int max)
    {
        var head = new byte[HeadBytes + name.Length];
        // Ein Paket, das hinter dem Verzeichnis aufhört, ist abgeschnitten; ohne seinen Anfang ist es keines.
        if (await source.FillAsync(head) < head.Length) throw name == PackageNames.Manifest ? PackageErrors.Unreadable.Error() : PackageErrors.Incomplete.With(("missing", name));
        if (PackageLayout.ReadHead(head, head.AsSpan(HeadBytes)) is not { } found || found.Name != name || found.Size > max) throw PackageErrors.Unreadable.Error();
        var content = new byte[found.Size];
        if (await source.FillAsync(content) < content.Length) throw PackageErrors.Incomplete.With(("missing", name));
        return (head, content);
    }

    private static async Task ContentAsync(Source source, byte[] expectedHeader, string name, long size, string sha256, string crc32, Func<IReadOnlyList<string>> missing)
    {
        var header = new byte[expectedHeader.Length];
        if (await source.FillAsync(header) < header.Length) throw PackageErrors.Incomplete.With(("missing", missing()));
        if (!header.AsSpan().SequenceEqual(expectedHeader)) throw PackageErrors.Altered.Error();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var crc = new PackageCrc();
        var buffer = new byte[(int)Math.Min(size, 1 << 20)];
        for (var left = size; left > 0;)
        {
            var part = buffer.AsMemory(0, (int)Math.Min(left, buffer.Length));
            if (await source.FillAsync(part) < part.Length) throw PackageErrors.Incomplete.With(("missing", missing()));
            hash.AppendData(part.Span);
            crc.Append(part.Span);
            left -= part.Length;
        }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != sha256 || crc.Value != Crc(crc32)) throw PackageErrors.FileCorrupt.With(("file", name));
    }

    /// <summary>Ein Paket einer neueren Fassung ist kein gefälschtes; das soll auch so dastehen.</summary>
    private static void CheckVersion(byte[] json)
    {
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.String && format.GetString() == PackageManifest.FormatName
                && root.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var number) && number == PackageManifest.CurrentVersion) return;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // kein JSON: beschädigt oder etwas anderes
        }
        throw PackageErrors.Unreadable.Error();
    }

    private static PackageManifest? Parse(byte[] json)
    {
        try
        {
            return PackageJson.Read(json);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Auch einem richtig unterschriebenen Verzeichnis wird nicht blind geglaubt: Stellen, Wege, Größen und Prüfsummen müssen die Form haben, die dieses Programm schreibt, und zusammen den Inhalt
    /// ergeben, für den Prüfung und Freigabe galten.
    /// </summary>
    private static bool IsConsistent(PackageManifest m)
    {
        if (m.Files.Count == 0 || m.Slip.Path != PackageNames.Slip || !IsPart(m.Slip.Size, m.Slip.Sha256, m.Slip.Crc32) || m.Slip.Size > PackageJson.MaxBytes) return false;
        long total = 0;
        for (var i = 0; i < m.Files.Count; i++)
        {
            var file = m.Files[i];
            if (!IsPart(file.Size, file.Sha256, file.Crc32) || (i > 0 && file.Position <= m.Files[i - 1].Position) || file.Position < 1 || file.Path != PackageNames.PathOf(file.Position, file.Name)) return false;
            total += file.Size;
            if (total > 1L << 50) return false;
        }
        return ManifestSha256(m) == m.Shipment.ManifestSha256;
    }

    private static bool IsPart(long size, string sha256, string crc32) => size is >= 0 and <= 1L << 50 && IsHex(sha256, 64) && IsHex(crc32, 8);

    private static bool IsHex(string text, int length) => text.Length == length && text.All(char.IsAsciiHexDigitLower);

    private static uint Crc(string hex) => uint.Parse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);

    /// <summary>Rechnet nach, wofür Prüfung und Freigabe galten, mit derselben Stelle wie der Server.</summary>
    private static string ManifestSha256(PackageManifest m) => ShipmentManifest.Sha256(
        new ShipmentInfo
        {
            Id = m.Shipment.Id, Number = m.Shipment.Number, RouteId = m.Shipment.Route.Id, Sender = new PrincipalRef(m.Shipment.Sender.Id, m.Shipment.Sender.Name, m.Shipment.Sender.Kind), Subject = m.Shipment.Subject,
            Purpose = m.Shipment.Purpose, State = ShipmentState.Available, StateSince = default, Version = 0,
        },
        [.. m.Files.Select(f => new ShipmentFileInfo { Id = "", ShipmentId = m.Shipment.Id, Position = f.Position, BlobId = "", Name = f.Name, Size = f.Size, Sha256 = f.Sha256 })]);

    /// <summary>Liest der Reihe nach und füllt immer ganz, was verlangt ist, solange noch etwas kommt.</summary>
    private sealed class Source(Stream stream, CancellationToken ct)
    {
        public ValueTask<int> FillAsync(Memory<byte> buffer) => stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
    }
}
