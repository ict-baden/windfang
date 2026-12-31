// SPDX-License-Identifier: MIT
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Tests.Data;

/// <summary>Datenbankzugang, Migrationen, Inhaltsspeicher, Alleinrechte.</summary>
public sealed class DbTests
{
    [DbTheory]
    public async Task A_failed_write_changes_nothing_and_reports_nothing(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var reported = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO stamps (name, value) VALUES ('test', 1)");
            tx.AfterCommit(() => reported = true);
            throw new InvalidOperationException("Absicht");
        }));
        Assert.False(reported);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM stamps WHERE name = 'test'")));

        await server.Db.WriteAsync(tx =>
        {
            tx.AfterCommit(() => throw new InvalidOperationException("Meldung scheitert"));
            tx.AfterCommit(() => reported = true);
            return Task.CompletedTask;
        });
        Assert.True(reported);
    }

    [Theory]
    [InlineData("Host=db;Password=Win;Geheim42;Database=x")]
    [InlineData("Host=db;Password=Win;Geheim42=1;Database=x")]
    [InlineData("Host=db;Password=\"Geheim42")]
    public void An_unreadable_connection_string_is_not_repeated(string text)
    {
        // Die Meldung steht beim Windows-Dienst in der Ereignisanzeige, und die liest jeder Benutzer des Rechners.
        var message = Assert.Throws<ConfigurationException>(() => new PostgresDialect(text)).Message;
        Assert.DoesNotContain("geheim", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_closed_database_leaves_no_file_open(bool writing)
    {
        using var folder = new TempFolder();
        var path = folder.File("test.db");
        var db = new Db(new SqliteDialect(path), NullLogger<Db>.Instance);
        var (inside, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        // Beim Anhalten läuft noch eine Anfrage, und eine zweite wartet auf das Schreiben.
        var running = Task.Run(() => writing
            ? db.WriteAsync(async tx => { await tx.ExecuteAsync("CREATE TABLE a (b INTEGER)"); inside.SetResult(); await go.Task; })
            : db.ReadAsync(async r => { await r.ScalarAsync<long>("SELECT 1"); inside.SetResult(); await go.Task; return true; }));
        await inside.Task;
        var closing = db.DisposeAsync().AsTask();
        var waiting = writing ? Task.Run(() => db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO a VALUES (1)"))) : Task.CompletedTask;
        await Task.Delay(100);
        Assert.False(closing.IsCompleted);
        go.SetResult();
        await running;
        await closing.WaitAsync(TimeSpan.FromSeconds(20));
        if (writing) await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
        File.Delete(path); // gelingt unter Windows nur, wenn keine Verbindung mehr offen ist
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!));
    }

    [DbTheory]
    public async Task Writes_do_not_nest_and_sessions_end_with_their_call(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(_ => server.Db.WriteAsync(_ => Task.CompletedTask)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(_ => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT 1"))));
        DbTx? kept = null;
        await server.Db.WriteAsync(tx =>
        {
            kept = tx;
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => kept!.ExecuteAsync("DELETE FROM stamps"));
    }

    [DbTheory]
    public async Task Parallel_writes_are_all_counted(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var stamps = server.Get<IStamps>();
        await Task.WhenAll(Enumerable.Range(0, 60).Select(_ => Task.Run(() => server.Db.WriteAsync(tx => stamps.BumpAsync(tx, "zähler")))));
        Assert.Equal(60, await server.Db.ReadAsync(r => stamps.GetAsync(r, "zähler")));
    }

    [DbTheory]
    public async Task A_snapshot_does_not_see_later_changes(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var stamps = server.Get<IStamps>();
        await server.Db.WriteAsync(tx => stamps.BumpAsync(tx, "stand"));
        await server.Db.SnapshotAsync(async r =>
        {
            Assert.Equal(1, await stamps.GetAsync(r, "stand"));
            await Task.Run(() => server.Db.WriteAsync(tx => stamps.BumpAsync(tx, "stand")));
            Assert.Equal(1, await stamps.GetAsync(r, "stand"));
            return true;
        });
        Assert.Equal(2, await server.Db.ReadAsync(r => stamps.GetAsync(r, "stand")));
    }

    [DbTheory]
    public async Task Values_survive_the_round_trip(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var time = DateTimeOffset.FromUnixTimeMilliseconds(1_790_000_000_123);
        const string text = "Größe „Ä“ 汉字 \\ ' \" % _ 🏷";
        var row = await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(tx.Dialect.Translate("CREATE TABLE probe (id TEXT NOT NULL PRIMARY KEY, at BIGINT NULL, flag INTEGER NOT NULL, bytes {BLOB} NOT NULL)"));
            await tx.ExecuteAsync("INSERT INTO probe (id, at, flag, bytes) VALUES (@text, @time, @flag, @bytes)", new { text, time, flag = true, bytes = new byte[] { 0, 255, 7 } });
            return await tx.FirstAsync<Probe>("SELECT * FROM probe WHERE id {IN ids}", new { ids = JsonList.Of([text, "x"]) });
        });
        Assert.Equal((text, time, true), (row!.Id, row.At, row.Flag));
        Assert.Equal(new byte[] { 0, 255, 7 }, row.Bytes);
        Assert.Null(await server.Db.ReadAsync(r => r.FirstAsync<Probe>("SELECT * FROM probe WHERE id {IN ids}", new { ids = JsonList.Of([]) })));
    }

    [DbTheory]
    public async Task Migrations_run_once_and_refuse_a_newer_or_altered_database(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        Assert.Equal(0, await server.Get<Migrator>().RunAsync());

        await server.Db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO schema_migrations (module, number, name, checksum, applied_at, applied_by) VALUES ('security', 9999, 'zukunft', 'x', 1, '9.9.9')"));
        Assert.Contains("security 9999", (await Assert.ThrowsAsync<ConfigurationException>(() => server.Get<Migrator>().RunAsync())).Message);

        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM schema_migrations WHERE number = 9999");
            await tx.ExecuteAsync("UPDATE schema_migrations SET checksum = 'anders' WHERE module = 'audit'");
        });
        await Assert.ThrowsAsync<ConfigurationException>(() => server.Get<Migrator>().RunAsync());
    }

    [DbTheory]
    public async Task Migrations_of_two_nodes_at_once_run_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var table in new[] { "audit_log", "audit_head" }) await tx.ExecuteAsync($"DROP TABLE {table}");
            await tx.ExecuteAsync("DELETE FROM schema_migrations WHERE module = 'audit'");
        });
        var backups = 0;
        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => new Migrator(server.Db, server.Get<ModuleCatalog>(), server.Get<Clock>(), NullLogger<Migrator>.Instance).RunAsync(() =>
        {
            Interlocked.Increment(ref backups);
            return Task.CompletedTask;
        }))));
        Assert.Equal(server.Get<ModuleCatalog>().Migrations.Count(m => m.Module == "audit"), counts.Sum());
        Assert.InRange(backups, 1, 4);
    }

    [Fact]
    public async Task Migrations_use_only_what_both_databases_know()
    {
        await using var server = await WindfangFixture.StartAsync();
        foreach (var migration in server.Get<ModuleCatalog>().Migrations)
        {
            Assert.DoesNotMatch("(?i)\\b(AUTOINCREMENT|SERIAL|JSONB|BOOLEAN|DATETIME|TIMESTAMPTZ?|VARCHAR|BYTEA|BLOB(?!\\}))\\b", migration.Sql);
        }
        // Fremdschlüssel gelten auch in SQLite
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("INSERT INTO security_group_members (group_id, user_id) VALUES ('fehlt', 'fehlt')")).Throws(CommonErrors.InUse);
    }

    [DbTheory]
    public async Task Content_is_stored_once_and_cleaned_up_when_unused(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddContentReference("probe_files", "content_sha256"));
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("CREATE TABLE probe_files (id TEXT NOT NULL PRIMARY KEY, content_sha256 TEXT NOT NULL)"));
        var content = server.Get<IContentStore>();
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("<Update><Title>Probe</Title></Update>\n", 500)));
        byte[] noise = [.. Enumerable.Range(0, 5000).Select(i => (byte)(i * 7919 % 251))];
        var hash = await server.Db.WriteAsync(async tx =>
        {
            var one = await content.PutAsync(tx, text);
            Assert.Equal(one, await content.PutAsync(tx, content.Prepare(text)));
            await content.PutAsync(tx, noise);
            await content.PutAsync(tx, []);
            await tx.ExecuteAsync("INSERT INTO probe_files (id, content_sha256) VALUES ('1', @one)", new { one });
            return one;
        });
        Assert.Equal(text, await content.GetAsync(hash));
        var usage = await content.UsageAsync();
        Assert.Equal(3, usage.Objects);
        Assert.True(usage.Bytes < text.Length + noise.Length, "Text wird gepackt abgelegt");
        Assert.Null(await content.GetAsync(new string('0', 64)));

        Assert.Equal(0, await content.CleanupAsync(TimeSpan.FromHours(1)));
        server.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(2, await content.CleanupAsync(TimeSpan.FromHours(1)));
        Assert.Equal(text, await content.GetAsync(hash));

        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE content SET bytes = @bytes", new { bytes = new byte[] { 1, 2, 3 } }));
        await Assert.ThrowsAnyAsync<Exception>(() => content.GetAsync(hash));
    }

    [DbTheory]
    public async Task Only_one_holder_gets_a_lease(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var one = Leases(server);
        var two = Leases(server);
        var won = (await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => (i % 2 == 0 ? one : two).TryAcquireAsync("test.arbeit"))))).OfType<ILease>().ToList();
        var lease = Assert.Single(won);
        await server.Db.WriteAsync(lease.AssertHeldAsync);
        await lease.DisposeAsync();
        await Assert.ThrowsAsync<LeaseLostException>(() => server.Db.WriteAsync(lease.AssertHeldAsync));
        await using var next = await two.TryAcquireAsync("test.arbeit");
        Assert.Equal(lease.Fence + 1, next!.Fence);
    }

    [DbTheory]
    public async Task A_lease_that_expired_goes_to_another_node_and_the_old_holder_notices(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var one = Leases(server);
        var two = Leases(server);
        var old = (await one.TryAcquireAsync("test.arbeit"))!;
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE leases SET expires_at = 1 WHERE name = 'test.arbeit'"));
        var next = await two.TryAcquireAsync("test.arbeit");
        Assert.NotNull(next);
        await Assert.ThrowsAsync<LeaseLostException>(() => server.Db.WriteAsync(old.AssertHeldAsync));
        Assert.False(old.Lost.IsCancellationRequested);
        await one.RenewAsync(default);
        Assert.True(old.Lost.IsCancellationRequested);
        await old.DisposeAsync(); // nimmt dem neuen Halter nichts weg
        await two.RenewAsync(default);
        Assert.False(next!.Lost.IsCancellationRequested);
    }

    private static Leases Leases(WindfangFixture server) => new(server.Db, new NodeInfo(server.Time), server.Get<Clock>(), NullLogger<Leases>.Instance);

    private sealed class Probe
    {
        public string Id { get; set; } = "";
        public DateTimeOffset? At { get; set; }
        public bool Flag { get; set; }
        public byte[] Bytes { get; set; } = [];
    }
}
