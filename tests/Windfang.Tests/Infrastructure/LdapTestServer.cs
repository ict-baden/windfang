// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Windfang.Tests;

/// <summary>Kleines Verzeichnis auf 127.0.0.1: anmelden, suchen, seitenweise antworten, StartTLS und LDAPS.</summary>
public sealed class LdapTestServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly X509Certificate2? _certificate;
    private readonly bool _ldaps;
    private readonly Task _loop;

    /// <summary>Startet das Verzeichnis.</summary>
    /// <param name="certificate">Zertifikat für LDAPS oder StartTLS; ohne es bleibt alles unverschlüsselt.</param>
    /// <param name="ldaps">Von Anfang an verschlüsselt statt StartTLS.</param>
    public LdapTestServer(X509Certificate2? certificate = null, bool ldaps = false)
    {
        (_certificate, _ldaps) = (certificate, ldaps);
        _listener.Start();
        _loop = AcceptAsync();
    }

    /// <summary>Port.</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Adresse mit Namen, wie sie im Zertifikat steht.</summary>
    public string Address => $"{(_certificate is null ? "127.0.0.1" : "localhost")}:{Port}";

    /// <summary>Einträge nach DN.</summary>
    public ConcurrentDictionary<string, LdapTestEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>So viele Einträge kommen höchstens auf einer Seite.</summary>
    public int PageSize { get; set; } = 3;

    /// <summary>Anmeldungen in ihrer Reihenfolge: Name und ob die Verbindung verschlüsselt war.</summary>
    public ConcurrentQueue<(string Name, bool Encrypted, bool Ok)> Binds { get; } = new();

    /// <summary>Angekommene Suchen.</summary>
    public int Searches;

    /// <summary>Antwortet auf jede Suche mit diesem Fehler.</summary>
    public int SearchError { get; set; }

    /// <summary>Legt einen Eintrag an. Werte sind Texte oder Bytes.</summary>
    public LdapTestEntry Add(string dn, string? password, params (string Name, object Value)[] attributes)
    {
        var entry = new LdapTestEntry(dn, password);
        foreach (var (name, value) in attributes) entry[name] = [.. entry[name], value is byte[] bytes ? bytes : Encoding.UTF8.GetBytes((string)value)];
        Entries[dn] = entry;
        return entry;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or InvalidOperationException) // auch „Not listening“, wenn das Ende zwischen zwei Verbindungen fällt
        {
            // beendet
        }
    }

    /// <summary>Eigene Zertifizierungsstelle und ein Zertifikat von ihr für <paramref name="host"/>.</summary>
    public static (string AuthorityPem, X509Certificate2 Server) CreateCertificate(string host = "localhost")
    {
        var now = DateTimeOffset.UtcNow;
        using var authorityKey = RSA.Create(2048);
        var authorityRequest = new CertificateRequest("CN=Test CA", authorityKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authorityRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var authority = authorityRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={host}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var signed = request.Create(authority, now.AddDays(-1), now.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using var withKey = signed.CopyWithPrivateKey(key);
        return (authority.ExportCertificatePem(), X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null));
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var client = await _listener.AcceptTcpClientAsync(_stop.Token);
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    try
                    {
                        await ServeAsync(client.GetStream());
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException)
                    {
                        // Gegenseite ist gegangen oder hat das Zertifikat abgelehnt
                    }
                }
            });
        }
    }

    private async Task<Stream> EncryptAsync(Stream stream)
    {
        var tls = new SslStream(stream);
        await tls.AuthenticateAsServerAsync(_certificate!);
        return tls;
    }

    private async Task ServeAsync(Stream stream)
    {
        var encrypted = false;
        var bound = false;
        if (_ldaps) (stream, encrypted) = (await EncryptAsync(stream), true);
        while (true)
        {
            var message = new AsnReader(await ReadAsync(stream), AsnEncodingRules.BER).ReadSequence();
            var id = (int)message.ReadInteger();
            var tag = message.PeekTag().TagValue;
            switch (tag)
            {
                case 0:
                    var bind = message.ReadSequence(new Asn1Tag(TagClass.Application, 0, true));
                    bind.ReadInteger();
                    var name = Encoding.UTF8.GetString(bind.ReadOctetString());
                    var password = Encoding.UTF8.GetString(bind.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
                    // Wie viele echte Server: Name ohne Kennwort gilt als Gast und gelingt.
                    var ok = password.Length == 0 || Entries.Values.Any(e => e.Password == password && (e.Dn.Equals(name, StringComparison.OrdinalIgnoreCase) || e.Text("userPrincipalName") == name));
                    bound = ok && password.Length > 0;
                    Binds.Enqueue((name, encrypted, ok));
                    await ReplyAsync(stream, id, 1, ok ? 0 : 49, ok ? "" : "80090308: LdapErr: data 52e");
                    break;
                case 2:
                    return;
                case 3:
                    Interlocked.Increment(ref Searches);
                    var search = message.ReadSequence(new Asn1Tag(TagClass.Application, 3, true));
                    if (!bound) await ReplyAsync(stream, id, 5, 1, "bind first");
                    else if (SearchError != 0) await ReplyAsync(stream, id, 5, SearchError, "broken");
                    else await SearchAsync(stream, id, search, message.HasData ? message : null);
                    break;
                case 23:
                    if (_certificate is null)
                    {
                        await ReplyAsync(stream, id, 24, 2, "unsupported");
                        break;
                    }
                    await ReplyAsync(stream, id, 24, 0, "");
                    (stream, encrypted) = (await EncryptAsync(stream), true);
                    break;
                default:
                    return;
            }
        }
    }

    private async Task SearchAsync(Stream stream, int id, AsnReader search, AsnReader? controls)
    {
        var baseDn = Encoding.UTF8.GetString(search.ReadOctetString());
        var subtree = (int)search.ReadEnumeratedValue<Any>() == 2;
        search.ReadEnumeratedValue<Any>();
        search.ReadInteger();
        search.ReadInteger();
        search.ReadBoolean();
        var filter = Filter(search);
        var wanted = new List<string>();
        var list = search.ReadSequence();
        while (list.HasData) wanted.Add(Encoding.ASCII.GetString(list.ReadOctetString()));
        if (!subtree && !Entries.ContainsKey(baseDn))
        {
            await ReplyAsync(stream, id, 5, 32, "no such object");
            return;
        }
        var offset = controls is null ? 0 : Offset(controls);
        var all = Entries.Values.Where(e => subtree ? e.Dn.EndsWith(baseDn, StringComparison.OrdinalIgnoreCase) : e.Dn.Equals(baseDn, StringComparison.OrdinalIgnoreCase)).Where(filter).OrderBy(e => e.Dn, StringComparer.Ordinal).ToList();
        var page = controls is null ? all : [.. all.Skip(offset).Take(PageSize)];
        foreach (var entry in page)
        {
            var writer = new AsnWriter(AsnEncodingRules.BER);
            using (writer.PushSequence())
            {
                writer.WriteInteger(id);
                using (writer.PushSequence(new Asn1Tag(TagClass.Application, 4, true)))
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(entry.Dn));
                    using (writer.PushSequence())
                    {
                        foreach (var attribute in wanted)
                        {
                            var values = attribute == "tokenGroups" ? TokenGroups(entry) : entry[attribute];
                            if (values.Count == 0) continue;
                            using (writer.PushSequence())
                            {
                                writer.WriteOctetString(Encoding.ASCII.GetBytes(attribute));
                                using (writer.PushSetOf())
                                {
                                    foreach (var value in values) writer.WriteOctetString(value);
                                }
                            }
                        }
                    }
                }
            }
            await stream.WriteAsync(writer.Encode());
        }
        await ReplyAsync(stream, id, 5, 0, "", controls is null ? null : offset + PageSize < all.Count ? Encoding.ASCII.GetBytes($"{offset + PageSize}") : []);
    }

    private IReadOnlyList<byte[]> TokenGroups(LdapTestEntry entry)
    {
        var result = new List<byte[]>();
        var open = new Queue<string>([entry.Dn]);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (open.TryDequeue(out var member))
        {
            foreach (var group in Entries.Values.Where(e => e["member"].Any(m => Encoding.UTF8.GetString(m).Equals(member, StringComparison.OrdinalIgnoreCase)) && seen.Add(e.Dn)))
            {
                result.AddRange(group["objectSid"]);
                open.Enqueue(group.Dn);
            }
        }
        return result;
    }

    private static int Offset(AsnReader message)
    {
        var control = message.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
        control.ReadOctetString();
        var value = new AsnReader(control.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
        value.ReadInteger();
        return int.TryParse(Encoding.ASCII.GetString(value.ReadOctetString()), out var offset) ? offset : 0;
    }

    private static Func<LdapTestEntry, bool> Filter(AsnReader reader)
    {
        var tag = reader.PeekTag();
        switch (tag.TagValue)
        {
            case 0 or 1:
                var set = reader.ReadSetOf(skipSortOrderValidation: true, tag);
                var parts = new List<Func<LdapTestEntry, bool>>();
                while (set.HasData) parts.Add(Filter(set));
                return tag.TagValue == 0 ? e => parts.All(p => p(e)) : e => parts.Any(p => p(e));
            case 2:
                var not = Filter(reader.ReadSequence(tag));
                return e => !not(e);
            case 3:
                var (name, value) = Pair(reader.ReadSequence(tag));
                return e => e[name].Any(v => Same(v, value));
            case 4:
                var sub = reader.ReadSequence(tag);
                var attribute = Encoding.ASCII.GetString(sub.ReadOctetString());
                var pieces = sub.ReadSequence();
                var pattern = new List<(int Kind, string Text)>();
                while (pieces.HasData) pattern.Add((pieces.PeekTag().TagValue, Encoding.UTF8.GetString(pieces.ReadOctetString(pieces.PeekTag()))));
                return e => e[attribute].Any(v => Matches(Encoding.UTF8.GetString(v), pattern));
            case 7:
                var present = Encoding.ASCII.GetString(reader.ReadOctetString(tag));
                return e => present.Equals("objectClass", StringComparison.OrdinalIgnoreCase) || e[present].Count > 0;
            default:
                throw new IOException($"Filter {tag.TagValue} kennt der Testserver nicht.");
        }

        static (string, byte[]) Pair(AsnReader pair) => (Encoding.ASCII.GetString(pair.ReadOctetString()), pair.ReadOctetString());
        static bool Same(byte[] one, byte[] two) => one.AsSpan().SequenceEqual(two) || Encoding.UTF8.GetString(one).Equals(Encoding.UTF8.GetString(two), StringComparison.OrdinalIgnoreCase);
        static bool Matches(string text, List<(int Kind, string Text)> pattern)
        {
            var at = 0;
            foreach (var (kind, part) in pattern)
            {
                var found = kind == 2 ? text.EndsWith(part, StringComparison.OrdinalIgnoreCase) ? text.Length - part.Length : -1 : text.IndexOf(part, at, StringComparison.OrdinalIgnoreCase);
                if (found < at || (kind == 0 && found != 0)) return false;
                at = found + part.Length;
            }
            return true;
        }
    }

    private static async Task ReplyAsync(Stream stream, int id, int tag, int code, string message, byte[]? cookie = null)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            using (writer.PushSequence(new Asn1Tag(TagClass.Application, tag, true)))
            {
                writer.WriteEnumeratedValue((Any)code);
                writer.WriteOctetString([]);
                writer.WriteOctetString(Encoding.UTF8.GetBytes(message));
            }
            if (cookie is not null)
            {
                var value = new AsnWriter(AsnEncodingRules.BER);
                using (value.PushSequence())
                {
                    value.WriteInteger(0);
                    value.WriteOctetString(cookie);
                }
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                using (writer.PushSequence())
                {
                    writer.WriteOctetString("1.2.840.113556.1.4.319"u8);
                    writer.WriteOctetString(value.Encode());
                }
            }
        }
        await stream.WriteAsync(writer.Encode());
    }

    private static async Task<byte[]> ReadAsync(Stream stream)
    {
        var head = new byte[6];
        await stream.ReadExactlyAsync(head.AsMemory(0, 2));
        var (length, used) = ((int)head[1], 2);
        if (length >= 0x80)
        {
            var count = length & 0x7f;
            await stream.ReadExactlyAsync(head.AsMemory(2, count));
            length = head.Skip(2).Take(count).Aggregate(0, (sum, b) => (sum << 8) | b);
            used += count;
        }
        var message = new byte[used + length];
        head.AsSpan(0, used).CopyTo(message);
        await stream.ReadExactlyAsync(message.AsMemory(used));
        return message;
    }

    private enum Any;
}

/// <summary>Eintrag des Testverzeichnisses.</summary>
public sealed class LdapTestEntry(string dn, string? password)
{
    private readonly ConcurrentDictionary<string, IReadOnlyList<byte[]>> _attributes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>DN.</summary>
    public string Dn => dn;

    /// <summary>Kennwort.</summary>
    public string? Password { get; set; } = password;

    /// <summary>Werte eines Attributs.</summary>
    public IReadOnlyList<byte[]> this[string name]
    {
        get => _attributes.GetValueOrDefault(name, []);
        set => _attributes[name] = value;
    }

    /// <summary>Erster Wert als Text.</summary>
    public string? Text(string name) => this[name] is [var first, ..] ? Encoding.UTF8.GetString(first) : null;

    /// <summary>Ersetzt ein Attribut durch Texte.</summary>
    public void Set(string name, params string[] values) => this[name] = [.. values.Select(Encoding.UTF8.GetBytes)];
}
