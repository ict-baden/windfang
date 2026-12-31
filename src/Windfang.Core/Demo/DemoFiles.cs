// SPDX-License-Identifier: MIT
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Windfang.Core.Demo;

/// <summary>
/// Inhalte der Beispieldateien. Sie entstehen zur Laufzeit und sind echt: Tabellen, die sich öffnen lassen, PDF mit Text, Firmware mit richtigen Zeilenprüfsummen. So urteilt über sie dieselbe
/// Prüfung wie über jede andere Datei. Schadsoftware ist nicht dabei, auch keine Testdatei: Der Fund ist die harmlose Marke, die nur der Demo-Scanner kennt.
/// </summary>
internal static class DemoFiles
{
    /// <summary>Text, den nur der Demo-Scanner als Fund meldet (docs/scanners.md).</summary>
    public const string ScannerMark = "WINDFANG-DEMO-FUND";

    /// <summary>Rezeptur: eine Zeile je Zutat und Produkt.</summary>
    public static byte[] Recipe(string[] columns, string[] products, string[] ingredients, int seed)
    {
        var random = new Random(seed);
        var text = new StringBuilder().AppendJoin(';', columns).Append("\r\n");
        foreach (var product in products)
        {
            foreach (var ingredient in ingredients) text.Append(CultureInfo.InvariantCulture, $"{product};{ingredient};{random.Next(20, 9000) / 10.0:0.0};{random.Next(4, 21)}\r\n");
        }
        return WithMark(text);
    }

    /// <summary>Rezeptur, in der jemand Formeln stehen ließ: ein Hinweis, keine Sperre.</summary>
    public static byte[] RecipeWithFormulas(string[] columns, string[] products, string[] ingredients, int seed)
    {
        var text = new StringBuilder(Encoding.UTF8.GetString(Recipe(columns, products, ingredients, seed))[1..]);
        text.Append(CultureInfo.InvariantCulture, $"{products[0]};{ingredients[0]};=C2*1.05;12\r\n{products[0]};{ingredients[1]};=C3*1.05;12\r\n");
        return WithMark(text);
    }

    /// <summary>Parameter einer Linie.</summary>
    public static byte[] Parameters(int seed)
    {
        var random = new Random(seed);
        return Encoding.UTF8.GetBytes(WindfangJson.Write(new
        {
            line = 2, valid = true, speed = random.Next(180, 260) * 100, fillVolume = 500, tolerance = 1.5, temperature = random.Next(30, 90) / 10.0, steps = Enumerable.Range(1, 8).Select(n => new { step = n, seconds = random.Next(5, 90), valve = "V" + random.Next(10, 60) }),
        }));
    }

    /// <summary>Ablauf eines Reinigungsprogramms.</summary>
    public static byte[] Program(int seed)
    {
        var random = new Random(seed);
        var text = new StringBuilder("<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<program number=\"4\">\n");
        for (var step = 1; step <= 14; step++) text.Append(CultureInfo.InvariantCulture, $"  <step number=\"{step}\" medium=\"{(step % 3 == 0 ? "NaOH" : "H2O")}\" temperature=\"{random.Next(20, 85)}\" seconds=\"{random.Next(30, 600)}\" />\n");
        return Encoding.UTF8.GetBytes(text.Append("</program>\n").ToString());
    }

    /// <summary>Messreihe, eine Zeile je Minute.</summary>
    public static byte[] Measurements(string[] columns, DateTimeOffset start, int rows, int seed)
    {
        var random = new Random(seed);
        var (pressure, temperature) = (3.2, 6.5);
        var text = new StringBuilder().AppendJoin(';', columns).Append("\r\n");
        for (var i = 0; i < rows; i++)
        {
            pressure += (random.NextDouble() - 0.5) / 20;
            temperature += (random.NextDouble() - 0.5) / 15;
            text.Append(CultureInfo.InvariantCulture, $"{start.AddMinutes(i):yyyy-MM-dd HH:mm};{pressure:0.00};{temperature:0.0};{random.Next(20_000, 24_000)}\r\n");
        }
        return WithMark(text);
    }

    /// <summary>Gewöhnliches ZIP.</summary>
    public static byte[] Zip(DateTimeOffset at, params (string Name, byte[] Content)[] files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in files)
            {
                var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
                entry.LastWriteTime = at;
                using var stream = entry.Open();
                stream.Write(content);
            }
        }
        return buffer.ToArray();
    }

    /// <summary>ZIP, dessen Einträge als verschlüsselt gekennzeichnet sind. Was darin steht, weiß niemand: Es sind Zufallswerte.</summary>
    public static byte[] LockedZip(DateTimeOffset at, string name, int size, int seed)
    {
        var random = new Random(seed);
        var secret = new byte[size + 12];
        random.NextBytes(secret);
        var (raw, crc) = (Encoding.ASCII.GetBytes(name), (uint)random.NextInt64(uint.MaxValue));
        var (time, date) = ((ushort)(at.Hour << 11 | at.Minute << 5), (ushort)(at.Year - 1980 << 9 | at.Month << 5 | at.Day));
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(0x04034B50u);
        Common();
        writer.Write((ushort)0);
        writer.Write(raw);
        writer.Write(secret);
        var directory = (uint)buffer.Position;
        writer.Write(0x02014B50u);
        writer.Write((ushort)20);
        Common();
        writer.Write(new byte[16]); // Zusatzfeld, Kommentar, Datenträger, Attribute, Stelle des Eintrags
        writer.Write(raw);
        var length = (uint)buffer.Position - directory;
        writer.Write(0x06054B50u);
        writer.Write(0u);
        writer.Write((ushort)1);
        writer.Write((ushort)1);
        writer.Write(length);
        writer.Write(directory);
        writer.Write((ushort)0);
        return buffer.ToArray();

        void Common()
        {
            writer.Write((ushort)20);
            writer.Write((ushort)1); // verschlüsselt
            writer.Write((ushort)0); // ungepackt
            writer.Write(time);
            writer.Write(date);
            writer.Write(crc);
            writer.Write((uint)secret.Length);
            writer.Write((uint)size);
            writer.Write((ushort)raw.Length);
        }
    }

    /// <summary>Einseitiges PDF mit Überschrift und Absätzen. Zeichen außerhalb von Latin-1 kann die eingebaute Schrift nicht; solche Texte stehen dann in der englischen Fassung.</summary>
    public static byte[] Pdf(string title, IEnumerable<string> lines)
    {
        var page = new StringBuilder("BT /F1 20 Tf 60 770 Td (" + Escape(title) + ") Tj /F1 11 Tf 0 -36 Td 16 TL ");
        foreach (var line in lines) page.Append('(').Append(Escape(line)).Append(") Tj T* ");
        page.Append("ET");
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>",
            $"<< /Length {Encoding.Latin1.GetByteCount(page.ToString())} >>\nstream\n{page}\nendstream", "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
        ];
        var text = new StringBuilder("%PDF-1.4\n%\u00E2\u00E3\u00CF\u00D3\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            offsets.Add(text.Length);
            text.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var table = text.Length;
        text.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets) text.Append(CultureInfo.InvariantCulture, $"{offset:0000000000} 00000 n \n");
        return Encoding.Latin1.GetBytes(text.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n").ToString());

        static string Escape(string s) => string.Concat(Plain(s).Select(c => c is '(' or ')' or '\\' ? "\\" + c : c > 255 ? "-" : c.ToString()));
    }

    /// <summary>Passt der Text in die eingebaute Schrift eines PDF?</summary>
    public static bool FitsPdf(string text) => Plain(text).All(c => c <= 255);

    /// <summary>Typografische Zeichen, für die es in Latin-1 ein einfaches gibt.</summary>
    private static string Plain(string text) => text.Replace('’', '\'').Replace('–', '-').Replace('„', '"').Replace('“', '"').Replace('”', '"').Replace('→', '>');

    /// <summary>Firmware als Intel HEX mit richtigen Prüfsummen je Zeile.</summary>
    public static byte[] Firmware(int kilobytes, int seed)
    {
        var random = new Random(seed);
        var data = new byte[16];
        var text = new StringBuilder();
        for (var block = 0; block < Math.Min(kilobytes, 64) * 64; block++)
        {
            random.NextBytes(data);
            Line(block * 16, 0, data);
        }
        Line(0, 1, []);
        return Encoding.ASCII.GetBytes(text.ToString());

        void Line(int address, byte kind, ReadOnlySpan<byte> bytes)
        {
            byte[] line = [(byte)bytes.Length, (byte)(address >> 8), (byte)address, kind, .. bytes];
            text.Append(':').Append(Convert.ToHexString(line)).Append(((byte)-line.Sum(b => b)).ToString("X2", CultureInfo.InvariantCulture)).Append("\r\n");
        }
    }

    /// <summary>Kopf eines Windows-Programms ohne ausführbaren Inhalt: genug, um als Programm erkannt zu werden, zu wenig, um zu laufen.</summary>
    public static byte[] ProgramHeader()
    {
        var bytes = new byte[2048];
        "MZ"u8.CopyTo(bytes);
        BitConverter.TryWriteBytes(bytes.AsSpan(0x3C), 0x80);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        BitConverter.TryWriteBytes(bytes.AsSpan(0x84), (ushort)0x8664);
        BitConverter.TryWriteBytes(bytes.AsSpan(0x94), (ushort)0xF0);
        BitConverter.TryWriteBytes(bytes.AsSpan(0x98), (ushort)0x20B);
        return bytes;
    }

    /// <summary>Textdatei mit der Marke des Demo-Scanners.</summary>
    public static byte[] Marked(string text) => Encoding.UTF8.GetBytes(text + "\r\n\r\n" + ScannerMark + "\r\n");

    /// <summary>Text.</summary>
    public static byte[] Text(string text) => Encoding.UTF8.GetBytes(text + "\r\n");

    /// <summary>UTF-8 mit Kennzeichen, damit eine Tabellenkalkulation Umlaute und chinesische Zeichen erkennt.</summary>
    private static byte[] WithMark(StringBuilder text) => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text.ToString())];
}
