// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace IctBaden.Inspection.Sealing;

/// <summary>Der verschlüsselte Inhalt ist verändert, abgeschnitten, vertauscht oder gehört zu einem anderen Schlüssel.</summary>
public sealed class SealBrokenException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// Aufbau einer versiegelten Datei. Kopf (16 Byte), Blöcke, Endmarke. Ein Block ist ein zufälliger Nonce (12), höchstens 64 KB
/// Geheimtext und das GCM-Siegel (16); nur der letzte darf kürzer sein. Die Endmarke ist ein Siegel ohne Inhalt über Zahl der Blöcke
/// und Länge. Mitgesichert sind Kennung, Blocknummer und Art, deshalb fällt Vertauschen, Kürzen und Verlängern auf.
/// </summary>
internal static class SealedFormat
{
    public const int KeyBytes = 32;
    public const int BlockBytes = 64 * 1024;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int Overhead = NonceBytes + TagBytes;
    public const int StoredBlockBytes = BlockBytes + Overhead;
    public const int HeaderBytes = 16;
    public const int EndBytes = Overhead;

    private const byte DataBlock = 0;
    private const byte EndMark = 1;

    /// <summary>Kennzeichen, Fassung und Blockgröße. Offen lesbar und nicht geheim; jede Abweichung wird abgelehnt.</summary>
    public static ReadOnlySpan<byte> Header => [(byte)'W', (byte)'F', (byte)'G', (byte)'T', (byte)'R', (byte)'E', (byte)'S', (byte)'R', 1, 0, 0, 0, 0, 0, 1, 0];

    public static long BlockOffset(long block) => HeaderBytes + block * StoredBlockBytes;

    /// <summary>Feste Kennung aus beliebigem Text, damit die mitgesicherten Daten immer gleich lang sind.</summary>
    public static byte[] ContextOf(string id)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        return SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id));
    }

    /// <summary>Verschlüsselt einen Block nach <paramref name="stored"/> (Nonce, Geheimtext, Siegel).</summary>
    public static void Seal(AesGcm cipher, byte[] context, long block, ReadOnlySpan<byte> plain, Span<byte> stored)
    {
        Span<byte> bound = stackalloc byte[49];
        Bind(bound, context, block, DataBlock, 0);
        RandomNumberGenerator.Fill(stored[..NonceBytes]);
        cipher.Encrypt(stored[..NonceBytes], plain, stored.Slice(NonceBytes, plain.Length), stored.Slice(NonceBytes + plain.Length, TagBytes), bound);
    }

    /// <summary>Entschlüsselt einen Block; <c>false</c>, wenn er nicht genau so geschrieben wurde.</summary>
    public static bool TryOpen(AesGcm cipher, byte[] context, long block, ReadOnlySpan<byte> stored, Span<byte> plain)
    {
        var length = stored.Length - Overhead;
        if (length is < 0 or > BlockBytes) return false;
        Span<byte> bound = stackalloc byte[49];
        Bind(bound, context, block, DataBlock, 0);
        return Decrypt(cipher, stored, plain[..length], bound);
    }

    public static void SealEnd(AesGcm cipher, byte[] context, long blocks, long length, Span<byte> stored)
    {
        Span<byte> bound = stackalloc byte[49];
        Bind(bound, context, blocks, EndMark, length);
        RandomNumberGenerator.Fill(stored[..NonceBytes]);
        cipher.Encrypt(stored[..NonceBytes], [], [], stored.Slice(NonceBytes, TagBytes), bound);
    }

    public static bool IsEnd(AesGcm cipher, byte[] context, long blocks, long length, ReadOnlySpan<byte> stored)
    {
        Span<byte> bound = stackalloc byte[49];
        Bind(bound, context, blocks, EndMark, length);
        return Decrypt(cipher, stored, [], bound);
    }

    private static bool Decrypt(AesGcm cipher, ReadOnlySpan<byte> stored, Span<byte> plain, ReadOnlySpan<byte> bound)
    {
        try
        {
            cipher.Decrypt(stored[..NonceBytes], stored.Slice(NonceBytes, plain.Length), stored.Slice(NonceBytes + plain.Length, TagBytes), plain, bound);
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    private static void Bind(Span<byte> bound, byte[] context, long number, byte kind, long length)
    {
        context.CopyTo(bound);
        BinaryPrimitives.WriteInt64LittleEndian(bound[32..], number);
        bound[40] = kind;
        BinaryPrimitives.WriteInt64LittleEndian(bound[41..], length);
    }

    /// <summary>
    /// Länge des Inhalts aus der Länge einer fertigen Datei; -1, wenn keine fertige Datei so lang sein kann.
    /// </summary>
    public static long PlainLength(long storedLength)
    {
        var body = storedLength - HeaderBytes - EndBytes;
        if (body < 0) return -1;
        var full = Math.DivRem(body, StoredBlockBytes, out var rest);
        return rest switch
        {
            0 => full * BlockBytes,
            <= Overhead => -1,
            _ => full * BlockBytes + rest - Overhead,
        };
    }

    public static long BlockCount(long length) => (length + BlockBytes - 1) / BlockBytes;

    /// <summary>Liest genau so viel, wie in <paramref name="buffer"/> passt; <c>false</c> am Dateiende.</summary>
    public static bool ReadFully(Microsoft.Win32.SafeHandles.SafeFileHandle file, long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var read = RandomAccess.Read(file, buffer, offset);
            if (read == 0) return false;
            buffer = buffer[read..];
            offset += read;
        }
        return true;
    }

    public static AesGcm Cipher(ReadOnlySpan<byte> key)
    {
        if (key.Length != KeyBytes) throw new ArgumentException("Der Schlüssel muss 32 Byte lang sein.", nameof(key));
        return new AesGcm(key, TagBytes);
    }
}
