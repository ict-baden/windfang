// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using IctBaden.Inspection.Scanners;

namespace IctBaden.Inspection.Tests.Scanners;

/// <summary>ICAP nach RFC 3507 gegen einen Nachbau, der Abstände und Blöcke nachrechnet.</summary>
public sealed class IcapTests
{
    private static readonly byte[] Text = "harmloser Inhalt"u8.ToArray();

    private static IcapScanner Client(FakeIcap server, int seconds = 120) => new(
        new() { Id = "icap", Kind = ScannerKind.Icap, MaxBytes = 1 << 20, Timeout = TimeSpan.FromSeconds(seconds) }, IcapScanner.ParseAddress($"icap://127.0.0.1:{server.Port}/pruefen?a=b")!);

    private static async Task<ScanResult> ScanAsync(byte[]? reply, byte[]? content = null)
    {
        await using var server = new FakeIcap { Reply = _ => reply };
        var result = await Client(server).ScanAsync(new TestSource(content ?? Text), default);
        Assert.Empty(server.Violations);
        return result;
    }

    private static Task<ScanResult> ScanAsync(string reply) => ScanAsync(Encoding.ASCII.GetBytes(reply));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65536)]
    [InlineData(2_500_001)]
    public async Task Sauber_ist_204_oder_derselbe_Inhalt(int size)
    {
        var content = RandomNumberGenerator.GetBytes(size);
        await using var server = new FakeIcap();
        Assert.Equal(ScanOutcome.Clean, (await Client(server).ScanAsync(new TestSource(content, 5000), default)).Outcome);
        server.Reply = body => size == 0 ? "ICAP/1.0 200 OK\r\nISTag: a\r\nEncapsulated: res-hdr=0, null-body=19\r\n\r\nHTTP/1.1 200 OK\r\n\r\n"u8.ToArray() : FakeIcap.Ok(body);
        Assert.Equal(ScanOutcome.Clean, (await Client(server).ScanAsync(new TestSource(content, 5000), default)).Outcome);
        Assert.Equal(2, server.Received.Count(h => h == Convert.ToHexStringLower(SHA256.HashData(content))));
        Assert.Empty(server.Violations);
    }

    [Fact]
    public async Task Ein_veraenderter_Inhalt_ist_ein_Fund()
    {
        var changed = (byte[])Text.Clone();
        changed[^1] ^= 1;
        foreach (var body in new[] { changed, Text[..^1], [.. Text, 0], "<html>gesperrt</html>"u8.ToArray() })
        {
            var result = await ScanAsync(FakeIcap.Ok(body));
            Assert.Equal((ScanOutcome.Infected, ScannerReasons.ContentChanged), (result.Outcome, result.Reason));
        }
    }

    [Theory]
    [InlineData("X-Infection-Found: Type=0; Resolution=2; Threat=Test.Fund;", ScanOutcome.Infected, "Test.Fund")]
    [InlineData("X-Virus-ID: Test.Fund", ScanOutcome.Infected, "Test.Fund")]
    [InlineData("X-Violations-Found: 1\r\n\tdatei.bin\r\n\tTest.Fund\r\n\t0\r\n\t0", ScanOutcome.Infected, "Test.Fund")]
    [InlineData("X-Violations-Found: 0", ScanOutcome.Clean, null)]
    [InlineData("X-Response-Info: Blocked", ScanOutcome.Infected, "Blocked")]
    [InlineData("X-Response-Info: Allowed", ScanOutcome.Clean, null)]
    [InlineData("X-Response-Info: Vielleicht", ScanOutcome.Unchecked, null)]
    [InlineData("X-Infection-Found: Type=0; Threat=Heuristics.Limits.Exceeded.MaxFileSize;", ScanOutcome.Unchecked, "Heuristics.Limits.Exceeded.MaxFileSize")]
    public async Task Fundkoepfe_zaehlen_auch_neben_einer_sauberen_Antwort(string header, ScanOutcome outcome, string? threat)
    {
        var unchanged = await ScanAsync($"ICAP/1.0 204 No Content\r\nISTag: a\r\n{header}\r\n\r\n");
        var body = await ScanAsync(FakeIcap.Ok(Text, extra: header + "\r\n"));
        var inside = await ScanAsync(FakeIcap.Ok(Text, http: "HTTP/1.1 200 OK\r\n" + header));
        Assert.All(new[] { unchanged, body, inside }, r => Assert.Equal((outcome, threat), (r.Outcome, r.Threat)));
    }

    [Theory]
    [InlineData("HTTP/1.1 403 Forbidden", ScanOutcome.Infected, ScannerReasons.ContentChanged)]
    [InlineData("HTTP/1.1 302 Found", ScanOutcome.Infected, ScannerReasons.ContentChanged)]
    [InlineData("HTTP/1.1 502 Bad Gateway", ScanOutcome.Unchecked, ScannerReasons.Error)]
    public async Task Eine_andere_Seite_ist_nie_sauber(string http, ScanOutcome outcome, string reason)
    {
        var result = await ScanAsync(FakeIcap.Ok(Text, http));
        Assert.Equal((outcome, reason), (result.Outcome, result.Reason));
    }

    [Theory]
    [InlineData("ICAP/1.0 204 No Content\r\n\r\n", ScannerReasons.UnexpectedReply)] // ohne ISTag
    [InlineData("ICAP/1.0 100 Continue\r\nISTag: a\r\n\r\n", ScannerReasons.Error)]
    [InlineData("ICAP/1.0 206 Partial\r\nISTag: a\r\n\r\n", ScannerReasons.Error)]
    [InlineData("ICAP/1.0 404 Not Found\r\nISTag: a\r\n\r\n", ScannerReasons.Error)]
    [InlineData("ICAP/1.0 500 Error\r\nISTag: a\r\n\r\n", ScannerReasons.Error)]
    [InlineData("ICAP/1.0 503 Busy\r\nISTag: a\r\n\r\n", ScannerReasons.Error)]
    [InlineData("HTTP/1.1 204 No Content\r\nISTag: a\r\n\r\n", ScannerReasons.UnexpectedReply)]
    [InlineData("ICAP/1.0 204 No Content\r\nISTag: a\r\n", ScannerReasons.Disconnected)] // Kopf endet nicht
    [InlineData("ICAP/1.0 200 OK\r\nISTag: a\r\n\r\n", ScannerReasons.UnexpectedReply)] // ohne Encapsulated
    [InlineData("Unsinn\r\n\r\n", ScannerReasons.UnexpectedReply)]
    public async Task Alles_andere_ist_nicht_geprueft(string reply, string reason)
    {
        var result = await ScanAsync(reply);
        Assert.Equal((ScanOutcome.Unchecked, reason, true), (result.Outcome, result.Reason, result.Transient));
    }

    [Fact]
    public async Task Falsche_Laengen_sind_nicht_geprueft()
    {
        Assert.Equal(ScanOutcome.Unchecked, (await ScanAsync(FakeIcap.Ok(Text, offset: 1))).Outcome);
        Assert.Equal(ScanOutcome.Unchecked, (await ScanAsync(FakeIcap.Ok(Text, offset: -1))).Outcome);
        Assert.Equal(ScanOutcome.Unchecked, (await ScanAsync(FakeIcap.Ok(Text, size: "zz"))).Outcome);
        Assert.Equal(ScanOutcome.Unchecked, (await ScanAsync(FakeIcap.Ok(Text, size: "-8"))).Outcome);
        Assert.Equal(ScanOutcome.Unchecked, (await ScanAsync(FakeIcap.Ok(Text, size: "7"))).Outcome);
        Assert.Equal(ScannerReasons.Disconnected, (await ScanAsync(FakeIcap.Ok(Text, end: ""))).Reason); // ohne letzten Block
        Assert.Equal(ScannerReasons.UnexpectedReply, (await ScanAsync("ICAP/1.0 204 OK\r\nISTag: a\r\nX: " + new string('a', 200_000) + "\r\n\r\n")).Reason);
    }

    [Fact]
    public async Task Ausfaelle_sind_nicht_geprueft()
    {
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Disconnected), (await ScanAsync((byte[]?)null)) is var r ? (r.Outcome, r.Reason) : default);

        await using var early = new FakeIcap { Early = FakeIcap.Clean };
        Assert.Equal(ScanOutcome.Unchecked, (await Client(early).ScanAsync(new TestSource(new byte[64 << 20]), default)).Outcome);

        await using var hanging = new FakeIcap { HangOnScan = true };
        Assert.Equal((ScanOutcome.Unchecked, ScannerReasons.Timeout), (await Client(hanging, 1).ScanAsync(new TestSource(Text), default)) is var h ? (h.Outcome, h.Reason) : default);
    }

    [Theory]
    [InlineData("ICAP/1.0 200 OK\r\nMethods: RESPMOD, OPTIONS\r\nISTag: \"abc\"\r\nService: Dienst 5\r\n\r\n", null)]
    [InlineData("ICAP/1.0 200 OK\r\nMethods: REQMOD\r\nISTag: abc\r\n\r\n", ScannerReasons.UnexpectedReply)]
    [InlineData("ICAP/1.0 200 OK\r\nMethods: RESPMOD\r\n\r\n", ScannerReasons.UnexpectedReply)]
    [InlineData("ICAP/1.0 404 Service not found\r\nISTag: abc\r\n\r\n", ScannerReasons.Error)]
    public async Task Fragt_den_Dienst_nach_seinen_Faehigkeiten(string options, string? reason)
    {
        await using var server = new FakeIcap { Options = options };
        var status = await Client(server).StatusAsync(default);
        Assert.Equal((reason is null, reason), (status.Ready, status.Reason));
        if (reason is null) Assert.Equal(("Dienst 5", "abc", null), (status.EngineVersion, status.SignatureStamp, status.SignaturesAt));
    }

    [Theory]
    [InlineData("icap://host/avscan", true)]
    [InlineData("icaps://host:11344/avscan", true)]
    [InlineData("http://host/avscan", false)]
    [InlineData("icap://user:geheim@host/avscan", false)]
    [InlineData("host:1344", false)]
    public void Prueft_die_Adresse(string address, bool valid) => Assert.Equal(valid, IcapScanner.ParseAddress(address) is not null);
}
