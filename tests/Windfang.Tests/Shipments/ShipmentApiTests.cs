// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Tests.Fakes;
using Windfang.Tests.Vault;

namespace Windfang.Tests.Shipments;

/// <summary>Abgeben und Abholen über die API, wie es Browser und <c>send</c>/<c>fetch</c> tun.</summary>
public sealed class ShipmentApiTests
{
    [DbTheory]
    public async Task A_file_travels_from_office_to_plant_over_the_api(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        var (office, plant) = (await server.SignInAsync(BuiltInRoles.Sender, Side.Office), await server.SignInAsync(BuiltInRoles.Collector, Side.Plant));
        var content = RandomNumberGenerator.GetBytes(300_000);
        var vendor = Convert.ToHexString(SHA256.HashData(content));

        var created = await office.PostAsync("/shipments", new { routeId = server.Route.Id, subject = "Firmware 4.2", purpose = "Update\nder Pumpen" }).Ok(HttpStatusCode.Created);
        var id = (string)created["id"]!;
        Assert.Equal(("W-1001", "draft", $"/api/v1/shipments/{id}"), ((string)created["number"]!, (string)created["state"]!, created.Headers["Location"]));
        var file = await office.PostAsync($"/shipments/{id}/files", new { name = "Pumpe Ü.bin", size = content.Length, vendorSha256 = $" {vendor[..32]} {vendor[32..]} " }).Ok(HttpStatusCode.Created);
        Assert.Equal((1, 0L, vendor.ToLowerInvariant()), ((int)file["position"]!, (long)file["received"]!, (string)file["vendorSha256"]!));

        var path = $"/shipments/{id}/files/1/content";
        Task<Answer> Send(int offset, int length, string? sha = null) => office.SendAsync(HttpMethod.Patch, $"{path}?offset={offset}", Chunk(content.AsSpan(offset, length)), ("X-Content-SHA256", sha ?? VaultTests.Sha(content.AsSpan(offset, length))));
        await office.SendAsync(HttpMethod.Patch, path, Chunk(content), ("X-Content-SHA256", VaultTests.Sha(content))).Fails(CommonErrors.BadRequest); // ohne Stelle
        await office.SendAsync(HttpMethod.Patch, path + "?offset=0", Chunk(content)).Fails(CommonErrors.BadRequest); // ohne Prüfsumme
        await Send(0, 200_000, VaultTests.Sha([1])).Fails(VaultErrors.ChunkCorrupt);
        Assert.Equal((200_000L, "uploading"), await Send(0, 200_000).Ok() is var first ? ((long)first["received"]!, (string)first["state"]!) : default);
        Assert.Equal(200_000L, (long)(await Send(0, 200_000).Fails(VaultErrors.OffsetMismatch))["error"]!["args"]!["expected"]!);
        await office.PostAsync($"/shipments/{id}/submit").Fails(ShipmentsErrors.UploadPending);
        Assert.Equal(200_000L, (long)(await office.GetAsync(path).Ok())["received"]!);
        Assert.Equal((VaultTests.Sha(content), "sealed"), await Send(200_000, 100_000).Ok() is var last ? ((string)last["sha256"]!, (string)last["state"]!) : default);
        Assert.Equal("awaitingApproval", (string)(await office.PostAsync($"/shipments/{id}/submit").Ok())["state"]!);
        await office.PutAsync($"/shipments/{id}", new { subject = "x", purpose = "y" }).Fails(ShipmentsErrors.Frozen);
        await office.DeleteAsync($"/shipments/{id}/files/1").Fails(ShipmentsErrors.Frozen);

        // Vor der Freigabe gibt es sie für den Abholer nicht.
        await plant.GetAsync($"/shipments/{id}").Fails(CommonErrors.NotFound);
        Assert.Empty((await plant.GetAsync("/pickup").Ok())["items"]!.AsArray());
        await plant.GetAsync($"/shipments/{id}/files/1/download").Fails(ApprovalErrors.NotReleased);
        await server.Fixture.Get<FakeApprovals>().ApproveAsync(id, server.Approver.Actor);
        await office.GetAsync($"/shipments/{id}/files/1/download").Fails(CommonErrors.Forbidden);

        var card = (await plant.GetAsync("/pickup").Ok())["items"]!.AsArray().Single()!;
        Assert.Equal(("Firmware 4.2", "Pumpe Ü.bin", VaultTests.Sha(content), true), ((string)card["subject"]!, (string)card["files"]![0]!["name"]!, (string)card["files"]![0]!["sha256"]!, (bool)card["files"]![0]!["vendorMatches"]!));
        var download = await plant.GetAsync($"/shipments/{id}/files/1/download").Ok(HttpStatusCode.OK);
        Assert.Equal(content, download.Bytes);
        Assert.Equal(("application/octet-stream", $"\"{VaultTests.Sha(content)}\"", "no-store", "nosniff"), (download.Headers["Content-Type"], download.Headers["ETag"], download.Headers["Cache-Control"], download.Headers["X-Content-Type-Options"]));
        Assert.StartsWith("attachment", download.Headers["Content-Disposition"]);
        Assert.Contains("filename*=UTF-8''Pumpe%20%C3%9C.bin", download.Headers["Content-Disposition"]);

        var (pickup, fileId) = (download.Headers["X-Windfang-Pickup"], download.Headers["X-Windfang-File"]);
        await plant.PostAsync($"/pickups/{pickup}/confirm", new { fileId, sha256 = VaultTests.Sha([1]) }).Fails(ShipmentsErrors.ConfirmMismatch);
        await office.PostAsync($"/pickups/{pickup}/confirm", new { fileId, sha256 = vendor }).Fails(CommonErrors.Forbidden);
        await plant.PostAsync($"/pickups/{pickup}/confirm", new { fileId, sha256 = vendor }).Ok(HttpStatusCode.NoContent);
        await plant.PostAsync($"/pickups/{pickup}/confirm", new { fileId, sha256 = vendor }).Ok(); // wiederholbar

        var detail = (await office.GetAsync($"/shipments/{id}").Ok()).Json;
        Assert.Equal(("collected", 1, 300_000L, "allowed", "Rezepte → Linie 2", "office", "plant", true), ((string)detail["state"]!, (int)detail["fileCount"]!, (long)detail["size"]!, (string)detail["verdict"]!, (string)detail["routeName"]!, (string)detail["from"]!, (string)detail["to"]!, (bool)detail["own"]!));
        Assert.Equal(["created", "checking", "awaitingApproval", "available", "pickupStarted", "collected", "pickupConfirmed"], detail["events"]!.AsArray().Select(e => (string)e!["kind"]!));
        Assert.Equal((1, 1, 1), ((int)detail["pickups"]![0]!["files"]!, (int)detail["pickups"]![0]!["complete"]!, (int)detail["pickups"]![0]!["confirmed"]!));
        Assert.Single(detail["decisions"]!.AsArray());
        Assert.Single(detail["inspections"]!.AsArray());

        // Alles Wesentliche steht im Systemverlauf, die Abholung mit Adresse.
        var actions = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log WHERE area = 'shipments' ORDER BY number"));
        Assert.Equal(["shipment.created", "shipment.fileAdded", "shipment.checking", "shipment.awaitingApproval", "shipment.available", "shipment.pickupStarted", "shipment.collected", "shipment.pickupConfirmed"], actions);
        Assert.Equal("127.0.0.1", await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT address FROM pickups")));
    }

    [Fact]
    public async Task Ranges_and_conditions_follow_the_standard()
    {
        await using var server = await ShipmentServer.StartAsync();
        var content = RandomNumberGenerator.GetBytes(150_000);
        var shipment = await server.ReleaseAsync(("a.bin", content), ("leer.txt", []));
        var plant = await server.SignInAsync(BuiltInRoles.Collector, Side.Plant);
        var etag = $"\"{VaultTests.Sha(content)}\"";
        Task<Answer> Get(params (string, string)[] headers) => plant.GetAsync($"/shipments/{shipment.Id}/files/1/download", headers);

        // Nichts davon ist eine Abholung.
        Assert.Equal(HttpStatusCode.NotModified, (await Get(("If-None-Match", etag))).Status);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await Get(("If-Match", "\"anders\""))).Status);
        var beyond = await Get(("Range", "bytes=150000-"));
        Assert.Equal((HttpStatusCode.RequestedRangeNotSatisfiable, "bytes */150000"), (beyond.Status, beyond.Headers["Content-Range"]));
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM pickups")));

        var start = await Get(("Range", "bytes=0-99999"));
        Assert.Equal((HttpStatusCode.PartialContent, "bytes 0-99999/150000"), (start.Status, start.Headers["Content-Range"]));
        Assert.Equal(content[..100_000], start.Bytes);
        Assert.Equal(content[^10..], (await Get(("Range", "bytes=-10"))).Bytes);
        Assert.Equal(content[65_530..65_540], (await Get(("Range", "bytes=65530-65539"))).Bytes); // über eine Blockgrenze
        Assert.Equal(ShipmentState.Available, (await server.GetAsync(shipment.Id)).State); // das Ende ging hinaus, die Mitte fehlt noch
        var rest = await Get(("Range", "bytes=100000-"), ("If-Range", etag));
        Assert.Equal(content[100_000..], rest.Bytes);
        Assert.Equal(HttpStatusCode.OK, (await Get(("Range", "bytes=5-"), ("If-Range", "\"anders\""))).Status); // ein anderer Stand: alles von vorn
        Assert.Equal(content, (await Get(("Range", "bytes=0-1,5-6"))).Bytes); // mehrere Abschnitte: ebenfalls alles

        var empty = await plant.GetAsync($"/shipments/{shipment.Id}/files/2/download").Ok();
        Assert.Empty(empty.Bytes);
        Assert.Equal(ShipmentState.Collected, (await server.GetAsync(shipment.Id)).State);
        await plant.GetAsync($"/shipments/{shipment.Id}/files/3/download").Fails(CommonErrors.NotFound);
    }

    [Fact]
    public async Task Too_much_and_too_little_in_a_request_is_refused()
    {
        await using var server = await ShipmentServer.StartAsync();
        var office = await server.SignInAsync(BuiltInRoles.Sender, Side.Office);
        var draft = await server.DraftAsync();
        foreach (var (body, field, error) in new (object, string, string)[]
        {
            (new { size = 1 }, "name", "common.required"), (new { name = "a\nb", size = 1 }, "name", "common.controlCharacters"), (new { name = new string('a', 256), size = 1 }, "name", "common.tooLong"),
            (new { name = "a" }, "size", "common.required"), (new { name = "a", size = -1 }, "size", "common.outOfRange"), (new { name = "a", size = 1, vendorSha256 = "abc" }, "vendorSha256", "shipments.checksumInvalid"),
        })
        {
            Assert.Equal([error], (await office.PostAsync($"/shipments/{draft.Id}/files", body).Fails(CommonErrors.Invalid)).FieldErrors(field));
        }
        // Tricks im Namen beurteilt die Prüfung; hier kommt er an, wie er ist, und wird nie ein Pfad.
        foreach (var name in new[] { "../../etc/passwd", "rezept\u202Evsc.exe", "CON", " a " }) Assert.Equal(name, (string)(await office.PostAsync($"/shipments/{draft.Id}/files", new { name, size = 1 }).Ok())["name"]!);
        await office.PostAsync($"/shipments/{draft.Id}/files", new { name = "con", size = 1 }).Fails(CommonErrors.NameTaken);
        await office.PostAsync("/shipments", new { routeId = server.Route.Id }).Fails(CommonErrors.Invalid);
        await office.PostAsync("/shipments", new { routeId = "x", subject = "a", purpose = "b" }).Fails(CommonErrors.NotFound);

        var path = $"/shipments/{draft.Id}/files/1/content?offset=0";
        await office.SendAsync(HttpMethod.Patch, path, Chunk([1, 2]), ("X-Content-SHA256", VaultTests.Sha([1, 2]))).Fails(VaultErrors.TooMuch);
        var large = Chunk([1]);
        large.Headers.ContentLength = (64L << 20) + 1;
        await Assert.ThrowsAnyAsync<Exception>(async () => (await office.SendAsync(HttpMethod.Patch, path, large, ("X-Content-SHA256", VaultTests.Sha([1])))).Is(CommonErrors.UnsupportedMedia));
    }

    [DbTheory]
    public async Task Everybody_sees_only_what_concerns_them(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        var other = await server.Fixture.Get<FakeRoutes>().AddAsync(server.Fixture, "Messdaten → Büro", r => r with { From = Side.Plant, To = Side.Office });
        await server.PersonAsync(BuiltInRoles.Sender, Side.Office, "-2");
        await server.PersonAsync(BuiltInRoles.Viewer, Side.Management);
        await server.PersonAsync(BuiltInRoles.Collector, Side.Office);
        await server.Fixture.CreatePersonAsync("niemand", [Side.Office]);
        var draft = await server.DraftAsync(("entwurf.csv", [1]));
        var waiting = await server.SendAsync();
        var ready = await server.ReleaseAsync();
        var people = new Dictionary<string, TestClient>
        {
            ["Absender"] = await server.SignInAsync(BuiltInRoles.Sender, Side.Office), ["anderer Absender"] = await server.SignInAsync(BuiltInRoles.Sender, Side.Office, "-2"), ["Freigeber"] = await server.SignInAsync(BuiltInRoles.Approver, Side.Plant),
            ["Abholer"] = await server.SignInAsync(BuiltInRoles.Collector, Side.Plant), ["Abholer im Büro"] = await server.SignInAsync(BuiltInRoles.Collector, Side.Office), ["Betrachter"] = await server.SignInAsync(BuiltInRoles.Viewer, Side.Management),
        };
        var expected = new Dictionary<string, string[]>
        {
            ["Absender"] = [draft.Id, waiting.Id, ready.Id], ["anderer Absender"] = [], ["Freigeber"] = [waiting.Id, ready.Id], ["Abholer"] = [ready.Id], ["Abholer im Büro"] = [], ["Betrachter"] = [waiting.Id, ready.Id],
        };
        foreach (var (who, client) in people)
        {
            var listed = (await client.GetAsync("/shipments").Ok())["items"]!.AsArray().Select(i => (string)i!["id"]!).Order().ToList();
            Assert.True(expected[who].Order().SequenceEqual(listed), who);
            // Die Einzelansicht folgt derselben Regel wie die Liste.
            foreach (var shipment in new[] { draft, waiting, ready }) Assert.Equal((who, expected[who].Contains(shipment.Id) ? HttpStatusCode.OK : HttpStatusCode.NotFound), (who, (await client.GetAsync($"/shipments/{shipment.Id}")).Status));
        }
        await (await server.Fixture.SignInAsync("niemand", side: Side.Office)).GetAsync("/shipments").Fails(CommonErrors.Forbidden);
        await (await server.Fixture.SignInAsync()).GetAsync("/shipments").Fails(CommonErrors.Forbidden); // Administrator ohne Recht an einer Strecke
        // Einen fremden Entwurf gibt es auch zum Schreiben nicht.
        var stranger = people["anderer Absender"];
        await stranger.PostAsync($"/shipments/{draft.Id}/files", new { name = "x", size = 1 }).Fails(CommonErrors.NotFound);
        await stranger.DeleteAsync($"/shipments/{draft.Id}").Fails(CommonErrors.NotFound);
        await stranger.PostAsync($"/shipments/{draft.Id}/submit").Fails(CommonErrors.NotFound);
        await stranger.GetAsync($"/shipments/{draft.Id}/files/1/content").Fails(CommonErrors.NotFound);
        await stranger.PostAsync($"/shipments/{ready.Id}/recall", new { }).Fails(CommonErrors.NotFound);
        Assert.NotEqual(server.Route.Id, other.Id);
    }

    [DbTheory]
    public async Task Lists_filter_search_and_page(DatabaseKind kind)
    {
        await using var server = await ShipmentServer.StartAsync(kind);
        var office = await server.SignInAsync(BuiltInRoles.Sender, Side.Office);
        var first = await server.SendAsync("Hefe 50%.csv");
        await server.DraftAsync(("Malz.csv", [7]));
        server.Inspections.Judge = _ => IctBaden.Inspection.Verdict.Blocked;
        var blocked = await server.SendAsync("Virus.exe");
        async Task<string> Numbers(string query) => string.Join(' ', (await office.GetAsync("/shipments?" + query).Ok())["items"]!.AsArray().Select(i => (string)i!["number"]!));

        Assert.Equal("W-1003 W-1002 W-1001", await Numbers(""));
        Assert.Equal("W-1001 W-1002 W-1003", await Numbers("sort=number"));
        Assert.Equal("W-1003", await Numbers("filter.state=rejected"));
        Assert.Equal("W-1003 W-1001", await Numbers("filter.state=rejected,awaitingApproval"));
        Assert.Equal("W-1003", await Numbers("filter.verdict=blocked"));
        Assert.Equal("W-1001", await Numbers("filter.file=" + Uri.EscapeDataString("~hefe 50%")));
        Assert.Equal("W-1003 W-1002 W-1001", await Numbers($"filter.own=true&filter.route={server.Route.Id}&filter.from=office"));
        Assert.Equal("", await Numbers("filter.own=false"));
        Assert.Equal("W-1002", await Numbers("filter.submittedAt=null"));
        Assert.Equal("W-1001", await Numbers("q=w-1001"));
        Assert.Equal("W-1001", await Numbers("q=HEFE"));
        Assert.Equal("W-1002", await Numbers("q=" + VaultTests.Sha([7])));
        Assert.Equal("W-1003 W-1002 W-1001", await Numbers("q=" + Uri.EscapeDataString("linie name sender-office"))); // Strecke und Absender
        Assert.Equal("", await Numbers("q=" + server.Sender.Actor.Id)); // die Kennung in derselben Spalte zählt nicht
        await office.GetAsync("/shipments?filter.gibtesnicht=1").Fails(CommonErrors.BadRequest);
        var page = await office.GetAsync("/shipments?limit=2").Ok();
        Assert.Equal(("W-1001", 3), (await Numbers("limit=2&cursor=" + (string)page["next"]!), (int)page["total"]!));
        var row = page["items"]![0]!;
        Assert.Equal((blocked.Id, "blocked", "shipments.reason.blocked", 1), ((string)row["id"]!, (string)row["verdict"]!, (string)row["stateReason"]!["key"]!, (int)row["fileCount"]!));
        Assert.Null((await office.GetAsync($"/shipments/{first.Id}").Ok())["stateReason"]);
    }

    [Fact]
    public async Task Open_pages_hear_about_changes_without_learning_more_than_they_may()
    {
        await using var server = await ShipmentServer.StartAsync();
        using var sender = await (await server.SignInAsync(BuiltInRoles.Sender, Side.Office)).EventsAsync(ShipmentTopics.Shipments);
        using var approver = await (await server.SignInAsync(BuiltInRoles.Approver, Side.Plant)).EventsAsync(ShipmentTopics.Shipments);
        foreach (var reader in new[] { sender, approver }) Assert.Equal("ready", (await reader.NextAsync())!.Value.Name);
        var draft = await server.DraftAsync(("a.csv", [1]));
        Assert.Equal((draft.Id, "draft"), await sender.NextAsync(ShipmentTopics.Shipments) is var mine ? ((string)mine["id"]!, (string)mine["state"]!) : default);
        await server.Shipments.SubmitAsync(server.Sender, draft.Id);
        // Der Entwurf eines anderen kam beim Freigeber nie an.
        Assert.Equal((draft.Id, "checking"), await approver.NextAsync(ShipmentTopics.Shipments) is var theirs ? ((string)theirs["id"]!, (string)theirs["state"]!) : default);
    }

    [Fact]
    public async Task An_api_client_hands_in_and_collects()
    {
        await using var server = await ShipmentServer.StartAsync();
        async Task<TestClient> ClientAsync(string role, Side side)
        {
            var clients = server.Fixture.Get<ApiClientService>();
            var client = await clients.CreateAsync(server.Fixture.System, new ApiClientInput { Name = role, Side = side, RoleIds = new Optional<IReadOnlyList<string>>([await server.Fixture.BuiltInRoleAsync(role)], true) });
            var http = server.Fixture.Anonymous(side: side);
            http.Bearer = client.Key;
            return http;
        }
        var (send, fetch) = (await ClientAsync(BuiltInRoles.Sender, Side.Office), await ClientAsync(BuiltInRoles.Collector, Side.Plant));
        var id = (string)(await send.PostAsync("/shipments", new { routeId = server.Route.Id, subject = "Messwerte", purpose = "täglich" }).Ok())["id"]!;
        await send.PostAsync($"/shipments/{id}/files", new { name = "a.csv", size = 3 }).Ok();
        await send.SendAsync(HttpMethod.Patch, $"/shipments/{id}/files/1/content?offset=0", Chunk([1, 2, 3]), ("X-Content-SHA256", VaultTests.Sha([1, 2, 3]))).Ok();
        await send.PostAsync($"/shipments/{id}/submit").Ok();
        await server.Fixture.Get<FakeApprovals>().ApproveAsync(id, server.Approver.Actor);
        Assert.Equal([1, 2, 3], (await fetch.GetAsync($"/shipments/{id}/files/1/download").Ok()).Bytes);
        var detail = (await send.GetAsync($"/shipments/{id}").Ok()).Json;
        Assert.Equal(("collected", "apiClient", "apiClient"), ((string)detail["state"]!, (string)detail["sender"]!["kind"]!, (string)detail["pickups"]![0]!["by"]!["kind"]!));

        // Findet eine spätere Prüfung etwas, bekommen die Leute hinter dem Programm eine Mail, und deren Verweis führt sie auch ans Ziel.
        var collector = await server.SignInAsync(BuiltInRoles.Collector, Side.Plant);
        await server.MoveAsync(id, ShipmentState.Collected, ShipmentState.Rejected, new ShipmentReason("shipments.reason.blocked"));
        Assert.Equal("rejected", (string)(await collector.GetAsync($"/shipments/{id}").Ok())["state"]!);
    }

    /// <summary>Wer ein Paket gerade abholt, bekommt nach einem Fund, nach dem Zurückziehen oder mit gesperrtem Konto nichts mehr, wie bei einer einzelnen Datei.</summary>
    [Theory]
    [InlineData("finding")]
    [InlineData("recall")]
    [InlineData("lock")]
    public async Task A_running_package_stops_as_soon_as_it_may_not_leave_any_more(string what)
    {
        await using var server = await ShipmentServer.StartAsync();
        var ready = await server.ReleaseAsync(("a.bin", RandomNumberGenerator.GetBytes(3_000_000)), ("b.bin", RandomNumberGenerator.GetBytes(3_000_000)));
        var plant = await server.SignInAsync(BuiltInRoles.Collector, Side.Plant);
        using var answer = await plant.OpenAsync($"/shipments/{ready.Id}/package");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        await using var body = await answer.Content.ReadAsStreamAsync();
        var buffer = new byte[4096];
        long received = await body.ReadAsync(buffer);
        Assert.True(received > 0);

        // Mehr als die erste Datei kann noch nicht unterwegs sein: Der Server wartet darauf, dass jemand liest.
        if (what == "finding") await server.MoveAsync(ready.Id, ShipmentState.Available, ShipmentState.Rejected);
        else if (what == "recall") await server.Shipments.RecallAsync(server.Sender, ready.Id, null);
        else await server.Fixture.Get<UserService>().BulkAsync(server.Fixture.System, "lock", [server.Collector.Actor.Id!]);

        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            while (await body.ReadAsync(buffer) is > 0 and var read) received += read;
            Assert.Equal(answer.Content.Headers.ContentLength, received); // ein vorzeitiges Ende ist auch ein Abbruch
            received = long.MaxValue;
        });
        Assert.InRange(received, 1, 4_000_000);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM pickup_files WHERE complete = 1")));
    }

    /// <summary>Ein Stück, das angekündigt ist und nicht kommt, hält weder andere Absender noch die andere Seite auf.</summary>
    [Fact]
    public async Task One_sender_who_never_finishes_does_not_stop_the_others()
    {
        const int Large = 128 << 20;
        await using var server = await ShipmentServer.StartAsync(configure: o => o with { MaxRequestMegabytes = 128 });
        await server.PersonAsync(BuiltInRoles.Sender, Side.Office, "-2");
        var back = await server.Fixture.Get<FakeRoutes>().AddAsync(server.Fixture, "Messwerte", r => r with { From = Side.Plant, To = Side.Office });
        await server.PersonAsync(BuiltInRoles.Sender, Side.Plant);
        var (slow, other, plant) = (await server.SignInAsync(BuiltInRoles.Sender, Side.Office), await server.SignInAsync(BuiltInRoles.Sender, Side.Office, "-2"), await server.SignInAsync(BuiltInRoles.Sender, Side.Plant));

        async Task<string> AnnounceAsync(TestClient client, string route, long size)
        {
            var id = (string)(await client.PostAsync("/shipments", new { routeId = route, subject = "S", purpose = "Z" }).Ok(HttpStatusCode.Created))["id"]!;
            await client.PostAsync($"/shipments/{id}/files", new { name = "a.bin", size }).Ok(HttpStatusCode.Created);
            return $"/shipments/{id}/files/1/content?offset=0";
        }

        using var endless = new Endless(Large);
        var stuck = slow.SendAsync(HttpMethod.Patch, await AnnounceAsync(slow, server.Route.Id, Large), endless, ("X-Content-SHA256", new string('0', 64)));
        await endless.Reading.WaitAsync(TimeSpan.FromMinutes(1));
        foreach (var (client, route) in new[] { (other, server.Route.Id), (plant, back.Id) })
        {
            await client.SendAsync(HttpMethod.Patch, await AnnounceAsync(client, route, 4), Chunk([1, 2, 3, 4]), ("X-Content-SHA256", VaultTests.Sha([1, 2, 3, 4]))).WaitAsync(TimeSpan.FromMinutes(1)).Ok();
        }
        Assert.False(stuck.IsCompleted);
        endless.End();
        await stuck.Fails(CommonErrors.BadRequest); // zu früh zu Ende
    }

    /// <summary>Kündigt viel an, schickt etwas und dann nichts mehr. <see cref="Reading"/> ist fertig, sobald der Server liest: Mehr als einen Puffer nimmt ihm vorher niemand ab.</summary>
    private sealed class Endless : HttpContent
    {
        private readonly TaskCompletionSource _reading = new(TaskCreationOptions.RunContinuationsAsynchronously), _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long _length;

        public Endless(long length) => (_length, Headers.ContentType) = (length, new MediaTypeHeaderValue("application/octet-stream"));

        public Task Reading => _reading.Task;

        public void End() => _end.TrySetResult();

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.WriteAsync(new byte[1 << 20]);
            await stream.FlushAsync();
            _reading.TrySetResult();
            await _end.Task;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }

    private static ByteArrayContent Chunk(ReadOnlySpan<byte> bytes) => new(bytes.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };
}
