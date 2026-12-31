// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Anmeldungen, die Module gegenüber <c>operations</c> machen.</summary>
public static class OperationsRegistration
{
    /// <summary>Meldet einen Bereich der Einstellungen an.</summary>
    public static IServiceCollection AddSettings<T>(this IServiceCollection services, SettingsSection<T> section) where T : class, new() =>
        services.AddSingleton<SettingsSection>(section);

    /// <summary>Meldet eine wiederkehrende Aufgabe an.</summary>
    public static IServiceCollection AddScheduledTask<T>(this IServiceCollection services) where T : class, IScheduledTask => services.AddSingleton<IScheduledTask, T>();

    /// <summary>Meldet eine Quelle von Hinweisen an.</summary>
    public static IServiceCollection AddNoticeSource<T>(this IServiceCollection services) where T : class, INoticeSource => services.AddSingleton<INoticeSource, T>();

    /// <summary>Meldet eine Quelle von Messwerten an.</summary>
    public static IServiceCollection AddMetricSource<T>(this IServiceCollection services) where T : class, IMetricSource => services.AddSingleton<IMetricSource, T>();

    /// <summary>Meldet einen Schritt beim Start an; Reihenfolge wie angemeldet.</summary>
    public static IServiceCollection AddStartupStep<T>(this IServiceCollection services) where T : class, IStartupStep => services.AddSingleton<IStartupStep, T>();

    /// <summary>Meldet an, was ein Modul nach dem Zurückspielen einer Sicherung aufräumt.</summary>
    public static IServiceCollection AddRestoreCleanup<T>(this IServiceCollection services) where T : class, IRestoreCleanup => services.AddSingleton<IRestoreCleanup, T>();

    /// <summary>
    /// Meldet eine Spalte mit verschlüsselten Geheimnissen an; passt der Hauptschlüssel nicht mehr dazu, bekommt der Verwalter einen Hinweis.
    /// Nur feste Namen aus dem Programm übergeben.
    /// </summary>
    public static IServiceCollection AddSecretColumn(this IServiceCollection services, string table, string column) => services.AddSingleton(new SecretColumn(table, column));

    /// <summary>Meldet Arten von Betriebsereignissen an, die sich als Alarm wählen lassen.</summary>
    public static IServiceCollection AddEventTypes(this IServiceCollection services, params IReadOnlyList<string> names)
    {
        foreach (var name in names) services.AddSingleton(new EventType(name));
        return services;
    }

    /// <summary>Meldet ein Thema für <c>/api/v1/events</c> an.</summary>
    public static IServiceCollection AddEventTopic(this IServiceCollection services, string name, string? permission = null) =>
        services.AddSingleton(new EventTopic(name, permission));
}

/// <summary>Allgemeine Angaben zur Installation (Einstellung <c>operations.general</c>).</summary>
public sealed record GeneralSettings
{
    /// <summary>Name der Installation.</summary>
    public string InstanceName { get; init; } = ProductInfo.Name;

    /// <summary>Adresse, unter der Verwalter die Verwaltung erreichen; für Verweise in Mails und den Rücksprung von Anmeldediensten.</summary>
    public string? PublicUrl { get; init; }

    /// <summary>Dasselbe für die Büroseite.</summary>
    public string? OfficeUrl { get; init; }

    /// <summary>Dasselbe für die Anlagenseite.</summary>
    public string? PlantUrl { get; init; }

    /// <summary>Öffentliche Adresse einer Seite, falls eingetragen.</summary>
    public string? UrlOf(Side side) => side switch { Side.Office => OfficeUrl, Side.Plant => PlantUrl, _ => PublicUrl };

    /// <summary>Sprache für Mails und unbekannte Browsersprachen.</summary>
    public string DefaultLanguage { get; init; } = "en";

    /// <summary>Zeitzone des Servers (IANA) für Zeitpläne und Mails.</summary>
    public string TimeZone { get; init; } = "UTC";

    /// <summary>Rolle der Umgebung.</summary>
    public EnvironmentKind EnvironmentKind { get; init; } = EnvironmentKind.Production;

    /// <summary>Eigener Name der Umgebung.</summary>
    public string? EnvironmentName { get; init; }

    /// <summary>Kennfarbe der Umgebung als <c>#rrggbb</c>.</summary>
    public string? EnvironmentColor { get; init; }

    /// <summary>Kennzeichen für alles, was den Server nach außen vertritt: eigener Name der Umgebung, sonst ihre Art; <c>null</c> in der Produktion.</summary>
    public string? EnvironmentLabel(ITexts texts, string language) => EnvironmentKind == EnvironmentKind.Production ? null
        : string.IsNullOrWhiteSpace(EnvironmentName) ? texts.Get(language, $"settings.operations.general.environmentKind.{EnumText.Of(EnvironmentKind)}") : EnvironmentName.Trim();

    /// <summary>Zeitzone als Objekt; unbekannte gelten als UTC.</summary>
    public TimeZoneInfo Zone() => TimeZoneInfo.TryFindSystemTimeZoneById(TimeZone, out var zone) ? zone : TimeZoneInfo.Utc;
}

/// <summary>Rolle einer Umgebung.</summary>
public enum EnvironmentKind
{
    /// <summary>Produktion.</summary>
    Production,

    /// <summary>Test.</summary>
    Test,

    /// <summary>Entwicklung.</summary>
    Development,

    /// <summary>Etwas anderes.</summary>
    Other,
}

/// <summary>Umgebung in Antworten für Programme.</summary>
/// <param name="Kind">Rolle.</param>
/// <param name="Name">Eigener Name.</param>
/// <param name="Color">Kennfarbe als <c>#rrggbb</c>.</param>
public sealed record ServerEnvironment(EnvironmentKind Kind, string? Name, string? Color);

/// <summary>Modul <c>operations</c>, Teil des Fundaments: Einstellungen, Ereignisse, Aufgaben, Hinweise.</summary>
public sealed partial class OperationsModule : IModule
{
    /// <inheritdoc/>
    public string Name => "operations";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ISettings>(sp => sp.GetRequiredService<SettingsService>());
        services.AddSingleton<EventHub>();
        services.AddSingleton<IEventHub>(sp => sp.GetRequiredService<EventHub>());
        if (options.Database.Kind == DatabaseKind.PostgreSql) services.AddHostedService<EventBridge>();
        services.AddSingleton<TaskRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<TaskRunner>());
        services.AddSingleton<NoticeService>();
        services.AddSingleton<BackupService>();
        services.AddSingleton<BackupSchedule>();
        if (options.Database.Kind == DatabaseKind.Sqlite)
        {
            services.AddScheduledTask<BackupTask>();
            services.AddSettings(new SettingsSection<BackupSettings>("operations.backup", Permissions.OperationsBackup).Flag(s => s.Enabled).Integer(s => s.Hour, 0, 23).Integer(s => s.Keep, 1, 365));
        }
        services.AddEventTypes("task.failed", "task.recovered");
        services.AddSingleton<RestoreCleanupService>();
        services.AddRestoreCleanup<FoundationRestoreCleanup>();
        services.AddSingleton(sp => new DatabaseSize(ct => sp.GetRequiredService<Db>().ReadAsync(r => r.Dialect.SizeAsync(r), ct), sp.GetRequiredService<Clock>(), sp.GetRequiredService<ILogger<DatabaseSize>>()));
        services.AddSingleton<SystemInfoService>();
        services.AddSingleton<DataSpace>();
        services.AddMetricSource<FoundationMetrics>();
        services.AddNoticeSource<FoundationNotices>();
        services.AddScheduledTask<NoticeCleanupTask>();
        services.AddSingleton<WorkAttempts>();
        services.AddScheduledTask<WorkAttemptsCleanupTask>();

        services.AddEventTopic("notices");
        services.AddEventTopic("settings");
        services.AddEventTopic("tasks", Permissions.OperationsTasks);
        services.AddEventTopic(BackupSchedule.Topic, Permissions.OperationsBackup);

        services.AddSettings(new SettingsSection<GeneralSettings>("operations.general", Permissions.OperationsSettings)
            .Text(s => s.InstanceName, max: 80)
            .Url(s => s.PublicUrl)
            .Url(s => s.OfficeUrl)
            .Url(s => s.PlantUrl)
            .Language(s => s.DefaultLanguage)
            .TimeZone(s => s.TimeZone)
            .Choice(s => s.EnvironmentKind)
            .Text(s => s.EnvironmentName, required: false, max: 40)
            .Color(s => s.EnvironmentColor));
        services.AddMessages();
    }

    /// <summary>Farbe als <c>#rrggbb</c>.</summary>
    [GeneratedRegex("^#[0-9a-fA-F]{6}$", RegexOptions.CultureInvariant)]
    internal static partial Regex ColorPattern();
}

/// <summary>Einstellungen, Aufgaben, Hinweise, Vermerke laufender Arbeit.</summary>
public sealed class M001Operations() : Migration("operations", 1, "foundation", """
    CREATE TABLE settings (
        key        TEXT    NOT NULL PRIMARY KEY,
        value      TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );

    CREATE TABLE scheduled_tasks (
        name             TEXT    NOT NULL PRIMARY KEY,
        next_run_at      BIGINT  NOT NULL,
        requested        INTEGER NOT NULL,
        running          INTEGER NOT NULL,
        node             TEXT,
        last_started_at  BIGINT,
        last_finished_at BIGINT,
        last_success     INTEGER,
        last_error       TEXT
    );

    CREATE TABLE announcements (
        id         TEXT    NOT NULL PRIMARY KEY,
        text       TEXT    NOT NULL,
        severity   TEXT    NOT NULL,
        starts_at  BIGINT,
        ends_at    BIGINT,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );

    CREATE TABLE notice_dismissals (
        user_id      TEXT   NOT NULL,
        notice_id    TEXT   NOT NULL,
        dismissed_at BIGINT NOT NULL,
        PRIMARY KEY (user_id, notice_id)
    );

    CREATE TABLE work_attempts (
        id         TEXT   NOT NULL PRIMARY KEY,
        name       TEXT   NOT NULL,
        node       TEXT   NOT NULL,
        program    TEXT   NOT NULL,
        started_at BIGINT NOT NULL
    );
    CREATE INDEX work_attempts_name ON work_attempts (name);
    """);
