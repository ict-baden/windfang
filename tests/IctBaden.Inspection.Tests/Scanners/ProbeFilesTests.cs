// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Security.Cryptography;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Die Probendateien selbst.</summary>
public sealed class ProbeFilesTests
{
    // Bekannte Prüfsumme der 68 Byte langen Testdatei
    private const string EicarSha256 = "275A021BBFB6489E54D471899F7DB9D1663FC695EC2FE2A2C4538AABF651FD0F";

    [Fact]
    public void Die_Testdatei_stimmt_und_steht_nirgends_im_Klartext()
    {
        var eicar = ProbeFiles.Eicar();
        Assert.Equal(EicarSha256, Convert.ToHexString(SHA256.HashData(eicar)));
        foreach (var assembly in new[] { typeof(ProbeFiles).Assembly, typeof(ProbeFilesTests).Assembly })
        {
            var program = File.ReadAllBytes(assembly.Location);
            // Auch kein Stück davon, weder als Bytes noch als Text im Programm
            for (var at = 0; at + 16 <= eicar.Length; at += 8)
            {
                var part = eicar.AsSpan(at, 16);
                Assert.True(program.AsSpan().IndexOf(part) < 0);
                Assert.True(program.AsSpan().IndexOf(System.Text.Encoding.Unicode.GetBytes(System.Text.Encoding.ASCII.GetString(part))) < 0);
            }
        }
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1 << 20)]
    [InlineData((5 << 20) + 12345)]
    [InlineData(uint.MaxValue - 1L)]
    [InlineData((long)uint.MaxValue)]
    [InlineData(6_000_000_123)]
    public async Task Die_Grenzprobe_ist_ein_gueltiges_ZIP_in_genau_der_Groesse(long length)
    {
        var probe = ProbeFiles.Limit(length);
        Assert.Equal(length, probe.Length);
        using var zip = new ZipArchive(new SourceStream(probe));
        Assert.Equal(2, zip.Entries.Count);
        Assert.All(zip.Entries, e => Assert.Equal(e.Length, e.CompressedLength));
        Assert.InRange(zip.Entries[0].Length, length - 600, length);

        using var last = new MemoryStream();
        await using (var stream = zip.Entries[1].Open()) await stream.CopyToAsync(last);
        Assert.Equal(EicarSha256, Convert.ToHexString(SHA256.HashData(last.ToArray())));

        // Der Füller im Kleinen ganz, sonst genügt die Rechnung aus dem nächsten Test
        if (length < 100 << 20)
        {
            using var filler = new MemoryStream();
            await using (var stream = zip.Entries[0].Open()) await stream.CopyToAsync(filler);
            Assert.Equal(zip.Entries[0].Crc32, Crc32.Of(filler.ToArray()));
        }
        Assert.Null(await ZipDirectory.ProblemAsync(probe, length, default));
        Assert.Equal(ScannerReasons.EntryTooLarge, await ZipDirectory.ProblemAsync(probe, length / 2, default));
    }

    [Fact]
    public void Die_hochgerechnete_Pruefsumme_stimmt()
    {
        Assert.Equal(0xCBF43926u, Crc32.Of("123456789"u8));
        var block = RandomNumberGenerator.GetBytes(1000);
        foreach (var length in new[] { 0, 1, 999, 1000, 1001, 7000, 12345 })
        {
            var whole = Enumerable.Range(0, length).Select(i => block[i % block.Length]).ToArray();
            Assert.Equal(Crc32.Of(whole), Crc32.Repeat(block, length));
        }
    }
}
