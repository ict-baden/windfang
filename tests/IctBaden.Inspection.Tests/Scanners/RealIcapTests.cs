// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;
using Xunit.Abstractions;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>
/// Gegen einen echten ICAP-Server auf diesem Rechner. Läuft nur mit <c>WINDFANG_TEST_ICAP</c> (Adresse mit Dienst); <c>WINDFANG_TEST_ICAP_MB</c> ist die
/// Höchstgröße, die er annimmt (sonst 5), siehe docs/scanners.md.
/// </summary>
public sealed class RealIcapTests(ITestOutputHelper output)
{
    [RealScannerFact("WINDFANG_TEST_ICAP")]
    public async Task Besteht_die_Proben_und_haelt_nichts_Boeses_fuer_sauber()
    {
        var megabytes = long.Parse(Environment.GetEnvironmentVariable("WINDFANG_TEST_ICAP_MB") ?? "5", System.Globalization.CultureInfo.InvariantCulture);
        var scanner = new ScannerFactory(new()).Create(new() { Id = "icap", Kind = ScannerKind.Icap, Address = Environment.GetEnvironmentVariable("WINDFANG_TEST_ICAP")!, MaxBytes = megabytes << 20 });
        var check = await scanner.CheckAsync(default);
        output.WriteLine($"{check.EngineVersion} bereit={check.Ready} {check.Reason}");
        foreach (var step in check.Steps) output.WriteLine($"  {step.Step}: {step.Passed} {step.Outcome} {step.Threat} {step.Reason} {step.Duration.TotalSeconds:0.0} s");
        Assert.True(check.Ready, check.Reason);

        var eicar = ProbeFiles.Eicar();
        Assert.Equal(ScanOutcome.Clean, (await scanner.ScanAsync(new TestSource("Rezept 1"u8.ToArray()), default)).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await scanner.ScanAsync(new TestSource(eicar), default)).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await scanner.ScanAsync(new TestSource(Zip.Of(("innen.zip", Zip.Of(("eicar.com", eicar))))), default)).Outcome);
    }
}
