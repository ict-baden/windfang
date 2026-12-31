// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Einstellungen, Aufgaben, Hinweise, Systemangaben.</summary>
public sealed class OperationsTests
{
    [DbTheory]
    public async Task Settings_are_checked_versioned_and_effective_at_once(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSettings(TestSection()));
        var admin = await server.SignInAsync();
        var keys = (await admin.GetAsync("/settings").Ok())["items"]!.AsArray().Select(s => (string)s!["key"]!).ToList();
        Assert.Contains("operations.general", keys);
        Assert.Contains("security.passwords", keys);

        // die Suche der Oberfläche findet damit Felder, ohne jeden Bereich einzeln zu laden
        var probe = (await admin.GetAsync("/settings").Ok())["items"]!.AsArray().Single(s => (string)s!["key"]! == "test.probe")!;
        Assert.Equal(["count", "names", "password"], probe["fields"]!.AsArray().Select(f => (string)f!).Order());

        var state = await admin.GetAsync("/settings/test.probe").Ok();
        Assert.Equal((0, 5), ((int)state["version"]!, (int)state["value"]!["count"]!));
        Assert.Equal(["count", "names", "password"], state["fields"]!.AsArray().Select(f => (string)f!["name"]!).Order());
        await admin.PutAsync("/settings/test.probe", new { value = new { count = 1 } }).Fails(CommonErrors.VersionRequired);
        var bad = await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { count = 99, gibtesnicht = 1 } }).Fails(CommonErrors.Invalid);
        Assert.Equal(["common.unknownField"], bad.FieldErrors("value.gibtesnicht"));
        Assert.Equal(["common.outOfRange"], (await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { count = 99 } }).Fails(CommonErrors.Invalid)).FieldErrors("value.count"));
        Assert.Equal(["common.wrongType"], (await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { count = "viele" } }).Fails(CommonErrors.Invalid)).FieldErrors("value.count"));
        Assert.Equal(["common.required"], (await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { names = (string?)null } }).Fails(CommonErrors.Invalid)).FieldErrors("value.names"));

        var saved = await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { count = 7, password = "Streng-Geheim" } }).Ok();
        Assert.Equal((1, true), ((int)saved["version"]!, (bool)saved["value"]!["password"]!["set"]!));
        Assert.DoesNotContain("Streng", saved.Text);
        await admin.PutAsync("/settings/test.probe", new { version = 0, value = new { count = 8 } }).Fails(CommonErrors.Changed);
        var settings = server.Get<ISettings>();
        Assert.Equal(new Probe { Count = 7, Password = "Streng-Geheim" }, await settings.GetAsync<Probe>("test.probe"));
        Assert.DoesNotContain("Streng", await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT value FROM settings WHERE key = 'test.probe'")));

        await admin.PutAsync("/settings/test.probe", new { version = 1, value = new { count = 8, password = new { set = true } } }).Ok();
        Assert.Equal("Streng-Geheim", (await settings.GetAsync<Probe>("test.probe")).Password); // zurückgeschickte Anzeige ändert nichts
        Assert.Equal(2, (int)(await admin.PutAsync("/settings/test.probe", new { version = 2, value = new { count = 8 } }).Ok())["version"]!);
        await admin.PutAsync("/settings/test.probe", new { version = 2, value = new { password = "" } }).Ok();
        Assert.Null((await settings.GetAsync<Probe>("test.probe")).Password);
        await admin.DeleteAsync("/settings/test.probe", ("If-Match", "\"3\"")).Ok();
        Assert.Equal(5, (await settings.GetAsync<Probe>("test.probe")).Count);
        await admin.GetAsync("/settings/gibtes.nicht").Fails(CommonErrors.NotFound);
        Assert.DoesNotContain("Streng", (await admin.GetAsync("/audit?filter.action=settings.updated").Ok()).Text);

        var other = await server.SignInWithAsync(Permissions.UsersPasswordPolicy);
        Assert.All((await other.GetAsync("/settings").Ok())["items"]!.AsArray(), s => Assert.Equal(Permissions.UsersPasswordPolicy, (string)s!["permission"]!));
        await other.GetAsync("/settings/operations.general").Fails(CommonErrors.Forbidden);
    }

    [DbTheory]
    public async Task Secrets_of_another_master_key_are_reported_and_kept(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSettings(TestSection()));
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<Probe>(tx, Actor.System(), p => p with { Password = "Alt" }));
        var stored = await StoredAsync();
        await server.RestartAsync(o => o with { MasterKey = Convert.ToBase64String(new byte[32]) }, s => s.AddSettings(TestSection()));
        Assert.Null((await server.Get<ISettings>().GetAsync<Probe>("test.probe")).Password);
        var admin = await server.SignInAsync();
        Assert.Contains("secrets.unreadable", (await admin.GetAsync("/notices").Ok()).Text);
        await admin.PutAsync("/settings/test.probe", new { version = 1, value = new { count = 6 } }).Ok();
        Assert.Contains(stored, await StoredAsync()); // unlesbar, aber nicht verworfen
        await server.RestartAsync(o => o with { MasterKey = null }, s => s.AddSettings(TestSection()));
        Assert.Equal(new Probe { Count = 6, Password = "Alt" }, await server.Get<ISettings>().GetAsync<Probe>("test.probe"));

        async Task<string> StoredAsync() => (string)System.Text.Json.Nodes.JsonNode.Parse((await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT value FROM settings WHERE key = 'test.probe'")))!)!["password"]!;
    }

    [DbTheory]
    public async Task Tasks_run_when_due_and_on_request_and_report_failures(DatabaseKind kind)
    {
        var good = new TestTask("test.gut");
        var bad = new TestTask("test.schlecht") { Work = _ => throw new InvalidOperationException("kaputt") };
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton<IScheduledTask>(good).AddSingleton<IScheduledTask>(bad).AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(50), FirstRun = TimeSpan.Zero }));
        await good.WaitForRunsAsync(1);
        await bad.WaitForRunsAsync(1);
        var admin = await server.SignInAsync();
        await EventuallyAsync(async () =>
        {
            var tasks = (await admin.GetAsync("/tasks").Ok())["items"]!.AsArray().ToDictionary(t => (string)t!["name"]!, t => t!);
            return (string?)tasks["test.gut"]["lastResult"] == "success" && (string?)tasks["test.schlecht"]["lastError"] == "kaputt" && (string)tasks["test.schlecht"]["state"]! == "idle";
        });
        Assert.Contains("task.failed.test.schlecht", (await admin.GetAsync("/notices").Ok()).Text);

        await admin.PostAsync("/tasks/test.gut/run").Ok(HttpStatusCode.Accepted);
        await good.WaitForRunsAsync(2);
        await admin.PostAsync("/tasks/gibtesnicht/run").Fails(CommonErrors.NotFound);
        server.Time.Advance(TimeSpan.FromHours(1.1));
        await good.WaitForRunsAsync(3);
        await bad.WaitForRunsAsync(2);
    }

    [DbTheory]
    public async Task Tasks_go_on_after_the_clock_ran_ahead_for_a_while(DatabaseKind kind)
    {
        var task = new TestTask("test.gut");
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton<IScheduledTask>(task).AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(50), FirstRun = TimeSpan.Zero }));
        await task.WaitForRunsAsync(1);
        server.Time.Advance(TimeSpan.FromDays(365));
        await task.WaitForRunsAsync(2);
        await EventuallyAsync(async () => await NextAsync() > server.Time.GetUtcNow());
        server.Time.Advance(TimeSpan.FromDays(-365));
        await task.WaitForRunsAsync(3);
        // Solange die Aufgabe läuft, ist NextAsync 0: erst weitergehen, wenn ihr Ende eingetragen ist, sonst überschreibt es die Änderung unten.
        await EventuallyAsync(async () => await NextAsync() is var next && next > server.Time.GetUtcNow() && next <= server.Time.GetUtcNow().AddHours(1));
        // Auch ohne Beginn in der Zukunft: Der Fehler trat auf, während die Uhr vorging, begonnen hatte die Aufgabe vorher.
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE scheduled_tasks SET next_run_at = @at WHERE name = 'test.gut'", new { at = server.Time.GetUtcNow().AddDays(300) }));
        await task.WaitForRunsAsync(4);
        await Task.Delay(300);
        Assert.Equal(4, task.Runs);

        async Task<DateTimeOffset> NextAsync() => DateTimeOffset.FromUnixTimeMilliseconds(await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT next_run_at FROM scheduled_tasks WHERE name = 'test.gut' AND running = 0")));
    }

    [DbTheory]
    public async Task A_running_task_is_not_started_twice(DatabaseKind kind)
    {
        var release = new TaskCompletionSource();
        var task = new TestTask("test.lang") { Work = ct => release.Task.WaitAsync(ct) };
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton<IScheduledTask>(task).AddSingleton(new TaskTimes { Poll = TimeSpan.FromMilliseconds(20), FirstRun = TimeSpan.Zero }));
        await task.WaitForRunsAsync(1);
        await server.Get<TaskRunner>().RequestAsync(server.System, "test.lang").Throws(OperationsErrors.TaskRunning);
        await Task.Delay(200);
        Assert.Equal(1, task.Runs);
        release.SetResult();
        await EventuallyAsync(async () => (await server.Get<TaskRunner>().ListAsync(server.System)).Single(t => t.Name == "test.lang") is { State: "idle", LastResult: "success" });
    }

    [DbTheory]
    public async Task Announcements_appear_in_their_time_and_can_be_hidden(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await server.CreateUserAsync("lena");
        var lena = await server.SignInAsync("lena");
        var now = server.Time.GetUtcNow();
        await admin.PostAsync("/announcements", new { text = "", severity = "info" }).Fails(CommonErrors.Invalid);
        await admin.PostAsync("/announcements", new { text = "x", startsAt = now, endsAt = now }).Fails(CommonErrors.Invalid);
        Assert.Equal(["common.notInFuture"], (await admin.PostAsync("/announcements", new { text = "x", endsAt = now.AddMinutes(-1) }).Fails(CommonErrors.Invalid)).FieldErrors("endsAt")); // niemand sähe sie je
        var one = await admin.PostAsync("/announcements", new { text = "Wartung um 18 Uhr", severity = "warning", endsAt = now.AddMinutes(30) }).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/announcements", new { text = "Später", startsAt = now.AddMinutes(10) }).Ok();

        var notice = (await lena.GetAsync("/notices").Ok())["items"]!.AsArray().Single()!;
        Assert.Equal(("Wartung um 18 Uhr", true), ((string)notice["text"]!, (bool)notice["dismissible"]!));
        await lena.PostAsync($"/notices/{notice["id"]}/dismiss").Ok(HttpStatusCode.NoContent);
        await lena.PostAsync($"/notices/{notice["id"]}/dismiss").Ok(HttpStatusCode.NoContent);
        Assert.Empty((await lena.GetAsync("/notices").Ok())["items"]!.AsArray());
        Assert.Single((await admin.GetAsync("/notices").Ok())["items"]!.AsArray());

        await admin.PatchAsync($"/announcements/{one["id"]}", new { version = 1, text = "Wartung um 19 Uhr" }).Ok();
        Assert.Single((await lena.GetAsync("/notices").Ok())["items"]!.AsArray()); // geändert erscheint sie wieder
        server.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("Später", (string)(await lena.GetAsync("/notices").Ok())["items"]!.AsArray().Single()!["text"]!);
        await admin.PatchAsync($"/announcements/{one["id"]}", new { version = 2, endsAt = now.AddMinutes(20) }).Fails(CommonErrors.Invalid);
        await admin.DeleteAsync($"/announcements/{one["id"]}", ("If-Match", "\"2\"")).Ok(HttpStatusCode.NoContent);
        await lena.PostAsync("/notices/gibtesnicht/dismiss").Fails(CommonErrors.NotFound);
    }

    [Fact]
    public async Task Unencrypted_access_over_the_network_is_a_lasting_notice()
    {
        await using var server = await WindfangFixture.StartAsync();
        var local = await server.SignInAsync();
        Assert.DoesNotContain("transport.insecure", (await local.GetAsync("/notices").Ok()).Text);
        var remote = await server.SignInAsync(address: "10.0.0.5");
        Assert.True((bool)(await remote.GetAsync("/info").Ok())["insecureTransport"]!);
        Assert.Contains("transport.insecure", (await remote.GetAsync("/notices").Ok()).Text);
        await remote.PostAsync("/notices/transport.insecure/dismiss").Fails(OperationsErrors.NoticeNotDismissible);
    }

    [DbTheory]
    public async Task System_information_and_metrics(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var system = await admin.GetAsync("/system").Ok();
        Assert.Equal(kind == DatabaseKind.Sqlite ? "sqlite" : "postgresql", (string)system["database"]!["kind"]!);
        await MailTests.UntilAsync(async () => (long?)(await admin.GetAsync("/system").Ok())["database"]!["sizeBytes"] > 0, 180); // wird im Hintergrund gemessen; PostgreSQL sieht dafür jede Datei an, auf einem vollen Testrechner dauert das
        Assert.Contains("security", system["database"]!["schema"]!.AsArray().Select(m => (string)m!["module"]!));

        var metrics = await server.Anonymous().GetAsync("~/metrics").Ok();
        Assert.Contains("windfang_sign_ins_total{result=\"success\"} 1", metrics.Text);
        await server.Anonymous("10.0.0.5").GetAsync("~/metrics").Fails(SecurityErrors.SignInRequired);
        await server.Anonymous().GetAsync("~/metrics", ("X-Forwarded-For", "10.0.0.5")).Fails(SecurityErrors.SignInRequired);
        await (await server.SignInAsync(address: "10.0.0.5")).GetAsync("~/metrics").Ok();
        Assert.Equal("ok", (string)(await server.Anonymous("10.0.0.5").GetAsync("~/health/live").Ok())["status"]!);
        Assert.Equal("ok", (string)(await server.Anonymous("10.0.0.5").GetAsync("~/health/ready").Ok())["status"]!);
    }

    /// <summary>„Nicht erreichbar“ schickte die Verwaltung auf die falsche Fährte: Es fehlt nur Platz.</summary>
    [Fact]
    public async Task A_full_disk_is_called_by_its_name()
    {
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await server.Db.WriteAsync(tx => tx.ScalarAsync<long>("PRAGMA max_page_count = 1")); // SQLite nimmt die jetzige Größe: Ab hier wächst die Datenbank nicht mehr
        Answer? refused = null;
        for (var i = 0; i < 500 && refused is null; i++)
        {
            var answer = await admin.PostAsync("/groups", new { name = $"Gruppe {i}", description = new string('x', 400) });
            if ((int)answer.Status >= 300) refused = answer;
        }
        refused!.Is(CommonErrors.DiskFull);
        await server.Db.WriteAsync(tx => tx.ScalarAsync<long>("PRAGMA max_page_count = 1000000"));
        await admin.PostAsync("/groups", new { name = "Wieder Platz" }).Ok();
    }

    [Fact]
    public async Task A_server_without_room_to_write_is_not_ready()
    {
        await using var server = await WindfangFixture.StartAsync();
        var space = server.Get<DataSpace>();
        space.Free = () => 10L << 20;
        var full = await server.Anonymous().GetAsync("~/health/ready");
        Assert.Equal((503, "unavailable"), ((int)full.Status, (string)full.Json["status"]!));
        await server.Anonymous().GetAsync("~/health/live").Ok(); // ein Neustart hülfe nicht
        space.Free = () => null; // ein Laufwerk, das seinen Platz nicht nennt
        await server.Anonymous().GetAsync("~/health/ready").Ok();
    }

    [Fact]
    public void Metric_labels_are_escaped()
    {
        var text = new MetricWriter().Gauge("windfang_probe", "Hilfe\nzwei", 1.5, ("name", "x\"y\\z\n")).Gauge("windfang_probe", "Hilfe", 2).ToString();
        Assert.Contains("windfang_probe{name=\"x\\\"y\\\\z\\n\"} 1.5", text);
        Assert.Single(text.Split('\n'), l => l.StartsWith("# TYPE windfang_probe", StringComparison.Ordinal));
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(50);
        }
        Assert.Fail("Der erwartete Zustand trat nicht ein.");
    }

    private static SettingsSection<Probe> TestSection() => new SettingsSection<Probe>("test.probe", Permissions.OperationsSettings).Integer(p => p.Count, 1, 10).List(p => p.Names).Secret(p => p.Password);

    private sealed record Probe
    {
        public int Count { get; init; } = 5;

        public IReadOnlyList<string> Names { get; init; } = [];

        public string? Password { get; init; }

        public bool Equals(Probe? other) => other is not null && Count == other.Count && Password == other.Password && Names.SequenceEqual(other.Names);

        public override int GetHashCode() => HashCode.Combine(Count, Password);
    }

    private sealed class TestTask(string name) : IScheduledTask
    {
        private readonly SemaphoreSlim _ran = new(0);
        private int _runs;

        public string Name => name;

        public TimeSpan Interval => TimeSpan.FromHours(1);

        public int Runs => Volatile.Read(ref _runs);

        public Func<CancellationToken, Task> Work { get; init; } = _ => Task.CompletedTask;

        public Task RunAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _runs);
            _ran.Release();
            return Work(ct);
        }

        public async Task WaitForRunsAsync(int count)
        {
            while (Runs < count) Assert.True(await _ran.WaitAsync(TimeSpan.FromSeconds(20)), $"{Name}: {Runs} statt {count} Läufe");
        }
    }
}
