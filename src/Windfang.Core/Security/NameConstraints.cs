// SPDX-License-Identifier: MIT
using System.Formats.Asn1;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;

namespace Windfang.Core.Security;

/// <summary>
/// Beschränkt eine Zertifizierungsstelle auf Namen und Adressen (RFC 5280, Abschnitt 4.2.1.10). Die Rechner vertrauen ihr in ihrem Speicher für den ganzen Computer; ohne diese Grenze könnte
/// jeder, der ihren Schlüssel bekommt, ihnen gegenüber jede Webseite vortäuschen.
/// </summary>
/// <remarks>
/// Aufgebaut, wie es die Baseline Requirements des CA/Browser Forum (7.1.5) für beschränkte Stellen verlangen: eine Adresse als acht oder 32 Byte aus Adresse und Maske, ein Name ohne Punkt am Anfang. Eine
/// Art, die nirgends erlaubt ist, wäre nicht beschränkt, sondern frei; sie wird deshalb ganz ausgeschlossen, mit einem leeren Namen oder mit den Netzen 0.0.0.0/0 und ::/0.
/// </remarks>
internal static class NameConstraints
{
    private const string Id = "2.5.29.30";
    private static readonly Asn1Tag Permitted = new(TagClass.ContextSpecific, 0, isConstructed: true), Excluded = new(TagClass.ContextSpecific, 1, isConstructed: true);
    private static readonly Asn1Tag Dns = new(TagClass.ContextSpecific, 2), Address = new(TagClass.ContextSpecific, 7);

    /// <summary>Kritische Erweiterung, die genau diese Namen und Adressen erlaubt; ein Name schließt nach der Regel des Standards die darunter ein.</summary>
    public static X509Extension Create(IReadOnlyList<string> names)
    {
        var addresses = names.Select(AddressOf).OfType<IPAddress>().ToList();
        var hosts = names.Where(n => AddressOf(n) is null).Select(HostOf).ToList();
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(Permitted))
            {
                foreach (var host in hosts) Subtree(() => writer.WriteCharacterString(UniversalTagNumber.IA5String, host, Dns));
                foreach (var address in addresses) Subtree(() => writer.WriteOctetString([.. address.GetAddressBytes(), .. Enumerable.Repeat((byte)0xFF, address.GetAddressBytes().Length)], Address));
            }
            var closed = new[] { (AddressFamily.InterNetwork, 8), (AddressFamily.InterNetworkV6, 32) }.Where(f => addresses.All(a => a.AddressFamily != f.Item1)).ToList();
            if (hosts.Count == 0 || closed.Count > 0)
            {
                using (writer.PushSequence(Excluded))
                {
                    if (hosts.Count == 0) Subtree(() => writer.WriteCharacterString(UniversalTagNumber.IA5String, "", Dns));
                    foreach (var (_, length) in closed) Subtree(() => writer.WriteOctetString(new byte[length], Address));
                }
            }
        }
        return new X509Extension(Id, writer.Encode(), critical: true);

        void Subtree(Action name)
        {
            using (writer.PushSequence()) name();
        }
    }

    /// <summary>Namen und Adressen, für die eine Stelle Zertifikate ausstellen darf; <c>null</c>, wenn sie nicht beschränkt ist.</summary>
    public static IReadOnlyList<string>? Read(X509Certificate2 authority)
    {
        if (authority.Extensions.FirstOrDefault(e => e.Oid?.Value == Id) is not { } extension) return null;
        var names = new List<string>();
        var reader = new AsnReader(extension.RawData, AsnEncodingRules.DER).ReadSequence();
        if (!reader.HasData || !reader.PeekTag().HasSameClassAndValue(Permitted)) return names;
        for (var permitted = reader.ReadSequence(Permitted); permitted.HasData;)
        {
            var name = permitted.ReadSequence();
            if (name.PeekTag().HasSameClassAndValue(Dns)) names.Add(name.ReadCharacterString(UniversalTagNumber.IA5String, Dns));
            else if (name.PeekTag().HasSameClassAndValue(Address) && name.ReadOctetString(Address) is { Length: 8 or 32 } bytes) names.Add(new IPAddress(bytes.AsSpan(0, bytes.Length / 2)).ToString());
        }
        return names;
    }

    /// <summary>Der Name oder die Adresse ist durch einen der erlaubten gedeckt.</summary>
    public static bool Covers(IReadOnlyList<string> permitted, string name)
    {
        if (AddressOf(name) is { } address) return permitted.Any(p => address.Equals(AddressOf(p)));
        var host = HostOf(name);
        return permitted.Any(p => AddressOf(p) is null && (host.Equals(p, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + p, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Adresse, wenn der Name eine ist.</summary>
    public static IPAddress? AddressOf(string name) => IPAddress.TryParse(name.Trim('[', ']'), out var address) ? address : null;

    /// <summary>Schreibweise eines Namens im Zertifikat; Umlaute stehen dort als Punycode.</summary>
    private static string HostOf(string name) => new IdnMapping().GetAscii(name);
}
