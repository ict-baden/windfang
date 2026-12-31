// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using IctBaden.Inspection.Archives;

namespace IctBaden.Inspection.Signatures;

/// <summary>
/// Signatur von Windows-Programmen (Authenticode). Zwei Prüfungen gehören zusammen: Die Prüfsumme der Datei muss zu der signierten passen, und die Signatur darüber muss
/// stimmen. Nur eine davon sagt nichts. Sperrlisten werden nicht gefragt, der Server spricht nicht mit dem Internet.
/// </summary>
internal static class PeCheck
{
    private const string IndirectData = "1.3.6.1.4.1.311.2.1.4";
    private const string NestedSignature = "1.3.6.1.4.1.311.2.4.1";
    private const string TimestampToken = "1.3.6.1.4.1.311.3.3.1";
    private const string CodeSigning = "1.3.6.1.5.5.7.3.3";
    private const string TimeStamping = "1.3.6.1.5.5.7.3.8";
    private const int LargestTable = 64 << 20;

    private enum State { Unchecked, Changed, Untrusted, Valid }

    public static void Run(ExaminedFile file)
    {
        var findings = file.Findings;
        var path = file.Path;
        var image = PeImage.Read(file.Content);
        if (image is null)
        {
            findings.Add(FindingIds.SignatureUnchecked, Verdict.Unchecked, path);
            return;
        }
        if (image.TableOffset == 0 || image.TableLength == 0)
        {
            findings.Add(FindingIds.SignatureNone, Verdict.Notice, path);
            Overlay(file, image, file.Content.Length - image.ImageEnd, file.Content.Length);
            return;
        }
        if (image.TableOffset < image.ImageEnd || image.TableLength > LargestTable || image.TableOffset + image.TableLength > file.Content.Length)
        {
            findings.Add(FindingIds.SignatureUnchecked, Verdict.Unchecked, path);
            return;
        }

        var (state, publisher, extra) = Verify(file, image);
        switch (state)
        {
            case State.Changed: findings.Add(FindingIds.SignatureChanged, Verdict.Blocked, path); break;
            case State.Valid: findings.Add(FindingIds.SignatureValid, Verdict.Allowed, path, ("publisher", publisher)); break;
            case State.Untrusted: findings.Add(FindingIds.SignatureUntrusted, Verdict.Notice, path, ("publisher", publisher)); break;
            default: findings.Add(FindingIds.SignatureUnchecked, Verdict.Unchecked, path); break;
        }
        // Windows lässt hier Daten zu, die nicht mitsigniert sind (CVE-2013-3900)
        if (extra) findings.Add(FindingIds.SignatureExtraData, Verdict.Notice, path);
        Overlay(file, image, image.TableOffset - image.ImageEnd + (file.Content.Length - image.TableOffset - image.TableLength), image.TableOffset);
    }

    /// <param name="file">Programm.</param>
    /// <param name="image">Sein Aufbau.</param>
    /// <param name="bytes">Länge aller Anhänge zusammen.</param>
    /// <param name="end">Hier endet der Anhang hinter dem Programm: am Signaturbereich oder am Dateiende.</param>
    private static void Overlay(ExaminedFile file, PeImage image, long bytes, long end)
    {
        // Bis zu sieben Byte füllen auf eine glatte Adresse auf
        if (bytes < 8) return;
        file.Findings.Add(FindingIds.ProgramOverlay, Verdict.Notice, file.Path, ("bytes", bytes));
        if (end > image.ImageEnd) file.Examination.HandOver(file.Content.Slice(image.ImageEnd, end - image.ImageEnd), "bin");
        // Ein ZIP bis zum Dateiende hat die Typbestimmung schon gemeldet; hier fehlen das abgeschnittene und das vor einer Signatur
        if (end <= image.ImageEnd || ZipDirectory.EndsLikeZip(file.Content)) return;
        var overlay = file.Content.Slice(image.ImageEnd, end - image.ImageEnd);
        if (overlay.Take(0, 4).AsSpan().SequenceEqual("PK\x03\x04"u8) || ZipDirectory.EndsLikeZip(overlay)) file.Findings.Add(FindingIds.ProgramArchive, Verdict.Unchecked, file.Path);
    }

    private static (State State, string Publisher, bool Extra) Verify(ExaminedFile file, PeImage image)
    {
        var table = file.Content.Take(image.TableOffset, (int)image.TableLength);
        var signatures = new List<SignedCms>();
        var extra = false;
        var unreadable = false;
        for (var at = 0; at + 8 <= table.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(at));
            var kind = BinaryPrimitives.ReadUInt16LittleEndian(table.AsSpan(at + 6));
            if (length < 8 || length > table.Length - at)
            {
                extra |= table.AsSpan(at).ContainsAnyExcept((byte)0);
                break;
            }
            var entry = table.AsSpan(at + 8, (int)length - 8);
            if (kind == 2)
            {
                if (Decode(entry, out var used) is { } cms) signatures.Add(cms);
                else unreadable = true;
                extra |= used > 0 && entry[used..].ContainsAnyExcept((byte)0);
            }
            else unreadable = true;
            at += (int)((length + 7) & ~7u);
        }
        // Zweite Signatur mit neuerem Verfahren, eingehängt in die erste
        foreach (var cms in signatures.ToArray())
        {
            try
            {
                if (cms.SignerInfos.Count == 0) continue;
                foreach (var nested in Values(cms.SignerInfos[0], NestedSignature)) if (Decode(nested, out _) is { } inner) signatures.Add(inner);
            }
            catch (CryptographicException)
            {
                unreadable = true;
            }
        }

        var (best, publisher) = (State.Unchecked, "");
        foreach (var cms in signatures)
        {
            State state;
            string name;
            try
            {
                (state, name) = Verify(file, image, cms);
            }
            catch (CryptographicException)
            {
                // SignedCms liest Zertifikate und Angaben erst beim Zugriff und wirft dann bei Unsinn
                (state, name) = (State.Unchecked, "");
            }
            // Passt eine einzige Prüfsumme nicht, ist die Datei verändert, egal was die anderen sagen
            if (state == State.Changed) return (state, name, extra);
            if (state > best) (best, publisher) = (state, name);
        }
        return (best == State.Unchecked || !unreadable ? best : State.Untrusted, publisher, extra);
    }

    private static (State State, string Publisher) Verify(ExaminedFile file, PeImage image, SignedCms cms)
    {
        if (cms.ContentInfo.ContentType.Value != IndirectData || cms.SignerInfos.Count != 1 || Digest(cms.ContentInfo.Content) is not var (algorithm, expected)) return (State.Unchecked, "");
        if (!image.Hash(file.Content, algorithm, file.Examination.Cancelled).AsSpan().SequenceEqual(expected)) return (State.Changed, "");

        var signer = cms.SignerInfos[0];
        if (signer.Certificate is not { } certificate) return (State.Unchecked, "");
        try
        {
            signer.CheckSignature(true);
        }
        catch (CryptographicException)
        {
            // Zwei Gründe sehen hier gleich aus: Das Verfahren ist zu alt für diesen Rechner (SHA-1), oder die Signatur ist gefälscht.
            // Der Inhalt der Datei passt; behauptet wird nur, was feststeht
            return (State.Unchecked, "");
        }
        var publisher = certificate.GetNameInfo(X509NameType.SimpleName, false);
        return (IsTrusted(file.Examination.Policy, cms, certificate, signer) ? State.Valid : State.Untrusted, publisher);
    }

    private static bool IsTrusted(InspectionPolicy policy, SignedCms cms, X509Certificate2 certificate, SignerInfo signer)
    {
        var pinned = policy.TrustedCertificates.Select(t => t.Replace(":", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var at = SignedAt(signer, cms) ?? DateTime.Now;
        if (at < certificate.NotBefore || at > certificate.NotAfter) return false;
        if (pinned.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256))) return true;

        using var chain = NewChain(cms.Certificates, at, CodeSigning);
        if (chain.Build(certificate)) return true;
        if (pinned.Count == 0) return false;
        // Eine angeheftete Stelle ersetzt nur das Vertrauen in die Wurzel, nicht Laufzeiten, Signaturen oder den Zweck der Zertifikate
        using var own = NewChain(cms.Certificates, at, CodeSigning);
        own.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        return own.Build(certificate) && own.ChainElements.Any(e => pinned.Contains(e.Certificate.GetCertHashString(HashAlgorithmName.SHA256)));
    }

    private static X509Chain NewChain(X509Certificate2Collection extra, DateTime at, string purpose)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        // Sonst holt der Rechner fehlende Zertifikate selbst aus dem Internet
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.ExtraStore.AddRange(extra);
        chain.ChainPolicy.VerificationTimeIgnored = false;
        chain.ChainPolicy.VerificationTime = at;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(purpose));
        return chain;
    }

    /// <summary>
    /// Zeitpunkt laut Zeitstempel. Er zählt nur, wenn auch dessen Aussteller vertraut wird: Sonst ließe sich mit einem abgelaufenen, gestohlenen Zertifikat zurückdatieren.
    /// </summary>
    private static DateTime? SignedAt(SignerInfo signer, SignedCms cms)
    {
        foreach (var value in Values(signer, TimestampToken))
        {
            if (!Rfc3161TimestampToken.TryDecode(value, out var token, out _)) continue;
            try
            {
                if (!token.VerifySignatureForSignerInfo(signer, out var authority, token.AsSignedCms().Certificates) || authority is null) continue;
                var at = token.TokenInfo.Timestamp.LocalDateTime;
                using var chain = NewChain(token.AsSignedCms().Certificates, at, TimeStamping);
                if (chain.Build(authority)) return at;
            }
            catch (CryptographicException)
            {
                // Kein gültiger Zeitstempel; dann gilt heute
            }
        }
        // Älteres Verfahren: eine Gegensignatur mit Uhrzeit
        foreach (var counter in signer.CounterSignerInfos)
        {
            try
            {
                counter.CheckSignature(true);
                var time = counter.SignedAttributes.Cast<CryptographicAttributeObject>().SelectMany(a => a.Values.Cast<AsnEncodedData>()).OfType<Pkcs9SigningTime>().FirstOrDefault();
                if (time is null || counter.Certificate is null) continue;
                var at = time.SigningTime.ToLocalTime();
                using var chain = NewChain(cms.Certificates, at, TimeStamping);
                if (chain.Build(counter.Certificate)) return at;
            }
            catch (CryptographicException)
            {
                // Wie oben
            }
        }
        return null;
    }

    private static SignedCms? Decode(ReadOnlySpan<byte> data, out int used)
    {
        used = 0;
        try
        {
            AsnDecoder.ReadEncodedValue(data, AsnEncodingRules.BER, out _, out _, out used);
            var cms = new SignedCms();
            cms.Decode(data[..used]);
            return cms;
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException)
        {
            return null;
        }
    }

    private static IEnumerable<byte[]> Values(SignerInfo signer, string oid) =>
        signer.UnsignedAttributes.Cast<CryptographicAttributeObject>().Where(a => a.Oid.Value == oid).SelectMany(a => a.Values.Cast<AsnEncodedData>()).Select(v => v.RawData);

    /// <summary>Signierte Prüfsumme: <c>SpcIndirectDataContent { data, messageDigest { algorithm, digest } }</c>.</summary>
    private static (HashAlgorithmName Algorithm, byte[] Digest)? Digest(byte[] content)
    {
        try
        {
            var reader = new AsnReader(content, AsnEncodingRules.BER);
            var first = reader.ReadSequence();
            // .NET liefert den Inhalt je nach Schreibweise mit oder ohne die äußere Klammer
            AsnReader info;
            if (reader.HasData) info = reader.ReadSequence();
            else
            {
                first.ReadSequence();
                info = first.ReadSequence();
            }
            var oid = info.ReadSequence().ReadObjectIdentifier();
            var digest = info.ReadOctetString();
            HashAlgorithmName? algorithm = oid switch
            {
                "1.3.14.3.2.26" => HashAlgorithmName.SHA1,
                "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
                "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
                "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
                _ => null,
            };
            return algorithm is { } known ? (known, digest) : null;
        }
        catch (AsnContentException)
        {
            return null;
        }
    }
}
