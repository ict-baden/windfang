// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Commands;
using Windfang.Core.Data;
using Windfang.Core.Shipments;
using Windfang.Hosting;

namespace Windfang.Tests.Commands;

/// <summary><c>send</c> und <c>fetch</c> gegen einen Nachbau der API, der sich auch danebenbenimmt.</summary>
public sealed class TransferTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly StringWriter _output = new(), _warnings = new();
    private readonly string _key, _box;

    public TransferTests()
    {
        _key = _folder.File("schluessel.txt");
        File.WriteAllText(_key, FakeServer.Key + "\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(_key, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        _box = _folder.File("ablage");
        Directory.CreateDirectory(_box);
    }

    public void Dispose() => _folder.Dispose();

    // ---------- send ----------

    [Fact]
    public async Task A_folder_becomes_one_shipment_and_is_tidied_up()
    {
        await using var server = await FakeServer.StartAsync();
        var large = RandomNumberGenerator.GetBytes((16 << 20) + 12_345); // zwei Stücke
        Put("a.bin", large);
        Put("b.csv", "Menge;Wert"u8.ToArray());
        Put("leer.txt", []);
        Put("halb.bin.part", [1]);
        Put(".versteckt", [1]);
        Directory.CreateDirectory(Path.Combine(_box, "unterordner"));
        if (!OperatingSystem.IsWindows()) File.CreateSymbolicLink(Path.Combine(_box, "verweis"), _key);

        Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move, Subject = "Charge 7" }));
        var shipment = Assert.Single(server.Shipments.Values);
        Assert.Equal(("available", "Charge 7", "Umstellung", "r1"), (shipment.State, shipment.Subject, shipment.Purpose, shipment.RouteId));
        Assert.Equal(["a.bin", "b.csv", "leer.txt"], shipment.Files.Select(f => f.Name));
        Assert.Equal(large, shipment.Files[0].Content.ToArray());
        Assert.NotNull(shipment.Files[2].Sha256);
        Assert.Contains(shipment.Number, _output.ToString());
        Assert.Equal(large, File.ReadAllBytes(Path.Combine(_box, "sent", shipment.Number, "a.bin")));
        Assert.True(File.Exists(Path.Combine(_box, "halb.bin.part")));

        Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move })); // der nächste geplante Lauf
        Assert.Single(server.Shipments);
        Assert.Contains("Nichts abzugeben", _output.ToString());
    }

    [Fact]
    public async Task Disturbances_on_the_way_change_nothing()
    {
        await using var server = await FakeServer.StartAsync();
        var content = RandomNumberGenerator.GetBytes(40 << 20);
        var calls = 0;
        server.Disturb = async context =>
        {
            if (context.Request.Method != "PATCH") return false;
            switch (Interlocked.Increment(ref calls))
            {
                case 1: // Server startet gerade neu
                    context.Response.StatusCode = 503;
                    return true;
                case 2: // unterwegs beschädigt
                    await FakeServer.FailAsync(context, 422, "WFG-3003", "Das Stück ist beschädigt.");
                    return true;
                default:
                    return false;
            }
        };
        var lost = 0;
        server.AfterAppend = context =>
        {
            if (Interlocked.Increment(ref lost) == 1) context.Abort(); // gespeichert, aber die Antwort geht verloren
        };
        Assert.Equal(0, await SendAsync(server, Put("firmware.bin", content), o => o with { Then = AfterSending.Delete, VendorSha256 = FakeServer.Sha(content) }));
        var file = Assert.Single(Assert.Single(server.Shipments.Values).Files);
        Assert.Equal(FakeServer.Sha(content), file.Sha256);
        Assert.Equal(FakeServer.Sha(content), file.VendorSha256);
        Assert.False(File.Exists(Path.Combine(_box, "firmware.bin")));
    }

    [Fact]
    public async Task What_somebody_still_writes_stays_for_the_next_run()
    {
        await using var server = await FakeServer.StartAsync();
        Put("fertig.csv", [1, 2, 3]);
        using (new FileStream(Path.Combine(_box, "offen.csv"), FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move }));
        }
        Assert.Equal("fertig.csv", Assert.Single(Assert.Single(server.Shipments.Values).Files).Name);
        Assert.Contains("offen.csv", _output.ToString());
        Assert.True(File.Exists(Path.Combine(_box, "offen.csv")));

        Put("offen.csv", [4, 5]);
        // Eine Änderung während des Hochladens fällt auf: Nichts wird abgeschickt.
        server.Disturb = context =>
        {
            if (context.Request.Method == "PATCH") File.SetLastWriteTimeUtc(Path.Combine(_box, "offen.csv"), DateTime.UnixEpoch);
            return Task.FromResult(false);
        };
        Assert.Contains("geändert", (await Assert.ThrowsAsync<ConfigurationException>(() => SendAsync(server, _box))).Message);
        Assert.DoesNotContain(server.Shipments.Values, s => s.State == "draft"); // der halbe Entwurf ist wieder weg
    }

    [Theory]
    [InlineData("available", 0, "liegt bereit")]
    [InlineData("held", 5, "angehalten: Der Grund fehlt")]
    [InlineData("rejected", 6, "gesperrt")]
    [InlineData("declined", 6, "„Falsche Charge“")]
    [InlineData("awaitingApproval", 1, "wartet auf Freigabe")]
    public async Task Waiting_ends_with_the_decision(string state, int expected, string text)
    {
        await using var server = await FakeServer.StartAsync();
        server.Outcome = (state, state switch { "held" => new ShipmentReason("x.y") { Comment = "Der Grund fehlt" }, "declined" => new ShipmentReason("x.y") { Comment = "Falsche Charge" }, _ => null });
        Assert.Equal(expected, await SendAsync(server, Put("a.csv", [1]), o => o with { Wait = TimeSpan.FromMilliseconds(1) }));
        Assert.Contains(text.Split(": ")[0], _output.ToString());
        Assert.Equal(state == "awaitingApproval", _warnings.ToString().Contains("noch nicht entschieden"));
    }

    [Fact]
    public async Task Wrong_places_and_keys_are_explained()
    {
        await using var server = await FakeServer.StartAsync();
        var file = Put("a.csv", [1]);
        Assert.Contains("Rezepte → Linie 2", (await Assert.ThrowsAsync<ConfigurationException>(() => SendAsync(server, file, o => o with { Route = "Nur lesen" }))).Message);
        server.Side = "management";
        Assert.Contains("Verwaltung", (await Assert.ThrowsAsync<ConfigurationException>(() => SendAsync(server, file))).Message);

        Assert.Contains("mitlesen", Assert.Throws<ConfigurationException>(() => RemoteServer.Open("http://schleuse.example:9341", _key, null)).Message);
        Assert.Throws<UsageException>(() => RemoteServer.Open("schleuse.example:9341", _key, null));
        Assert.Throws<UsageException>(() => RemoteServer.Open("https://schleuse.example:9341/pfad", _key, null));

        File.WriteAllText(_key, "wfg_falsch");
        using var remote = server.Open(_key);
        var problem = await Assert.ThrowsAsync<RemoteException>(() => remote.CheckAsync(default));
        Assert.Contains("nimmt den Schlüssel nicht an", remote.Explain(problem));
        Assert.Empty(server.Shipments);
    }

    [Fact]
    public async Task A_server_that_stays_away_is_not_awaited_forever()
    {
        await using var server = await FakeServer.StartAsync();
        server.Disturb = context =>
        {
            context.Response.StatusCode = 503;
            return Task.FromResult(true);
        };
        using var remote = server.Open(_key, TimeSpan.Zero);
        var problem = await Assert.ThrowsAsync<RemoteException>(() => remote.CheckAsync(default));
        Assert.Contains("nicht wie Windfang", remote.Explain(problem));
    }

    [Fact]
    public async Task The_certificate_of_the_server_has_to_be_known()
    {
        using var root = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Eigene Stelle", root, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var authority = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        await File.WriteAllTextAsync(_folder.File("ca.crt"), authority.ExportCertificatePem());

        await using var good = await FakeServer.StartAsync(Issue(authority, IPAddress.Loopback));
        using (var stranger = RemoteServer.Open(good.Address, _key, null))
        {
            var problem = await Assert.ThrowsAsync<HttpRequestException>(() => stranger.CheckAsync(default)); // sofort, ohne es zehn Minuten zu versuchen
            Assert.Contains("--ca", stranger.Explain(problem));
        }
        using (var known = RemoteServer.Open(good.Address, _key, _folder.File("ca.crt"))) await known.CheckAsync(default);

        await using var other = await FakeServer.StartAsync(Issue(authority, IPAddress.Parse("192.0.2.1")));
        using (var wrongName = RemoteServer.Open(other.Address, _key, _folder.File("ca.crt"))) await Assert.ThrowsAsync<HttpRequestException>(() => wrongName.CheckAsync(default));
    }

    // ---------- fetch ----------

    [Fact]
    public async Task A_shipment_appears_when_it_is_complete_and_is_confirmed()
    {
        await using var server = await FakeServer.StartAsync();
        var large = RandomNumberGenerator.GetBytes(3 << 20);
        var shipment = server.Put(("rezept.csv", [1, 2, 3]), ("bild.bin", large), ("leer.txt", []));
        var aborted = 0;
        server.Disturb = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("files/2/download", StringComparison.Ordinal) || Interlocked.Increment(ref aborted) != 1) return false;
            Assert.False(Directory.Exists(Path.Combine(_box, shipment.Number))); // noch nicht vollständig, also noch nicht zu sehen
            context.Response.Headers[FetchCommand.PickupHeader] = "p-2";
            context.Response.ContentLength = large.Length;
            await context.Response.Body.WriteAsync(large.AsMemory(0, 1 << 20));
            await context.Response.Body.FlushAsync();
            context.Abort();
            return true;
        };
        Assert.Equal(0, await FetchAsync(server));
        Assert.Equal(2, aborted);
        Assert.Equal(large, File.ReadAllBytes(Path.Combine(_box, shipment.Number, "bild.bin")));
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_box, shipment.Number)).Length);
        Assert.Equal(shipment.Files.Select(f => ("p-" + f.Position, f.Id, f.Sha256!)).Order(), server.Confirmed.Order());
        Assert.False(Directory.Exists(Path.Combine(_box, shipment.Number + ".part")));

        Assert.Equal(0, await FetchAsync(server));
        Assert.Contains("Nichts abzuholen", _output.ToString());
    }

    /// <summary>In eine Sendung passen 200 Dateien; ein größerer Ordner blieb früher für immer liegen. Dasselbe gilt für zwei Namen, die unter Windows einer wären.</summary>
    [Fact]
    public async Task A_folder_too_large_for_one_shipment_becomes_several()
    {
        await using var server = await FakeServer.StartAsync();
        for (var i = 0; i < 201; i++) Put($"m{i:000}.csv", [(byte)i]);
        if (OperatingSystem.IsLinux()) Put("M000.csv", [0]);
        Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move, Subject = "Messwerte", Wait = TimeSpan.FromMinutes(1) }));
        var shipments = server.Shipments.Values.OrderBy(s => s.Number).ToList();
        Assert.Equal(OperatingSystem.IsLinux() ? [200, 2] : [200, 1], shipments.Select(s => s.Files.Count));
        Assert.All(shipments, s => Assert.Equal(s.Files.Count, s.Files.Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()));
        Assert.Equal(["Messwerte (1/2)", "Messwerte (2/2)"], shipments.Select(s => s.Subject));
        Assert.Empty(Left());
        foreach (var shipment in shipments) Assert.Equal(shipment.Files.Count, Directory.GetFiles(Path.Combine(_box, SendCommand.SentFolder, shipment.Number)).Length);

        // Scheitert die zweite, ist die erste trotzdem erledigt, und der nächste Lauf macht dort weiter.
        for (var i = 0; i < 201; i++) Put($"n{i:000}.csv", [(byte)i]);
        var created = 0;
        server.Disturb = async context =>
        {
            if (context.Request.Method != "POST" || !context.Request.Path.Value!.EndsWith("/shipments", StringComparison.Ordinal) || ++created != 2) return false;
            await FakeServer.FailAsync(context, 409, "WFG-4501", "Die Strecke ist angehalten.");
            return true;
        };
        await Assert.ThrowsAsync<RemoteException>(() => SendAsync(server, _box, o => o with { Then = AfterSending.Move }));
        Assert.Contains("W-2043", _warnings.ToString());
        Assert.Equal(["n200.csv"], Left());
        Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move }));
        Assert.Empty(Left());
    }

    /// <summary>Leere Dateien unter echtem Namen sehen für andere Programme wie eine Lieferung aus.</summary>
    /// <summary>Auch die Größe je Sendung teilt einen Ordner. Früher wies der Server dann jeden Lauf ab, und mit jeder neuen Datei wurde es schlimmer.</summary>
    [Fact]
    public async Task A_folder_above_the_limit_of_the_route_becomes_several()
    {
        await using var server = await FakeServer.StartAsync();
        server.MaxBytes = 1000;
        foreach (var name in new[] { "a", "b", "c", "d" }) Put(name + ".csv", new byte[300]);
        Put("genau.bin", new byte[1000]);
        Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move, Subject = "Messwerte" }));
        Assert.Equal([["a.csv", "b.csv", "c.csv"], ["d.csv"], ["genau.bin"]], server.Shipments.Values.OrderBy(s => s.Number).Select(s => s.Files.Select(f => f.Name)));
        Assert.Empty(Left());
        Assert.Empty(_warnings.ToString());

        // Was allein schon zu groß ist, bleibt liegen und wird genannt; der Rest geht trotzdem.
        server.Shipments.Clear();
        Put("a.csv", new byte[300]);
        Put("riesig.bin", new byte[1001]);
        Assert.Equal(1, await SendAsync(server, _box, o => o with { Then = AfterSending.Move }));
        Assert.Equal("a.csv", Assert.Single(Assert.Single(server.Shipments.Values).Files).Name);
        Assert.Equal(["riesig.bin"], Left());
        Assert.Contains("riesig.bin", _warnings.ToString());

        // Auch wenn sonst nichts da ist: kein leerer Entwurf, und der Lauf meldet es wieder.
        server.Shipments.Clear();
        Assert.Equal(1, await SendAsync(server, _box, o => o with { Then = AfterSending.Move, Wait = TimeSpan.FromMinutes(1) }));
        Assert.Empty(server.Shipments);
        Assert.Equal(["riesig.bin"], Left());
    }

    [Fact]
    public async Task A_refused_shipment_leaves_no_empty_files_behind()
    {
        await using var server = await FakeServer.StartAsync();
        var shipment = server.Put(("rezept.csv", [1, 2, 3]));
        var code = "WFG-5503";
        server.Disturb = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/download", StringComparison.Ordinal)) return false;
            await FakeServer.FailAsync(context, 409, code, "Nicht freigegeben.");
            return true;
        };
        Assert.Equal(1, await FetchAsync(server));
        Assert.Empty(Directory.GetDirectories(_box));
        code = "WFG-5507"; // wird gerade noch einmal geprüft
        Assert.Equal(0, await FetchAsync(server));
        Assert.Empty(Directory.GetDirectories(_box));

        // Reste früherer Läufe: Leeres verschwindet, angefangener Inhalt und Fremdes bleiben
        foreach (var name in new[] { "W-77.part", "W-78.part", "anderes.part" }) Directory.CreateDirectory(Path.Combine(_box, name));
        File.WriteAllBytes(Path.Combine(_box, "W-77.part", "a.csv"), []);
        File.WriteAllBytes(Path.Combine(_box, "W-78.part", "a.csv"), [1]);
        shipment.State = "expired";
        Assert.Equal(0, await FetchAsync(server));
        Assert.Equal(["W-78.part", "anderes.part"], Directory.GetDirectories(_box).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    /// <summary>Nach dem Zurückspielen einer Sicherung liegt Abgeholtes auf dem Server wieder bereit. Ist hier alles schon da, wird es nur bestätigt und nicht jeden Lauf neu gemeldet.</summary>
    [Fact]
    public async Task What_is_already_here_unchanged_counts_as_collected()
    {
        await using var server = await FakeServer.StartAsync();
        var shipment = server.Put(("rezept.csv", [1, 2, 3]), ("leer.txt", []));
        Assert.Equal(0, await FetchAsync(server));
        shipment.State = "available";
        var recipe = Path.Combine(_box, shipment.Number, "rezept.csv");
        var written = File.GetLastWriteTimeUtc(recipe);
        Assert.Equal(0, await FetchAsync(server));
        Assert.Equal(4, server.Confirmed.Count);
        Assert.Equal(("collected", written), (shipment.State, File.GetLastWriteTimeUtc(recipe)));
        Assert.Equal(0, await FetchAsync(server, o => o with { Shipment = shipment.Number })); // ausdrücklich noch einmal, in denselben Ordner
        Assert.Empty(_warnings.ToString());
        Assert.False(Directory.Exists(Path.Combine(_box, shipment.Number + ".part")));

        // Anderer Inhalt bleibt, wie er ist, und die Meldung sagt, was zu tun ist.
        File.WriteAllBytes(recipe, [9]);
        shipment.State = "available";
        Assert.Equal(1, await FetchAsync(server));
        Assert.Equal([9], File.ReadAllBytes(recipe));
        Assert.Contains("umbenennen", _warnings.ToString());
        Assert.Equal("available", shipment.State);
    }

    [Fact]
    public async Task The_same_package_is_not_stored_twice()
    {
        await using var server = await FakeServer.StartAsync();
        var shipment = server.Put(("rezept.csv", [1, 2]));
        var good = new Packages(() => [new CheckedFile("rezept.csv", 2, FakeServer.Sha([1, 2]), true)]);
        for (var i = 0; i < 2; i++)
        {
            shipment.State = "available";
            Assert.Equal(0, await FetchAsync(server, o => o with { Package = true }, good));
        }
        Assert.Equal(2, server.Confirmed.Count);
        Assert.Equal([shipment.Number + ".zip"], Directory.GetFiles(_box).Select(Path.GetFileName).Where(n => n![0] != '.'));
    }

    [Fact]
    public async Task An_interrupted_run_is_continued_even_if_the_server_counts_it_as_collected()
    {
        await using var server = await FakeServer.StartAsync();
        var content = RandomNumberGenerator.GetBytes(2 << 20);
        var shipment = server.Put(("firmware.bin", content));
        shipment.State = "collected";
        Assert.Equal(0, await FetchAsync(server));
        Assert.Empty(server.Confirmed); // ohne Unfertiges gilt sie als erledigt

        var part = Directory.CreateDirectory(Path.Combine(_box, shipment.Number + ".part")).FullName;
        File.WriteAllBytes(Path.Combine(part, "firmware.bin"), content); // alles da, nur nie bestätigt
        File.WriteAllBytes(Path.Combine(part, "rest.tmp"), [1]);
        var ranges = new List<string>();
        server.Disturb = context =>
        {
            if (context.Request.Headers.Range is [{ } range]) lock (ranges) ranges.Add(range);
            return Task.FromResult(false);
        };
        Assert.Equal(0, await FetchAsync(server));
        Assert.Equal([$"bytes={content.Length - 1}-"], ranges);
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_box, shipment.Number, "firmware.bin")));
        Assert.Single(Directory.GetFiles(Path.Combine(_box, shipment.Number)));
        Assert.Single(server.Confirmed);

        // Falsche Reste schaden nicht: Die Prüfsumme deckt sie auf, und die Datei kommt neu.
        var second = server.Put(("firmware.bin", content));
        var wrong = Directory.CreateDirectory(Path.Combine(_box, second.Number + ".part")).FullName;
        File.WriteAllBytes(Path.Combine(wrong, "firmware.bin"), new byte[1 << 20]);
        Assert.Equal(0, await FetchAsync(server));
        Assert.Equal(content, File.ReadAllBytes(Path.Combine(_box, second.Number, "firmware.bin")));
    }

    [Fact]
    public async Task What_is_wrong_never_appears_and_does_not_stop_the_others()
    {
        await using var server = await FakeServer.StartAsync();
        var changed = server.Put(("a.csv", [1, 2, 3]));
        server.Serve = f => changed.Files.Contains(f) ? [9, 9, 9] : f.Content.ToArray();
        string[] names = ["../../flucht.csv", "a/b.csv", @"..\flucht.csv", "CON.txt", "ende.", ".bashrc", "umkehr\u202egnp.exe", "strom.txt:Zone.Identifier", "zeile\n.csv", ""];
        var odd = names.Select(n => server.Put((n, [1]))).ToList();
        var twice = server.Put(("Rezept.csv", [1]), ("rezept.CSV", [2]));
        var good = server.Put(("gut.csv", [7]));

        Assert.Equal(1, await FetchAsync(server));
        var warnings = _warnings.ToString();
        Assert.Contains("falschen Prüfsumme", warnings);
        foreach (var shipment in odd.Append(twice)) Assert.Contains(shipment.Number + ":", warnings);
        Assert.Equal([good.Number], Directory.GetDirectories(_box).Select(Path.GetFileName).Where(n => !n!.EndsWith(".part", StringComparison.Ordinal)));
        Assert.Equal(good.Files[0].Id, Assert.Single(server.Confirmed).FileId);
        Assert.Empty(Directory.GetFiles(_folder.Path, "flucht*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Into_one_folder_without_overwriting_by_accident()
    {
        await using var server = await FakeServer.StartAsync();
        File.WriteAllBytes(Path.Combine(_box, "rezept.csv"), [0]);
        var shipment = server.Put(("rezept.csv", [1]), ("neu.csv", [2]));
        Assert.Equal(1, await FetchAsync(server, o => o with { Flat = true }));
        Assert.Contains("--replace", _warnings.ToString());
        Assert.False(File.Exists(Path.Combine(_box, "neu.csv")));
        Assert.Equal(0, await FetchAsync(server, o => o with { Flat = true, Replace = true }));
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_box, "rezept.csv")));
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(_box, "neu.csv")));
        Assert.Empty(Directory.GetDirectories(_box));

        Assert.Equal(0, await FetchAsync(server, o => o with { Shipment = shipment.Number.ToLowerInvariant() })); // ausdrücklich noch einmal
        Assert.True(File.Exists(Path.Combine(_box, shipment.Number, "neu.csv")));
        await Assert.ThrowsAsync<ConfigurationException>(() => FetchAsync(server, o => o with { Shipment = "W-1" }));
        await Assert.ThrowsAsync<ConfigurationException>(() => FetchAsync(server, o => o with { To = Path.Combine(_box, "fehlt") }));
    }

    [Fact]
    public async Task A_package_is_checked_before_it_appears()
    {
        await using var server = await FakeServer.StartAsync();
        var shipment = server.Put(("rezept.csv", [1, 2]));
        var target = Path.Combine(_box, shipment.Number + ".zip");
        Assert.Equal(1, await FetchAsync(server, o => o with { Package = true }, new Packages(() => throw Core.Package.PackageErrors.SignatureInvalid.Error())));
        Assert.Equal(1, await FetchAsync(server, o => o with { Package = true }, new Packages(() => [new CheckedFile("anderes.csv", 2, FakeServer.Sha([1, 2]), true)])));
        Assert.Contains("WFG-6001", _warnings.ToString());
        Assert.False(File.Exists(target));
        Assert.Empty(server.Confirmed);
        Assert.Equal(0, await FetchAsync(server, o => o with { Package = true }, new Packages(() => [new CheckedFile("rezept.csv", 2, FakeServer.Sha([1, 2]), true)])));
        Assert.Equal([1, 2], File.ReadAllBytes(target));
        Assert.Contains("11111 22222", _output.ToString());
        Assert.Equal("p-paket", Assert.Single(server.Confirmed).Pickup);
    }

    [Fact]
    public async Task Only_one_run_at_a_time()
    {
        await using var server = await FakeServer.StartAsync();
        server.Put(("a.csv", [1]));
        Put("b.csv", [1]);
        using (FolderTurn.Take(_box, "fetch"))
        using (FolderTurn.Take(_box, "send"))
        {
            Assert.Equal(0, await FetchAsync(server));
            Assert.Equal(0, await SendAsync(server, _box, o => o with { Then = AfterSending.Move }));
        }
        Assert.Empty(server.Confirmed);
        Assert.Single(server.Shipments);
        Assert.Equal(0, await FetchAsync(server));
        Assert.Single(server.Confirmed);
    }

    [Fact]
    public void Reports_say_what_a_signature_proves()
    {
        var package = Packages.Of([new CheckedFile("rezept\u001b[2J.csv", 2, FakeServer.Sha([1, 2]), false)]);
        PackageSummary.Write(package, new Texts(new WebFiles(), NullLogger<Texts>.Instance), false, _output);
        var text = _output.ToString();
        Assert.Contains("--fingerprint", text);
        Assert.Contains("mit einer Ausnahme weitergegeben", text);
        Assert.Contains("rezept�[2J.csv  (ließ sich nicht vollständig prüfen)", text);
        Assert.DoesNotContain("geprüft und freigegeben", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain('\u001b', text);
        Assert.DoesNotContain("sicher", text);
    }

    // ---------- Hilfen ----------

    /// <summary>Was in der Ablage noch liegt, ohne die Sperre des Befehls.</summary>
    private IReadOnlyList<string> Left() => [.. Directory.GetFiles(_box).Select(p => Path.GetFileName(p)).Where(n => n[0] != '.')];

    private string Put(string name, byte[] content)
    {
        var path = Path.Combine(_box, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    private async Task<int> SendAsync(FakeServer server, string source, Func<SendOptions, SendOptions>? change = null)
    {
        using var remote = server.Open(_key);
        var options = new SendOptions { Source = source, Route = "rezepte → linie 2", Reason = "Umstellung", Settle = TimeSpan.Zero };
        return await new SendCommand(remote, new Texts(new WebFiles(), NullLogger<Texts>.Instance), _output, _warnings).RunAsync(change?.Invoke(options) ?? options);
    }

    private async Task<int> FetchAsync(FakeServer server, Func<FetchOptions, FetchOptions>? change = null, IPackageCheck? packages = null)
    {
        using var remote = server.Open(_key);
        var options = new FetchOptions { Route = "r1", To = _box };
        return await new FetchCommand(remote, packages, new Texts(new WebFiles(), NullLogger<Texts>.Instance), _output, _warnings).RunAsync(change?.Invoke(options) ?? options);
    }

    private static X509Certificate2 Issue(X509Certificate2 authority, IPAddress address)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Server", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(address);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var issued = request.Create(authority, DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(2), RandomNumberGenerator.GetBytes(8));
        using var full = issued.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(full.Export(X509ContentType.Pkcs12), null); // unter Windows braucht TLS einen gespeicherten Schlüssel
    }

    private sealed class Packages(Func<IReadOnlyList<CheckedFile>> files) : IPackageCheck
    {
        public async Task<CheckedPackage> CheckAsync(string path, string? fingerprint, CancellationToken ct)
        {
            await Task.CompletedTask;
            return Of(files());
        }

        public static CheckedPackage Of(IReadOnlyList<CheckedFile> files) => new()
        {
            Number = "W-2041", Subject = "Rezepte", Purpose = "Umstellung", Route = "Rezepte → Linie 2", Sender = "Lena", Decisions = ["Freigegeben von Frank"], Release = files.All(f => f.Checked) ? Core.Approval.ReleaseForm.Approved : Core.Approval.ReleaseForm.Exception, CreatedAt = DateTimeOffset.UnixEpoch, Server = "Werk Süd",
            Fingerprint = "11111 22222 33333", Files = files,
        };
    }
}
