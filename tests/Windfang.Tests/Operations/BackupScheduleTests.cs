// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Operations;

/// <summary>Sicherungen aus dem Browser und nach Zeitplan.</summary>
public sealed class BackupScheduleTests
{
    private const string TaskName = "operations.backup";

    [Fact]
    public async Task Whoever_may_back_up_requests_one_and_sees_the_files()
    {
        await using var server = await WindfangFixture.StartAsync();
        await (await server.SignInWithAsync(Permissions.OperationsSystem)).GetAsync("/operations/backups").Fails(CommonErrors.Forbidden);
        await (await server.SignInWithAsync(Permissions.OperationsSystem)).PostAsync("/operations/backups", null).Fails(CommonErrors.Forbidden);
        var client = await server.SignInWithAsync(Permissions.OperationsBackup);
        var before = await client.GetAsync("/operations/backups").Ok();
        Assert.Equal((true, false, false, 0), ((bool)before["supported"]!, (bool)before["enabled"]!, (bool)before["pending"]!, before["items"]!.AsArray().Count));

        await client.PostAsync("/operations/backups", null).Ok();
        await client.PostAsync("/operations/backups", null).Ok(); // doppelt geklickt: eine Sicherung
        Assert.True((bool)(await client.GetAsync("/operations/backups").Ok())["pending"]!);
        await server.RunAsync(TaskName);
        await server.RunAsync(TaskName);
        var after = await client.GetAsync("/operations/backups").Ok();
        var file = Assert.Single(after["items"]!.AsArray())!;
        Assert.Equal(("manual", false), ((string)file["kind"]!, (bool)after["pending"]!));
        Assert.True((long)file["bytes"]! > 0);
        var path = Path.Combine(server.Options.DataFolder, "backup", (string)file["name"]!);
        using (var zip = ZipFile.OpenRead(path)) Assert.DoesNotContain(zip.Entries, e => e.Name == MasterKey.FileName); // der Schlüssel gehört nicht neben die Daten
        var log = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log WHERE action LIKE 'backup.%' ORDER BY number"));
        Assert.Equal(["backup.requested", "backup.created"], log);

        // Zurückgespielt fordert sie sich nicht selbst noch einmal an.
        await server.StopAsync();
        await BackupService.RestoreAsync(path, new DataFolder(server.Options.DataFolder), ServerHost.Modules, server.Options, new Clock(server.Time));
        await server.RestartAsync();
        Assert.False((await server.Get<BackupSchedule>().GetAsync(server.System)).Pending);
        Assert.Contains((await server.Get<BackupSchedule>().GetAsync(server.System)).Items, i => i.Kind == BackupKind.BeforeRestore);
    }

    [Fact]
    public async Task Every_day_at_its_hour_and_old_ones_go()
    {
        await using var server = await WindfangFixture.StartAsync();
        var schedule = server.Get<BackupSchedule>();
        await server.RunAsync(TaskName);
        Assert.Empty((await schedule.GetAsync(server.System)).Items); // ohne Einstellung geschieht nichts
        await schedule.RequestAsync(server.System);
        await server.RunAsync(TaskName);
        await server.ChangeAsync<BackupSettings>(s => s with { Enabled = true, Hour = 3, Keep = 2 });
        for (var day = 0; day < 4; day++)
        {
            await server.RunAsync(TaskName);
            await server.RunAsync(TaskName); // am selben Tag nur eine
            server.Time.Advance(TimeSpan.FromDays(1));
        }
        var files = (await schedule.GetAsync(server.System)).Items;
        Assert.Equal((2, 1), (files.Count(f => f.Kind == BackupKind.Automatic), files.Count(f => f.Kind == BackupKind.Manual))); // von Hand angelegte räumt niemand weg
        Assert.Equal(5, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'backup.created'")));
        var admin = await server.SignInAsync();
        var current = await admin.GetAsync("/settings/operations.backup").Ok();
        Assert.NotEmpty((await admin.PutAsync("/settings/operations.backup", new { version = (int)current["version"]!, value = new { enabled = true, hour = 24, keep = 0 } })).FieldErrors("value.hour"));
    }

    [Fact]
    public async Task A_failed_backup_says_why_and_is_repeated()
    {
        await using var server = await WindfangFixture.StartAsync();
        var schedule = server.Get<BackupSchedule>();
        await schedule.RequestAsync(server.System);
        var folder = Path.Combine(server.Options.DataFolder, "backup");
        if (Directory.Exists(folder)) Directory.Delete(folder);
        await File.WriteAllTextAsync(folder, "im Weg");
        await Assert.ThrowsAnyAsync<Exception>(() => server.RunAsync(TaskName));
        Assert.True((await schedule.GetAsync(server.System)).Pending);
        File.Delete(folder);
        await server.RunAsync(TaskName);
        var state = await schedule.GetAsync(server.System);
        Assert.False(state.Pending);
        Assert.Single(state.Items);
    }

    [DbTheory]
    public async Task Only_a_database_the_server_can_copy_offers_it(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var sqlite = kind == DatabaseKind.Sqlite;
        Assert.Equal(sqlite, (bool)(await admin.GetAsync("/operations/backups").Ok())["supported"]!);
        if (sqlite) await admin.GetAsync("/settings/operations.backup").Ok();
        else
        {
            await admin.PostAsync("/operations/backups", null).Fails(OperationsErrors.BackupUnsupported);
            await admin.GetAsync("/settings/operations.backup").Fails(CommonErrors.NotFound);
        }
        Assert.Equal(sqlite, server.Get<IEnumerable<IScheduledTask>>().Any(t => t.Name == TaskName));
    }

    [Theory]
    [InlineData("2026-03-28T12:00:00Z", 2, "2026-03-29T01:00:00Z")] // die Stunde fehlt: eine später
    [InlineData("2026-03-10T00:59:00Z", 2, "2026-03-10T01:00:00Z")]
    [InlineData("2026-03-10T01:00:00Z", 2, "2026-03-11T01:00:00Z")]
    public void The_next_time_follows_the_clock_of_the_server(string after, int hour, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), DailyTime.Next(DateTimeOffset.Parse(after, System.Globalization.CultureInfo.InvariantCulture), hour, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")));
}
