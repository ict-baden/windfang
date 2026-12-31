// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Shipments;
using Xunit.Abstractions;

namespace Windfang.Tests.Inspection;

/// <summary>
/// Der ganze Prüfablauf gegen ein echtes ClamAV auf diesem Rechner. Läuft nur mit <c>WINDFANG_TEST_CLAMD</c> (Adresse eines <c>clamd</c> mit der Vorgabe aus <c>packaging/clamav</c>),
/// siehe docs/scanners.md.
/// </summary>
public sealed class RealClamAvFlowTests(ITestOutputHelper output)
{
    [ClamdFact]
    public async Task Nothing_harmful_becomes_available_and_a_harmless_file_does()
    {
        await using var s = await InspectionServer.StartRealAsync(ClamdFactAttribute.Address!, new RouteInput { Approval = RouteApproval.WhenNotice, AllowUnchecked = true, Policy = new RoutePolicy { AllowExecutables = true, AllowActiveContent = true } });
        var detail = await s.Server.Get<ScannerService>().GetAsync(s.Server.System, s.ScannerId);
        output.WriteLine($"{detail.EngineVersion}, Signaturen {detail.SignaturesAt:u}");
        foreach (var step in detail.Tests[0].Steps) output.WriteLine($"  {step.Step}: {step.Passed} {step.Milliseconds} ms");
        Assert.Equal(4, detail.Tests[0].Steps.Count(x => x.Passed));

        var eicar = ClamdReplica.Eicar();
        var clean = await SubmitAsync("rezept.csv", Encoding.UTF8.GetBytes("Menge;Zutat\n5;Hefe\n"));
        Assert.Equal(ShipmentState.Available, clean.State);
        Assert.True(await s.CurrentAsync(clean.Id));

        // Das ungepackte 7z meldet ClamAV 1.4.7 selbst als „OK“; angehalten wird es, weil auch die Dateiprüfung das Verfahren nicht liest
        var files = new List<(string Name, byte[] Content)>
        {
            ("probe.txt", eicar), ("ungepackt.7z", SevenZip("a.txt", eicar)), ("probe.zip", InspectionFlowTests.Zip(("a.txt", eicar))), ("tief.zip", InspectionFlowTests.Zip(("b.zip", InspectionFlowTests.Zip(("a.txt", eicar))))),
            // Hinter der Größe, die hier eingestellt ist: roh und verpackt
            ("gross.bin", [.. RandomNumberGenerator.GetBytes(3 << 20), .. eicar]), ("gross.zip", InspectionFlowTests.Zip(("gross.bin", [.. new byte[3 << 20], .. eicar]))),
        };
        if (await PackAsync(eicar) is { } packed) files.Add(("gepackt.7z", packed));
        foreach (var (name, content) in files)
        {
            var bad = await SubmitAsync(name, content);
            Assert.True(bad.State is ShipmentState.Rejected or ShipmentState.Held, $"{name}: {bad.State}");
            Assert.False(bad.State == ShipmentState.Held && bad.StateReason!.Hold == HoldKind.Technical, $"{name}: {bad.StateReason?.Key}");
        }

        async Task<ShipmentInfo> SubmitAsync(string name, byte[] content)
        {
            var id = await s.SubmitAsync((name, content));
            await InspectionServer.WaitAsync(() => Task.FromResult(s.Shipment(id).State != ShipmentState.Checking), () => $"{name} wird nicht fertig.");
            var scan = (await s.RunsAsync(id))[0].Scans.Single();
            output.WriteLine($"{name,-13} {s.Shipment(id).State,-16} {s.Shipment(id).StateReason?.Key} {scan.Outcome} {scan.Threat} {scan.Reason}");
            return s.Shipment(id);
        }
    }

    /// <summary>Ein gewöhnliches 7z, wenn das Programm <c>7z</c> da ist; .NET kann keines schreiben.</summary>
    private async Task<byte[]?> PackAsync(byte[] content)
    {
        using var folder = new TempFolder();
        try
        {
            using var program = Process.Start(new ProcessStartInfo("7z", ["a", "-sia.txt", Path.Combine(folder.Path, "a.7z")]) { RedirectStandardInput = true, RedirectStandardOutput = true })!;
            await program.StandardInput.BaseStream.WriteAsync(content);
            program.StandardInput.Close();
            await program.StandardOutput.ReadToEndAsync();
            await program.WaitForExitAsync();
            return await File.ReadAllBytesAsync(Path.Combine(folder.Path, "a.7z"));
        }
        catch (Win32Exception)
        {
            output.WriteLine("Ohne das Programm 7z entfällt das gepackte 7z.");
            return null;
        }
    }

    /// <summary>Kleinstes 7z mit einer ungepackten Datei (bis 127 Byte), nach der Formatbeschreibung 7zFormat.txt.</summary>
    private static byte[] SevenZip(string name, byte[] content)
    {
        var names = Encoding.Unicode.GetBytes(name + "\0");
        byte[] crc = [1, .. BitConverter.GetBytes(Crc(content))];
        byte[] header =
        [
            0x01, 0x04, 0x06, 0, 1, 0x09, (byte)content.Length, 0x00, // ein gepackter Strom
            0x07, 0x0B, 1, 0, 1, 0x01, 0x00, 0x0C, (byte)content.Length, 0x0A, .. crc, 0x00, 0x00, // ein Ordner mit dem Verfahren „Copy“
            0x05, 1, 0x11, (byte)(names.Length + 1), 0, .. names, 0x00, 0x00, // eine Datei
        ];
        byte[] place = [.. BitConverter.GetBytes((long)content.Length), .. BitConverter.GetBytes((long)header.Length), .. BitConverter.GetBytes(Crc(header))];
        return [.. "7z"u8, 0xBC, 0xAF, 0x27, 0x1C, 0, 4, .. BitConverter.GetBytes(Crc(place)), .. place, .. content, .. header];
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320 & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class ClamdFactAttribute : FactAttribute
    {
        public static string? Address { get; } = Environment.GetEnvironmentVariable("WINDFANG_TEST_CLAMD") is { Length: > 0 } text ? text : null;

        public ClamdFactAttribute()
        {
            if (Address is null) Skip = "Braucht ein echtes clamd: WINDFANG_TEST_CLAMD=tcp://127.0.0.1:3310";
        }
    }
}
