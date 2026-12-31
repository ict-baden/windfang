// SPDX-License-Identifier: MIT
using System.Text;
using SharpCompress.Compressors.LZMA;

namespace IctBaden.Inspection.Tests;

/// <summary>Ein Verfahren oder Filter in einem 7z.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Encode">Packt und nennt die Eigenschaften, die im Archiv stehen.</param>
internal sealed record SevenZipCoder(byte[] Id, Func<byte[], (byte[] Data, byte[] Properties)> Encode)
{
    public static readonly SevenZipCoder Copy = new([0], data => (data, []));
    public static readonly SevenZipCoder Deflate = new([4, 1, 8], data => (Zip.Deflate(data), []));
    public static readonly SevenZipCoder BZip2 = new([4, 2, 2], data => (Packings.BZip2(data), []));

    public static readonly SevenZipCoder Lzma = new([3, 1, 1], Lzma1);

    /// <summary>Ein Block: Kennbyte, Längen, Eigenschaften, dann Daten wie bei LZMA; dahinter das Ende.</summary>
    public static readonly SevenZipCoder Lzma2 = new([0x21], data =>
    {
        var (packed, properties) = Lzma1(data);
        var (length, size) = (data.Length - 1, packed.Length - 1);
        return ([(byte)(0xE0 | length >> 16), (byte)(length >> 8), (byte)length, (byte)(size >> 8), (byte)size, properties[0], .. packed, 0], [24]);
    });

    public static SevenZipCoder Delta(int distance) => new([3], data => ([.. data.Select((b, i) => (byte)(b - (i < distance ? 0 : data[i - distance])))], [(byte)(distance - 1)]));

    /// <summary>Filter für Programme eines Prozessors. In gewöhnlichem Text finden sie nichts umzurechnen.</summary>
    public static SevenZipCoder Branch(params byte[] id) => new(id, data => (data, []));

    private static (byte[] Data, byte[] Properties) Lzma1(byte[] data)
    {
        var output = new MemoryStream();
        byte[] properties;
        using (var stream = new LzmaStream(new LzmaEncoderProperties(false, 1 << 20), false, output))
        {
            properties = stream.Properties;
            stream.Write(data);
        }
        return (output.ToArray(), properties);
    }
}

/// <summary>Baut 7z-Dateien nach <c>7zFormat.txt</c>: alle Dateien in einem Block, mit jeder Kette von Verfahren.</summary>
internal static class SevenZipForge
{
    /// <param name="files">Dateien, gemeinsam gepackt.</param>
    /// <param name="packedHead">Auch das Verzeichnis ist gepackt, wie es 7-Zip von sich aus macht.</param>
    /// <param name="coders">Verfahren in der Reihenfolge des Packens, also der Filter zuerst. Im Archiv stehen sie wie bei 7-Zip andersherum.</param>
    public static byte[] Of((string Name, byte[] Data)[] files, bool packedHead, params SevenZipCoder[] coders) => Of(files, packedHead, false, coders);

    /// <param name="files">Dateien, gemeinsam gepackt.</param>
    /// <param name="packedHead">Auch das Verzeichnis ist gepackt.</param>
    /// <param name="filterFirst">Der Filter steht auch im Archiv zuerst. Das ist genauso erlaubt.</param>
    /// <param name="coders">Verfahren in der Reihenfolge des Packens.</param>
    public static byte[] Of((string Name, byte[] Data)[] files, bool packedHead, bool filterFirst, params SevenZipCoder[] coders)
    {
        byte[] data = [.. files.SelectMany(f => f.Data)];
        var (chain, sizes) = (new List<byte[]>(), new List<byte[]>());
        foreach (var coder in coders)
        {
            sizes.Add(Number(data.Length));
            (data, var properties) = coder.Encode(data);
            chain.Add([(byte)(coder.Id.Length | (properties.Length > 0 ? 0x20 : 0)), .. coder.Id, .. properties.Length > 0 ? [(byte)properties.Length, .. properties] : Array.Empty<byte>()]);
        }
        if (!filterFirst)
        {
            chain.Reverse();
            sizes.Reverse();
        }
        // Der Eingang des Filters ist der Ausgang des Verfahrens dahinter
        for (var i = 0; i + 1 < coders.Length; i++) chain.Add(filterFirst ? [(byte)i, (byte)(i + 1)] : [(byte)(i + 1), (byte)i]);
        return Finish(files, [data], [(byte)coders.Length, .. chain.SelectMany(c => c)], [.. sizes.SelectMany(z => z)], packedHead);
    }

    /// <summary>BCJ2 teilt in vier Ströme. Ohne Sprungbefehle steht alles im ersten, und der letzte enthält nur den Anfang seines Zählers.</summary>
    public static byte[] Split((string Name, byte[] Data)[] files) =>
        Finish(files, [[.. files.SelectMany(f => f.Data)], [], [], new byte[5]], [1, 0x14, 3, 3, 1, 0x1B, 4, 1, 0, 1, 2, 3], [.. Number(files.Sum(f => f.Data.Length))], false);

    private static byte[] Finish((string Name, byte[] Data)[] files, byte[][] streams, byte[] folder, byte[] sizes, bool packedHead)
    {
        byte[] names = [.. files.SelectMany(f => Encoding.Unicode.GetBytes(f.Name + "\0"))];
        byte[] parts = files.Length == 1 ? [] : [0x0D, .. Number(files.Length), 9, .. files[..^1].SelectMany(f => Number(f.Data.Length))];
        byte[] head =
        [
            1, 4, .. Streams(0, streams, folder, sizes, null), 8, .. parts, 0x0A, 1, .. files.SelectMany(f => BitConverter.GetBytes(Zip.Crc(f.Data))), 0, 0,
            5, .. Number(files.Length), 0x11, .. Number(names.Length + 1), 0, .. names, 0, 0,
        ];
        byte[] body = [.. streams.SelectMany(s => s)];
        if (packedHead)
        {
            var (packed, properties) = SevenZipCoder.Lzma.Encode(head);
            byte[] outer = [0x17, .. Streams(body.Length, [packed], [1, 0x23, 3, 1, 1, 5, .. properties], [.. Number(head.Length)], Zip.Crc(head)), 0];
            body = [.. body, .. packed];
            head = outer;
        }
        byte[] place = [.. BitConverter.GetBytes(body.LongLength), .. BitConverter.GetBytes(head.LongLength), .. BitConverter.GetBytes(Zip.Crc(head))];
        return [.. "7z"u8, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, .. BitConverter.GetBytes(Zip.Crc(place)), .. place, .. body, .. head];
    }

    private static byte[] Streams(long at, byte[][] streams, byte[] folder, byte[] sizes, uint? crc) =>
    [
        6, .. Number(at), .. Number(streams.Length), 9, .. streams.SelectMany(s => Number(s.Length)), 0,
        7, 0x0B, 1, 0, .. folder, 0x0C, .. sizes, .. crc is { } sum ? [0x0A, 1, .. BitConverter.GetBytes(sum)] : Array.Empty<byte>(), 0,
    ];

    private static byte[] Number(long value) => value switch
    {
        < 0x80 => [(byte)value],
        < 0x4000 => [(byte)(0x80 | value >> 8), (byte)value],
        < 0x200000 => [(byte)(0xC0 | value >> 16), (byte)value, (byte)(value >> 8)],
        _ => [0xFF, .. BitConverter.GetBytes(value)],
    };
}
