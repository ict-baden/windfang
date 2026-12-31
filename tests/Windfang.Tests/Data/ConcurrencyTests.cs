// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Data;

/// <summary>Gleichzeitige Änderungen, gescheiterte Aktualisierungen und Eingaben, die nicht jede Datenbank speichern kann.</summary>
public sealed class ConcurrencyTests
{
    [DbTheory]
    public async Task Members_added_and_removed_at_once_are_not_lost(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var users = new List<string>();
        for (var i = 0; i < 12; i++) users.Add((await server.CreateUserAsync($"person{i}")).Id);
        var groups = server.Get<GroupService>();
        var roles = server.Get<RoleService>();
        var group = await groups.CreateAsync(server.System, new GroupInput { Name = "Lager", MemberIds = new Optional<IReadOnlyList<string>>([.. users.Take(4)], true) });
        var role = await roles.CreateAsync(server.System, new RoleInput { Name = "Leser", Members = new Optional<IReadOnlyList<MemberRef>>([.. users.Take(4).Select(User)], true) });

        await Task.WhenAll(users.Skip(4).Select(id => Task.Run(() => groups.AddMembersAsync(server.System, group.Id, [id])))
            .Concat(users.Take(4).Select(id => Task.Run(() => groups.RemoveMemberAsync(server.System, group.Id, id))))
            .Concat(users.Skip(4).Select(id => (Task)Task.Run(() => roles.AddMembersAsync(server.System, role.Id, [User(id)]))))
            .Concat(users.Take(4).Select(id => Task.Run(() => roles.RemoveMemberAsync(server.System, role.Id, User(id))))));

        Assert.Equal(users.Skip(4).Order(), (await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT user_id FROM security_group_members WHERE group_id = @Id", new { group.Id }))).Order());
        Assert.Equal(users.Skip(4).Order(), (await roles.GetAsync(server.System, role.Id)).Members.Select(m => m.Id).Order());

        static MemberRef User(string id) => new(PrincipalKind.User, id);
    }

    [DbTheory]
    public async Task A_failing_migration_leaves_the_old_state(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var table in new[] { "audit_log", "audit_head" }) await tx.ExecuteAsync($"DROP TABLE {table}");
            await tx.ExecuteAsync("DELETE FROM schema_migrations WHERE module = 'audit'");
            // „audit“ läuft noch durch; „operations“ scheitert an den Tabellen, die es schon gibt.
            await tx.ExecuteAsync("DELETE FROM schema_migrations WHERE module = 'operations'");
        });
        var migrator = new Migrator(server.Db, server.Get<ModuleCatalog>(), server.Get<Clock>(), NullLogger<Migrator>.Instance);
        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAnyAsync<Exception>(() => migrator.RunAsync());
            Assert.False(await server.Db.ReadAsync(r => r.Dialect.TableExistsAsync(r, "audit_log")));
            Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM schema_migrations WHERE module = 'audit'")));
        }
        await server.Db.WriteAsync(async tx =>
        {
            foreach (var table in new[] { "settings", "scheduled_tasks", "announcements", "notice_dismissals", "mail_deliveries", "mails", "webhook_deliveries", "alerts", "alert_states", "alert_rules", "webhooks", "work_attempts", "operational_events" }) await tx.ExecuteAsync($"DROP TABLE {table}");
        });
        Assert.True(await migrator.RunAsync() >= 3);
    }

    [DbTheory]
    public async Task Text_no_database_can_store_is_a_bad_request(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.GetAsync("/users?q=a%00b").Fails(CommonErrors.BadRequest);
        await admin.GetAsync("/users?filter.userName=a%00b").Fails(CommonErrors.BadRequest);
        await server.Anonymous().PostAsync("/session", new { userName = "ad\0min", password = "x" }).Fails(SecurityErrors.InvalidCredentials);
        await admin.PostAsync("/groups", new { name = "a\0b" }).Fails(CommonErrors.Invalid);
        await admin.GetAsync("/audit?limit=1").Ok();
        var next = (string)(await admin.GetAsync("/audit?limit=1").Ok())["next"]!;
        await admin.GetAsync($"/audit?limit=1&cursor={Uri.EscapeDataString(next)}").Ok();
        await admin.GetAsync("/audit?cursor=unsinn").Fails(CommonErrors.BadRequest);
    }

    [Fact]
    public async Task A_search_with_too_many_words_is_refused_instead_of_shortened()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.GetAsync("/users?q=" + string.Join('+', Enumerable.Range(0, ListDefinition.MaxWords).Select(i => $"w{i}"))).Ok();
        var refused = await admin.GetAsync("/users?q=" + string.Join('+', Enumerable.Range(0, ListDefinition.MaxWords + 1).Select(i => $"w{i}"))).Fails(CommonErrors.BadRequest);
        Assert.Equal("q", (string)refused["error"]!["args"]!["name"]!);
    }

    [DbTheory]
    public async Task A_name_taken_at_the_same_moment_is_reported_at_its_field(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => admin.PostAsync("/users", new { sides = new[] { "management" }, userName = "doppelt", password = WindfangFixture.Password }))));
        Assert.Single(answers, a => a.Status == HttpStatusCode.Created);
        Assert.All(answers.Where(a => a.Status != HttpStatusCode.Created), a => Assert.NotEmpty(a.Is(CommonErrors.NameTaken).FieldErrors("userName")));
    }

    [Fact]
    public async Task A_task_started_twice_at_once_runs_once()
    {
        var task = new CountingTask();
        await using var server = await WindfangFixture.StartAsync(services: s => s.AddSingleton<IScheduledTask>(task));
        var admin = await server.SignInAsync();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => admin.PostAsync("/tasks/test.zaehlt/run"))));
        await Task.Delay(500);
        Assert.Equal(1, task.MostAtOnce);
    }

    [Fact]
    public async Task A_database_that_folds_only_ascii_is_reported()
    {
        if (TestDatabases.Postgres is null) return;
        var name = "c" + Guid.NewGuid().ToString("N");
        await ExecuteAsync($"CREATE DATABASE {name} LOCALE_PROVIDER libc LC_COLLATE 'C' LC_CTYPE 'C' TEMPLATE template0");
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(TestDatabases.Postgres) { Database = name, Pooling = false }.ToString();
            await using (var server = await WindfangFixture.StartAsync(configure: o => o with { Database = new DatabaseOptions { Kind = DatabaseKind.PostgreSql, ConnectionString = connection } }))
            {
                Assert.Contains("operations.notice.collation", (await (await server.SignInAsync()).GetAsync("/notices").Ok()).Text);
            }
            await using var good = await WindfangFixture.StartAsync(DatabaseKind.PostgreSql);
            Assert.DoesNotContain("operations.notice.collation", (await (await good.SignInAsync()).GetAsync("/notices").Ok()).Text);
        }
        finally
        {
            await ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");
        }

        static async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(TestDatabases.Postgres);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 }; // wartet auf einen Prüfpunkt der ganzen Instanz
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class CountingTask : IScheduledTask
    {
        private int _running;
        private int _most;

        public string Name => "test.zaehlt";

        public TimeSpan Interval => TimeSpan.FromDays(1);

        public int MostAtOnce => _most;

        public async Task RunAsync(CancellationToken ct)
        {
            _most = Math.Max(_most, Interlocked.Increment(ref _running));
            await Task.Delay(100, ct);
            Interlocked.Decrement(ref _running);
        }
    }
}
