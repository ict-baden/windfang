// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>Der Client für <c>clamd</c> gegen einen Nachbau, der jede Abweichung vom Protokoll meldet.</summary>
public sealed class ClamAvTests
{
    private static readonly byte[] Text = "harmloser Inhalt"u8.ToArray();

    internal static ScannerSettings Settings(int port) => new() { Id = "clamav", Kind = ScannerKind.ClamAv, Address = $"tcp://127.0.0.1:{port}", MaxBytes = 1 << 20, Timeout = TimeSpan.FromMinutes(2) };

    private static ClamAvScanner Client(FakeClamd server, Func<ScannerSettings, ScannerSettings>? change = null) =>
        new((change ?? (s => s))(Settings(server.Port)), new IPEndPoint(IPAddress.Loopback, server.Port));

    [Theory]
    [InlineData(0, 100)]
    [InlineData(1, 100)]
    [InlineData(65535, 1000)]
    [InlineData(65536, int.MaxValue)]
    [InlineData(65537, int.MaxValue)]
    [InlineData(3_000_001, 7777)]
    public async Task Sendet_jedes_Byte_im_richtigen_Rahmen(int size, int piece)
    {
        await using var server = new FakeClamd();
        var content = RandomNumberGenerator.GetBytes(size);

        var result = await Client(server).ScanAsync(new TestSource(content, piece), default);

        Assert.Equal(ScanOutcome.Clean, result.Outcome);
        Assert.Equal([Convert.ToHexStringLower(SHA256.HashData(content))], server.Received);
        Assert.Empty(server.Violations);
    }

    [Fact]
    public async Task Spricht_auch_ueber_einen_Unix_Socket()
    {
        using var folder = new TestFolder();
        var path = Path.Combine(folder.Path, "s");
        await using var server = new FakeClamd(path);
        var target = ClamAvScanner.ParseAddress("unix:" + path);
        Assert.NotNull(target);
        var client = new ClamAvScanner(Settings(1), target);

        Assert.True((await client.StatusAsync(default)).Ready);
        Assert.Equal(ScanOutcome.Clean, (await client.ScanAsync(new TestSource(Text), default)).Outcome);
        Assert.Equal(ScanOutcome.Infected, (await client.ScanAsync(new TestSource(Encoding.ASCII.GetBytes(Detection.Marker)), default)).Outcome);
    }

    [Theory]
    [InlineData("stream: OK\0", ScanOutcome.Clean, null, null)]
    [InlineData("stream: Win.Test-1 FOUND\0", ScanOutcome.Infected, "Win.Test-1", null)]
    [InlineData("stream: Boese\u0007\u0085! FOUND\0", ScanOutcome.Infected, "Boese??!", null)]
    [InlineData("stream: Heuristics.Limits.Exceeded.MaxFileSize FOUND\0", ScanOutcome.Unchecked, "Heuristics.Limits.Exceeded.MaxFileSize", ScannerReasons.LimitExceeded)]
    [InlineData("stream: Heuristics.Encrypted.Zip FOUND\0", ScanOutcome.Unchecked, "Heuristics.Encrypted.Zip", ScannerReasons.Encrypted)]
    [InlineData("INSTREAM size limit exceeded. ERROR\0", ScanOutcome.Unchecked, null, ScannerReasons.TooLarge)]
    [InlineData("stream: Can't allocate memory ERROR\0", ScanOutcome.Unchecked, null, ScannerReasons.Error)]
    [InlineData("stream: Bad format or broken data ERROR\0", ScanOutcome.Unchecked, null, ScannerReasons.FileDamaged)]
    [InlineData("COMMAND READ TIMED OUT\n", ScanOutcome.Unchecked, null, ScannerReasons.Timeout)]
    [InlineData("UNKNOWN COMMAND\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream: OK", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream: OK\n", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream: OK \0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream: ok\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream: OK\0stream: X FOUND\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("1: stream: OK\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("stream:  FOUND\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("\0", ScanOutcome.Unchecked, null, ScannerReasons.UnexpectedReply)]
    [InlineData("", ScanOutcome.Unchecked, null, ScannerReasons.Disconnected)]
    public async Task Versteht_nur_ausdrueckliche_Antworten(string reply, ScanOutcome outcome, string? threat, string? reason)
    {
        await using var server = new FakeClamd { Reply = _ => reply };

        var result = await Client(server).ScanAsync(new TestSource(Text), default);

        Assert.Equal((outcome, threat, reason), (result.Outcome, result.Threat, result.Reason));
        Assert.Equal(reason is ScannerReasons.Error or ScannerReasons.Timeout or ScannerReasons.UnexpectedReply or ScannerReasons.Disconnected, result.Transient);
    }

    [Fact]
    public async Task Liest_Antworten_auch_in_einzelnen_Bytes_und_begrenzt_ihre_Laenge()
    {
        await using var server = new FakeClamd { OneByteAtATime = true };
        Assert.Equal(ScanOutcome.Clean, (await Client(server).ScanAsync(new TestSource(Text), default)).Outcome);

        server.OneByteAtATime = false;
        server.Reply = _ => "stream: " + new string('A', 100_000) + " FOUND\0";
        Assert.Equal(ScannerReasons.UnexpectedReply, (await Client(server).ScanAsync(new TestSource(Text), default)).Reason);
    }

    [Theory]
    [InlineData("INSTREAM size limit exceeded. ERROR\0", ScanOutcome.Unchecked)]
    [InlineData("stream: OK\0", ScanOutcome.Unchecked)]
    [InlineData("stream: Win.Test-1 FOUND\0", ScanOutcome.Infected)]
    [InlineData(null, ScanOutcome.Unchecked)]
    public async Task Eine_Antwort_mitten_im_Senden_ist_nie_sauber(string? reply, ScanOutcome outcome)
    {
        // Groß genug, dass der Inhalt nicht in die Puffer des Betriebssystems passt
        await using var server = new FakeClamd { Early = (100_000, reply) };
        var result = await Client(server).ScanAsync(new TestSource(new byte[64 << 20]), default);

        // Trennt der Dienst mit ungelesenen Daten, kann seine Antwort verloren gehen; dann bleibt „getrennt“
        if (result.Reason == ScannerReasons.Disconnected) outcome = ScanOutcome.Unchecked;
        Assert.Equal(outcome, result.Outcome);
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task Stillstand_endet_mit_Zeitablauf()
    {
        await using var scanning = new FakeClamd { HangOnScan = true };
        var waiting = await Client(scanning, s => s with { Timeout = TimeSpan.FromSeconds(1) }).ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Timeout, true), (waiting.Outcome, waiting.Reason, waiting.Transient));

        // Nimmt nichts mehr an: Die Grenze für den Stillstand greift vor der Gesamtzeit
        await using var stuck = new FakeClamd { HangOnConnect = true };
        var stalled = await Client(stuck, s => s with { StallTimeout = TimeSpan.FromMilliseconds(500), Timeout = TimeSpan.FromHours(1) }).ScanAsync(new TestSource(new byte[64 << 20]), default);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Timeout), (stalled.Outcome, stalled.Reason));
        Assert.Equal(ScannerReasons.Timeout, (await Client(stuck, s => s with { ConnectTimeout = TimeSpan.FromMilliseconds(500) }).StatusAsync(default)).Reason);
    }

    [Fact]
    public async Task Ohne_Dienst_ist_nichts_sauber()
    {
        int port;
        await using (var server = new FakeClamd()) port = server.Port;
        var client = new ClamAvScanner(Settings(port), new IPEndPoint(IPAddress.Loopback, port));

        Assert.Equal((false, ScannerReasons.Unreachable), ((await client.StatusAsync(default)) is var s ? (s.Ready, s.Reason) : default));
        var result = await client.ScanAsync(new TestSource(Text), default);
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Unreachable, true), (result.Outcome, result.Reason, result.Transient));
    }

    [Fact]
    public async Task Ein_Fehler_im_eigenen_Inhalt_ist_kein_Ergebnis()
    {
        await using var server = new FakeClamd();
        var tooShort = await Client(server).ScanAsync(new TestSource(Text, announced: 1000), default);
        var broken = await Client(server).ScanAsync(new TestSource(Text, failure: new IOException("Platte")), default);

        Assert.All(new[] { tooShort, broken }, r => Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.SourceFailed), (r.Outcome, r.Reason)));
        Assert.Empty(server.Received);
    }

    [Fact]
    public async Task Nur_der_Abbruch_des_Aufrufers_wirft()
    {
        await using var server = new FakeClamd { HangOnScan = true };
        using var cancel = new CancellationTokenSource();
        var scan = Client(server).ScanAsync(new TestSource(Text), cancel.Token);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);
    }

    [Theory]
    [InlineData("ClamAV 1.4.7/28210/Sun Dec 13 06:26:32 2026\0", true, null, "ClamAV 1.4.7", "2026-12-13T06:26:32Z")]
    [InlineData("ClamAV 1.4.7/28190/Tue Dec  1 06:26:32 2026\0", true, null, "ClamAV 1.4.7", "2026-12-01T06:26:32Z")]
    [InlineData("ClamAV 1.4.7\0", true, null, "ClamAV 1.4.7", null)]
    [InlineData("ClamAV 1.4.7/28210/gestern\0", true, null, "ClamAV 1.4.7", null)]
    [InlineData("COMMAND UNAVAILABLE\0", false, ScannerReasons.SignaturesUnknown, null, null)]
    [InlineData("HTTP/1.1 400 Bad Request\0", false, ScannerReasons.UnexpectedReply, null, null)]
    public async Task Liest_Stand_und_Alter_der_Signaturen(string reply, bool ready, string? reason, string? engine, string? at)
    {
        await using var server = new FakeClamd { Version = reply };
        var status = await Client(server).StatusAsync(default);
        Assert.Equal((ready, reason, engine), (status.Ready, status.Reason, status.EngineVersion));
        Assert.Equal(at is null ? null : DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture), status.SignaturesAt);
    }

    [Theory]
    [InlineData("tcp://127.0.0.1:3310", true)]
    [InlineData("tcp://clamav", true)]
    [InlineData("tcp://[::1]:3310", true)]
    [InlineData("127.0.0.1:3310", false)]
    [InlineData("http://127.0.0.1:3310", false)]
    [InlineData("tcp://user@host:3310", false)]
    [InlineData("tcp://host:3310/pfad", false)]
    [InlineData("unix:relativ.sock", false)]
    [InlineData("", false)]
    public void Prueft_die_Adresse(string address, bool valid) => Assert.Equal(valid, ClamAvScanner.ParseAddress(address) is not null);
}
