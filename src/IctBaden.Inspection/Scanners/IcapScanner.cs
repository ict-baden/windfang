// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace IctBaden.Inspection.Scanners;

/// <summary>
/// ICAP nach RFC 3507, nur OPTIONS und RESPMOD. Bewusst ohne <c>Preview</c>: Damit dürfte der Server nach den ersten Bytes „unverändert“ antworten.
/// </summary>
internal sealed class IcapScanner(ScannerSettings settings, Uri service) : ScannerEngine(settings)
{
    private readonly EndPoint _target = ScannerAddress.EndPoint(service, PortOf(service));
    private readonly string? _tlsHost = service.Scheme == "icaps" ? service.DnsSafeHost : null;
    private readonly string _host = service.IsDefaultPort || service.Port < 0 ? service.Host : service.Host + ":" + service.Port;

    /// <summary>ICAP nennt nur eine Kennung (<c>ISTag</c>), nie das Alter der Signaturen.</summary>
    public override bool ReportsSignatureAge => false;

    protected override async Task<ScannerStatus> QueryAsync(CancellationToken ct)
    {
        await using var link = await ConnectAsync(ct);
        await Exchange.WriteAsync(link, Encoding.ASCII.GetBytes($"OPTIONS {service.AbsoluteUri} ICAP/1.0\r\nHost: {_host}\r\nConnection: close\r\nEncapsulated: null-body=0\r\n\r\n"), Settings.StallTimeout, ct);
        var reader = new IcapReader(link);
        var (status, headers) = await reader.HeadAsync("ICAP/1.0", ct);
        if (status != 200) throw new ScannerException(ScannerReasons.Error);
        var tag = Tag(headers) ?? throw new ScannerException(ScannerReasons.UnexpectedReply);
        var methods = headers.Get("Methods") ?? "";
        if (!methods.Contains("RESPMOD", StringComparison.OrdinalIgnoreCase)) throw new ScannerException(ScannerReasons.UnexpectedReply);
        return new(true, null, ScannerText.Tidy(headers.Get("Service"), 100) ?? "ICAP", null, tag);
    }

    protected override async Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        await using var link = await ConnectAsync(ct);
        using var sent = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var result = await Exchange.RunAsync((progress, stop) => SendAsync(link, content, sent, progress, stop), stop => ReceiveAsync(link, content.Length, stop), ct);
        if (result.Reply is not { } reply) throw result.Error ?? new ScannerException(ScannerReasons.UnexpectedReply);

        var answer = Judge(reply, content.Length);
        if (answer.Outcome != ScanOutcome.Clean) return answer;
        if (!result.Sent) return ScanAnswer.Unchecked(result.Error is null ? ScannerReasons.UnexpectedReply : Explain(result.Error, ct.IsCancellationRequested));
        if (reply.Status == 200 && content.Length > 0 && !sent.GetHashAndReset().AsSpan().SequenceEqual(reply.BodyHash)) return ScanAnswer.Found(null, ScannerReasons.ContentChanged);
        return ScanAnswer.Clean;
    }

    /// <summary>„Sauber“ ist nur 204, oder 200 mit unverändertem Rumpf, jeweils ohne jeden Hinweis auf einen Fund.</summary>
    private static ScanAnswer Judge(IcapReply reply, long length)
    {
        foreach (var headers in new[] { reply.Headers, reply.HttpHeaders })
        {
            if (Threat(headers) is { } finding) return finding;
        }
        if (reply.Status is not (200 or 204)) return ScanAnswer.Unchecked(ScannerReasons.Error);
        if (Tag(reply.Headers) is null) return ScanAnswer.Unchecked(ScannerReasons.UnexpectedReply);
        if (reply.Status == 204) return ScanAnswer.Clean;
        // Fehlerseite des Scanners oder Sperrseite anstelle der Datei
        if (reply.HttpStatus >= 500) return ScanAnswer.Unchecked(ScannerReasons.Error);
        return reply.HttpStatus == 200 && reply.BodyLength == length ? ScanAnswer.Clean : ScanAnswer.Found(null, ScannerReasons.ContentChanged);
    }

    /// <summary>Fundköpfe sind nicht genormt; verbreitet sind die aus draft-stecher-icap-subid und <c>X-Response-Info</c>.</summary>
    private static ScanAnswer? Threat(IcapHeaders headers)
    {
        if (headers.Get("X-Infection-Found") is { } infection)
        {
            var name = infection.Split(';').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("Threat=", StringComparison.OrdinalIgnoreCase));
            return ScanAnswer.Found(name is null ? headers.Get("X-Virus-ID") ?? infection : name[7..]);
        }
        if ((headers.Get("X-Virus-ID") ?? headers.Get("X-Virus-Name")) is { Length: > 0 } virus) return ScanAnswer.Found(virus);
        if (headers.Get("X-Violations-Found") is { } violations)
        {
            // Mehrzeilig: Anzahl, dann je Fund Datei, Name, Nummer, Maßnahme
            var lines = violations.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (lines is not ["0"]) return ScanAnswer.Found(lines.Length > 2 ? lines[2] : violations);
        }
        if (headers.Get("X-Response-Info") is { } info && !info.Equals("Allowed", StringComparison.OrdinalIgnoreCase))
            return info.Contains("Block", StringComparison.OrdinalIgnoreCase) ? ScanAnswer.Found(info) : ScanAnswer.Unchecked(ScannerReasons.UnexpectedReply);
        return null;
    }

    private async Task SendAsync(Stream link, IInspectionSource content, IncrementalHash hash, SendProgress progress, CancellationToken ct)
    {
        const string Request = "GET http://windfang.invalid/file HTTP/1.1\r\nHost: windfang.invalid\r\n\r\n";
        var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {content.Length}\r\n\r\n";
        var head = $"RESPMOD {service.AbsoluteUri} ICAP/1.0\r\nHost: {_host}\r\nAllow: 204\r\nConnection: close\r\n"
            + $"Encapsulated: req-hdr=0, res-hdr={Request.Length}, res-body={Request.Length + response.Length}\r\n\r\n";
        await Exchange.WriteAsync(link, Encoding.ASCII.GetBytes(head + Request + response), Settings.StallTimeout, ct);

        // Blocklänge als acht Hexziffern vor, Zeilenende hinter den Daten: ein Schreibvorgang je Block
        var reader = new SourceReader(content);
        var block = new byte[10 + SourceReader.BlockSize + 2];
        while (await reader.ReadAsync(block.AsMemory(10, SourceReader.BlockSize), ct) is > 0 and var read)
        {
            Encoding.ASCII.GetBytes($"{read:x8}\r\n", block);
            hash.AppendData(block, 10, read);
            "\r\n"u8.CopyTo(block.AsSpan(10 + read));
            await Exchange.WriteAsync(link, block.AsMemory(0, 12 + read), Settings.StallTimeout, ct);
        }
        progress.StartLastWrite();
        await Exchange.WriteAsync(link, "0\r\n\r\n"u8.ToArray(), Settings.StallTimeout, ct);
    }

    private static async Task<IcapReply> ReceiveAsync(Stream link, long length, CancellationToken ct)
    {
        var reader = new IcapReader(link);
        var (status, headers) = await reader.HeadAsync("ICAP/1.0", ct);
        if (status != 200) return new(status, headers, 0, IcapHeaders.None, 0, []);

        // Nur „res-hdr=0, res-body=n“ oder „res-hdr=0, null-body=n“; n muss zur Länge des Kopfs passen
        var parts = (headers.Get("Encapsulated") ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (parts is not ["res-hdr=0", var body] || body.Split('=') is not [var kind, var offset] || kind is not ("res-body" or "null-body")
            || !int.TryParse(offset, System.Globalization.NumberStyles.None, null, out var expected)) throw new ScannerException(ScannerReasons.UnexpectedReply);
        var start = reader.Consumed;
        var (httpStatus, httpHeaders) = await reader.HeadAsync("HTTP/1.", ct);
        if (reader.Consumed - start != expected) throw new ScannerException(ScannerReasons.UnexpectedReply);

        // Eine Sperrseite muss niemand lesen
        if (kind == "null-body" || httpStatus != 200) return new(status, headers, httpStatus, httpHeaders, 0, []);
        var (received, hash) = await reader.BodyAsync(length, ct);
        return new(status, headers, httpStatus, httpHeaders, received, hash);
    }

    private Task<Stream> ConnectAsync(CancellationToken ct) => ScannerLink.ConnectAsync(_target, _tlsHost, Settings.ConnectTimeout, ct);

    private static string? Tag(IcapHeaders headers) => ScannerText.Tidy(headers.Get("ISTag")?.Trim().Trim('"'), 100);

    private static int PortOf(Uri uri) => uri.IsDefaultPort || uri.Port < 0 ? uri.Scheme == "icaps" ? 11344 : 1344 : uri.Port;

    /// <summary>Versteht <c>icap://host[:port]/dienst</c> und <c>icaps://…</c>.</summary>
    public static Uri? ParseAddress(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "icap" or "icaps" && uri.Host.Length > 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && PortOf(uri) is > 0 and <= 65535 && uri.AbsoluteUri.All(c => c is > ' ' and <= '~') ? uri : null;
}

internal sealed record IcapReply(int Status, IcapHeaders Headers, int HttpStatus, IcapHeaders HttpHeaders, long BodyLength, byte[] BodyHash);

/// <summary>Kopfzeilen; mehrfache und fortgesetzte Zeilen mit <c>\n</c> verbunden.</summary>
internal sealed class IcapHeaders
{
    public static readonly IcapHeaders None = new();

    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string name) => _values.GetValueOrDefault(name);

    public void Add(string name, string value) => _values[name] = _values.TryGetValue(name, out var before) ? before + "\n" + value : value;
}

/// <summary>Liest ICAP-Antworten mit festen Grenzen.</summary>
internal sealed class IcapReader(Stream stream)
{
    private const int MaxHead = 64 * 1024, MaxLine = 16 * 1024;

    private readonly byte[] _buffer = new byte[64 * 1024];
    private int _start, _end;

    /// <summary>Bisher verbrauchte Bytes.</summary>
    public long Consumed { get; private set; }

    public async Task<(int Status, IcapHeaders Headers)> HeadAsync(string version, CancellationToken ct)
    {
        var begin = Consumed;
        var first = await LineAsync(ct);
        var parts = first.Split(' ', 3);
        if (!first.StartsWith(version, StringComparison.Ordinal) || parts.Length < 2 || parts[1].Length != 3 || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out var status))
            throw Unexpected();
        var headers = new IcapHeaders();
        string? name = null;
        while (await LineAsync(ct) is { Length: > 0 } line)
        {
            if (Consumed - begin > MaxHead) throw Unexpected();
            if (line[0] is ' ' or '\t')
            {
                headers.Add(name ?? throw Unexpected(), line.Trim());
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0) throw Unexpected();
            name = line[..colon].Trim();
            headers.Add(name, line[(colon + 1)..].Trim());
        }
        return (status, headers);
    }

    /// <summary>Liest den Rumpf in Blöcken bis zum Ende und bildet die Prüfsumme. Mehr als <paramref name="expected"/> Bytes liest es nicht weiter: Dann ist er verändert.</summary>
    public async Task<(long Length, byte[] Hash)> BodyAsync(long expected, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        while (true)
        {
            var line = await LineAsync(ct);
            var digits = line.Split(';', 2)[0].Trim();
            if (digits.Length is 0 or > 15 || !long.TryParse(digits, System.Globalization.NumberStyles.AllowHexSpecifier, null, out var size)) throw Unexpected();
            if (size == 0)
            {
                while (await LineAsync(ct) is { Length: > 0 }) { }
                return (total, hash.GetHashAndReset());
            }
            total += size;
            if (total > expected) return (total, []);
            while (size > 0)
            {
                if (_start == _end) await FillAsync(ct);
                var part = (int)Math.Min(size, _end - _start);
                hash.AppendData(_buffer, _start, part);
                Take(part);
                size -= part;
            }
            if ((await LineAsync(ct)).Length != 0) throw Unexpected();
        }
    }

    private async Task<string> LineAsync(CancellationToken ct)
    {
        var line = new StringBuilder();
        while (true)
        {
            if (_start == _end) await FillAsync(ct);
            var end = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
            var part = (end < 0 ? _end : end) - _start;
            if (line.Length + part > MaxLine) throw Unexpected();
            line.Append(Encoding.Latin1.GetString(_buffer, _start, part));
            Take(end < 0 ? part : part + 1);
            if (end < 0) continue;
            if (line.Length > 0 && line[^1] == '\r') line.Length--;
            return line.ToString();
        }
    }

    private void Take(int count)
    {
        _start += count;
        Consumed += count;
    }

    private async Task FillAsync(CancellationToken ct)
    {
        _start = 0;
        _end = 0;
        _end = await stream.ReadAsync(_buffer, ct);
        if (_end == 0) throw new ScannerException(ScannerReasons.Disconnected);
    }

    private static ScannerException Unexpected() => new(ScannerReasons.UnexpectedReply);
}
