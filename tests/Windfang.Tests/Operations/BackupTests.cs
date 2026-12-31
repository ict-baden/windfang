// SPDX-License-Identifier: MIT
using System.IO.Compression;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Operations;

/// <summary>Sichern im laufenden Betrieb und Zurückspielen.</summary>
public sealed class BackupTests
{
    [Fact]
    public async Task A_backup_taken_under_load_restores_a_consistent_state()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, Actor.System(), s => s with { InstanceName = "Vorher" }));
        using var stop = new CancellationTokenSource();
        var log = server.Get<IAuditLog>();
        var writing = Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++) await log.WriteAsync(Actor.System(), new AuditEntry("test", "last") { Details = new { i, text = new string('x', 2000) } });
        });
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await stop.CancelAsync();
        await writing;
        Assert.StartsWith(Path.Combine(server.Options.DataFolder, "backup"), file);
        Assert.Contains("backup.created", string.Join(' ', await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT action FROM audit_log"))));

        await server.SignInAsync();
        await server.Db.WriteAsync(tx => server.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, Actor.System(), s => s with { InstanceName = "Nachher" }));
        await server.StopAsync();
        var folder = new DataFolder(server.Options.DataFolder);
        File.WriteAllText(folder.Path(MasterKey.FileName), Convert.ToBase64String(new byte[32]));
        var result = await BackupService.RestoreAsync(file, folder, ServerHost.Modules, server.Options, new Clock(server.Time));
        Assert.Equal(2, result.Notes.Count); // alte Datenbank und alter Schlüssel aufgehoben
        await server.RestartAsync();
        Assert.Equal("Vorher", (await server.Get<ISettings>().GetAsync<GeneralSettings>()).InstanceName);
        Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions")));
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
        await server.SignInAsync();
        Assert.Empty(Directory.GetFiles(folder.Temp));
    }

    [Fact]
    public async Task Leftover_logs_of_another_database_are_moved_away()
    {
        await using var server = await WindfangFixture.StartAsync();
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await server.CreateUserAsync("spaeter");
        var folder = new DataFolder(server.Options.DataFolder);
        var database = folder.Path(DatabaseOptions.SqliteFileName);
        // Absturz: Das Schreibprotokoll mit den letzten Änderungen liegt noch da, die Datenbank hat jemand schon gelöscht.
        byte[] wal;
        await using (var stream = new FileStream(database + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            wal = new byte[stream.Length];
            await stream.ReadExactlyAsync(wal);
        }
        Assert.NotEmpty(wal);
        await server.StopAsync();
        File.Delete(database);
        File.WriteAllBytes(database + "-wal", wal);
        File.WriteAllText(database + "-shm", "fremd");

        var result = await BackupService.RestoreAsync(file, folder, ServerHost.Modules, server.Options, new Clock(server.Time));
        Assert.Single(result.Notes);
        await server.RestartAsync();
        Assert.Equal(["admin"], (await server.Get<UserService>().ListAsync(server.System, new ListQuery())).Items.Select(u => u.UserName));
        Assert.True((await server.Get<AuditChain>().VerifyAsync()).Ok);
        Assert.Equal(wal, File.ReadAllBytes(Directory.GetFiles(folder.Backups, "*.db-wal").Single()));
    }

    [Fact]
    public async Task A_restore_that_fails_halfway_leaves_the_old_state()
    {
        if (!OperatingSystem.IsWindows()) return; // anderswo hält eine offene Datei niemanden auf
        await using var server = await WindfangFixture.StartAsync();
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await server.CreateUserAsync("spaeter");
        await server.StopAsync();
        var folder = new DataFolder(server.Options.DataFolder);
        var before = File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName));
        File.WriteAllText(folder.Path(DatabaseOptions.SqliteFileName + "-wal"), "");
        // Ein anderer Hauptschlüssel zwingt zum Austausch der Schlüsseldatei, und die lässt sich nicht bewegen.
        var key = Convert.ToBase64String(new byte[32]);
        File.WriteAllText(folder.Path(MasterKey.FileName), key);
        using (new FileStream(folder.Path(MasterKey.FileName), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await Assert.ThrowsAnyAsync<IOException>(() => BackupService.RestoreAsync(file, folder, ServerHost.Modules, server.Options, new Clock(server.Time)));
        }
        Assert.Equal(before, File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName)));
        Assert.True(File.Exists(folder.Path(DatabaseOptions.SqliteFileName + "-wal")));
        Assert.Equal(key, File.ReadAllText(folder.Path(MasterKey.FileName)));
        Assert.Empty(Directory.GetFiles(folder.Backups, "vor-wiederherstellung-*"));
        Assert.Empty(Directory.GetFiles(folder.Temp));
    }

    [Fact]
    public async Task Modules_clean_up_exactly_once_after_a_restore()
    {
        var cleanup = new CountingCleanup();
        await using var server = await WindfangFixture.StartAsync(services: s => s.AddSingleton<IRestoreCleanup>(cleanup));
        await server.SignInAsync();
        await server.CreateUserAsync("lena");
        for (var i = 0; i < 10; i++) await server.Anonymous("10.0.0.7").PostAsync("/session", new { userName = "lena", password = "falsch" });
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await server.StopAsync();
        await BackupService.RestoreAsync(file, new DataFolder(server.Options.DataFolder), ServerHost.Modules, server.Options, new Clock(server.Time));
        Assert.Equal(0, cleanup.Runs); // erst beim nächsten Start, mit den Diensten der Module
        for (var i = 0; i < 2; i++) await server.RestartAsync(services: s => s.AddSingleton<IRestoreCleanup>(cleanup));
        Assert.Equal(1, cleanup.Runs);
        foreach (var table in new[] { "security_sessions", "security_login_failures" }) Assert.Equal(0, await server.Db.ReadAsync(r => r.ScalarAsync<long>($"SELECT COUNT(*) FROM {table}")));
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'backup.restored'")));
    }

    [DbTheory]
    public async Task After_a_foreign_restore_the_command_cleans_up_only_without_running_servers(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.SignInAsync();
        await server.Get<Leases>().RenewAsync(default); // meldet den Knoten als lebend
        var service = server.Get<RestoreCleanupService>();
        Assert.Contains("noch ein Server", (await Assert.ThrowsAsync<ConfigurationException>(() => service.RunAfterForeignRestoreAsync(Actor.System()))).Message);
        Assert.Equal(1, await Sessions());
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE nodes SET seen_at = 1"));
        await service.RunAfterForeignRestoreAsync(Actor.System());
        Assert.Equal(0, await Sessions());
        Task<long> Sessions() => server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM security_sessions"));
    }

    [Fact]
    public async Task Only_old_working_files_disappear_at_the_start()
    {
        await using var server = await WindfangFixture.StartAsync();
        var temp = server.Get<DataFolder>().Temp;
        await server.StopAsync();
        File.WriteAllText(Path.Combine(temp, "gerade.db"), "eine Sicherung läuft");
        File.WriteAllText(Path.Combine(temp, "alt.db"), "Rest eines Absturzes");
        File.SetLastWriteTimeUtc(Path.Combine(temp, "alt.db"), DateTime.UtcNow.AddHours(-3));
        await server.RestartAsync();
        Assert.Equal(["gerade.db"], Directory.GetFiles(temp).Select(Path.GetFileName));
    }

    /// <summary>Ersatzrechner: Der frisch gestartete Server hat schon eine eigene Zertifizierungsstelle, die Rechner vertrauen aber der gesicherten.</summary>
    [Fact]
    public async Task The_certificate_authority_of_the_backup_replaces_the_one_of_a_fresh_server()
    {
        static WindfangOptions Named(WindfangOptions options) => options with { AccessNames = ["schleuse.example"] };
        await using var old = await WindfangFixture.StartAsync(configure: Named);
        old.Get<ClientAuthority>().Refresh();
        var trusted = AuthorityOf(old);
        var file = await old.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: true);
        await old.StopAsync();

        await using var fresh = await WindfangFixture.StartAsync(configure: Named);
        fresh.Get<ClientAuthority>().Refresh();
        var own = AuthorityOf(fresh);
        Assert.NotEqual(trusted, own);
        await fresh.StopAsync();
        var folder = new DataFolder(fresh.Options.DataFolder);
        var before = File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName));

        // Scheitert der letzte Schritt, gilt auch hier wieder das Bisherige.
        await Assert.ThrowsAsync<ConfigurationException>(() => BackupService.RestoreAsync(file, folder, ServerHost.Modules, fresh.Options with { MasterKey = "kaputt" }, new Clock(fresh.Time)));
        Assert.Equal(own, AuthorityOf(fresh));
        Assert.Equal(before, File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName)));

        var result = await BackupService.RestoreAsync(file, folder, ServerHost.Modules, fresh.Options, new Clock(fresh.Time));
        Assert.Equal(trusted, AuthorityOf(fresh));
        var kept = Assert.Single(Directory.GetDirectories(folder.Backups, DataFolder.CertificatesName + "-*"));
        Assert.Equal(own, File.ReadAllText(Path.Combine(kept, ClientAuthority.AuthorityFile)));
        Assert.Contains(result.Notes, n => n.Contains(kept, StringComparison.Ordinal));
        await fresh.RestartAsync();
        fresh.Get<ClientAuthority>().Refresh(); // öffnet Stelle und Serverzertifikat mit dem Schlüssel aus der Sicherung
        Assert.Equal(["schleuse.example"], fresh.Get<ClientAuthority>().Current!.Names);

        // Noch einmal über denselben Stand: Es ist schon die richtige, also bleibt sie samt dem Serverzertifikat unberührt.
        await fresh.StopAsync();
        result = await BackupService.RestoreAsync(file, folder, ServerHost.Modules, fresh.Options, new Clock(fresh.Time));
        Assert.DoesNotContain(result.Notes, n => n.Contains("Zertifizierungsstelle", StringComparison.Ordinal));

        static string AuthorityOf(WindfangFixture server) => File.ReadAllText(Path.Combine(server.Options.DataFolder, DataFolder.CertificatesName, ClientAuthority.AuthorityFile));
    }

    private sealed class CountingCleanup : IRestoreCleanup
    {
        public int Runs { get; private set; }

        public Task RunAsync(DbTx tx, CancellationToken ct)
        {
            Runs++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Without_the_key_the_restore_says_so()
    {
        await using var server = await WindfangFixture.StartAsync();
        var file = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: false);
        await server.StopAsync();
        using (var zip = ZipFile.OpenRead(file)) Assert.DoesNotContain(zip.Entries, e => e.Name == MasterKey.FileName);
        using var other = new TempFolder();
        var result = await BackupService.RestoreAsync(file, new DataFolder(other.Path), ServerHost.Modules, server.Options with { DataFolder = other.Path }, new Clock(server.Time));
        Assert.Contains("Hauptschlüssel passt nicht", Assert.Single(result.Notes));
    }

    [Fact]
    public async Task Unusable_files_are_refused_and_the_data_stays()
    {
        await using var server = await WindfangFixture.StartAsync();
        var good = await server.Get<BackupService>().CreateAsync(Actor.System(), null, includeKey: false);
        await Assert.ThrowsAsync<ConfigurationException>(() => server.Get<BackupService>().CreateAsync(Actor.System(), good, includeKey: false)); // überschreibt nichts
        await server.StopAsync();
        var folder = new DataFolder(server.Options.DataFolder);
        var before = File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName));

        var text = folder.Path("text.zip");
        File.WriteAllText(text, "kein Archiv");
        await Refused(text);
        await Refused(folder.Path("fehlt.zip"));
        var empty = folder.Path("leer.zip");
        await using (var zip = await ZipFile.OpenAsync(empty, ZipArchiveMode.Create)) zip.CreateEntry("x");
        await Refused(empty);
        var changed = folder.Path("anders.zip");
        File.Copy(good, changed);
        await using (var zip = await ZipFile.OpenAsync(changed, ZipArchiveMode.Update))
        {
            await using var stream = await zip.GetEntry("windfang.db")!.OpenAsync();
            stream.Position = 5000;
            stream.WriteByte(0x55);
            stream.WriteByte(0x55);
        }
        await Refused(changed);
        Assert.Equal(before, File.ReadAllBytes(folder.Path(DatabaseOptions.SqliteFileName)));

        Task Refused(string path) => Assert.ThrowsAsync<ConfigurationException>(() => BackupService.RestoreAsync(path, folder, ServerHost.Modules, server.Options, new Clock(server.Time)));
    }

    [Fact]
    public async Task Before_an_upgrade_the_last_three_backups_stay()
    {
        await using var server = await WindfangFixture.StartAsync();
        for (var i = 0; i < 5; i++)
        {
            await server.Get<BackupService>().BeforeUpgradeAsync();
            server.Time.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.Equal(3, Directory.GetFiles(Path.Combine(server.Options.DataFolder, "backup"), "vor-aktualisierung-*.zip").Length);
    }
}
