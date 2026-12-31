// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Demo;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>
/// Alles, was vor der ersten Anfrage geschehen muss: Alleinnutzung des Datenordners, Aktualisierung der Datenbank, Startschritte der
/// Module, Beispieldaten, Einrichtungscode. Läuft im Start des Hosts und nicht davor, weil Windows von einem Dienst binnen 30 Sekunden ein
/// Lebenszeichen erwartet und eine Aktualisierung länger dauern kann. systemd meldet den Start dagegen erst danach als gelungen; deshalb steht in der Einheit
/// <c>TimeoutStartSec=infinity</c>.
/// </summary>
internal sealed class ServerStart(
    WindfangOptions options, DataFolder folder, Db db, Migrator migrator, BackupService backup, RestoreCleanupService restore, IEnumerable<IStartupStep> steps, SetupService setup, ModuleCatalog modules,
    SideTls tls, IServiceProvider services, ILogger<ServerStart> log) : IHostedLifecycleService, IDisposable
{
    private static readonly TimeSpan DatabaseWait = TimeSpan.FromMinutes(2);

    /// <summary>Ein Befehl der Konsole hält den Ordner kurz fest, während er die Datenbank vorbereitet.</summary>
    private static readonly TimeSpan FolderWait = TimeSpan.FromSeconds(5);

    /// <summary>Jüngere Arbeitsdateien kann ein Befehl der Konsole gerade benutzen (Abbild für eine Sicherung).</summary>
    private static readonly TimeSpan TempAge = TimeSpan.FromHours(1);
    private FolderLock? _lock;

    /// <summary>Code für die Ersteinrichtung, falls sie noch aussteht.</summary>
    public string? SetupCode { get; private set; }

    /// <summary>Läuft, bevor irgendein anderer Dienst startet.</summary>
    public async Task StartingAsync(CancellationToken ct)
    {
        ReportFolderAccess();
        if (options.Database.Kind == DatabaseKind.Sqlite)
        {
            _lock = await TakeFolderAsync(ct);
            ClearTemp();
            folder.CreatePrivateIfMissing(DatabaseOptions.SqliteFileName);
        }
        await WaitForDatabaseAsync(ct);
        await migrator.RunAsync(() => backup.BeforeUpgradeAsync(ct), ct);
        await restore.RunPendingAsync(Actor.System(), ct);
        if (!await db.ReadAsync(r => r.Dialect.FoldsUnicodeAsync(r), ct))
        {
            log.LogWarning("Die Zeichenklassifizierung (LC_CTYPE) der Datenbank kennt nur ASCII: Suche, Sortierung und die Eindeutigkeit von Namen unterscheiden bei Umlauten und Akzenten Groß- und Kleinschreibung. Abhilfe: docs/installation.md, PostgreSQL.");
        }
        foreach (var step in steps) await step.RunAsync(ct);
        if (options.Demo) await SeedAsync(ct);
        SetupCode = await setup.PrepareAsync(ct);
        if (SetupCode is not null)
        {
            // Nie als Warnung: Warnungen stehen auch in der Ereignisanzeige von Windows, und die liest jeder Benutzer des Rechners.
            log.LogInformation("Der Server ist noch nicht eingerichtet. Einrichtungscode: {Code} (auch in {File})", SetupCode, folder.Path(SetupService.CodeFile));
        }
        foreach (var proxy in options.TrustedProxies.Where(p => Networks.TryParse(p, out var network) && network.PrefixLength < network.BaseAddress.GetAddressBytes().Length * 8))
        {
            log.LogWarning("trustedProxies nennt das ganze Netz {Network}. Jeder Rechner darin kann seine Adresse frei angeben und so Adressprüfungen und Sperren umgehen. Nur die Adressen der Proxys eintragen, wenn dort auch Benutzer oder API-Zugänge sitzen.", proxy);
        }
        if (!options.LoopbackOnly && options.Urls.Any(u => u.StartsWith("http:", StringComparison.OrdinalIgnoreCase)) && options.TrustedProxies.Count == 0)
        {
            log.LogWarning("Die Verwaltung ist im Netz unverschlüsselt erreichbar; Kennwörter lassen sich mitlesen. HTTPS einrichten (docs/installation.md).");
        }
        if (options.IssuesCertificate && tls.Certificate(tls.IsOwn(Side.Office) ? Side.Office : Side.Plant) is null)
        {
            log.LogInformation("Büro- und Anlagenseite haben noch kein Zertifikat und nehmen deshalb keine Verbindungen an. In der Verwaltung unter „Zugänge“ ausstellen oder eigene eintragen (docs/installation.md).");
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _lock?.Dispose();

    private void ReportFolderAccess()
    {
        var access = folder.Access;
        if (access.Removed.Count > 0)
        {
            log.LogWarning("Der Datenordner {Folder} war zugänglich für: {Groups}. Der Zugriff ist entfernt. Wer ihn vorher hatte, kann Datenbank und Hauptschlüssel gelesen oder geändert haben.", folder.Root, string.Join(", ", access.Removed));
        }
        if (access.Open.Count > 0) log.LogError("Der Datenordner {Folder} ist zugänglich für: {Groups}. Die Rechte ließen sich nicht ändern; bitte selbst einschränken.", folder.Root, string.Join(", ", access.Open));
        if (access.Accounts.Count > 0) log.LogWarning("Diese Konten haben zusätzlich Zugriff auf den Datenordner {Folder}: {Accounts}", folder.Root, string.Join(", ", access.Accounts));
        if (access.ForeignOwner) log.LogWarning("Der Datenordner {Folder} gehört einem anderen Konto.", folder.Root);
    }

    private async Task<FolderLock> TakeFolderAsync(CancellationToken ct)
    {
        var until = Environment.TickCount64 + (long)FolderWait.TotalMilliseconds;
        while (true)
        {
            if (FolderLock.TryTake(folder) is { } taken) return taken;
            if (Environment.TickCount64 >= until) throw new ConfigurationException($"Ein anderer Windfang-Server benutzt den Datenordner schon: {folder.Root}");
            await Task.Delay(200, ct);
        }
    }

    /// <summary>In Containern startet die Datenbank oft später als der Server.</summary>
    private async Task WaitForDatabaseAsync(CancellationToken ct)
    {
        if (options.Database.Kind == DatabaseKind.Sqlite) return;
        var until = Environment.TickCount64 + (long)DatabaseWait.TotalMilliseconds;
        for (var wait = 1; ; wait = Math.Min(wait * 2, 15))
        {
            try
            {
                await db.ReadAsync(r => r.ScalarAsync<long>("SELECT 1"), ct);
                return;
            }
            catch (Exception ex) when (db.IsUnavailable(ex) && Environment.TickCount64 < until)
            {
                log.LogWarning("Datenbank noch nicht erreichbar, nächster Versuch in {Seconds} s: {Message}", wait, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(wait), ct);
            }
        }
    }

    private void ClearTemp()
    {
        var old = DateTime.UtcNow - TempAge;
        foreach (var entry in new DirectoryInfo(folder.Temp).EnumerateFileSystemInfos().Where(e => e.LastWriteTimeUtc < old))
        {
            try
            {
                if (entry is DirectoryInfo directory) directory.Delete(recursive: true);
                else entry.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log.LogWarning("Arbeitsdatei {Path} ließ sich nicht löschen: {Message}", entry.FullName, ex.Message);
            }
        }
    }

    private async Task SeedAsync(CancellationToken ct)
    {
        var context = new DemoContext(services);
        context.Time.TravelTo(context.Time.Present - DemoContext.History);
        try
        {
            foreach (var seeder in modules.Create<IDemoSeeder>().OrderBy(s => s.Order).ThenBy(s => s.GetType().Name, StringComparer.Ordinal)) await seeder.SeedAsync(context, ct);
        }
        finally
        {
            context.Time.Return();
        }
        log.LogInformation("Beispieldaten angelegt.");
    }
}
