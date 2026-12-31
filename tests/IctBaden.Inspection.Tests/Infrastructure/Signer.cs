// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace IctBaden.Inspection.Tests;

/// <summary>Signiert ein Programm wie <c>signtool</c>, mit einer eigenen Stelle, der kein Rechner vertraut.</summary>
internal sealed class Signer : IDisposable
{
    private const string Sha256 = "2.16.840.1.101.3.4.2.1";
    private readonly RSA _rootKey = RSA.Create(2048);
    private readonly RSA _key = RSA.Create(2048);

    public Signer(DateTimeOffset? until = null)
    {
        var root = new CertificateRequest("CN=Teststelle", _rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        root.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        Root = root.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-5), DateTimeOffset.UtcNow.AddYears(5));
        var leaf = new CertificateRequest("CN=Musterhersteller", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        leaf.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.3")], false));
        Certificate = leaf.Create(Root, DateTimeOffset.UtcNow.AddYears(-3), until ?? DateTimeOffset.UtcNow.AddYears(1), [1, 2, 3, 4]);
    }

    public X509Certificate2 Root { get; }

    public X509Certificate2 Certificate { get; }

    public void Dispose()
    {
        Root.Dispose();
        Certificate.Dispose();
        _rootKey.Dispose();
        _key.Dispose();
    }

    /// <summary>Hängt den Signaturbereich an; das Programm aus <see cref="Samples.Program"/> hat dafür Platz im Kopf.</summary>
    public byte[] Sign(byte[] program, byte[]? padding = null)
    {
        const int Checksum = 0x98 + 64;
        const int Directory = 0x98 + 112 + 32;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(program, 0, Checksum);
        hash.AppendData(program, Checksum + 4, Directory - Checksum - 4);
        hash.AppendData(program, Directory + 8, program.Length - Directory - 8);
        byte[] cms = [.. Message(hash.GetHashAndReset()), .. padding ?? []];
        var entry = new byte[(cms.Length + 8 + 7) & ~7];
        BinaryPrimitives.WriteInt32LittleEndian(entry, entry.Length);
        entry[5] = 2;
        entry[6] = 2;
        cms.CopyTo(entry, 8);
        byte[] result = [.. program, .. entry];
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Directory), program.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(Directory + 4), entry.Length);
        return result;
    }

    private byte[] Message(byte[] digest)
    {
        var inner = new AsnWriter(AsnEncodingRules.DER);
        using (inner.PushSequence())
        {
            inner.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.15");
            using (inner.PushSequence()) inner.WriteBitString([]);
        }
        using (inner.PushSequence())
        {
            Algorithm(inner, Sha256);
            inner.WriteOctetString(digest);
        }
        var content = inner.Encode();

        var attributes = new AsnWriter(AsnEncodingRules.DER);
        using (attributes.PushSetOf())
        {
            Attribute(attributes, "1.2.840.113549.1.9.3", w => w.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.4"));
            Attribute(attributes, "1.2.840.113549.1.9.4", w => w.WriteOctetString(SHA256.HashData(content)));
        }
        var signed = attributes.Encode();
        var signature = _key.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier("1.2.840.113549.1.7.2");
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
            using (writer.PushSequence())
            {
                writer.WriteInteger(1);
                using (writer.PushSetOf()) Algorithm(writer, Sha256);
                using (writer.PushSequence())
                {
                    writer.WriteObjectIdentifier("1.3.6.1.4.1.311.2.1.4");
                    using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
                    using (writer.PushSequence())
                    {
                        // Zwei fertige Werte hintereinander
                        var reader = new AsnReader(content, AsnEncodingRules.DER);
                        while (reader.HasData) writer.WriteEncodedValue(reader.ReadEncodedValue().Span);
                    }
                }
                using (writer.PushSetOf(new Asn1Tag(TagClass.ContextSpecific, 0)))
                {
                    writer.WriteEncodedValue(Root.RawData);
                    writer.WriteEncodedValue(Certificate.RawData);
                }
                using (writer.PushSetOf())
                using (writer.PushSequence())
                {
                    writer.WriteInteger(1);
                    using (writer.PushSequence())
                    {
                        writer.WriteEncodedValue(Certificate.IssuerName.RawData);
                        writer.WriteInteger(Certificate.SerialNumberBytes.Span);
                    }
                    Algorithm(writer, Sha256);
                    // Dieselben Bytes, nur mit anderem Kennzeichen
                    byte[] tagged = [0xA0, .. signed[1..]];
                    writer.WriteEncodedValue(tagged);
                    Algorithm(writer, "1.2.840.113549.1.1.1");
                    writer.WriteOctetString(signature);
                }
            }
        }
        return writer.Encode();
    }

    private static void Algorithm(AsnWriter writer, string oid)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
            writer.WriteNull();
        }
    }

    private static void Attribute(AsnWriter writer, string oid, Action<AsnWriter> value)
    {
        using (writer.PushSequence())
        {
            writer.WriteObjectIdentifier(oid);
            using (writer.PushSetOf()) value(writer);
        }
    }
}
