// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IctBaden.Inspection.Worker;

/// <summary>Art einer Nachricht zwischen Server und Hilfsprozess.</summary>
internal enum FrameKind : byte
{
    /// <summary>Server: Auftrag.</summary>
    Start = 1,

    /// <summary>Hilfsprozess: Leseanfrage, Position und Länge.</summary>
    Read = 2,

    /// <summary>Server: gelesene Bytes.</summary>
    Data = 3,

    /// <summary>Server: Lesen gescheitert.</summary>
    Failed = 4,

    /// <summary>Hilfsprozess: Ergebnis; danach endet er.</summary>
    Report = 5,

    /// <summary>Hilfsprozess: Platz auf dem Datenträger, als Zahl mit Vorzeichen. Eine Bitte beantwortet der Server mit <see cref="Data"/> ohne Inhalt, <see cref="Failed"/> oder <see cref="Never"/>, eine Rückgabe gar nicht.</summary>
    Space = 6,

    /// <summary>Server: So viel Platz gibt es für eine Prüfung nie.</summary>
    Never = 7,
}

/// <summary>Auftrag. Er nennt weder Pfad noch Schlüssel.</summary>
internal sealed record StartMessage(string FileName, long Length, InspectionPolicy Policy);

/// <summary>JSON ohne Reflexion, damit der Hilfsprozess schnell startet.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, MaxDepth = 16)]
[JsonSerializable(typeof(StartMessage))]
[JsonSerializable(typeof(InspectionReport))]
internal sealed partial class FrameJson : JsonSerializerContext;

/// <summary>Rahmen: ein Byte Art, vier Byte Länge, Inhalt. Beide Seiten lehnen Überlanges ab, bevor sie Speicher dafür belegen.</summary>
internal static class Frames
{
    /// <summary>Größte Leseanfrage.</summary>
    public const int LargestRead = 1 << 20;

    /// <summary>Größter Auftrag und größtes Ergebnis.</summary>
    public const int LargestMessage = 4 << 20;

    public static async Task WriteAsync(Stream stream, FrameKind kind, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        var head = new byte[5];
        head[0] = (byte)kind;
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(1), content.Length);
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(content, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Kopf der nächsten Nachricht; <c>null</c>, wenn die Gegenseite zu Ende ist.</summary>
    /// <exception cref="InvalidDataException">Unbekannte Art oder zu lang.</exception>
    public static async Task<(FrameKind Kind, int Length)?> ReadHeadAsync(Stream stream, CancellationToken ct)
    {
        var head = new byte[5];
        var read = await stream.ReadAtLeastAsync(head, head.Length, false, ct).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < head.Length) throw new EndOfStreamException();
        var kind = (FrameKind)head[0];
        var length = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(1));
        var largest = kind switch { FrameKind.Start or FrameKind.Report => LargestMessage, FrameKind.Data => LargestRead, FrameKind.Read => 12, FrameKind.Failed or FrameKind.Never => 0, FrameKind.Space => 8, _ => -1 };
        if (length < 0 || length > largest) throw new InvalidDataException("Unzulässige Nachricht.");
        return (kind, length);
    }
}
