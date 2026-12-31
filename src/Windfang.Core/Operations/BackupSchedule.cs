// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Zeitplan der Sicherung (<c>operations.backup</c>). Gibt es nur mit SQLite.</summary>
public sealed record BackupSettings
{
    /// <summary>Jeden Tag von selbst sichern.</summary>
    public bool Enabled { get; init; }

    /// <summary>Volle Stunde in der Zeitzone des Servers.</summary>
    public int Hour { get; init; } = 1;

    /// <summary>So viele der selbst angelegten Sicherungen bleiben.</summary>
    public int Keep { get; init; } = 14;
}

/// <summary>Anlass einer Sicherung.</summary>
public enum BackupKind
{
    /// <summary>Im Browser oder mit <c>windfang backup</c> angelegt; bleibt, bis jemand die Datei löscht.</summary>
    Manual,

    /// <summary>Nach dem Zeitplan angelegt.</summary>
    Automatic,

    /// <summary>Vor einer Aktualisierung der Datenbank angelegt.</summary>
    BeforeUpgrade,

    /// <summary>Bisherige Datenbank, beiseitegelegt beim Zurückspielen.</summary>
    BeforeRestore,
}

/// <summary>Eine Sicherung im Ordner <c>backup</c>.</summary>
/// <param name="Name">Dateiname.</param>
/// <param name="Kind">Anlass.</param>
/// <param name="CreatedAt">Zeitpunkt.</param>
/// <param name="Bytes">Größe.</param>
public sealed record BackupFile(string Name, BackupKind Kind, DateTimeOffset CreatedAt, long Bytes);

/// <summary>Stand der Sicherungen.</summary>
public sealed record BackupOverview
{
    /// <summary>Der Server kann diese Datenbank selbst sichern (nur SQLite).</summary>
    public required bool Supported { get; init; }

    /// <summary>Er tut es jeden Tag.</summary>
    public bool Enabled { get; init; }

    /// <summary>Stunde des Zeitplans.</summary>
    public int Hour { get; init; }

    /// <summary>So viele selbst angelegte bleiben.</summary>
    public int Keep { get; init; }

    /// <summary>Eine Sicherung ist angefordert oder läuft.</summary>
    public bool Pending { get; init; }

    /// <summary>Fehler des letzten Versuchs.</summary>
    public string? Error { get; init; }

    /// <summary>Ordner auf dem Server.</summary>
    public string? Folder { get; init; }

    /// <summary>Vorhandene Dateien, neueste zuerst.</summary>
    public IReadOnlyList<BackupFile> Items { get; init; } = [];
}

/// <summary>
/// Sicherungen im laufenden Betrieb, von Hand und nach Zeitplan. Herunterladen und löschen lassen sie sich hier bewusst nicht: Eine Sicherung
/// enthält alle Daten, und wer ein Konto übernimmt, soll nicht auch noch die Sicherungen mitnehmen oder beseitigen können.
/// </summary>
internal sealed class BackupSchedule(Db db, BackupService backup, DataFolder folder, ISettings settings, IAuditLog audit, IEventHub events, Clock clock, ILogger<BackupSchedule> log)
{
    public const string Topic = "backups";
    internal const string Requested = "backup.requested";
    private const string LastAutomatic = "backup.automatic";

    private bool Supported => db.Dialect is SqliteDialect;

    /// <summary>Zeitplan, Zustand und Dateien.</summary>
    public async Task<BackupOverview> GetAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsBackup);
        if (!Supported) return new BackupOverview { Supported = false };
        var plan = await settings.GetAsync<BackupSettings>(ct);
        var (requested, running, error) = await db.ReadAsync(async r =>
        {
            var row = await r.FirstAsync<TaskRow>("SELECT running, last_success, last_error FROM scheduled_tasks WHERE name = @name", new { name = BackupTask.TaskName });
            return (await ServerValues.GetAsync(r, Requested) is not null, row?.Running == true, row?.LastSuccess == false ? row.LastError : null);
        }, ct);
        var files = await Task.Run(List, ct);
        return new BackupOverview { Supported = true, Enabled = plan.Enabled, Hour = plan.Hour, Keep = plan.Keep, Pending = requested || (running && await IsDueAsync(ct)), Error = error, Folder = folder.Backups, Items = files };
    }

    /// <summary>Fordert eine Sicherung an. Sie entsteht nach wenigen Sekunden im Hintergrund.</summary>
    public async Task RequestAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsBackup);
        if (!Supported) throw OperationsErrors.BackupUnsupported.Error();
        await db.WriteAsync(async tx =>
        {
            if (await ServerValues.GetAsync(tx, Requested) is not null) return; // schon angefordert
            await ServerValues.SetAsync(tx, Requested, "1", clock);
            await ScheduledTasks.RequestAsync(tx, BackupTask.TaskName, clock);
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", "backup.requested"));
            tx.AfterCommit(() => events.Publish(Topic, new { state = "requested" }));
        }, ct);
    }

    /// <summary>Holt nach, was ansteht. Eine gescheiterte Anforderung bleibt stehen und wird beim nächsten Lauf wieder versucht.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (await db.ReadAsync(r => ServerValues.GetAsync(r, Requested), ct) is not null)
            {
                await backup.CreateAsync(Actor.System(), null, includeKey: false, ct);
                await db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM server_values WHERE name = @name", new { name = Requested }), ct);
            }
            if (!await IsDueAsync(ct)) return;
            await backup.CreateAsync(Actor.System(), backup.DefaultTarget(BackupService.AutomaticPrefix), includeKey: false, ct);
            await db.WriteAsync(tx => ServerValues.SetAsync(tx, LastAutomatic, clock.UnixMs.ToString(System.Globalization.CultureInfo.InvariantCulture), clock), ct);
            foreach (var old in Directory.GetFiles(folder.Backups, BackupService.AutomaticPrefix + "*.zip").OrderDescending(StringComparer.Ordinal).Skip((await settings.GetAsync<BackupSettings>(ct)).Keep))
            {
                File.Delete(old);
                log.LogInformation("Alte Sicherung entfernt: {Path}", old);
            }
        }
        finally
        {
            events.Publish(Topic, new { state = "idle" });
        }
    }

    /// <summary>Seit dem letzten Termin fehlt die Sicherung. Nach dem Einschalten entsteht die erste gleich, dann weiß man, dass es geht.</summary>
    private async Task<bool> IsDueAsync(CancellationToken ct)
    {
        if (await settings.GetAsync<BackupSettings>(ct) is not { Enabled: true } plan) return false;
        var last = await db.ReadAsync(r => ServerValues.GetAsync(r, LastAutomatic), ct);
        if (!long.TryParse(last, System.Globalization.CultureInfo.InvariantCulture, out var at) || at > clock.UnixMs) return true;
        var zone = (await settings.GetAsync<GeneralSettings>(ct)).Zone();
        return DailyTime.Next(DateTimeOffset.FromUnixTimeMilliseconds(at), plan.Hour, zone) <= clock.Now;
    }

    private IReadOnlyList<BackupFile> List()
    {
        if (!Directory.Exists(folder.Backups)) return [];
        var found = new List<BackupFile>();
        foreach (var file in new DirectoryInfo(folder.Backups).EnumerateFiles())
        {
            BackupKind? kind = (file.Extension, file.Name) switch
            {
                (".zip", var name) when name.StartsWith(BackupService.AutomaticPrefix, StringComparison.Ordinal) => BackupKind.Automatic,
                (".zip", var name) when name.StartsWith(BackupService.UpgradePrefix, StringComparison.Ordinal) => BackupKind.BeforeUpgrade,
                (".zip", _) => BackupKind.Manual,
                (".db", var name) when name.StartsWith(BackupService.RestorePrefix, StringComparison.Ordinal) => BackupKind.BeforeRestore,
                _ => null,
            };
            if (kind is not { } known) continue;
            try
            {
                found.Add(new BackupFile(file.Name, known, new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero), file.Length));
            }
            catch (FileNotFoundException)
            {
                // gerade entfernt
            }
        }
        return [.. found.OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Name, StringComparer.Ordinal)];
    }

    private sealed class TaskRow
    {
        public bool Running { get; set; }
        public bool? LastSuccess { get; set; }
        public string? LastError { get; set; }
    }
}

/// <summary>Sieht oft nach statt einmal am Tag: Ein geänderter Zeitplan gilt so sofort, und ein Fehler wird bald wiederholt.</summary>
internal sealed class BackupTask(BackupSchedule schedule) : IScheduledTask
{
    public const string TaskName = "operations.backup";

    public string Name => TaskName;

    public TimeSpan Interval => TimeSpan.FromMinutes(10);

    public Task RunAsync(CancellationToken ct) => schedule.RunAsync(ct);
}

/// <summary>Tägliche Uhrzeit in der Zeitzone des Servers.</summary>
internal static class DailyTime
{
    /// <summary>Nächster Termin nach einem Zeitpunkt.</summary>
    public static DateTimeOffset Next(DateTimeOffset after, int hour, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(after, zone).DateTime;
        var next = local.Date.AddHours(hour);
        if (next <= local) next = next.AddDays(1);
        if (zone.IsInvalidTime(next)) next = next.AddHours(1); // die Stunde fehlt am Tag der Umstellung
        return new DateTimeOffset(next, zone.GetUtcOffset(next));
    }
}
