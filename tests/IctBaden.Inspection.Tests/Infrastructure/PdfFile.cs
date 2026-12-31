// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Baut PDF-Dateien mit richtigem Verzeichnis, und auf Wunsch mit einem falschen.</summary>
internal static class PdfFile
{
    /// <summary>Ein Katalog als Objekt 1, dazu diese Stücke der Reihe nach. Beginnt eines mit „Nummer 0 obj“, steht es im Verzeichnis.</summary>
    public static byte[] Of(params byte[][] objects) => With(null, objects);

    /// <param name="hidden">Text, auf dessen erste Fundstelle das Verzeichnis als Objekt 9 zeigt.</param>
    /// <param name="objects">Stücke.</param>
    public static byte[] With(string? hidden, params byte[][] objects)
    {
        var stream = new MemoryStream();
        var entries = new SortedDictionary<int, long>();
        stream.Write("%PDF-1.7\n%\xE2\xE3\n"u8);
        foreach (var part in (byte[][])["1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj"u8.ToArray(), .. objects])
        {
            var start = Encoding.Latin1.GetString(part, 0, Math.Min(part.Length, 20)).Split(' ');
            if (start.Length > 2 && int.TryParse(start[0], out var number) && start[2].StartsWith("obj", StringComparison.Ordinal)) entries.TryAdd(number, stream.Length);
            stream.Write(part);
            stream.Write("\n"u8);
        }
        if (hidden is not null) entries[9] = stream.ToArray().AsSpan().IndexOf(Encoding.Latin1.GetBytes(hidden));
        var table = stream.Length;
        stream.Write("xref\n0 1\n0000000000 65535 f \n"u8);
        foreach (var (number, offset) in entries) stream.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{number} 1\n{offset:D10} 00000 n \n")));
        stream.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"trailer\n<</Size 20/Root 1 0 R>>\nstartxref\n{table}\n%%EOF\n")));
        return stream.ToArray();
    }

    /// <summary>Verzeichnis als Datenstrom: je Zeile Art, Stelle (4 Byte) und Platz; die Objekte selbst stehen in <paramref name="objects"/>.</summary>
    /// <param name="rows">Nummer, Art und Stelle oder Sammlung. Stelle -1: dort, wo das Objekt dieser Nummer beginnt.</param>
    /// <param name="objects">Stücke.</param>
    /// <param name="predictor">Zeilen nach PNG vorhergesagt, wie es üblich ist.</param>
    public static byte[] Packed((int Number, byte Kind, int Place)[] rows, byte[][] objects, bool predictor = false)
    {
        var stream = new MemoryStream();
        var starts = new Dictionary<int, long>();
        stream.Write("%PDF-1.7\n"u8);
        foreach (var part in objects)
        {
            starts[int.Parse(Encoding.Latin1.GetString(part, 0, part.AsSpan().IndexOf((byte)' ')), CultureInfo.InvariantCulture)] = stream.Length;
            stream.Write(part);
            stream.Write("\n"u8);
        }
        var table = stream.Length;
        var data = new MemoryStream();
        var above = new byte[6];
        foreach (var (number, kind, place) in rows)
        {
            var offset = place < 0 ? (int)starts[number] : place;
            byte[] row = [kind, (byte)(offset >> 24), (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, 0];
            if (predictor) data.WriteByte(2);
            for (var i = 0; i < row.Length; i++) data.WriteByte((byte)(row[i] - (predictor ? above[i] : 0)));
            above = row;
        }
        var index = string.Join(' ', rows.Select(r => $"{r.Number} 1"));
        stream.Write(Stream(50, $"/Type/XRef/W[1 4 1]/Size 60/Root 1 0 R/Index[{index}]/Filter/FlateDecode" + (predictor ? "/DecodeParms<</Predictor 12/Columns 6>>" : ""), Flate(data.ToArray())));
        stream.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"\nstartxref\n{table}\n%%EOF\n")));
        return stream.ToArray();
    }

    /// <summary>Objekt mit Datenstrom; ohne <paramref name="length"/> steht dessen Länge in Objekt 99, das niemand schreibt.</summary>
    public static byte[] Stream(int number, string dictionary, byte[] data, bool length = true) =>
        [.. Encoding.Latin1.GetBytes($"{number} 0 obj\n<<{dictionary}{(length ? $"/Length {data.Length}" : "/Length 99 0 R")}>>\nstream\n"), .. data, .. "\nendstream\nendobj"u8];

    public static byte[] Flate(byte[] data)
    {
        var stream = new MemoryStream();
        using (var zlib = new ZLibStream(stream, CompressionLevel.Optimal, true)) zlib.Write(data);
        return stream.ToArray();
    }
}
