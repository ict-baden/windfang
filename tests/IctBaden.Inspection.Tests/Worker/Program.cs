// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using IctBaden.Inspection.Worker;

namespace IctBaden.Inspection.Tests.Worker;

/// <summary>
/// Das Testprogramm als Hilfsprozess: <c>dotnet IctBaden.Inspection.Tests.dll inspect-worker</c>, dazu Varianten, die sich danebenbenehmen.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        switch (args.FirstOrDefault())
        {
            case "inspect-worker": return await InspectWorker.RunAsync(input, output, CancellationToken.None);
            case "crash": Environment.FailFast("Absichtlich"); return 1;
            case "exit": return 3;
            case "hang": await Task.Delay(Timeout.Infinite); return 1;
            case "garbage": await output.WriteAsync("Hallo, das ist kein Rahmen."u8.ToArray()); await Task.Delay(Timeout.Infinite); return 1;
            // Kündigt ein Ergebnis von 2 GB an
            case "huge": await Frame(output, 5, [], int.MaxValue); await Task.Delay(Timeout.Infinite); return 1;
            case "outside": await Frame(output, 2, [255, 255, 255, 255, 255, 255, 255, 127, 16, 0, 0, 0]); await Task.Delay(Timeout.Infinite); return 1;
            // Behauptet „erlaubt“ trotz eines sperrenden Befundes
            case "lie":
                await StartAsync();
                await Frame(output, 5, """{"verdict":0,"typeId":"csv","findings":[{"id":"archive.crc","verdict":3,"path":"","values":{}}],"complete":true,"rulesVersion":"x"}"""u8.ToArray());
                return 0;
            case "worse":
                await StartAsync();
                await Frame(output, 5, """{"verdict":3,"typeId":"csv","findings":[],"complete":true,"rulesVersion":"x"}"""u8.ToArray());
                return 0;
            // Bietet den Scannern etwas an und benimmt sich dann daneben
            case "unpacked-huge": return await OfferAsync(long.MaxValue, null);
            case "unpacked-empty": return await OfferAsync(0, null);
            case "unpacked-one": return await OfferAsync(1, null);
            case "unpacked-silent": return await OfferAsync(1000, null);
            case "unpacked-garbage": return await OfferAsync(1000, () => Frame(output, 10, new byte[1001]));
            case "unpacked-gone": return await OfferAsync(1000, () => { Environment.Exit(0); return Task.CompletedTask; });
            // Verrät im Typ, was der Prozess an Umgebung sieht
            case "environment":
                await StartAsync();
                var names = string.Join(",", Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("WINDFANG", StringComparison.OrdinalIgnoreCase) || k == "TMPDIR"));
                await Frame(output, 5, System.Text.Encoding.UTF8.GetBytes($$"""{"verdict":0,"typeId":"{{names}}","findings":[],"complete":true,"rulesVersion":"x"}"""));
                return 0;
            // Ein Scanner als Programm: scan <Datei> <utf8|utf16>, mit Zeilenenden wie unter Windows
            case "scan":
                if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("WINDFANG", StringComparison.OrdinalIgnoreCase))) return 9;
                var found = (await File.ReadAllTextAsync(args[1])).Contains(Scanners.Detection.Marker, StringComparison.Ordinal);
                var encoding = args[2] == "utf16" ? System.Text.Encoding.Unicode : System.Text.Encoding.UTF8;
                await output.WriteAsync(encoding.GetBytes($"Nachbau 1.0\r\n{args[1]}: {(found ? "Test.Fund FOUND" : "OK")}\r\nEnde\r\n"));
                return found ? 1 : 0;
            case "native":
                // Speicher außerhalb der Laufzeit, den DOTNET_GCHeapHardLimit nicht sieht
                unsafe
                {
                    for (var i = 0; i < 64; i++) System.Runtime.InteropServices.NativeMemory.Fill(System.Runtime.InteropServices.NativeMemory.Alloc(32 << 20), 32 << 20, 1);
                }
                await Task.Delay(Timeout.Infinite);
                return 1;
            default: return 2;
        }
    }

    /// <summary>Kündigt etwas Ausgepacktes an und wartet, bis der Server danach fragt.</summary>
    private static async Task<int> OfferAsync(long length, Func<Task>? answer)
    {
        await StartAsync();
        await Frame(Console.OpenStandardOutput(), 8, BitConverter.GetBytes(length));
        if (answer is not null)
        {
            await Console.OpenStandardInput().ReadExactlyAsync(new byte[17]);
            await answer();
        }
        await Task.Delay(Timeout.Infinite);
        return 1;
    }

    /// <summary>Wartet wie der echte Hilfsprozess auf den Auftrag. Wer vorher endet, gilt zu Recht als abgestürzt.</summary>
    private static async Task StartAsync()
    {
        var input = Console.OpenStandardInput();
        var head = new byte[5];
        await input.ReadExactlyAsync(head);
        await input.ReadExactlyAsync(new byte[BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(1))]);
    }

    private static async Task Frame(Stream output, byte kind, byte[] content, int? length = null)
    {
        var head = new byte[5];
        head[0] = kind;
        BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(1), length ?? content.Length);
        await output.WriteAsync(head);
        await output.WriteAsync(content);
        await output.FlushAsync();
    }
}
