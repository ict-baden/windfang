// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Schreibt einen OLE-Behälter mit Sektoren zu 512 Byte. Kleine Ströme liegen wie vorgeschrieben im gemeinsamen kleinen Strom.</summary>
internal static class Ole
{
    private const uint End = 0xFFFFFFFE;
    private const uint Free = 0xFFFFFFFF;

    /// <summary>Einträge ohne Daten sind Ordner; „Ordner/Name“ liegt in einem davor genannten. Ein „?“ vorn hängt den Eintrag nirgends ein.</summary>
    public static byte[] Of(Guid root, params (string Name, byte[]? Data)[] entries)
    {
        var sectors = new List<byte[]>();
        var table = new List<uint>();
        var mini = new MemoryStream();
        var miniTable = new List<uint>();
        var directory = new MemoryStream();
        directory.Write(new byte[128]);
        foreach (var (name, data) in entries)
        {
            var start = End;
            if (data is { Length: >= 4096 }) start = Store(data);
            else if (data is { Length: > 0 })
            {
                start = (uint)miniTable.Count;
                var count = (data.Length + 63) / 64;
                for (var i = 0; i < count; i++) miniTable.Add(i == count - 1 ? End : start + (uint)i + 1);
                mini.Write(data);
                mini.Write(new byte[count * 64 - data.Length]);
            }
            directory.Write(Entry(name[(name.LastIndexOfAny(['/', '?']) + 1)..], data is null ? (byte)1 : (byte)2, start, data?.Length ?? 0, default));
        }
        var miniStart = mini.Length > 0 ? Store(mini.ToArray()) : End;
        Entry("Root Entry", 5, miniStart, mini.Length, root).CopyTo(directory.GetBuffer().AsSpan());
        Link(directory.GetBuffer(), [.. entries.Select(e => e.Name)]);
        var miniTableStart = miniTable.Count > 0 ? Store([.. miniTable.Concat(Enumerable.Repeat(Free, 128)).Take((miniTable.Count + 127) / 128 * 128).SelectMany(BitConverter.GetBytes)]) : End;
        var directoryStart = Store(directory.ToArray());
        var tableSectors = (sectors.Count + 126) / 127;
        var tableStart = sectors.Count;
        for (var i = 0; i < tableSectors; i++) table.Add(0xFFFFFFFD);
        while (table.Count % 128 != 0) table.Add(Free);

        var head = new byte[512];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(head, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(24), 0x3E);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(26), 3);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(28), 0xFFFE);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(30), 9);
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(32), 6);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(44), tableSectors);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(48), directoryStart);
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(56), 4096);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(60), miniTableStart);
        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(68), End);
        for (var i = 0; i < 109; i++) BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(76 + 4 * i), i < tableSectors ? (uint)(tableStart + i) : Free);
        return [.. head, .. sectors.SelectMany(s => s), .. table.SelectMany(BitConverter.GetBytes)];

        uint Store(byte[] data)
        {
            var start = (uint)sectors.Count;
            var count = (data.Length + 511) / 512;
            for (var i = 0; i < count; i++)
            {
                var sector = new byte[512];
                data.AsSpan(i * 512, Math.Min(512, data.Length - i * 512)).CopyTo(sector);
                sectors.Add(sector);
                table.Add(i == count - 1 ? End : start + (uint)i + 1);
            }
            return start;
        }
    }

    /// <summary>Baut den Baum: jeder Ordner zeigt auf sein erstes Kind, jedes Kind rechts auf das nächste.</summary>
    private static void Link(byte[] directory, string[] names)
    {
        foreach (var folder in names.Prepend("").Distinct())
        {
            var at = folder.Length == 0 ? 0 : Array.IndexOf(names, folder) + 1;
            var field = 76;
            for (var i = 0; i < names.Length; i++)
            {
                var slash = names[i].LastIndexOf('/');
                if (names[i].StartsWith('?') || (slash < 0 ? "" : names[i][..slash]) != folder) continue;
                BinaryPrimitives.WriteInt32LittleEndian(directory.AsSpan(at * 128 + field), i + 1);
                (at, field) = (i + 1, 72);
            }
        }
    }

    private static byte[] Entry(string name, byte kind, uint start, long length, Guid id)
    {
        var entry = new byte[128];
        Encoding.Unicode.GetBytes(name).CopyTo(entry, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(entry.AsSpan(64), (ushort)(name.Length * 2 + 2));
        entry[66] = kind;
        entry[67] = 1;
        for (var i = 68; i < 80; i++) entry[i] = 0xFF;
        id.TryWriteBytes(entry.AsSpan(80));
        BinaryPrimitives.WriteUInt32LittleEndian(entry.AsSpan(116), start);
        BinaryPrimitives.WriteInt64LittleEndian(entry.AsSpan(120), length);
        return entry;
    }

    /// <summary>„Ole10Native“ des Objektpaketierers.</summary>
    public static byte[] Native(string name, byte[] file)
    {
        var body = new MemoryStream();
        body.Write([2, 0]);
        body.Write(Encoding.Latin1.GetBytes(name + "\0C:\\quelle\\" + name + "\0"));
        body.Write([0, 0, 3, 0]);
        var path = Encoding.Latin1.GetBytes("C:\\temp\\" + name + "\0");
        body.Write(BitConverter.GetBytes(path.Length));
        body.Write(path);
        body.Write(BitConverter.GetBytes(file.Length));
        body.Write(file);
        return [.. BitConverter.GetBytes((int)body.Length), .. body.ToArray()];
    }

    /// <summary>Sätze einer alten Arbeitsmappe.</summary>
    public static byte[] Workbook(params (ushort Id, byte[] Data)[] records)
    {
        var stream = new MemoryStream();
        foreach (var (id, data) in ((ushort Id, byte[] Data)[])[(0x0809, [0, 6, 5, 0, 0, 0, 0, 0]), .. records, (0x000A, [])])
        {
            stream.Write(BitConverter.GetBytes(id));
            stream.Write(BitConverter.GetBytes((ushort)data.Length));
            stream.Write(data);
        }
        return stream.ToArray();
    }

    /// <summary>Dokument von Word 6: Der Text steht an einem Stück, eine Tabelle gibt es nicht.</summary>
    public static byte[] WordStream(bool encrypted, string text)
    {
        var data = new byte[5000];
        BinaryPrimitives.WriteUInt16LittleEndian(data, 0xA5DC);
        data[2] = 101;
        data[11] = encrypted ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x18), 1000);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x1C), 1000 + text.Length);
        Encoding.Latin1.GetBytes(text).CopyTo(data, 1000);
        return data;
    }

    /// <summary>Dokument von Word 97 bis 2003. Jedes Stück liegt woanders, abwechselnd mit einem und zwei Byte je Zeichen; in der Datei steht das letzte zuerst.</summary>
    public static (string Name, byte[]? Data)[] Word97(string? template, params string[] pieces)
    {
        var data = new byte[4000 + 4 * pieces.Sum(p => p.Length + 10)];
        BinaryPrimitives.WriteUInt16LittleEndian(data, 0xA5EC);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(2), 0xC1);
        data[11] = 2; // 1Table
        data[32] = 14;
        data[62] = 22;
        data[152] = 0x5D;
        var (at, place) = (0, data.Length);
        var (places, list) = (new MemoryStream(), new MemoryStream());
        places.Write(BitConverter.GetBytes(0));
        for (var i = 0; i < pieces.Length; i++)
        {
            var wide = i % 2 == 1;
            var bytes = (wide ? Encoding.Unicode : Encoding.Latin1).GetBytes(pieces[i]);
            place = (place - bytes.Length - 8) & ~1;
            bytes.CopyTo(data, place);
            places.Write(BitConverter.GetBytes(at += pieces[i].Length));
            list.Write([0, 0, .. BitConverter.GetBytes(wide ? (uint)place : (uint)place * 2 | 0x40000000), 0, 0]);
        }
        byte[] table = [2, .. BitConverter.GetBytes((int)(places.Length + list.Length)), .. places.ToArray(), .. list.ToArray()];
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(418), 0);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(422), table.Length);
        if (template is not null)
        {
            byte[] names = [0xFF, 0xFF, 2, 0, 0, 0, 0, 0, .. BitConverter.GetBytes((ushort)template.Length), .. Encoding.Unicode.GetBytes(template)];
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(410), table.Length);
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(414), names.Length);
            table = [.. table, .. names];
        }
        return [("WordDocument", data), ("1Table", table)];
    }
}
