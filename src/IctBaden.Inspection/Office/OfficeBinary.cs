// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Office;

/// <summary>Binäre Bestandteile, die in Dokumenten üblich sind und von sich aus nichts tun. Erkannt wird jeder an seinem Aufbau, wo er einen hat; der angekündigte Typ allein genügt nicht.</summary>
internal static class OfficeBinary
{
    /// <summary>Druckereinstellungen sind ein Block des Druckertreibers ohne festen Aufbau; größer sind sie nie.</summary>
    private const int LargestPrinterSettings = 1 << 20;

    /// <summary>Gehört dieser Teil zu den bekannten harmlosen?</summary>
    /// <param name="content">Inhalt.</param>
    /// <param name="type">Inhaltstyp, klein geschrieben; leer, wenn keiner angegeben ist.</param>
    public static bool IsHarmless(FileContent content, string type)
    {
        Span<byte> buffer = stackalloc byte[96];
        var head = buffer[..content.ReadUpTo(0, buffer)];
        return IsMetafile(head, content.Length) || IsMedia(head, type) || IsFont(head, content.Length)
            || type.EndsWith(".printersettings", StringComparison.Ordinal) && content.Length <= LargestPrinterSettings
            || type.EndsWith(".digital-signature-certificate", StringComparison.Ordinal) && IsCertificate(head, content.Length);
    }

    /// <summary>EMF, WMF, das Bildformat von LibreOffice und JPEG XR.</summary>
    private static bool IsMetafile(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 18) return false;
        if (head.Length >= 52 && BinaryPrimitives.ReadUInt32LittleEndian(head) == 1 && head[40..44].SequenceEqual(" EMF"u8)) return BinaryPrimitives.ReadUInt32LittleEndian(head[48..]) <= length;
        if (head.StartsWith((ReadOnlySpan<byte>)[0xD7, 0xCD, 0xC6, 0x9A]) || head.StartsWith("VCLMTF"u8) || head.StartsWith((ReadOnlySpan<byte>)[(byte)'I', (byte)'I', 0xBC])) return true;
        // Kopf ohne Rahmen: Art, neun Wörter Kopf, Fassung 1 oder 3, Länge in Wörtern
        return BinaryPrimitives.ReadUInt16LittleEndian(head) is 1 or 2 && BinaryPrimitives.ReadUInt16LittleEndian(head[2..]) == 9 && BinaryPrimitives.ReadUInt16LittleEndian(head[4..]) is 0x0100 or 0x0300
            && BinaryPrimitives.ReadUInt32LittleEndian(head[6..]) * 2L <= length + 2;
    }

    private static bool IsMedia(ReadOnlySpan<byte> head, string type)
    {
        if (head.Length < 12) return false;
        var kind = head[8..12];
        return head[4..8].SequenceEqual("ftyp"u8) || head.StartsWith("RIFF"u8) && (kind.SequenceEqual("WAVE"u8) || kind.SequenceEqual("AVI "u8)) || head.StartsWith("ID3"u8) || head.StartsWith("OggS"u8)
            || head.StartsWith("fLaC"u8) || head.StartsWith("MThd"u8) || head.StartsWith((ReadOnlySpan<byte>)[0x1A, 0x45, 0xDF, 0xA3]) || head.StartsWith((ReadOnlySpan<byte>)[0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11])
            || head[0] == 0xFF && (head[1] & 0xE6) == 0xE2 && type.StartsWith("audio/", StringComparison.Ordinal); // MP3 ohne Kopf: Die Kennung ist zu kurz, um allein zu zählen
    }

    /// <summary>Schriften: offen, für PowerPoint verpackt (EOT) oder wie in Word mit einem Schlüssel über den ersten 32 Byte.</summary>
    private static bool IsFont(ReadOnlySpan<byte> head, long length)
    {
        if (head.Length < 76) return false;
        if (head.StartsWith("wOFF"u8) || head.StartsWith("wOF2"u8)) return true;
        if (head[34] == 0x4C && head[35] == 0x50 && BinaryPrimitives.ReadUInt32LittleEndian(head) == length) return true;
        // Tabellenverzeichnis: je 16 Byte Kürzel, Prüfsumme, Stelle, Länge. Ab dem dritten Eintrag liegt es hinter dem verschleierten Teil
        for (var at = 44; at <= 60; at += 16)
        {
            foreach (var letter in head.Slice(at, 4)) if (letter is < 0x20 or > 0x7E) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(head[(at + 8)..]) + (long)BinaryPrimitives.ReadUInt32BigEndian(head[(at + 12)..]) > length) return false;
        }
        return true;
    }

    private static bool IsCertificate(ReadOnlySpan<byte> head, long length) => head.Length > 4 && head[0] == 0x30 && head[1] == 0x82 && BinaryPrimitives.ReadUInt16BigEndian(head[2..]) + 4 == length;
}
