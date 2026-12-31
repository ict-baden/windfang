// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Tests.Vault;

/// <summary>Verschlüsselte Ablage: Stücke, Fortsetzen, Platz, Löschen, Schäden.</summary>
public sealed class VaultTests
{
    private static readonly PrincipalRef Owner = new("u1", "Lena", ActorKind.User);
    private static readonly PrincipalRef Other = new("u2", "Ahmet", ActorKind.User);

    [DbTheory]
    public async Task Chunks_become_a_sealed_file_that_reveals_nothing(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var vault = server.Get<IVault>();
        var content = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Geheime Rezeptur 4711;", 20_000)));
        var blob = await BeginAsync(server, content.Length);
        Assert.Equal((BlobState.Uploading, 0L, null), (blob.State, blob.Received, blob.Sha256));

        // Stücke, die nicht auf Blockgrenzen enden
        for (var offset = 0; offset < content.Length;)
        {
            var size = Math.Min(100_001, content.Length - offset);
            blob = await vault.AppendAsync(blob.Id, offset, content.AsMemory(offset, size), Sha(content.AsSpan(offset, size)).ToUpperInvariant());
            Assert.Equal(offset += size, blob.Received);
        }
        await vault.OpenForInspectionAsync(blob.Id).Throws(VaultErrors.Incomplete); // noch nicht versiegelt
        blob = await vault.SealAsync(blob.Id);
        Assert.Equal((BlobState.Sealed, Sha(content)), (blob.State, blob.Sha256));
        Assert.Equal(blob, await vault.SealAsync(blob.Id)); // wiederholbar
        Assert.Equal(blob, await server.Db.ReadAsync(r => vault.GetAsync(r, blob.Id)));
        Assert.Equal(content, await ReadAsync(await vault.OpenForInspectionAsync(blob.Id)));
        Assert.Equal((long)content.Length, (await vault.SpaceAsync()).StoredBytes);

        var folder = new DirectoryInfo(Path.Combine(server.Options.DataFolder, "tresor"));
        var file = folder.GetFiles("*.tresor").Single();
        Assert.DoesNotContain("Rezeptur", Encoding.Latin1.GetString(File.ReadAllBytes(file.FullName)));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, folder.UnixFileMode);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, file.UnixFileMode);
        }
        // Der Schlüssel in der Datenbank ist verpackt und an diesen Inhalt gebunden.
        var key = await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT wrapped_key FROM vault_blobs"));
        Assert.Equal(32, Convert.FromBase64String(server.Get<ISecretProtector>().Unprotect("vault.blob:" + blob.Id, key!)).Length);
        Assert.Throws<ApiException>(() => server.Get<ISecretProtector>().Unprotect("vault.blob:" + VaultFiles.NewId(), key!));
    }

    [DbTheory]
    public async Task A_chunk_counts_only_at_the_right_place_whole_and_within_the_announced_size(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var vault = server.Get<IVault>();
        var content = RandomNumberGenerator.GetBytes(200_000);
        var blob = await BeginAsync(server, content.Length);
        Task<VaultBlob> Append(int offset, int length, string? sha = null) => vault.AppendAsync(blob.Id, offset, content.AsMemory(offset, length), sha ?? Sha(content.AsSpan(offset, length)));

        await Append(0, 1000, Sha([1])).Throws(VaultErrors.ChunkCorrupt);
        Assert.Equal(0L, (await Append(1000, 1000).Throws(VaultErrors.OffsetMismatch)).Args["expected"]);
        await Append(0, 70_000);
        Assert.Equal(70_000L, (await Append(0, 70_000).Throws(VaultErrors.OffsetMismatch)).Args["expected"]); // die Antwort ging verloren, das Stück kommt noch einmal
        await vault.AppendAsync(blob.Id, 70_000, new byte[130_001], Sha(new byte[130_001])).Throws(VaultErrors.TooMuch);
        var incomplete = await vault.SealAsync(blob.Id).Throws(VaultErrors.Incomplete);
        Assert.Equal((70_000L, 200_000L), (incomplete.Args["received"], incomplete.Args["size"]));

        // Zwei schicken dasselbe Stück zugleich: Eines zählt, der Inhalt stimmt.
        var both = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try
            {
                return (await Append(70_000, 130_000)).Received;
            }
            catch (ApiException ex) when (ex.Code == VaultErrors.OffsetMismatch.Code)
            {
                return -1;
            }
        }));
        Assert.Equal([-1L, 200_000L], both.Order());
        Assert.Equal(Sha(content), (await vault.SealAsync(blob.Id)).Sha256);
        Assert.Equal(200_000L, (await Append(0, 1).Throws(VaultErrors.OffsetMismatch)).Args["expected"]);
        await vault.AppendAsync(VaultFiles.NewId(), 0, new byte[1], Sha(new byte[1])).Throws(CommonErrors.NotFound);
    }

    [DbTheory]
    public async Task An_upload_continues_after_a_hard_stop(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var content = RandomNumberGenerator.GetBytes(500_000);
        var blob = await BeginAsync(server, content.Length);
        await server.Get<IVault>().AppendAsync(blob.Id, 0, content.AsMemory(0, 300_000), Sha(content.AsSpan(0, 300_000)));
        var path = Directory.GetFiles(Path.Combine(server.Options.DataFolder, "tresor"), "*.tresor").Single();
        await server.StopAsync();
        // So sieht es aus, wenn der Server mitten im nächsten Stück ausfiel: mehr auf der Platte als vermerkt, der letzte Block halb.
        await using (var file = File.OpenWrite(path))
        {
            file.Seek(0, SeekOrigin.End);
            file.Write(RandomNumberGenerator.GetBytes(90_000));
        }
        await server.RestartAsync();

        var vault = server.Get<IVault>();
        Assert.Equal(300_000L, (await server.Db.ReadAsync(r => vault.GetAsync(r, blob.Id)))!.Received);
        // Der angefangene Block wurde gerade neu geschrieben und ist verloren: weiter an der Blockgrenze davor, nicht von vorn.
        const int Boundary = 4 * 65_536;
        Assert.Equal((long)Boundary, (await vault.AppendAsync(blob.Id, 300_000, content.AsMemory(300_000), Sha(content.AsSpan(300_000))).Throws(VaultErrors.OffsetMismatch)).Args["expected"]);
        await vault.AppendAsync(blob.Id, Boundary, content.AsMemory(Boundary, 65_536 * 2), Sha(content.AsSpan(Boundary, 65_536 * 2)));
        // Steht der Stand an einer Blockgrenze, geht es genau dort weiter.
        await server.StopAsync();
        await using (var file = File.OpenWrite(path))
        {
            file.Seek(0, SeekOrigin.End);
            file.Write(RandomNumberGenerator.GetBytes(90_000));
        }
        await server.RestartAsync();
        vault = server.Get<IVault>();
        await vault.AppendAsync(blob.Id, Boundary + 65_536 * 2, content.AsMemory(Boundary + 65_536 * 2), Sha(content.AsSpan(Boundary + 65_536 * 2)));
        Assert.Equal(Sha(content), (await vault.SealAsync(blob.Id)).Sha256);
        Assert.Equal(content, await ReadAsync(await vault.OpenForInspectionAsync(blob.Id)));

        // Ausfall zwischen Versiegeln und Vermerk: Die Datei ist fertig, die Datenbank weiß es nicht.
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE vault_blobs SET state = 'uploading', sha256 = NULL, sealed_at = NULL");
            await tx.ExecuteAsync("INSERT INTO vault_uploads (blob_id, owner, announced, received, touched_at) VALUES (@Id, 'x', 500000, 500000, 0)", new { blob.Id });
        });
        Assert.Equal(Sha(content), (await vault.SealAsync(blob.Id)).Sha256);
        Assert.Equal(content, await ReadAsync(await vault.OpenForInspectionAsync(blob.Id)));
    }

    [Fact]
    public async Task A_damaged_beginning_starts_over_instead_of_being_sealed()
    {
        await using var server = await WindfangFixture.StartAsync();
        var content = RandomNumberGenerator.GetBytes(300_000);
        var blob = await BeginAsync(server, content.Length);
        await server.Get<IVault>().AppendAsync(blob.Id, 0, content, Sha(content));
        await server.StopAsync();
        var path = Directory.GetFiles(Path.Combine(server.Options.DataFolder, "tresor"), "*.tresor").Single();
        Flip(path, 70_000);
        await server.RestartAsync();
        var vault = server.Get<IVault>();
        Assert.Equal(0L, (await vault.SealAsync(blob.Id).Throws(VaultErrors.OffsetMismatch)).Args["expected"]);
        Assert.Equal(0L, (await server.Db.ReadAsync(r => vault.GetAsync(r, blob.Id)))!.Received);
        await vault.AppendAsync(blob.Id, 0, content, Sha(content));
        Assert.Equal(Sha(content), (await vault.SealAsync(blob.Id)).Sha256);
    }

    [DbTheory]
    public async Task Announced_uploads_count_for_everybody_and_the_reserve_stays_free(DatabaseKind kind)
    {
        long? free = 100L << 20;
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton(new VaultLimits { Reserve = 10L << 20, FreeBytes = () => free }));
        var vault = server.Get<IVault>();
        var first = await BeginAsync(server, 60L << 20);
        var full = await BeginAsync(server, 40L << 20, Other).Throws(VaultErrors.DiskFull);
        Assert.Equal((41L, 22L, 10L), (full.Args["needed"], full.Args["free"], full.Args["reserve"])); // drei Viertel von dem, was noch frei ist
        await BeginAsync(server, 20L << 20, Other);
        Assert.Equal(new VaultSpace(100L << 20, 80L << 20, 0), await vault.SpaceAsync());
        // Was ankommt, ist nicht mehr nur angekündigt, sondern belegt.
        await vault.AppendAsync(first.Id, 0, new byte[1 << 20], Sha(new byte[1 << 20]));
        Assert.Equal((79L << 20, 1L << 20), ((await vault.SpaceAsync()).AnnouncedBytes, (await vault.SpaceAsync()).StoredBytes));
        await server.Db.WriteAsync(tx => vault.EraseAsync(tx, first.Id));
        await BeginAsync(server, 50L << 20);
        await BeginAsync(server, 10L << 20, new PrincipalRef("u3", "Mia", ActorKind.User));

        var admin = await server.SignInAsync();
        Assert.DoesNotContain("vault.notice.full", await NoticesAsync(admin));
        free = 85L << 20;
        Assert.Contains("vault.notice.full", await NoticesAsync(admin)); // angekündigt ist mehr, als außer der Reserve noch frei ist
        Assert.Equal(80L << 20, (long)(await admin.GetAsync("/vault").Ok())["announcedBytes"]!);
        free = null; // ein Laufwerk, das seinen Platz nicht nennt, hält niemanden auf
        await BeginAsync(server, 1L << 40);
        Assert.DoesNotContain("vault.notice.full", await NoticesAsync(admin));
    }

    [DbTheory]
    public async Task Whoever_only_announces_locks_nobody_out(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddSingleton(new VaultLimits { Reserve = 10L << 20, FreeBytes = () => 110L << 20 }));
        var vault = server.Get<IVault>();
        var first = await BeginAsync(server, 40L << 20);
        await BeginAsync(server, 30L << 20);
        Assert.Equal(5L, (await BeginAsync(server, 10L << 20).Throws(VaultErrors.DiskFull)).Args["free"]); // mehrere Ankündigungen zählen zusammen
        await BeginAsync(server, 20L << 20, Other);

        // Nach einer Stunde ohne ein einziges Stück ist der Platz wieder für alle da
        server.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(0L, (await vault.SpaceAsync()).AnnouncedBytes);
        var next = await BeginAsync(server, 70L << 20, Other);
        // Der alte Upload geht erst weiter, wenn er wieder hineinpasst
        await vault.AppendAsync(first.Id, 0, new byte[10], Sha(new byte[10])).Throws(VaultErrors.DiskFull);
        await server.Db.WriteAsync(tx => vault.EraseAsync(tx, next.Id));
        Assert.Equal(10L, (await vault.AppendAsync(first.Id, 0, new byte[10], Sha(new byte[10]))).Received);
        Assert.Equal((40L << 20) - 10, (await vault.SpaceAsync()).AnnouncedBytes);
    }

    [Fact]
    public async Task The_cleanup_makes_a_running_database_forget_destroyed_keys()
    {
        await using var server = await WindfangFixture.StartAsync(DatabaseKind.Sqlite);
        var blob = await StoreAsync(server, [1, 2, 3]);
        var key = Encoding.UTF8.GetBytes((await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT wrapped_key FROM vault_blobs WHERE id = @Id", new { blob.Id })))!);
        await server.Db.WriteAsync(tx => server.Get<IVault>().EraseAsync(tx, blob.Id));
        Assert.True(InDatabase()); // in der WAL-Datei steht noch die alte Seite
        // Liest gerade jemand, holt es ein späterer Lauf nach
        for (var run = 0; run < 20 && InDatabase(); run++) await server.RunAsync("vault.cleanup");
        Assert.False(InDatabase());

        bool InDatabase() => Directory.EnumerateFiles(server.Options.DataFolder, "windfang.db*").Any(f =>
        {
            using var file = File.Open(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            return bytes.AsSpan().IndexOf(key) >= 0;
        });
    }

    /// <summary>„Vernichtet“ heißt: Der verpackte Schlüssel steht nach dem Aufräumen in keiner Datei mehr, auch nicht im freien Platz der Datenbank.</summary>
    [Fact]
    public async Task A_destroyed_key_is_not_left_in_the_database_file()
    {
        await using var server = await WindfangFixture.StartAsync(DatabaseKind.Sqlite);
        var blob = await StoreAsync(server, [1, 2, 3]);
        var key = (await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT wrapped_key FROM vault_blobs WHERE id = @Id", new { blob.Id })))!;
        await server.StopAsync();
        Assert.True(InAnyFile());
        await server.RestartAsync();
        await server.Db.WriteAsync(tx => server.Get<IVault>().EraseAsync(tx, blob.Id));
        await server.StopAsync(); // räumt die WAL-Datei auf
        Assert.False(InAnyFile());

        bool InAnyFile() => Directory.EnumerateFiles(server.Options.DataFolder, "*", SearchOption.AllDirectories).Any(f => File.ReadAllBytes(f).AsSpan().IndexOf(Encoding.UTF8.GetBytes(key)) >= 0);
    }

    [DbTheory]
    public async Task Erasing_destroys_the_key_first_and_the_file_after(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var vault = server.Get<IVault>();
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        var blob = await StoreAsync(server, [1, 2, 3]);
        var open = await vault.OpenForInspectionAsync(blob.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(async tx =>
        {
            await vault.EraseAsync(tx, blob.Id);
            throw new InvalidOperationException("doch nicht");
        }));
        Assert.Single(Directory.GetFiles(folder, "*.tresor")); // zurückgerollt: nichts ist weg
        await server.Db.WriteAsync(tx => vault.EraseAsync(tx, blob.Id));
        Assert.Empty(Directory.GetFiles(folder, "*.tresor"));
        Assert.Equal((0L, 3L), await server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(wrapped_key) FROM vault_blobs"), await r.ScalarAsync<long>("SELECT size FROM vault_blobs"))));
        Assert.Equal((BlobState.Erased, blob.Sha256), await server.Db.ReadAsync(r => vault.GetAsync(r, blob.Id)) is { } erased ? (erased.State, erased.Sha256) : default);
        await vault.OpenForInspectionAsync(blob.Id).Throws(VaultErrors.Erased);
        await vault.SealAsync(blob.Id).Throws(VaultErrors.Erased);
        await server.Db.WriteAsync(tx => vault.EraseAsync(tx, blob.Id)); // zweimal schadet nicht
        if (!OperatingSystem.IsWindows()) Assert.Equal([1, 2, 3], await ReadAsync(open)); // wer schon liest, liest zu Ende

        // Auch ein angefangener Upload verschwindet samt Datei.
        var upload = await BeginAsync(server, 10);
        await vault.AppendAsync(upload.Id, 0, new byte[4], Sha(new byte[4]));
        await server.Db.WriteAsync(tx => vault.EraseAsync(tx, upload.Id));
        Assert.Empty(Directory.GetFiles(folder, "*.tresor"));
        Assert.Equal(0, (await vault.SpaceAsync()).AnnouncedBytes);
        await vault.AppendAsync(upload.Id, 4, new byte[6], Sha(new byte[6])).Throws(VaultErrors.Erased);
    }

    [Fact]
    public async Task The_cleanup_removes_what_has_no_key_and_leaves_the_rest()
    {
        await using var server = await WindfangFixture.StartAsync();
        var vault = server.Get<IVault>();
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        var kept = await StoreAsync(server, [1]);
        var erased = await StoreAsync(server, [2]);
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE vault_blobs SET state = 'erased', wrapped_key = NULL WHERE id = @Id", new { erased.Id })); // Ausfall vor dem Löschen der Datei
        var unknown = Path.Combine(folder, VaultFiles.NewId() + ".tresor");
        File.WriteAllText(unknown, "x");
        File.WriteAllText(Path.Combine(folder, "liesmich.txt"), "x");
        await server.RunAsync("vault.cleanup");
        Assert.Equal(2, Directory.GetFiles(folder, "*.tresor").Length);
        Assert.True(File.Exists(unknown)); // könnte zu einem Stand gehören, den jemand gleich zurückholt
        File.SetLastWriteTimeUtc(unknown, DateTime.UtcNow.AddDays(-31));
        await server.RunAsync("vault.cleanup");
        Assert.False(File.Exists(unknown));
        Assert.True(File.Exists(Path.Combine(folder, "liesmich.txt")));
        Assert.Equal([1], await ReadAsync(await vault.OpenForInspectionAsync(kept.Id)));
    }

    [Fact]
    public async Task Content_leaves_only_with_a_valid_ticket_for_exactly_this_file()
    {
        await using var server = await WindfangFixture.StartAsync();
        var vault = server.Get<IVault>();
        var blob = await StoreAsync(server, [1, 2, 3]);
        ReleaseTicket Ticket(DateTimeOffset at, string? sha = null) => new("s", "W-1", "m", Actor.System(), Side.Plant, [new ReleasedFile("f", 1, blob.Id, "a.csv", 3, sha ?? blob.Sha256!)], at);
        var now = server.Time.GetUtcNow();
        Assert.Equal([1, 2, 3], await ReadAsync(await vault.OpenForPickupAsync(Ticket(now), "f")));
        await vault.OpenForPickupAsync(Ticket(now), "g").Throws(ApprovalErrors.NotReleased);
        await vault.OpenForPickupAsync(Ticket(now - ReleaseTicket.Validity - TimeSpan.FromSeconds(1)), "f").Throws(ApprovalErrors.NotReleased);
        await vault.OpenForPickupAsync(Ticket(now.AddMinutes(5)), "f").Throws(ApprovalErrors.NotReleased);
        await vault.OpenForPickupAsync(Ticket(now, Sha([9])), "f").Throws(VaultErrors.Corrupt);
        await Assert.ThrowsAsync<ArgumentNullException>(() => vault.OpenForPickupAsync(null!, "f"));
    }

    [Fact]
    public async Task Damage_is_reported_once_and_never_handed_out()
    {
        await using var server = await WindfangFixture.StartAsync();
        var vault = server.Get<IVault>();
        var blob = await StoreAsync(server, RandomNumberGenerator.GetBytes(200_000));
        var path = Directory.GetFiles(Path.Combine(server.Options.DataFolder, "tresor"), "*.tresor").Single();
        Flip(path, 100_000);
        for (var i = 0; i < 2; i++)
        {
            await using var content = await vault.OpenForInspectionAsync(blob.Id);
            Assert.Equal(65_536, await content.ReadAsync(0, new byte[65_536], default)); // der erste Block ist in Ordnung
            await content.ReadAsync(65_536, new byte[65_536], default).AsTask().Throws(VaultErrors.Corrupt);
        }
        File.Delete(path);
        await vault.OpenForInspectionAsync(blob.Id).Throws(VaultErrors.Corrupt);
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM operational_events WHERE type = 'vault.corrupt'")));
    }

    [Fact]
    public async Task A_missing_folder_is_not_replaced_by_an_empty_one()
    {
        await using var server = await WindfangFixture.StartAsync();
        var blob = await StoreAsync(server, [1]);
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        await server.StopAsync();
        Directory.Move(folder, folder + "-weg");
        await server.RestartAsync();
        Assert.False(Directory.Exists(folder));
        await BeginAsync(server, 1).Throws(VaultErrors.FolderUnavailable);
        await server.Get<IVault>().OpenForInspectionAsync(blob.Id).Throws(VaultErrors.FolderUnavailable);
        await server.RunAsync("vault.cleanup");
        Assert.Contains("vault.notice.folderMissing", await NoticesAsync(await server.SignInAsync()));
        Directory.Move(folder + "-weg", folder); // das Laufwerk ist wieder da, ohne Neustart
        Assert.Equal([1], await ReadAsync(await server.Get<IVault>().OpenForInspectionAsync(blob.Id)));
        await BeginAsync(server, 1);
    }

    /// <summary>Der Fall, der alles kosten könnte: Nach dem Zurückspielen startet der Server, und statt des Laufwerks ist da nur der leere Einhängepunkt.</summary>
    [DbTheory]
    public async Task An_empty_mount_point_after_a_restore_costs_nothing(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var (kept, gone, upload) = (await StoreAsync(server, [1]), await StoreAsync(server, [2]), await BeginAsync(server, 10));
        await server.Get<IVault>().AppendAsync(upload.Id, 0, new byte[4], Sha(new byte[4]));
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        await server.Db.WriteAsync(tx => ServerValues.SetAsync(tx, RestoreMarker.Name, WindfangJson.Write(new RestoreMarker("r", server.Time.GetUtcNow())), server.Get<Clock>()));
        await server.StopAsync();
        Directory.Move(folder, folder + "-weg");
        File.Delete(Path.Combine(folder + "-weg", gone.Id + ".tresor")); // nach der Sicherung gelöscht
        Directory.CreateDirectory(folder);
        await server.RestartAsync();

        await BeginAsync(server, 1).Throws(VaultErrors.FolderUnavailable);
        await server.Get<IVault>().AppendAsync(upload.Id, 4, new byte[6], Sha(new byte[6])).Throws(VaultErrors.FolderUnavailable);
        await server.Get<IVault>().OpenForInspectionAsync(kept.Id).Throws(VaultErrors.FolderUnavailable);
        await server.RunAsync("vault.cleanup");
        Assert.Empty(Directory.GetFileSystemEntries(folder));
        Assert.Equal((3L, 4L), await KeysAsync());
        var admin = await server.SignInAsync();
        Assert.Contains("vault.notice.folderUnmarked", await NoticesAsync(admin));
        Assert.Equal(new VaultFolderInfo(VaultFolderState.Unmarked, folder, 2, 2), await server.Get<VaultFolder>().InfoAsync(server.System));

        // Das Laufwerk ist wieder da, ohne Neustart. Jetzt lässt sich feststellen, was wirklich fehlt.
        Directory.Delete(folder);
        Directory.Move(folder + "-weg", folder);
        await server.RunAsync("vault.cleanup");
        Assert.Equal([1], await ReadAsync(await server.Get<IVault>().OpenForInspectionAsync(kept.Id)));
        await server.Get<IVault>().OpenForInspectionAsync(gone.Id).Throws(VaultErrors.Erased);
        Assert.Equal((2L, 4L), await KeysAsync());
        Assert.DoesNotContain("vault.notice.folder", await NoticesAsync(admin));

        Task<(long, long)> KeysAsync() => server.Db.ReadAsync(async r => (await r.ScalarAsync<long>("SELECT COUNT(wrapped_key) FROM vault_blobs"), await r.ScalarAsync<long>("SELECT received FROM vault_uploads")));
    }

    [Fact]
    public async Task The_cleanup_touches_nothing_in_the_vault_of_another_database()
    {
        await using var server = await WindfangFixture.StartAsync();
        await StoreAsync(server, [1]);
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        Directory.Move(folder, folder + "-weg"); // im laufenden Betrieb
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, VaultFiles.MarkName), VaultFiles.NewId());
        var other = Path.Combine(folder, VaultFiles.NewId() + ".tresor");
        File.WriteAllText(other, "x");
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddDays(-31));
        await server.RunAsync("vault.cleanup");
        Assert.True(File.Exists(other));
        await BeginAsync(server, 1).Throws(VaultErrors.FolderUnavailable);
        Assert.Contains("vault.notice.folderForeign", await NoticesAsync(await server.SignInAsync()));
    }

    [Fact]
    public async Task A_folder_is_marked_by_itself_only_while_nothing_can_be_lost()
    {
        await using var server = await WindfangFixture.StartAsync();
        var folder = Path.Combine(server.Options.DataFolder, "tresor");
        await server.StopAsync();
        Directory.Move(folder, folder + "-alt"); // noch leer: Der Tresor zieht um
        await server.RestartAsync();
        var blob = await StoreAsync(server, [1]);
        // Eine Datenbank, die noch keine Kennung kennt, übernimmt den Ordner, wenn ihre Dateien darin liegen
        await server.Db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = VaultFolder.IdName }));
        await server.StopAsync();
        File.Delete(Path.Combine(folder, VaultFiles.MarkName));
        await server.RestartAsync();
        Assert.Equal([1], await ReadAsync(await server.Get<IVault>().OpenForInspectionAsync(blob.Id)));
        await BeginAsync(server, 1);
    }

    [Fact]
    public async Task Idle_uploads_give_their_files_back()
    {
        await using var server = await WindfangFixture.StartAsync(services: s => s.AddSingleton(new VaultLimits { KeepOpen = TimeSpan.Zero, MaxOpen = 1 }));
        var vault = server.Get<IVault>();
        var content = RandomNumberGenerator.GetBytes(100_000);
        var blobs = new[] { await BeginAsync(server, content.Length), await BeginAsync(server, content.Length) };
        for (var offset = 0; offset < content.Length; offset += 10_000)
        {
            foreach (var blob in blobs) await vault.AppendAsync(blob.Id, offset, content.AsMemory(offset, 10_000), Sha(content.AsSpan(offset, 10_000)));
        }
        foreach (var blob in blobs) Assert.Equal(Sha(content), (await vault.SealAsync(blob.Id)).Sha256);
    }

    internal static string Sha(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    internal static async Task<byte[]> ReadAsync(IVaultContent content)
    {
        await using (content)
        {
            var bytes = new byte[content.Length];
            for (var offset = 0; offset < bytes.Length;) offset += await content.ReadAsync(offset, bytes.AsMemory(offset, Math.Min(99_999, bytes.Length - offset)), default);
            return bytes;
        }
    }

    private static Task<VaultBlob> BeginAsync(WindfangFixture server, long size, PrincipalRef? owner = null) => server.Db.WriteAsync(tx => server.Get<IVault>().BeginAsync(tx, owner ?? Owner, size));

    private static async Task<VaultBlob> StoreAsync(WindfangFixture server, byte[] content)
    {
        var blob = await BeginAsync(server, content.Length);
        await server.Get<IVault>().AppendAsync(blob.Id, 0, content, Sha(content));
        return await server.Get<IVault>().SealAsync(blob.Id);
    }

    private static async Task<string> NoticesAsync(TestClient client) => (await client.GetAsync("/notices").Ok()).Text;

    private static void Flip(string path, long position)
    {
        using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
        file.Position = position;
        var value = file.ReadByte();
        file.Position = position;
        file.WriteByte((byte)(value ^ 1));
    }
}
