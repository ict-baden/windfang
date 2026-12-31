// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Windfang.Core.Security;

/// <summary>
/// Hauptschlüssel des Servers: 32 zufällige Byte in der Datei <c>schluessel</c> oder aus <c>WINDFANG_MASTER_KEY</c>. Ohne ihn sind
/// gespeicherte Geheimnisse nicht lesbar; er gehört getrennt von der Datenbank gesichert.
/// </summary>
public sealed class MasterKey
{
    /// <summary>Name der Schlüsseldatei im Datenordner.</summary>
    public const string FileName = "schluessel";

    private readonly byte[] _key;

    private MasterKey(byte[] key, bool created)
    {
        _key = key;
        Created = created;
        Id = Convert.ToHexStringLower(SHA256.HashData([.. "windfang-key-id"u8, .. key]).AsSpan(0, 4));
    }

    /// <summary>Kurze Kennung des Schlüssels; steht an jedem Geheimnis und verrät nichts über ihn.</summary>
    public string Id { get; }

    /// <summary>Bei diesem Start neu erzeugt.</summary>
    public bool Created { get; }

    /// <summary>Lädt den Schlüssel oder erzeugt beim ersten Start einen.</summary>
    public static MasterKey Load(WindfangOptions options, DataFolder folder, ILogger? log = null)
    {
        if (!string.IsNullOrWhiteSpace(options.MasterKey)) return new MasterKey(Parse(options.MasterKey, "WINDFANG_MASTER_KEY"), false);
        var path = folder.Path(FileName);
        if (File.Exists(path)) return new MasterKey(Parse(File.ReadAllText(path), path), false);
        var key = RandomNumberGenerator.GetBytes(32);
        DataFolder.WritePrivateFile(path, Encoding.ASCII.GetBytes(Convert.ToBase64String(key) + "\n"));
        log?.LogInformation("Hauptschlüssel für Geheimnisse angelegt: {Path}. Bitte getrennt von der Datenbank sichern.", path);
        return new MasterKey(key, true);
    }

    /// <summary>Teilschlüssel für einen Zweck (HKDF).</summary>
    internal byte[] Derive(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, info: Encoding.UTF8.GetBytes("windfang:" + purpose));

    /// <summary>Inhalt der Schlüsseldatei, nur für Sicherungen mit Schlüssel.</summary>
    internal byte[] Export() => Encoding.ASCII.GetBytes(Convert.ToBase64String(_key) + "\n");

    private static byte[] Parse(string text, string source)
    {
        var buffer = new byte[64];
        return Convert.TryFromBase64String(text.Trim(), buffer, out var written) && written == 32
            ? buffer[..32]
            : throw new Data.ConfigurationException($"Hauptschlüssel in {source} ist unbrauchbar: erwartet werden 32 Byte als Base64.");
    }
}

/// <summary>AES-256-GCM; Aufbau: <c>v1.Schlüsselkennung.Nonce+Prüfwert+Daten</c>, gebunden an den Zweck.</summary>
internal sealed class SecretProtector(MasterKey key) : ISecretProtector
{
    private const string Version = "v1";
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public string Protect(string purpose, string plain)
    {
        var data = Encoding.UTF8.GetBytes(plain);
        var result = new byte[NonceSize + TagSize + data.Length];
        var nonce = result.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key.Derive(purpose), TagSize);
        aes.Encrypt(nonce, data, result.AsSpan(NonceSize + TagSize), result.AsSpan(NonceSize, TagSize), Associated(purpose));
        return $"{Version}.{key.Id}.{Convert.ToBase64String(result)}";
    }

    public string Unprotect(string purpose, string cipher)
    {
        try
        {
            if (cipher.Split('.') is [Version, var id, var text] && id == key.Id)
            {
                var data = Convert.FromBase64String(text);
                if (data.Length >= NonceSize + TagSize)
                {
                    var plain = new byte[data.Length - NonceSize - TagSize];
                    using var aes = new AesGcm(key.Derive(purpose), TagSize);
                    aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain, Associated(purpose));
                    return Encoding.UTF8.GetString(plain);
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            // unten einheitlich gemeldet, ohne Einzelheiten
        }
        throw Operations.OperationsErrors.SecretUnreadable.With(("purpose", purpose));
    }

    public bool IsCurrent(string cipher) => cipher.StartsWith($"{Version}.{key.Id}.", StringComparison.Ordinal);

    private static byte[] Associated(string purpose) => Encoding.UTF8.GetBytes($"{Version}:{purpose}");
}

/// <summary>Zufällige Schlüssel für Sitzungen und API-Zugänge; gespeichert wird nur der SHA-256.</summary>
internal static class SecretKeys
{
    /// <summary>Beginn jedes API-Schlüssels, damit Prüfprogramme versehentlich veröffentlichte erkennen.</summary>
    public const string ApiPrefix = "wfg_";

    public static string NewSessionKey() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string NewApiKey() => ApiPrefix + NewSessionKey();

    /// <summary>Hash zum Nachschlagen. Ohne Salz genügt hier, weil der Schlüssel selbst 256 Bit Zufall hat.</summary>
    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
