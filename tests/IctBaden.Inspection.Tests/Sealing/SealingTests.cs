// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using IctBaden.Inspection.Sealing;

namespace IctBaden.Inspection.Tests.Sealing;

public sealed class SealingTests : IDisposable
{
    private const int Block = 64 * 1024;
    private const int Stored = Block + 28;
    private readonly string _folder = Directory.CreateTempSubdirectory("windfang-seal-").FullName;
    private readonly byte[] _key = SealedWriter.NewKey();

    public void Dispose() => Directory.Delete(_folder, true);

    private string NewPath() => Path.Combine(_folder, Guid.NewGuid().ToString("N"));

    private static byte[] Bytes(int length) => RandomNumberGenerator.GetBytes(length);

    private string Write(byte[] data)
    {
        var path = NewPath();
        using var writer = SealedWriter.Create(path, _key, "a");
        writer.Append(data);
        var result = writer.Complete();
        Assert.Equal(data.Length, result.Length);
        Assert.Equal(SHA256.HashData(data), result.Sha256);
        return path;
    }

    private static byte[] ReadAll(SealedReader reader)
    {
        using var stream = reader.OpenStream();
        var result = new MemoryStream();
        stream.CopyTo(result);
        return result.ToArray();
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(Block - 1), InlineData(Block), InlineData(Block + 1), InlineData(3 * Block), InlineData(5 * Block + 777)]
    public void WhatGoesInComesOut(int length)
    {
        var data = Bytes(length);
        var path = Write(data);
        using var reader = SealedReader.Open(path, _key, "a");
        Assert.Equal(length, reader.Length);
        Assert.Equal(data, ReadAll(reader));
        Assert.Equal(SHA256.HashData(data), reader.ComputeSha256());
        // Kein Klartext auf der Platte
        if (length > 100) Assert.Equal(-1, File.ReadAllBytes(path).AsSpan().IndexOf(data.AsSpan(0, 32)));
    }

    [Fact]
    public async Task ReadsAtEveryPosition()
    {
        var data = Bytes(4 * Block + 1234);
        using var reader = SealedReader.Open(Write(data), _key, "a");
        var random = new Random(1);
        // Mehrere Leser zugleich dürfen sich nicht stören
        await Parallel.ForEachAsync(Enumerable.Range(0, 400).Select(_ => (random.Next(data.Length + 10), random.Next(1, 3 * Block))).ToList(), async (part, ct) =>
        {
            var (offset, count) = part;
            var buffer = new byte[count];
            var read = await reader.ReadAsync(offset, buffer, ct);
            var expected = offset >= data.Length ? [] : data.AsSpan(offset, Math.Min(count, data.Length - offset)).ToArray();
            Assert.Equal(expected, buffer[..read]);
        });
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(Block - 1), InlineData(Block), InlineData(2 * Block + 5), InlineData(3 * Block)]
    public void ContinuesAtEveryPosition(int position)
    {
        var data = Bytes(3 * Block + 500);
        foreach (var finished in new[] { false, true })
        {
            var path = NewPath();
            using (var writer = SealedWriter.Create(path, _key, "a"))
            {
                writer.Append(data.AsSpan(0, 3 * Block + 100));
                if (finished) writer.Complete();
                else writer.Flush();
            }
            using (var writer = SealedWriter.Resume(path, _key, "a", position))
            {
                Assert.Equal(position, writer.Length);
                writer.Append(data.AsSpan(position));
                Assert.Equal(SHA256.HashData(data), writer.Complete().Sha256);
            }
            using var reader = SealedReader.Open(path, _key, "a");
            Assert.Equal(data, ReadAll(reader));
        }
    }

    [Fact]
    public void SurvivesACrashAtEveryByte()
    {
        var data = Bytes(2 * Block + 300);
        var path = NewPath();
        using (var writer = SealedWriter.Create(path, _key, "a"))
        {
            writer.Append(data);
            writer.Flush();
        }
        var stored = File.ReadAllBytes(path);
        foreach (var cut in new[] { 0, 5, 16, 17, 60, 16 + Stored - 1, 16 + Stored, 16 + Stored + 28, 16 + 2 * Stored, 16 + 2 * Stored + 300, stored.Length - 1, stored.Length })
        {
            File.WriteAllBytes(path, stored[..cut]);
            using (var writer = SealedWriter.Resume(path, _key, "a"))
            {
                Assert.True(writer.Length <= data.Length);
                Assert.True(cut < stored.Length ? writer.Length == Math.Min(2, Math.Max(0, cut - 16) / Stored) * (long)Block : writer.Length == data.Length, $"{cut}: {writer.Length}");
                writer.Append(data.AsSpan((int)writer.Length));
                writer.Complete();
            }
            using var reader = SealedReader.Open(path, _key, "a");
            Assert.Equal(data, ReadAll(reader));
        }
    }

    [Fact]
    public void AnInterruptedUploadCannotBeOpened()
    {
        var path = NewPath();
        using (var writer = SealedWriter.Create(path, _key, "a"))
        {
            writer.Append(Bytes(2 * Block));
            writer.Flush();
        }
        Assert.Throws<SealBrokenException>(() => SealedReader.Open(path, _key, "a"));
    }

    [Fact]
    public void ADamagedBlockIsFoundBeforeSealing()
    {
        var path = NewPath();
        using (var writer = SealedWriter.Create(path, _key, "a"))
        {
            writer.Append(Bytes(3 * Block));
            writer.Flush();
        }
        Flip(path, 16 + 100);
        using var resumed = SealedWriter.Resume(path, _key, "a");
        Assert.Throws<SealBrokenException>(() => resumed.Complete());
    }

    [Fact]
    public void EveryChangeIsNoticed()
    {
        var data = Bytes(3 * Block + 50);
        var original = File.ReadAllBytes(Write(data));
        var random = new Random(2);
        var changes = new Dictionary<string, Func<byte[]>>
        {
            ["gekürzt um ein Byte"] = () => original[..^1],
            ["Endmarke fehlt"] = () => original[..^28],
            ["letzter Block fehlt"] = () => [.. original[..(16 + 3 * Stored)], .. original[^28..]],
            ["mittlerer Block fehlt"] = () => [.. original[..(16 + Stored)], .. original[(16 + 2 * Stored)..]],
            ["Blöcke vertauscht"] = () => [.. original[..16], .. original[(16 + Stored)..(16 + 2 * Stored)], .. original[16..(16 + Stored)], .. original[(16 + 2 * Stored)..]],
            ["Block verdoppelt"] = () => [.. original[..(16 + Stored)], .. original[16..]],
            ["verlängert"] = () => [.. original, 0],
            ["Endmarke verdoppelt"] = () => [.. original, .. original[^28..]],
            ["leer"] = () => [],
            ["nur Kopf"] = () => original[..16],
        };
        for (var i = 0; i < 60; i++)
        {
            var at = i < 44 ? i : random.Next(original.Length);
            changes[$"Bit in Byte {at} ({i})"] = () =>
            {
                var copy = original.ToArray();
                copy[at] ^= (byte)(1 << (i & 7));
                return copy;
            };
        }
        for (var i = 1; i <= 28; i++)
        {
            var at = original.Length - i;
            changes[$"Endmarke Byte {i}"] = () =>
            {
                var copy = original.ToArray();
                copy[at] ^= 1;
                return copy;
            };
        }
        var path = NewPath();
        foreach (var (name, change) in changes)
        {
            File.WriteAllBytes(path, change());
            var thrown = Record.Exception(() =>
            {
                using var reader = SealedReader.Open(path, _key, "a");
                ReadAll(reader);
            });
            Assert.True(thrown is SealBrokenException, $"{name}: {thrown}");
        }
    }

    [Fact]
    public void KeyAndIdBelongToTheFile()
    {
        var path = Write(Bytes(100));
        Assert.Throws<SealBrokenException>(() => SealedReader.Open(path, SealedWriter.NewKey(), "a"));
        Assert.Throws<SealBrokenException>(() => SealedReader.Open(path, _key, "b"));
        Assert.Throws<SealBrokenException>(() => SealedWriter.Resume(path, _key, "a", 101));
        Assert.Throws<IOException>(() => SealedWriter.Create(path, _key, "a"));
    }

    [Fact]
    public void TheSameContentNeverLooksTheSame()
    {
        var data = new byte[Block];
        Assert.NotEqual(File.ReadAllBytes(Write(data))[16..], File.ReadAllBytes(Write(data))[16..]);
    }

    private static void Flip(string path, int at)
    {
        var bytes = File.ReadAllBytes(path);
        bytes[at] ^= 1;
        File.WriteAllBytes(path, bytes);
    }
}
