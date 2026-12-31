// SPDX-License-Identifier: MIT
using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Windfang.Core.Security.Ldap;

/// <summary>Schutz der Verbindung zum Verzeichnis.</summary>
public enum LdapSecurity
{
    /// <summary>Von Anfang an verschlüsselt, üblich Port 636.</summary>
    Ldaps,

    /// <summary>Unverschlüsselter Beginn, Umschalten vor der Anmeldung, üblich Port 389.</summary>
    StartTls,

    /// <summary>Ohne Verschlüsselung; nur zum eigenen Rechner.</summary>
    None,
}

/// <summary>Das Verzeichnis hat geantwortet, aber abgelehnt, oder die Antwort war unlesbar.</summary>
/// <param name="code">Ergebnis nach RFC 4511; -1 für eine unlesbare Antwort.</param>
/// <param name="message">Meldung des Servers.</param>
internal sealed class LdapException(int code, string message) : Exception(message)
{
    public const int NoSuchObject = 32;
    public const int InvalidCredentials = 49;

    public int Code => code;
}

/// <summary>Eintrag eines Suchergebnisses.</summary>
internal sealed class LdapEntry(string dn, IReadOnlyDictionary<string, IReadOnlyList<byte[]>> attributes)
{
    public string Dn => dn;

    public IReadOnlyList<byte[]> Bytes(string attribute) => attributes.GetValueOrDefault(attribute, []);

    /// <summary>Erster Wert als Text; <c>null</c>, wenn er fehlt oder leer ist.</summary>
    public string? Text(string attribute) => Bytes(attribute) is [{ Length: > 0 } first, ..] ? Encoding.UTF8.GetString(first) : null;
}

/// <summary>Ein Server des Verzeichnisses.</summary>
internal sealed record LdapEndpoint(string Host, int Port, LdapSecurity Security, X509Certificate2Collection? Trusted, TimeSpan Timeout)
{
    /// <summary>Liest <c>rechner</c>, <c>rechner:port</c> oder <c>[2001:db8::1]:636</c>.</summary>
    public static bool TryParse(string text, LdapSecurity security, X509Certificate2Collection? trusted, TimeSpan timeout, out LdapEndpoint endpoint)
    {
        endpoint = null!;
        var value = text.Trim();
        var port = security == LdapSecurity.Ldaps ? 636 : 389;
        var colon = value.LastIndexOf(':');
        var host = value;
        if (colon > 0 && (value[0] == '[' ? value[colon - 1] == ']' : value.IndexOf(':') == colon))
        {
            if (!int.TryParse(value.AsSpan(colon + 1), System.Globalization.NumberStyles.None, null, out port) || port is < 1 or > 65535) return false;
            host = value[..colon];
        }
        host = host.Trim('[', ']');
        if (host.Length is 0 or > 253 || Uri.CheckHostName(host) == UriHostNameType.Unknown) return false;
        endpoint = new LdapEndpoint(host, port, security, trusted, timeout);
        return true;
    }

    /// <summary>Ist der eigene Rechner.</summary>
    public bool IsLoopback => Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(Host, out var address) && IPAddress.IsLoopback(address));

    public override string ToString() => $"{Host}:{Port}";
}

/// <summary>
/// Schlanker LDAP-Client: anmelden und lesen, sonst nichts. Eigene Umsetzung, weil die des Frameworks unter Linux eine Bibliothek des
/// Systems braucht, deren Fassung und Zertifikatsprüfung sich von hier aus nicht festlegen lassen. Eine Verbindung gehört einem Ablauf;
/// Anfragen laufen nacheinander. Verweise auf andere Server werden nicht verfolgt.
/// </summary>
internal sealed class LdapConnection : IAsyncDisposable
{
    private const int MaxMessage = 32 * 1024 * 1024;
    private const int PageSize = 500;
    private const string StartTlsOid = "1.3.6.1.4.1.1466.20037";
    private const string PagedResults = "1.2.840.113556.1.4.319";

    private readonly LdapEndpoint _endpoint;
    private Stream _stream;
    private int _id;

    private LdapConnection(LdapEndpoint endpoint, Stream stream) => (_endpoint, _stream) = (endpoint, stream);

    public LdapEndpoint Endpoint => _endpoint;

    /// <summary>Verbindet und verschlüsselt. Wirft <see cref="IOException"/>, <see cref="SocketException"/>, <see cref="TimeoutException"/> oder <see cref="System.Security.Authentication.AuthenticationException"/>.</summary>
    public static async Task<LdapConnection> ConnectAsync(LdapEndpoint endpoint, CancellationToken ct)
    {
        if (endpoint is { Security: LdapSecurity.None, IsLoopback: false }) throw new IOException("Unverschlüsselt geht es nur zum eigenen Rechner.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(endpoint.Timeout);
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(endpoint.Host, endpoint.Port, limit.Token);
            var connection = new LdapConnection(endpoint, new NetworkStream(client.Client, ownsSocket: true));
            if (endpoint.Security == LdapSecurity.StartTls) await connection.RequestTlsAsync(limit.Token);
            if (endpoint.Security != LdapSecurity.None) await connection.EncryptAsync(limit.Token);
            return connection;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            client.Dispose();
            throw new TimeoutException($"{endpoint} antwortet nicht.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>Meldet an. Ein leeres Kennwort wird nie geschickt: Viele Server nehmen es als Gast an, und jeder wäre jeder.</summary>
    public async Task BindAsync(string name, string password, CancellationToken ct)
    {
        if (name.Length == 0 || password.Length == 0) throw new LdapException(LdapException.InvalidCredentials, "Name oder Kennwort fehlt.");
        var (tag, body) = await RequestAsync(writer =>
        {
            using (writer.PushSequence(Application(0)))
            {
                writer.WriteInteger(3);
                writer.WriteOctetString(Encoding.UTF8.GetBytes(name));
                writer.WriteOctetString(Encoding.UTF8.GetBytes(password), new Asn1Tag(TagClass.ContextSpecific, 0));
            }
        }, ct);
        if (tag != 1) throw new LdapException(-1, "Auf die Anmeldung kam eine unerwartete Antwort.");
        ReadResult(body.ReadSequence(Application(1)));
    }

    /// <summary>Sucht seitenweise bis zu <paramref name="limit"/> Einträge.</summary>
    public async Task<IReadOnlyList<LdapEntry>> SearchAsync(string baseDn, bool subtree, string filter, IReadOnlyList<string> attributes, int limit, CancellationToken ct)
    {
        var entries = new List<LdapEntry>();
        byte[] cookie = [];
        do
        {
            cookie = await PageAsync(baseDn, subtree, filter, attributes, Math.Min(PageSize, limit - entries.Count), cookie, entries, ct);
        }
        while (cookie.Length > 0 && entries.Count < limit);
        return entries.Count > limit ? entries.GetRange(0, limit) : entries;
    }

    private async Task<byte[]> PageAsync(string baseDn, bool subtree, string filter, IReadOnlyList<string> attributes, int size, byte[] cookie, List<LdapEntry> entries, CancellationToken ct)
    {
        using var limit = Limit(ct);
        try
        {
            var id = await SendAsync(writer =>
            {
                using (writer.PushSequence(Application(3)))
                {
                    writer.WriteOctetString(Encoding.UTF8.GetBytes(baseDn));
                    writer.WriteEnumeratedValue(subtree ? Scope.Subtree : Scope.Base);
                    writer.WriteEnumeratedValue(Aliases.Never);
                    writer.WriteInteger(0);
                    writer.WriteInteger((int)_endpoint.Timeout.TotalSeconds);
                    writer.WriteBoolean(false);
                    LdapFilter.Write(writer, filter);
                    using (writer.PushSequence())
                    {
                        foreach (var attribute in attributes) writer.WriteOctetString(Encoding.ASCII.GetBytes(attribute));
                    }
                }
            }, subtree ? writer => WritePaging(writer, size, cookie) : null, limit.Token);
            while (true)
            {
                var (tag, body, controls) = await ReceiveAsync(id, limit.Token);
                switch (tag)
                {
                    case 4:
                        entries.Add(ReadEntry(body));
                        break;
                    case 5:
                        ReadResult(body.ReadSequence(Application(5)));
                        return ReadCookie(controls);
                    case 19: // Verweis auf einen anderen Server
                        break;
                    default:
                        throw new LdapException(-1, "Auf die Suche kam eine unerwartete Antwort.");
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{_endpoint} antwortet nicht.");
        }
        catch (AsnContentException ex)
        {
            throw new LdapException(-1, ex.Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendAsync(writer => writer.WriteNull(new Asn1Tag(TagClass.Application, 2)), null, limit.Token);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException)
        {
            // Der Abschied ist nur höflich.
        }
        await _stream.DisposeAsync();
    }

    private async Task RequestTlsAsync(CancellationToken ct)
    {
        var (tag, body) = await RequestAsync(writer =>
        {
            using (writer.PushSequence(Application(23))) writer.WriteOctetString(Encoding.ASCII.GetBytes(StartTlsOid), new Asn1Tag(TagClass.ContextSpecific, 0));
        }, ct);
        if (tag != 24) throw new LdapException(-1, "Der Server beherrscht StartTLS nicht.");
        ReadResult(body.ReadSequence(Application(24)));
    }

    private async Task EncryptAsync(CancellationToken ct)
    {
        var tls = new SslStream(_stream, leaveInnerStreamOpen: false);
        _stream = tls;
        var policy = new X509ChainPolicy { RevocationMode = X509RevocationMode.NoCheck };
        if (_endpoint.Trusted is { Count: > 0 } trusted)
        {
            // Eigene Zertifizierungsstelle: Nur sie gilt, nicht zusätzlich jede öffentliche.
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.AddRange(trusted);
            policy.ExtraStore.AddRange(trusted);
        }
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = _endpoint.Host, CertificateChainPolicy = policy }, ct);
    }

    private async Task<(int Tag, AsnReader Body)> RequestAsync(Action<AsnWriter> operation, CancellationToken ct)
    {
        using var limit = Limit(ct);
        try
        {
            var id = await SendAsync(operation, null, limit.Token);
            var (tag, body, _) = await ReceiveAsync(id, limit.Token);
            return (tag, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"{_endpoint} antwortet nicht.");
        }
        catch (AsnContentException ex)
        {
            throw new LdapException(-1, ex.Message);
        }
    }

    private CancellationTokenSource Limit(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_endpoint.Timeout);
        return limit;
    }

    private async Task<int> SendAsync(Action<AsnWriter> operation, Action<AsnWriter>? controls, CancellationToken ct)
    {
        var id = ++_id;
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(id);
            operation(writer);
            if (controls is not null)
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true))) controls(writer);
            }
        }
        await _stream.WriteAsync(writer.Encode(), ct);
        await _stream.FlushAsync(ct);
        return id;
    }

    private async Task<(int Tag, AsnReader Body, AsnReader? Controls)> ReceiveAsync(int id, CancellationToken ct)
    {
        while (true)
        {
            var message = new AsnReader(await ReadMessageAsync(ct), AsnEncodingRules.BER).ReadSequence();
            if (!message.TryReadInt32(out var answered)) throw new LdapException(-1, "Die Antwort hat keine Nummer.");
            var tag = message.PeekTag();
            if (tag.TagClass != TagClass.Application) throw new LdapException(-1, "Die Antwort ist unlesbar.");
            // Nummer 0: Der Server beendet die Verbindung und sagt, warum.
            if (answered == 0) throw new IOException($"{_endpoint} hat die Verbindung beendet.");
            var body = new AsnReader(message.ReadEncodedValue(), AsnEncodingRules.BER);
            if (answered != id) continue;
            var controls = message.HasData && message.PeekTag() is { TagClass: TagClass.ContextSpecific, TagValue: 0 } found ? message.ReadSequence(found) : null;
            return (tag.TagValue, body, controls);
        }
    }

    private async Task<byte[]> ReadMessageAsync(CancellationToken ct)
    {
        var head = new byte[6];
        await _stream.ReadExactlyAsync(head.AsMemory(0, 2), ct);
        if (head[0] != 0x30) throw new LdapException(-1, "Der Server spricht kein LDAP.");
        var length = (int)head[1];
        var used = 2;
        if (length >= 0x80)
        {
            var count = length & 0x7f;
            if (count is 0 or > 4) throw new LdapException(-1, "Die Antwort ist unlesbar.");
            await _stream.ReadExactlyAsync(head.AsMemory(2, count), ct);
            long size = 0;
            for (var i = 0; i < count; i++) size = (size << 8) | head[2 + i];
            if (size > MaxMessage) throw new LdapException(-1, "Die Antwort ist zu groß.");
            length = (int)size;
            used += count;
        }
        var message = new byte[used + length];
        head.AsSpan(0, used).CopyTo(message);
        await _stream.ReadExactlyAsync(message.AsMemory(used), ct);
        return message;
    }

    private static LdapEntry ReadEntry(AsnReader body)
    {
        var entry = body.ReadSequence(Application(4));
        var dn = Encoding.UTF8.GetString(entry.ReadOctetString());
        var attributes = new Dictionary<string, IReadOnlyList<byte[]>>(StringComparer.OrdinalIgnoreCase);
        var list = entry.ReadSequence();
        while (list.HasData)
        {
            var attribute = list.ReadSequence();
            var name = Encoding.UTF8.GetString(attribute.ReadOctetString());
            var values = new List<byte[]>();
            var set = attribute.ReadSetOf(skipSortOrderValidation: true);
            while (set.HasData) values.Add(set.ReadOctetString());
            // Große Listen teilt Active Directory auf: „member;range=0-1499“
            attributes[name.Split(';')[0]] = values;
        }
        return new LdapEntry(dn, attributes);
    }

    private static void ReadResult(AsnReader result)
    {
        var code = (int)result.ReadEnumeratedValue<ResultCode>();
        _ = result.ReadOctetString();
        var message = Encoding.UTF8.GetString(result.ReadOctetString()).Trim('\0', ' ', '\n', '\r');
        if (code != 0) throw new LdapException(code, message.Length > 0 ? message : $"LDAP {code}");
    }

    private static void WritePaging(AsnWriter writer, int size, byte[] cookie)
    {
        var value = new AsnWriter(AsnEncodingRules.BER);
        using (value.PushSequence())
        {
            value.WriteInteger(size);
            value.WriteOctetString(cookie);
        }
        using (writer.PushSequence())
        {
            writer.WriteOctetString(Encoding.ASCII.GetBytes(PagedResults));
            writer.WriteOctetString(value.Encode());
        }
    }

    private static byte[] ReadCookie(AsnReader? controls)
    {
        while (controls?.HasData == true)
        {
            var control = controls.ReadSequence();
            var type = Encoding.ASCII.GetString(control.ReadOctetString());
            if (control.HasData && control.PeekTag().HasSameClassAndValue(Asn1Tag.Boolean)) control.ReadBoolean();
            if (type != PagedResults || !control.HasData) continue;
            var value = new AsnReader(control.ReadOctetString(), AsnEncodingRules.BER).ReadSequence();
            value.ReadInteger();
            return value.ReadOctetString();
        }
        return [];
    }

    private static Asn1Tag Application(int number) => new(TagClass.Application, number, isConstructed: true);

    private enum Scope
    {
        Base = 0,
        Subtree = 2,
    }

    private enum Aliases
    {
        Never = 0,
    }

    private enum ResultCode;
}
