// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>ZIP-Einträge, zu denen ClamAV „OK“ sagt, ohne sie geprüft zu haben.</summary>
public sealed class ZipDirectoryTests
{
    internal static byte[] Zip(params (string Name, byte[] Content)[] entries)
    {
        using var packed = new MemoryStream();
        using (var zip = new ZipArchive(packed, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(content);
            }
        }
        return packed.ToArray();
    }

    private static Task<string?> ProblemAsync(byte[] content, long maxEntry = 1000) => ZipDirectory.ProblemAsync(new TestSource(content, 777), maxEntry, default);

    /// <summary>Ändert ein Feld im ersten Eintrag des Verzeichnisses.</summary>
    private static byte[] Patch(byte[] zip, int field, ushort value)
    {
        var at = zip.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(at + field), value);
        return zip;
    }

    [Fact]
    public async Task Gewoehnliche_Dateien_gehen_durch()
    {
        Assert.Null(await ProblemAsync([]));
        Assert.Null(await ProblemAsync("PK kein Archiv"u8.ToArray()));
        Assert.Null(await ProblemAsync(Zip(("a", new byte[1000]), ("b", new byte[5]))));
        // Mehr als ein Lesefenster
        Assert.Null(await ProblemAsync(Zip([.. Enumerable.Range(0, 5000).Select(i => ($"ordner/mit/einem/recht/langen/namen/datei-{i}.txt", new byte[3]))])));
    }

    [Fact]
    public async Task Findet_was_Scanner_uebergehen()
    {
        Assert.Equal(ScannerReasons.EntryTooLarge, await ProblemAsync(Zip(("a", new byte[5]), ("b", new byte[1001]))));
        foreach (ushort method in new ushort[] { 14, 93, 95, 98 }) Assert.Equal(ScannerReasons.ArchiveUnreadable, await ProblemAsync(Patch(Zip(("a", new byte[5])), 10, method)));
        Assert.Equal(ScannerReasons.Encrypted, await ProblemAsync(Patch(Zip(("a", new byte[5])), 8, 1)));
    }

    [Fact]
    public async Task Beschaedigte_Verzeichnisse_sind_nicht_lesbar()
    {
        var zip = Zip(("a", new byte[5]), ("b", new byte[6]));
        for (var cut = 1; cut < zip.Length - 4; cut++) Assert.Equal(ScannerReasons.ArchiveUnreadable, await ProblemAsync(zip[..^cut]));
        Assert.Equal(ScannerReasons.ArchiveUnreadable, await ProblemAsync([.. zip, 0]));
        Assert.Equal(ScannerReasons.ArchiveUnreadable, await ProblemAsync(Patch(zip, 28, 60000)));

        // Zufällige Veränderungen: irgendein Ergebnis, aber nie eine Ausnahme
        var random = new Random(1);
        for (var i = 0; i < 3000; i++)
        {
            var broken = Zip(("a", new byte[5]), ("b", new byte[6]));
            for (var n = 0; n < 4; n++) broken[random.Next(4, broken.Length)] = (byte)random.Next(256);
            await ProblemAsync(broken);
        }
    }
}
