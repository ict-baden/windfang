// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Package;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Approval;

namespace Windfang.Tests.Package;

/// <summary>Signiertes Paket: Schreiben, Abholen und strenges Lesen ohne Server (Abnahme 12).</summary>
public sealed class PackageTests
{
    [DbTheory]
    public async Task A_package_is_an_ordinary_zip_that_proves_itself(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        gate.Inspections.Judge = f => f.Name.StartsWith("leer", StringComparison.Ordinal) ? Verdict.Notice : Verdict.Allowed;
        var (ticket, bytes) = await WriteAsync(gate, ("rezept.csv", "Menge;Zutat\n5;Hefe\n"), ("rezept.csv", "gleicher Name"), ("Übersicht 中文.txt", "ü"), ("leer.txt", ""), ("CON", "reserviert"));
        var packages = gate.Server.Get<PackageService>();
        Assert.Equal(bytes.Length, await packages.SizeAsync(ticket));

        var identity = await packages.IdentityAsync();
        Assert.Matches(@"^\d{5}( \d{5}){7}$", identity.Fingerprint);
        var report = await PackageReader.VerifyAsync(new Dribble(bytes), identity.Fingerprint.Replace(" ", "-", StringComparison.Ordinal));
        Assert.Equal((identity.Fingerprint, bytes.Length), (report.Fingerprint, report.Size));
        Assert.Equal(("Test", ticket.Number, "Rezepte", Side.Office, Side.Plant, "Name lena", "Name paul"),
            (report.Manifest.Server.Name, report.Manifest.Shipment.Number, report.Manifest.Shipment.Route.Name, report.Manifest.Shipment.Route.From, report.Manifest.Shipment.Route.To, report.Manifest.Shipment.Sender.Name, report.Manifest.CollectedBy.Name));
        Assert.Equal((DecisionKind.Approved, "Name frank"), Assert.Single(report.Manifest.Decisions) is var d ? (d.Kind, d.Person.Name) : default);
        Assert.Equal(["files/1/rezept.csv", "files/2/rezept.csv", "files/3/Übersicht 中文.txt", "files/4/leer.txt", "files/5/file"], report.Manifest.Files.Select(f => f.Path)); // CON ist unter Windows kein Dateiname
        Assert.Equal(("CON", Verdict.Notice), (report.Manifest.Files[4].Name, report.Manifest.Files[3].Verdict!.Value));

        // Jedes gewöhnliche Programm kann es öffnen.
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(["windfang.json", "windfang.sig", "slip.html", .. report.Manifest.Files.Select(f => f.Path)], zip.Entries.Select(e => e.FullName));
        Assert.Equal("Menge;Zutat\n5;Hefe\n", await new StreamReader(zip.GetEntry("files/1/rezept.csv")!.Open()).ReadToEndAsync());
        foreach (var (entry, file) in zip.Entries.Skip(3).Zip(report.Manifest.Files)) Assert.Equal((file.Size, file.Size, file.Crc32), (entry.Length, entry.CompressedLength, entry.Crc32.ToString("x8")));

        // Und jedes kann die Signatur prüfen, auch ohne Windfang: RSASSA-PSS mit SHA-256 über windfang.json.
        using var key = RSA.Create();
        key.ImportFromPem((string)JsonNode.Parse(Read(zip, "windfang.json"))!["server"]!["publicKey"]!);
        Assert.Equal(identity.PublicKey, key.ExportSubjectPublicKeyInfoPem());
        Assert.True(key.VerifyData(Read(zip, "windfang.json"), Read(zip, "windfang.sig"), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
    }

    /// <summary>Kein Byte lässt sich ändern, weglassen oder anhängen, ohne dass es auffällt.</summary>
    [Fact]
    public async Task Every_change_to_a_package_is_noticed()
    {
        await using var gate = await Gate.OpenAsync();
        var (_, bytes) = await WriteAsync(gate, ("a.csv", "1;2"), ("b.csv", "3"));
        await PackageReader.VerifyAsync(new MemoryStream(bytes));
        var codes = new HashSet<string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, bytes.Length), async (i, ct) =>
        {
            var changed = bytes.ToArray();
            changed[i] ^= (byte)(1 << i % 8);
            var error = await Assert.ThrowsAsync<ApiException>(() => PackageReader.VerifyAsync(new MemoryStream(changed), null, ct));
            lock (codes) codes.Add(error.Code);
        });
        Assert.Subset(new HashSet<string> { "WFG-6001", "WFG-6002", "WFG-6003", "WFG-6004", "WFG-6006" }, codes);
        await Parallel.ForEachAsync(Enumerable.Range(0, bytes.Length), async (length, ct) =>
        {
            var error = await Assert.ThrowsAsync<ApiException>(() => PackageReader.VerifyAsync(new MemoryStream(bytes, 0, length), null, ct));
            Assert.True(error.Code == PackageErrors.Incomplete.Code || length < 43, $"{length}: {error.Code}");
        });
        await PackageReader.VerifyAsync(new MemoryStream([.. bytes, 0])).Throws(PackageErrors.Altered);
        await PackageReader.VerifyAsync(new MemoryStream([.. bytes, .. bytes])).Throws(PackageErrors.Altered);
        await PackageReader.VerifyAsync(new MemoryStream([0, .. bytes])).Throws(PackageErrors.Unreadable);
        await PackageReader.VerifyAsync(new MemoryStream("PK, aber kein Paket"u8.ToArray())).Throws(PackageErrors.Unreadable);

        // Bis auf den Namen gleich große Dateien vertauscht, ein fehlender Schluss: Die Meldung sagt, was los ist.
        var at = Find(bytes, "1;2"u8);
        bytes[at] = (byte)'9';
        Assert.Equal("a.csv", (await PackageReader.VerifyAsync(new MemoryStream(bytes)).Throws(PackageErrors.FileCorrupt)).Args["file"]);
        bytes[at] = (byte)'1';
        Assert.Equal(["a.csv", "b.csv"], (IReadOnlyList<string>)(await PackageReader.VerifyAsync(new MemoryStream(bytes, 0, at + 1)).Throws(PackageErrors.Incomplete)).Args["missing"]!);
    }

    [Fact]
    public async Task A_package_from_another_server_or_with_a_forged_directory_is_refused()
    {
        await using var gate = await Gate.OpenAsync();
        await using var other = await Gate.OpenAsync();
        var (_, bytes) = await WriteAsync(gate, ("a.csv", "1"));
        var expected = (await other.Server.Get<PackageService>().IdentityAsync()).Fingerprint;
        var error = await PackageReader.VerifyAsync(new MemoryStream(bytes), expected).Throws(PackageErrors.OtherSender);
        Assert.Equal((await gate.Server.Get<PackageService>().IdentityAsync()).Fingerprint, error.Args["actual"]);
        await PackageReader.VerifyAsync(new MemoryStream(bytes), "12345").Throws(PackageErrors.OtherSender); // kein Fingerabdruck passt zu niemandem

        // Ein Fälscher mit eigenem Schlüssel: Was er unterschreibt, muss trotzdem in sich stimmen, und sein Fingerabdruck ist ein anderer.
        using var zip = new ZipArchive(new MemoryStream(bytes));
        var json = Encoding.UTF8.GetString(Read(zip, "windfang.json"));
        using var key = RSA.Create(PackageKeys.Bits);
        var (pem, print) = (key.ExportSubjectPublicKeyInfoPem(), PackageKeys.Fingerprint(key.ExportSubjectPublicKeyInfo()));
        byte[] Forge(Action<JsonNode> change, Func<string, string>? text = null)
        {
            var node = JsonNode.Parse(json)!;
            (node["server"]!["publicKey"], node["server"]!["fingerprint"]) = (pem, print);
            change(node);
            var raw = Encoding.UTF8.GetBytes(text?.Invoke(node.ToJsonString()) ?? node.ToJsonString());
            var signature = PackageKeys.Sign(key, raw);
            var manifest = PackageJson.Read(Encoding.UTF8.GetBytes(json))!;
            var layout = PackageReader.Layout(manifest, raw, signature);
            return [.. layout.LocalHeader(0), .. raw, .. layout.LocalHeader(1), .. signature, .. layout.LocalHeader(2), .. Read(zip, "slip.html"), .. layout.LocalHeader(3), .. "1"u8, .. layout.End];
        }
        var forged = await PackageReader.VerifyAsync(new MemoryStream(Forge(_ => { })));
        Assert.Equal(print, forged.Fingerprint);
        await PackageReader.VerifyAsync(new MemoryStream(Forge(_ => { })), expected).Throws(PackageErrors.OtherSender);
        foreach (var change in new Action<JsonNode>[]
        {
            n => n["server"]!["fingerprint"] = expected, n => n["files"]![0]!["path"] = "../a.csv", n => n["files"]![0]!["name"] = "../a.csv", n => n["files"]![0]!["position"] = 0, n => n["files"]![0]!["size"] = -1, n => n["files"]![0]!["sha256"] = "x",
            n => n["files"] = new JsonArray(), n => n["shipment"]!["purpose"] = "Etwas anderes", n => n["slip"]!["path"] = "slip.exe", n => n["version"] = 2, n => n["format"] = "zip",
        }) await PackageReader.VerifyAsync(new MemoryStream(Forge(change))).Throws(PackageErrors.Unreadable);
        // Unbekannte, doppelte und fehlende Angaben gelten nicht als Verzeichnis dieser Fassung.
        await PackageReader.VerifyAsync(new MemoryStream(Forge(n => n["extra"] = 1))).Throws(PackageErrors.SignatureInvalid);
        await PackageReader.VerifyAsync(new MemoryStream(Forge(n => n.AsObject().Remove("decisions")))).Throws(PackageErrors.SignatureInvalid);
        await PackageReader.VerifyAsync(new MemoryStream(Forge(n => n["files"] = null))).Throws(PackageErrors.SignatureInvalid);
        await PackageReader.VerifyAsync(new MemoryStream(Forge(_ => { }, t => t[..^1] + ",\"createdAt\":\"2020-01-01T00:00:00.000Z\"}"))).Throws(PackageErrors.SignatureInvalid);
    }

    [DbTheory]
    public async Task Collecting_the_package_is_recorded_and_ends_the_waiting(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        var sent = await gate.SendAsync(("a.csv", "1;2"), ("b.csv", "3"));
        var paul = await gate.Server.SignInAsync("paul", side: Side.Plant);
        await paul.GetAsync($"/shipments/{sent.Id}/package").Fails(ApprovalErrors.NotReleased);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        await (await gate.Server.SignInAsync("frank", side: Side.Plant)).GetAsync($"/shipments/{sent.Id}/package").Fails(CommonErrors.Forbidden);
        await gate.Server.Anonymous(side: Side.Plant).GetAsync($"/shipments/{sent.Id}/package").Fails(SecurityErrors.SignInRequired);
        await (await gate.Server.SignInAsync()).GetAsync($"/shipments/{sent.Id}/package").Fails(CommonErrors.NotFound); // in der Verwaltung gibt es das nicht

        var answer = await paul.GetAsync($"/shipments/{sent.Id}/package").Ok();
        Assert.Equal(("application/octet-stream", answer.Bytes.Length.ToString(), "no-store"), (answer.Headers["Content-Type"], answer.Headers["Content-Length"], answer.Headers["Cache-Control"]));
        Assert.Contains($"attachment; filename={sent.Number}.windfang.zip", answer.Headers["Content-Disposition"].Replace("\"", "", StringComparison.Ordinal));
        var identity = await paul.GetAsync("/package/identity").Ok();
        var report = await PackageReader.VerifyAsync(new MemoryStream(answer.Bytes), (string)identity["fingerprint"]!);
        Assert.Equal(sent.ManifestSha256, report.Manifest.Shipment.ManifestSha256);
        Assert.DoesNotContain("PRIVATE", identity.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(ShipmentState.Collected, (await gate.Shipments.NowAsync(sent.Id)).State);
        Assert.Equal(answer.Headers["X-Windfang-Pickup"], await gate.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT p.id FROM pickups p WHERE p.form = 'package' AND (SELECT COUNT(*) FROM pickup_files f WHERE f.pickup_id = p.id AND f.complete = 1) = 2")));

        // Der Schlüssel übersteht einen Neustart, sonst wäre jeder Vergleich des Fingerabdrucks wertlos. In der Datenbank steht er nur verschlüsselt.
        var stored = (await gate.Server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT secret FROM package_identity")))!;
        var plain = gate.Server.Get<ISecretProtector>().Unprotect("package.identity", stored);
        Assert.StartsWith("MII", plain);
        Assert.DoesNotContain(plain[..40], stored, StringComparison.Ordinal);
        Assert.Equal((string)identity["fingerprint"]!, (await gate.Server.Get<PackageService>().IdentityAsync()).Fingerprint);
    }

    [Fact]
    public async Task Damaged_or_exchanged_contents_never_leave_in_a_package()
    {
        await using var gate = await Gate.OpenAsync();
        var sent = await gate.SendAsync(("a.csv", "1;2"));
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        var ticket = (await gate.CheckAsync(sent.Id)).Require();
        // Ein Inhalt gleicher Länge an der falschen Stelle: Der Tresor gibt ihn heraus, das Paket nicht.
        var wrong = gate.Server.Get<Fakes.FakeVault>().Store("9;9"u8.ToArray());
        var forged = new ReleaseTicket(ticket.ShipmentId, ticket.Number, ticket.ManifestSha256, ticket.Actor, ticket.Side, [ticket.Files[0] with { BlobId = wrong.Id }], ticket.IssuedAt);
        await gate.Server.Get<PackageService>().WriteAsync(forged, Stream.Null).Throws(VaultErrors.Corrupt);
        await gate.Shipments.ForceAsync(sent.Id, "manifest_sha256", new string('0', 64));
        await gate.Server.Get<PackageService>().WriteAsync(ticket, Stream.Null).Throws(ApprovalErrors.NotReleased);
        gate.Server.Time.Advance(ReleaseTicket.Validity);
        await gate.Server.Get<PackageService>().SizeAsync(ticket).Throws(ApprovalErrors.NotReleased);
    }

    /// <summary>Über 4 GB braucht ZIP andere Felder. Der Inhalt sind gedachte Nullen; gelesen wird nur, was drumherum steht.</summary>
    [Fact]
    public async Task Packages_beyond_four_gigabytes_stay_readable()
    {
        const long Large = 5L << 30;
        PackageEntry[] entries = [new("windfang.json", 3, PackageCrc.Of("abc"u8)), new("files/1/abbild.bin", Large, 0x12345678), new("files/2/danach.txt", 3, PackageCrc.Of("abc"u8)), new("files/3/genau.bin", uint.MaxValue, 1), new("files/4/ende.txt", 3, PackageCrc.Of("abc"u8))];
        var layout = new PackageLayout(entries, new DateTimeOffset(2026, 12, 31, 13, 30, 10, TimeSpan.Zero));
        var parts = new List<(byte[]? Bytes, long Length)>();
        for (var i = 0; i < entries.Length; i++)
        {
            parts.Add((layout.LocalHeader(i), layout.LocalHeader(i).Length));
            parts.Add(entries[i].Size == 3 ? ("abc"u8.ToArray(), 3) : (null, entries[i].Size));
        }
        parts.Add((layout.End, layout.End.Length));
        await using var stream = new Sparse(parts);
        Assert.Equal(layout.Size, stream.Length);
        using var zip = new ZipArchive(stream);
        Assert.Equal(entries.Select(e => (e.Name, e.Size, e.Crc)), zip.Entries.Select(e => (e.FullName, e.Length, e.Crc32)));
        Assert.Equal(new DateTime(2026, 12, 31, 13, 30, 10), zip.Entries[0].LastWriteTime.DateTime);
        foreach (var name in new[] { "files/2/danach.txt", "files/4/ende.txt" }) Assert.Equal("abc"u8.ToArray(), Read(zip, name));
    }

    [Fact]
    public async Task The_slip_inside_is_a_page_without_anything_active()
    {
        await using var gate = await Gate.OpenAsync();
        var sent = await gate.SendAsync(("a.csv", "1"));
        await gate.Shipments.ForceAsync(sent.Id, "subject", "<script>alert(1)</script> & \"Rezept\"");
        await gate.Server.Db.WriteAsync(async tx => await tx.ExecuteAsync("UPDATE shipments SET manifest_sha256 = @m WHERE id = @Id", new { sent.Id, m = ShipmentManifest.Sha256((await gate.Shipments.GetAsync(tx, sent.Id))!, await gate.Shipments.FilesAsync(tx, sent.Id)) }));
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version, "<b>Gut</b>"));
        using var package = new MemoryStream();
        await gate.Server.Get<PackageService>().WriteAsync((await gate.CheckAsync(sent.Id)).Require(), package);
        using var zip = new ZipArchive(package);
        var html = Encoding.UTF8.GetString(Read(zip, "slip.html"));
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("http", html.Replace("http-equiv", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("default-src 'none'", html, StringComparison.Ordinal);
        foreach (var text in new[] { "Begleitzettel " + sent.Number, "Freigegeben von Name frank", "Büroseite → Anlagenseite", "„Testscanner“ hat nichts gefunden", (await gate.Server.Get<PackageService>().IdentityAsync()).Fingerprint, "Übergeben: Name" }) Assert.Contains(text, WebUtility.HtmlDecode(html), StringComparison.Ordinal);
        Assert.DoesNotMatch(@"slip\.[a-z]", html.Replace("slip.html", "", StringComparison.Ordinal)); // kein fehlender Text
    }

    [Fact]
    public void Fingerprints_are_read_in_any_notation()
    {
        const string Print = "01234 56789 01234 56789 01234 56789 01234 56789";
        foreach (var text in new[] { Print, Print.Replace(" ", "", StringComparison.Ordinal), Print.Replace(' ', '-'), $"  {Print}\n" }) Assert.Equal(Print, PackageKeys.Normalize(text));
        foreach (var text in new[] { null, "", "1234", Print + "1", Print.Replace('0', 'O') }) Assert.Null(PackageKeys.Normalize(text));
    }

    /// <summary>Gibt etwas ab, gibt es frei und schreibt das Paket.</summary>
    private static async Task<(ReleaseTicket Ticket, byte[] Bytes)> WriteAsync(Gate gate, params (string Name, string Content)[] files)
    {
        var sent = await gate.SendAsync(files);
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        var ticket = (await gate.CheckAsync(sent.Id)).Require();
        using var target = new MemoryStream();
        await gate.Server.Get<IPackages>().WriteAsync(ticket, target);
        return (ticket, target.ToArray());
    }

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var source = zip.GetEntry(name)!.Open();
        using var target = new MemoryStream();
        source.CopyTo(target);
        return target.ToArray();
    }

    private static int Find(byte[] bytes, ReadOnlySpan<byte> wanted) => bytes.AsSpan().IndexOf(wanted);

    /// <summary>Liefert höchstens sieben Byte auf einmal und kann nicht spulen, wie eine Leitung.</summary>
    private sealed class Dribble(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => base.ReadAsync(buffer[..Math.Min(7, buffer.Length)], cancellationToken);
    }

    /// <summary>Strom aus Stücken; <c>null</c> steht für Nullen, die nirgends liegen.</summary>
    private sealed class Sparse(IReadOnlyList<(byte[]? Bytes, long Length)> parts) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length { get; } = parts.Sum(p => p.Length);
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var at = Position;
            foreach (var (bytes, length) in parts)
            {
                if (at < length)
                {
                    var read = (int)Math.Min(count, length - at);
                    if (bytes is null) buffer.AsSpan(offset, read).Clear();
                    else bytes.AsSpan((int)at, read).CopyTo(buffer.AsSpan(offset));
                    Position += read;
                    return read;
                }
                at -= length;
            }
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => Position + offset, _ => Length + offset };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
