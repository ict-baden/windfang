// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Windfang.Core.Package;

/// <summary>Schlüssel, Signatur und Fingerabdruck: RSA mit 3072 Bit, RSASSA-PSS über SHA-256. Die Signatur ist immer gleich lang, deshalb steht die Größe eines Pakets vorher fest.</summary>
public static class PackageKeys
{
    internal const int Bits = 3072;

    /// <summary>Länge einer Signatur in Byte.</summary>
    internal const int SignatureBytes = Bits / 8;

    /// <summary>
    /// Fingerabdruck eines öffentlichen Schlüssels: acht Gruppen zu fünf Ziffern, die sich am Telefon vorlesen lassen. Gerechnet wird SHA-512 über den Schlüssel (SubjectPublicKeyInfo); je fünf Byte
    /// davon ergeben eine Gruppe.
    /// </summary>
    internal static string Fingerprint(ReadOnlySpan<byte> publicKey)
    {
        Span<byte> hash = stackalloc byte[SHA512.HashSizeInBytes];
        SHA512.HashData(publicKey, hash);
        Span<byte> number = stackalloc byte[8];
        var groups = new string[8];
        for (var i = 0; i < groups.Length; i++)
        {
            number.Clear();
            hash.Slice(i * 5, 5).CopyTo(number[3..]);
            groups[i] = (BinaryPrimitives.ReadUInt64BigEndian(number) % 100_000).ToString("00000", CultureInfo.InvariantCulture);
        }
        return string.Join(' ', groups);
    }

    /// <summary>Bringt einen eingegebenen Fingerabdruck in die übliche Form; <c>null</c>, wenn es keiner ist. Leerzeichen und Striche zählen nicht.</summary>
    public static string? Normalize(string? fingerprint)
    {
        var digits = string.Concat((fingerprint ?? "").Where(c => !char.IsWhiteSpace(c) && c is not ('-' or ':' or '.')));
        return digits.Length == 40 && digits.All(char.IsAsciiDigit) ? string.Join(' ', Enumerable.Range(0, 8).Select(i => digits.Substring(i * 5, 5))) : null;
    }

    /// <summary>Liest einen öffentlichen Schlüssel, wie ihn dieses Programm schreibt; alles andere ergibt <c>null</c>.</summary>
    internal static RSA? ReadPublic(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize == Bits && rsa.ExportSubjectPublicKeyInfoPem() == pem) return rsa;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            // kein brauchbarer Schlüssel
        }
        rsa.Dispose();
        return null;
    }

    internal static byte[] Sign(RSA key, ReadOnlySpan<byte> data) => key.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);

    internal static bool Verify(RSA key, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature) => signature.Length == SignatureBytes && key.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
}
