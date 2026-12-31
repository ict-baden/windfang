// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Inspection;
using Windfang.Core.Package;
using Windfang.Core.Security;

namespace Windfang.Commands;

/// <summary><see cref="IPackageCheck"/> über das Modul <c>package</c>.</summary>
internal sealed class PackageReaderCheck : IPackageCheck
{
    public async Task<CheckedPackage> CheckAsync(string path, string? fingerprint, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var (manifest, signer, _) = await PackageReader.VerifyAsync(file, fingerprint, ct);
        return new CheckedPackage
        {
            Number = manifest.Shipment.Number, Subject = manifest.Shipment.Subject, Purpose = manifest.Shipment.Purpose, Route = manifest.Shipment.Route.Name, Sender = manifest.Shipment.Sender.Name,
            Release = manifest.Release, Decisions = [.. manifest.Decisions.Select(Describe)], CreatedAt = manifest.CreatedAt, Server = manifest.Server.Name, Fingerprint = signer,
            Files = [.. manifest.Files.Select(f => new CheckedFile(f.Name, f.Size, f.Sha256, f is { Check.Complete: true, Verdict: not (null or IctBaden.Inspection.Verdict.Unchecked) }))],
        };
    }

    private static string Describe(PackageDecision decision)
    {
        if (decision is { Kind: DecisionKind.Approved, Person.Kind: ActorKind.System }) return $"Ohne Freigabe weitergegeben, weil bei der Prüfung nichts aufgefallen ist, {decision.At.ToLocalTime():yyyy-MM-dd HH:mm}";
        var what = decision.Kind switch
        {
            DecisionKind.Approved => "Freigegeben", DecisionKind.Declined => "Abgelehnt", DecisionKind.Exception => "Mit Ausnahme weitergegeben", DecisionKind.Emergency => "Notfreigabe", _ => "Notfreigabe zur Kenntnis genommen",
        };
        return $"{what} von {decision.Person.Name}{(decision.OnBehalfOf is { } other ? $" in Vertretung für {other.Name}" : "")}{(decision.Own ? ", zugleich Absender" : "")}, {decision.At.ToLocalTime():yyyy-MM-dd HH:mm}{(decision.Reason is { Length: > 0 } reason ? $": „{reason}“" : "")}";
    }
}

/// <summary><see cref="IScannerProbes"/> über das Modul <c>inspection</c>.</summary>
internal sealed class PoolProbes(ScannerPool pool, ScannerService scanners, IInspections inspections, Core.Data.Db db, IAccessFactory access) : IScannerProbes
{
    public async Task<ScannerProbes> RunAsync(string scannerId, CancellationToken ct)
    {
        await pool.TestAsync(scannerId, ct);
        var test = (await scanners.GetAsync(access.System("Konsole"), scannerId, ct)).Tests.FirstOrDefault();
        return new ScannerProbes
        {
            Scanner = (await db.ReadAsync(inspections.ScannersAsync, ct)).Single(s => s.Id == scannerId),
            Steps = [.. (test?.Steps ?? []).Select(s => new ScannerProbe(s.Step switch { ProbeStep.SelfTest => "Selbsttest", ProbeStep.Harmless => "Harmlose Datei", ProbeStep.Limit => "Grenzprobe", _ => "Überlaufprobe" }, s.Passed, s.Reason, TimeSpan.FromMilliseconds(s.Milliseconds)))],
        };
    }
}
