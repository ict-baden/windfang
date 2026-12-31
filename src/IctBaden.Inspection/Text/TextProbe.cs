// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Text;
using System.Text.Unicode;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Text;

/// <summary>Was über einen Text feststeht, nachdem er einmal ganz gelesen wurde.</summary>
/// <param name="Encoding">Kodierung zum Lesen.</param>
/// <param name="Known">UTF-8 oder UTF-16; sonst wurde Windows-1252 angenommen.</param>
internal sealed record TextKind(Encoding Encoding, bool Known);

/// <summary>Unterscheidet Text von Binärdaten und bestimmt die Kodierung.</summary>
internal static class TextProbe
{
    private static readonly Encoding Windows1252 = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

    /// <summary>Kodierung; <c>null</c> für Binärdaten, also alles mit Nullbytes außerhalb von UTF-16.</summary>
    public static TextKind? Probe(FileContent content)
    {
        Span<byte> mark = stackalloc byte[4];
        mark = mark[..content.ReadUpTo(0, mark)];
        if (mark.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) && !mark.SequenceEqual((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0])) return Utf16(content, new UnicodeEncoding(false, true, true));
        if (mark.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return Utf16(content, new UnicodeEncoding(true, true, true));

        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var valid = true;
            var carry = 0;
            for (long at = 0; at < content.Length;)
            {
                var read = content.ReadUpTo(at, buffer.AsSpan(carry, 64 * 1024 - carry));
                if (read == 0) break;
                at += read;
                var part = buffer.AsSpan(0, carry + read);
                if (part.Contains((byte)0)) return null;
                carry = 0;
                if (!valid) continue;
                if (Utf8.IsValid(part)) continue;
                // Ein Zeichen kann über die Grenze des Puffers reichen
                var tail = at < content.Length ? IncompleteTail(part) : 0;
                if (tail == 0 || !Utf8.IsValid(part[..^tail]))
                {
                    valid = false;
                    continue;
                }
                part[^tail..].CopyTo(buffer);
                carry = tail;
            }
            return valid ? new TextKind(new UTF8Encoding(true, true), true) : new TextKind(Windows1252, false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static int IncompleteTail(ReadOnlySpan<byte> part)
    {
        for (var back = 1; back <= Math.Min(3, part.Length); back++)
        {
            var b = part[^back];
            if ((b & 0xC0) == 0x80) continue;
            var needed = b switch { >= 0xF0 => 4, >= 0xE0 => 3, >= 0xC0 => 2, _ => 1 };
            return needed > back ? back : 0;
        }
        return 0;
    }

    private static TextKind? Utf16(FileContent content, Encoding encoding)
    {
        if (content.Length % 2 != 0) return null;
        try
        {
            using var reader = Open(content, encoding);
            var buffer = new char[16 * 1024];
            int read;
            while ((read = reader.Read(buffer)) > 0) if (buffer.AsSpan(0, read).Contains('\0')) return null;
            return new TextKind(encoding, true);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>Liest ohne Rücksicht auf andere Kennzeichen genau in dieser Kodierung.</summary>
    public static StreamReader Open(FileContent content, Encoding encoding)
    {
        var reader = new StreamReader(content.OpenStream(), encoding, false, 32 * 1024);
        if (reader.Peek() == 0xFEFF) reader.Read();
        return reader;
    }
}
