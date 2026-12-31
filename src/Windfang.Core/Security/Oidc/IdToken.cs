// SPDX-License-Identifier: MIT
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Windfang.Core.Security.Oidc;

/// <summary>Das Token ist nicht echt, abgelaufen oder für jemand anderen.</summary>
/// <param name="reason">Grund für Protokoll und Probe.</param>
internal sealed class TokenException(string reason) : Exception(reason);

/// <summary>Öffentlicher Schlüssel eines Anbieters (JWK).</summary>
internal sealed record JsonWebKey
{
    public string? Kty { get; init; }
    public string? Kid { get; init; }
    public string? Use { get; init; }
    public string? Alg { get; init; }
    public string? N { get; init; }
    public string? E { get; init; }
    public string? Crv { get; init; }
    public string? X { get; init; }
    public string? Y { get; init; }
}

/// <summary>Liest und prüft ID-Token (RFC 7519, OpenID Connect Core 3.1.3.7). Nur Signaturen mit öffentlichem Schlüssel; <c>none</c> und HMAC gelten nie.</summary>
internal static class IdToken
{
    private const int MaxLength = 200_000;
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(3);

    /// <summary>Kennung des Schlüssels, mit dem unterschrieben ist.</summary>
    public static string? KeyId(string token) => Header(Split(token)[0]).Kid;

    /// <summary>Prüft Signatur, Aussteller, Empfänger, Zeit und Einmalwert und liefert den Inhalt.</summary>
    public static JsonElement Validate(string token, IReadOnlyList<JsonWebKey> keys, string issuer, string clientId, string nonce, DateTimeOffset now)
    {
        var parts = Split(token);
        var (algorithm, kid) = Header(parts[0]);
        var signed = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        var signature = Decode(parts[2]);
        var candidates = keys.Where(k => (kid is null || k.Kid == kid) && k.Use is null or "sig" && (k.Alg is null || k.Alg == algorithm)).ToList();
        if (candidates.Count == 0) throw new TokenException("Kein passender Schlüssel des Anbieters.");
        if (!candidates.Any(k => (kid is null || k.Kid == kid) && Verify(k, algorithm, signed, signature))) throw new TokenException("Die Unterschrift stimmt nicht.");

        var claims = Parse(parts[1]);
        if (Text(claims, "iss") != issuer) throw new TokenException("Der Aussteller stimmt nicht.");
        var audience = Values(claims, "aud");
        if (!audience.Contains(clientId, StringComparer.Ordinal)) throw new TokenException("Das Token ist für eine andere Anwendung.");
        if (Text(claims, "azp") is { } party ? party != clientId : audience.Count > 1) throw new TokenException("Das Token ist für eine andere Anwendung.");
        if (Time(claims, "exp") is not { } expires || expires + Skew <= now) throw new TokenException("Das Token ist abgelaufen.");
        if (Time(claims, "nbf") is { } from && from - Skew > now) throw new TokenException("Das Token gilt noch nicht. Gehen die Uhren gleich?");
        if (Time(claims, "iat") is { } issued && issued - Skew > now) throw new TokenException("Das Token kommt aus der Zukunft. Gehen die Uhren gleich?");
        if (Text(claims, "nonce") is not { } given || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(nonce))) throw new TokenException("Das Token gehört nicht zu dieser Anmeldung.");
        return claims;
    }

    /// <summary>Textwert; Zahlen und Wahrheitswerte als Text, <c>null</c> für alles andere.</summary>
    public static string? Text(JsonElement claims, string name) => claims.TryGetProperty(name, out var value) ? Text(value) : null;

    /// <summary>Werte einer Angabe, die einzeln oder als Liste kommen darf.</summary>
    public static IReadOnlyList<string> Values(JsonElement claims, string name)
    {
        if (!claims.TryGetProperty(name, out var value)) return [];
        return value.ValueKind == JsonValueKind.Array ? [.. value.EnumerateArray().Select(Text).OfType<string>()] : Text(value) is { } text ? [text] : [];
    }

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() is { Length: > 0 } text ? text : null,
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null,
    };

    private static DateTimeOffset? Time(JsonElement claims, string name) =>
        claims.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var seconds) && seconds is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;

    private static string[] Split(string token)
    {
        var parts = token.Length > MaxLength ? [] : token.Split('.');
        return parts.Length == 3 && parts.All(p => p.Length > 0) ? parts : throw new TokenException("Das Token ist unlesbar.");
    }

    private static (string Algorithm, string? Kid) Header(string part)
    {
        var header = Parse(part);
        // Mit „crit“ verlangt der Absender Regeln, die hier niemand kennt.
        if (header.TryGetProperty("crit", out _)) throw new TokenException("Das Token verlangt unbekannte Regeln.");
        return (Text(header, "alg") ?? "", Text(header, "kid"));
    }

    private static JsonElement Parse(string part)
    {
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(Decode(part));
            return value.ValueKind == JsonValueKind.Object ? value : throw new TokenException("Das Token ist unlesbar.");
        }
        catch (JsonException)
        {
            throw new TokenException("Das Token ist unlesbar.");
        }
    }

    private static byte[] Decode(string text)
    {
        try
        {
            return Base64Url.DecodeFromChars(text);
        }
        catch (FormatException)
        {
            throw new TokenException("Das Token ist unlesbar.");
        }
    }

    private static bool Verify(JsonWebKey key, string algorithm, byte[] data, byte[] signature)
    {
        if (algorithm.Length != 5) return false;
        HashAlgorithmName? hash = algorithm[2..] switch
        {
            "256" => HashAlgorithmName.SHA256,
            "384" => HashAlgorithmName.SHA384,
            "512" => HashAlgorithmName.SHA512,
            _ => null,
        };
        if (hash is null) return false;
        try
        {
            switch (algorithm[..2])
            {
                case "RS" or "PS" when key is { Kty: "RSA", N: { } n, E: { } e }:
                    using (var rsa = RSA.Create(new RSAParameters { Modulus = Decode(n), Exponent = Decode(e) }))
                    {
                        return rsa.KeySize >= 2048 && rsa.VerifyData(data, signature, hash.Value, algorithm[0] == 'R' ? RSASignaturePadding.Pkcs1 : RSASignaturePadding.Pss);
                    }
                case "ES" when key is { Kty: "EC", X: { } x, Y: { } y }:
                    ECCurve? curve = (key.Crv, algorithm) switch
                    {
                        ("P-256", "ES256") => ECCurve.NamedCurves.nistP256,
                        ("P-384", "ES384") => ECCurve.NamedCurves.nistP384,
                        ("P-521", "ES512") => ECCurve.NamedCurves.nistP521,
                        _ => null,
                    };
                    if (curve is null) return false;
                    using (var ec = ECDsa.Create(new ECParameters { Curve = curve.Value, Q = new ECPoint { X = Decode(x), Y = Decode(y) } })) return ec.VerifyData(data, signature, hash.Value);
                default:
                    return false;
            }
        }
        catch (CryptographicException)
        {
            return false; // unbrauchbarer Schlüssel
        }
    }
}
