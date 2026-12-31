// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace IctBaden.Inspection.Scanners;

/// <summary>
/// ClamAV über <c>clamd</c>: je Datei eine Verbindung mit <c>INSTREAM</c>. Nach dem Handbuch clamd(8) geschrieben, kein Code von ClamAV.
/// </summary>
internal sealed partial class ClamAvScanner(ScannerSettings settings, EndPoint target) : ScannerEngine(settings)
{
    private const int MaxReply = 4096;

    protected override async Task<ScannerStatus> QueryAsync(CancellationToken ct)
    {
        await using var link = await ScannerLink.ConnectAsync(target, null, Settings.ConnectTimeout, ct);
        await Exchange.WriteAsync(link, "zVERSION\0"u8.ToArray(), Settings.StallTimeout, ct);
        return ClamdReply.Version(await ReadReplyAsync(link, ct));
    }

    protected override async Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        await using var link = await ScannerLink.ConnectAsync(target, null, Settings.ConnectTimeout, ct);
        var result = await Exchange.RunAsync((progress, stop) => SendAsync(link, content, progress, stop), stop => ReadReplyAsync(link, stop), ct);
        if (result.Reply is null) throw result.Error ?? new ScannerException(ScannerReasons.UnexpectedReply);
        var answer = ClamdReply.Scan(result.Reply);
        if (answer.Outcome != ScanOutcome.Clean || result.Sent) return answer;
        // „OK“ vor dem Ende der Datei kann nicht für die ganze Datei gelten
        return ScanAnswer.Unchecked(result.Error is null ? ScannerReasons.UnexpectedReply : Explain(result.Error, ct.IsCancellationRequested));
    }

    private async Task SendAsync(Stream link, IInspectionSource content, SendProgress progress, CancellationToken ct)
    {
        await Exchange.WriteAsync(link, "zINSTREAM\0"u8.ToArray(), Settings.StallTimeout, ct);
        var reader = new SourceReader(content);
        var block = new byte[4 + SourceReader.BlockSize];
        while (await reader.ReadAsync(block.AsMemory(4), ct) is > 0 and var read)
        {
            BinaryPrimitives.WriteInt32BigEndian(block, read);
            await Exchange.WriteAsync(link, block.AsMemory(0, 4 + read), Settings.StallTimeout, ct);
        }
        progress.StartLastWrite();
        await Exchange.WriteAsync(link, new byte[4], Settings.StallTimeout, ct);
    }

    /// <summary>Liest bis zum Nullbyte. „COMMAND READ TIMED OUT“ endet als einzige Antwort mit einem Zeilenumbruch; er bleibt stehen, damit kein „OK“ so durchgeht.</summary>
    private static async Task<string> ReadReplyAsync(Stream link, CancellationToken ct)
    {
        var buffer = new byte[MaxReply];
        var filled = 0;
        while (true)
        {
            var read = await link.ReadAsync(buffer.AsMemory(filled), ct);
            if (read == 0)
            {
                if (filled > 0 && buffer[filled - 1] == '\n') return Encoding.Latin1.GetString(buffer, 0, filled);
                throw new ScannerException(filled == 0 ? ScannerReasons.Disconnected : ScannerReasons.UnexpectedReply);
            }
            var end = Array.IndexOf(buffer, (byte)0, filled, read);
            filled += read;
            if (end >= 0)
            {
                if (end != filled - 1) throw new ScannerException(ScannerReasons.UnexpectedReply);
                return Encoding.Latin1.GetString(buffer, 0, end);
            }
            if (filled == buffer.Length) throw new ScannerException(ScannerReasons.UnexpectedReply);
        }
    }

    /// <summary>Versteht <c>tcp://host:port</c> und <c>unix:/pfad</c>.</summary>
    public static EndPoint? ParseAddress(string address)
    {
        if (address.StartsWith("unix:", StringComparison.OrdinalIgnoreCase))
        {
            var path = address[5..];
            if (path.StartsWith("//", StringComparison.Ordinal)) path = path[2..];
            if (!Path.IsPathFullyQualified(path)) return null;
            try
            {
                return new UnixDomainSocketEndPoint(path);
            }
            catch (Exception e) when (e is ArgumentException or PlatformNotSupportedException)
            {
                return null;
            }
        }
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != "tcp" || uri.Host.Length == 0) return null;
        if (uri.UserInfo.Length > 0 || uri.PathAndQuery is not ("" or "/") || uri.Fragment.Length > 0) return null;
        var port = uri.IsDefaultPort || uri.Port < 0 ? 3310 : uri.Port;
        return port is > 0 and <= 65535 ? ScannerAddress.EndPoint(uri, port) : null;
    }
}

/// <summary>Adresse aus einer URL: feste IP oder Name.</summary>
internal static class ScannerAddress
{
    public static EndPoint EndPoint(Uri uri, int port) =>
        IPAddress.TryParse(uri.DnsSafeHost, out var ip) ? new IPEndPoint(ip, port) : new DnsEndPoint(uri.DnsSafeHost, port);
}

/// <summary>Versteht die Antworten von <c>clamd</c>.</summary>
internal static partial class ClamdReply
{
    /// <summary>„Sauber“ nur bei genau <c>stream: OK</c>.</summary>
    public static ScanAnswer Scan(string reply)
    {
        const string Prefix = "stream: ", Found = " FOUND", Error = "ERROR";
        if (reply == "stream: OK") return ScanAnswer.Clean;
        if (reply.StartsWith(Prefix, StringComparison.Ordinal) && reply.EndsWith(Found, StringComparison.Ordinal) && reply.Length > Prefix.Length + Found.Length)
            return ScanAnswer.Found(reply[Prefix.Length..^Found.Length]);
        if (reply.StartsWith("COMMAND READ TIMED OUT", StringComparison.Ordinal)) return ScanAnswer.Unchecked(ScannerReasons.Timeout);
        if (!reply.EndsWith(Error, StringComparison.Ordinal)) return ScanAnswer.Unchecked(ScannerReasons.UnexpectedReply);
        if (reply.Contains("size limit exceeded", StringComparison.OrdinalIgnoreCase)) return ScanAnswer.Unchecked(ScannerReasons.TooLarge);
        var damaged = reply.Contains("Malformed", StringComparison.OrdinalIgnoreCase) || reply.Contains("Bad format", StringComparison.OrdinalIgnoreCase);
        return ScanAnswer.Unchecked(damaged ? ScannerReasons.FileDamaged : ScannerReasons.Error);
    }

    /// <summary>
    /// <c>ClamAV 1.4.7/28210/Sun Dec 13 06:26:32 2026</c>. Das Datum nennt keine Zeitzone und wird als UTC gelesen; der Fehler bleibt unter einem Tag.
    /// Ohne Datum fehlt nur <see cref="ScannerStatus.SignaturesAt"/>, darüber entscheidet der Aufrufer.
    /// </summary>
    public static ScannerStatus Version(string reply)
    {
        var match = VersionLine().Match(reply);
        if (!match.Success)
        {
            var off = reply == "COMMAND UNAVAILABLE";
            return new(false, off ? ScannerReasons.SignaturesUnknown : ScannerReasons.UnexpectedReply, null, null, null);
        }
        var engine = "ClamAV " + ScannerText.Tidy(match.Groups[1].Value, 60);
        if (!match.Groups[2].Success) return new(true, null, engine, null, null);
        DateTimeOffset? at = DateTimeOffset.TryParseExact(match.Groups[3].Value, "ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var parsed) ? parsed : null;
        return new(true, null, engine, at, ScannerText.Tidy(match.Groups[2].Value + "/" + match.Groups[3].Value));
    }

    [GeneratedRegex(@"\AClamAV ([^/\r\n]{1,100})(?:/(\d{1,12})/([^/\r\n]{1,40}))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionLine();
}
