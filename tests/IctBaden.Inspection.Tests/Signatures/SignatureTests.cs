// SPDX-License-Identifier: MIT
using System.Security.Cryptography;

namespace IctBaden.Inspection.Tests.Signatures;

public sealed class SignatureTests
{
    private static readonly InspectionPolicy Allowed = new() { AllowExecutables = true };

    [Fact]
    public async Task Unsigned()
    {
        var report = await Inspect.File("werkzeug.exe", Samples.Program, Allowed);
        report.Has(FindingIds.SignatureNone, Verdict.Notice);
        Assert.Equal(("pe", Verdict.Notice), (report.TypeId, report.Verdict));
        (await Inspect.File("werkzeug.exe", [.. Samples.Program, .. new byte[100]], Allowed)).Has(FindingIds.ProgramOverlay, Verdict.Notice);
        (await Inspect.File("alt.exe", [.. "MZ"u8, .. new byte[200]], Allowed)).Has(FindingIds.SignatureUnchecked, Verdict.Unchecked);
    }

    [Fact]
    public async Task SignedAndChanged()
    {
        using var signer = new Signer();
        var file = signer.Sign(Samples.Program);
        var unknown = await Inspect.File("werkzeug.exe", file, Allowed);
        unknown.Has(FindingIds.SignatureUntrusted, Verdict.Notice);
        Assert.Equal("Musterhersteller", unknown.Findings.Single(f => f.Id == FindingIds.SignatureUntrusted).Values["publisher"]);

        foreach (var pinned in new[] { signer.Certificate, signer.Root })
        {
            var policy = Allowed with { TrustedCertificates = [pinned.GetCertHashString(HashAlgorithmName.SHA256)] };
            (await Inspect.File("werkzeug.exe", file, policy)).Has(FindingIds.SignatureValid, Verdict.Allowed);
        }

        // Ein Byte im Programm, im Kopf, dahinter
        foreach (var at in new[] { 600, 0x90, 1023 })
        {
            var changed = file.ToArray();
            changed[at] ^= 1;
            var report = await Inspect.File("werkzeug.exe", changed, Allowed with { TrustedCertificates = [signer.Certificate.GetCertHashString(HashAlgorithmName.SHA256)] });
            report.Has(FindingIds.SignatureChanged, Verdict.Blocked);
            report.Lacks(FindingIds.SignatureValid);
        }
        (await Inspect.File("werkzeug.exe", [.. file, .. "Anhang, der nicht signiert ist"u8], Allowed)).Has(FindingIds.SignatureChanged, Verdict.Blocked);
        (await Inspect.File("werkzeug.exe", signer.Sign(Samples.Program, "versteckt"u8.ToArray()), Allowed)).Has(FindingIds.SignatureExtraData, Verdict.Notice);
    }

    [Fact]
    public async Task AForgedSignatureIsNeverValid()
    {
        using var signer = new Signer();
        var file = signer.Sign(Samples.Program);
        file[^20] ^= 1;
        var report = await Inspect.File("werkzeug.exe", file, Allowed with { TrustedCertificates = [signer.Root.GetCertHashString(HashAlgorithmName.SHA256)] });
        report.Lacks(FindingIds.SignatureValid);
        report.Lacks(FindingIds.SignatureUntrusted);
    }

    [Fact]
    public async Task ExpiredWithoutTimestampIsNotTrusted()
    {
        using var signer = new Signer(DateTimeOffset.UtcNow.AddDays(-1));
        (await Inspect.File("werkzeug.exe", signer.Sign(Samples.Program), Allowed with { TrustedCertificates = [signer.Certificate.GetCertHashString(HashAlgorithmName.SHA256)] })).Has(FindingIds.SignatureUntrusted, Verdict.Notice);
    }
}
