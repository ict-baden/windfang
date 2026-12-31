// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Audit;

/// <summary>Systemverlauf: vollständig, verkettet, durchsuchbar.</summary>
public sealed class AuditTests
{
    [DbTheory]
    public async Task Entries_belong_to_their_transaction(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var before = await LastNumberAsync(server);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(async tx =>
        {
            await server.Get<IAuditLog>().AppendAsync(tx, Actor.System(), new AuditEntry("test", "verworfen"));
            throw new InvalidOperationException("Absicht");
        }));
        Assert.Equal(before, await LastNumberAsync(server));
        await server.Db.WriteAsync(async tx =>
        {
            await server.Get<IAuditLog>().AppendAsync(tx, Actor.System(), new AuditEntry("test", "eins"));
            await server.Get<IAuditLog>().AppendAsync(tx, Actor.System(), new AuditEntry("test", "zwei"));
        });
        Assert.Equal(before + 2, await LastNumberAsync(server));
    }

    [DbTheory]
    public async Task Numbers_and_chain_stay_complete_under_load(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var log = server.Get<IAuditLog>();
        var before = await LastNumberAsync(server);
        await Task.WhenAll(Enumerable.Range(0, 80).Select(i => Task.Run(() => server.Db.WriteAsync(async tx =>
        {
            for (var n = 0; n <= i % 3; n++) await log.AppendAsync(tx, Actor.System(), new AuditEntry("test", "last") { Details = new { i, n } });
        }))));
        var result = await server.Get<AuditChain>().VerifyAsync();
        Assert.True(result.Ok);
        Assert.Equal(before + Enumerable.Range(0, 80).Sum(i => (i % 3) + 1), result.LastNumber);
        Assert.Equal(1L, result.FirstNumber);
        Assert.Equal(result.LastNumber, result.Checked);
    }

    [DbTheory]
    public async Task Tampering_is_found(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        for (var i = 0; i < 4; i++) await server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("test", $"schritt{i}"));
        var last = await LastNumberAsync(server);
        var admin = await server.SignInAsync();
        Assert.True((bool)(await admin.PostAsync("/audit/verify").Ok())["ok"]!);

        await Tamper("UPDATE audit_log SET actor_name = 'Niemand' WHERE number = @n", last - 1, "changed");
        await Tamper("UPDATE audit_log SET details = '{\"a\":2}' WHERE number = @n", last, "changed");
        await Tamper("DELETE FROM audit_log WHERE number = @n", last - 2, "missing");

        async Task Tamper(string sql, long number, string problem)
        {
            var row = await server.Db.ReadAsync(r => r.FirstAsync<AuditRow>("SELECT * FROM audit_log WHERE number = @number", new { number }));
            await server.Db.WriteAsync(tx => tx.ExecuteAsync(sql, new { n = number }));
            var result = await server.Get<AuditChain>().VerifyAsync();
            Assert.Equal(new AuditProblem(number, problem), result.Problem);
            await server.Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == "audit.verify").RunAsync(default);
            Assert.Contains("audit.broken", (await admin.GetAsync("/notices").Ok()).Text);
            await server.Db.WriteAsync(async tx =>
            {
                await tx.ExecuteAsync("DELETE FROM audit_log WHERE number = @number", new { number });
                await tx.ExecuteAsync(
                    """
                    INSERT INTO audit_log (number, at, area, action, success, actor_kind, actor_id, actor_name, address, api_client_id, target_type, target_id, target_name, changes, details, node, hash)
                    VALUES (@Number, @At, @Area, @Action, @Success, @ActorKind, @ActorId, @ActorName, @Address, @ApiClientId, @TargetType, @TargetId, @TargetName, @Changes, @Details, @Node, @Hash)
                    """, row);
            });
            Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
        }
    }

    [DbTheory]
    public async Task A_removed_end_is_found(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var last = await LastNumberAsync(server);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM audit_log WHERE number = @last", new { last }));
        Assert.Equal(new AuditProblem(last, "truncated"), (await server.Get<AuditChain>().VerifyAsync()).Problem);
    }

    [DbTheory]
    public async Task A_shortened_and_recalculated_chain_is_found(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        for (var i = 0; i < 4; i++) await server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("test", $"schritt{i}"));
        var before = await server.Db.ReadAsync(r => r.FirstAsync<HeadRow>("SELECT number, hash, anchor_number, anchor_hash, seal FROM audit_head WHERE id = 1"));
        for (var i = 0; i < 3; i++) await server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("test", "verraeterisch"));

        // Wer nur in die Datenbank schreiben kann, schneidet das Ende ab und setzt das Kettenende passend zurück.
        var last = before!.Number - 1;
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM audit_log WHERE number > @last", new { last });
            await tx.ExecuteAsync("UPDATE audit_head SET number = @last, hash = (SELECT hash FROM audit_log WHERE number = @last) WHERE id = 1", new { last });
        });
        Assert.Equal(new AuditProblem(last, "unsealed"), (await server.Get<AuditChain>().VerifyAsync()).Problem);
        // Weder neue Einträge noch ein Neustart heilen das Siegel.
        await server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("test", "danach"));
        await server.RestartAsync();
        Assert.Equal("unsealed", (await server.Get<AuditChain>().VerifyAsync()).Problem?.Kind);
        Assert.Equal("unsealed", (string)(await (await server.SignInAsync()).PostAsync("/audit/verify").Ok())["problem"]!["kind"]!);
    }

    [DbTheory]
    public async Task An_older_state_with_its_genuine_seal_is_found_after_a_check(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var old = await server.Db.ReadAsync(r => r.FirstAsync<HeadRow>("SELECT number, hash, anchor_number, anchor_hash, seal FROM audit_head WHERE id = 1"));
        await server.Get<IAuditLog>().WriteAsync(Actor.System(), new AuditEntry("test", "verraeterisch"));
        await server.Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == "audit.verify").RunAsync(default);
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM audit_log WHERE number > @Number", new { old!.Number });
            await tx.ExecuteAsync("UPDATE audit_head SET number = @Number, hash = @Hash, seal = @Seal WHERE id = 1", old);
        });
        Assert.Equal(new AuditProblem(old!.Number + 1, "truncated"), (await server.Get<AuditChain>().VerifyAsync()).Problem);
    }

    [DbTheory]
    public async Task A_new_master_key_seals_again_and_says_so(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.RestartAsync(o => o with { MasterKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()) });
        var result = await server.Get<AuditChain>().VerifyAsync();
        Assert.True(result.Ok);
        Assert.Equal(64, result.LastHash!.Length);
        var entry = (await (await server.SignInAsync()).GetAsync("/audit?filter.action=audit.sealed").Ok())["items"]!.AsArray().Single()!;
        Assert.Equal("otherKey", (string)entry["details"]!["reason"]!);
        await server.RestartAsync();
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'audit.sealed'")));
    }

    [DbTheory]
    public async Task Entries_can_be_searched_read_and_exported(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.CreateUserAsync("lena", Permissions.AuditView);
        var admin = await server.SignInAsync();
        await admin.PatchAsync("/me", new { theme = "dark" }).Ok();
        var created = (await admin.GetAsync("/audit?filter.action=user.created&filter.area=security&q=lena").Ok())["items"]!.AsArray().Single()!;
        Assert.Equal(("user", "lena", "success"), ((string)created["target"]!["type"]!, (string)created["target"]!["name"]!, (string)created["result"]!));
        var name = created["changes"]!.AsArray().Single(c => (string)c!["field"]! == "displayName")!;
        Assert.Equal("Name lena", (string)name["new"]!);
        Assert.False(name.AsObject().ContainsKey("old"));

        var detail = await admin.GetAsync($"/audit/{created["number"]}").Ok();
        Assert.Equal((64, 64), (((string)detail["hash"]!).Length, ((string)detail["previousHash"]!).Length));
        await admin.GetAsync("/audit/999999").Fails(CommonErrors.NotFound);
        var facets = await admin.GetAsync("/audit/facets").Ok();
        Assert.Contains("session.created", facets["actions"]!.AsArray().Select(a => (string)a!));
        var from = Times.Format(server.Time.GetUtcNow().AddMinutes(1));
        Assert.Empty((await admin.GetAsync($"/audit?filter.at=%3E={from}").Ok())["items"]!.AsArray());

        var numbers = new List<long>();
        string? next = null;
        do
        {
            var page = await admin.GetAsync($"/audit?limit=3{(next is null ? "" : "&cursor=" + next)}").Ok();
            numbers.AddRange(page["items"]!.AsArray().Select(i => (long)i!["number"]!));
            next = (string?)page["next"];
        }
        while (next is not null);
        Assert.Equal(Enumerable.Range(1, numbers.Count).Select(n => (long)n).Reverse(), numbers);

        var csv = await admin.GetAsync("/audit/export?format=csv&language=en&filter.action=user.created").Ok();
        Assert.StartsWith("text/csv", csv.Headers["Content-Type"]);
        Assert.Contains("attachment", csv.Headers["Content-Disposition"]);
        Assert.Contains("lena", csv.Text);
        var lines = (await admin.GetAsync("/audit/export?format=jsonl").Ok()).Text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(numbers.Count + 1, lines.Length); // der erste Export steht schon mit drin
        await admin.GetAsync("/audit/export?format=xml").Fails(CommonErrors.BadRequest);
        await admin.GetAsync("/audit?filter.gibtesnicht=1").Fails(CommonErrors.BadRequest);

        var reader = await server.SignInAsync("lena");
        await reader.GetAsync("/audit").Ok();
        await reader.GetAsync("/audit/export").Fails(CommonErrors.Forbidden);
    }

    [Fact]
    public void Secrets_never_reach_the_log()
    {
        var changes = new AuditChanges().Secret("password").Secret("other", changed: false).Add("name", "a", "a").Add("size", 1, 2);
        Assert.Equal(["password", "size"], changes.Items.Select(c => c.Field));
        Assert.Equal((null, null), (changes.Items[0].Old, changes.Items[0].New));
    }

    [Fact]
    public async Task Passwords_and_keys_are_in_no_table_and_no_answer()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var user = await admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "lena", password = "Sehr-Geheim-9911" }).Ok(HttpStatusCode.Created);
        Assert.DoesNotContain("pbkdf2", user.Text, StringComparison.OrdinalIgnoreCase);
        var key = (string)(await admin.PostAsync("/api-clients", new { side = "management", name = "ERP" }).Ok())["key"]!;
        await admin.PutAsync($"/users/{user["id"]}/password", new { password = "Noch-Geheimer-22" }).Ok();
        var found = await server.Db.ReadAsync(async r =>
        {
            var hits = new List<string>();
            foreach (var table in await r.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table'"))
            {
                foreach (IDictionary<string, object?> row in await r.QueryAsync<dynamic>($"SELECT * FROM {table}"))
                {
                    if (row.Values.OfType<string>().Any(v => v.Contains("Geheim") || v.Contains(key[8..]) || v.Contains(admin.SessionKey!))) hits.Add(table);
                }
            }
            return hits;
        });
        Assert.Empty(found);
    }

    private static Task<long> LastNumberAsync(WindfangFixture server) => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT number FROM audit_head"));
}
