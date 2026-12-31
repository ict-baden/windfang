// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;
using Windfang.Tests.Fakes;

namespace Windfang.Tests;

/// <summary>
/// Ein vollständiger Server mit echter Datenbank in einem eigenen Temp-Ordner, ohne Netzwerkport. Je Test einer:
/// <c>await using var server = await WindfangFixture.StartAsync(kind);</c>
/// </summary>
public sealed class WindfangFixture : IAsyncDisposable
{
    /// <summary>Kennwort aller Testkonten.</summary>
    public const string Password = "Werkbank-Regal-42";

    /// <summary>Anmeldename des Administrators nach <see cref="StartAsync"/>.</summary>
    public const string AdminName = "admin";

    private readonly string? _schema;
    private readonly bool _ownsFolder;
    private WebApplication? _app;

    private WindfangFixture(WindfangOptions options, ShiftedTime time, string? schema, bool ownsFolder)
    {
        Options = options;
        Time = time;
        _schema = schema;
        _ownsFolder = ownsFolder;
    }

    /// <summary>Konfiguration.</summary>
    public WindfangOptions Options { get; private set; }

    /// <summary>Uhr des Servers; lässt sich vorstellen.</summary>
    public ShiftedTime Time { get; }

    /// <summary>Kennung des Administrators.</summary>
    public string AdminId { get; private set; } = "";

    /// <summary>Dienste.</summary>
    public IServiceProvider Services => App.Services;

    /// <summary>Datenbank.</summary>
    public Db Db => Get<Db>();

    /// <summary>Der Server selbst mit allen Rechten.</summary>
    public IAccess System => Get<IAccessFactory>().System();

    internal WebApplication App => _app ?? throw new InvalidOperationException("Server läuft nicht.");

    /// <summary>Startet einen eingerichteten Server mit dem Konto <see cref="AdminName"/>.</summary>
    public static async Task<WindfangFixture> StartAsync(DatabaseKind kind = DatabaseKind.Sqlite, Func<WindfangOptions, WindfangOptions>? configure = null, Action<IServiceCollection>? services = null, ShiftedTime? time = null)
    {
        var fixture = await StartEmptyAsync(kind, configure, services, time);
        var session = await fixture.Get<SetupService>().CompleteAsync(new SetupInput
        {
            Code = fixture.SetupCode, InstanceName = "Test", Language = "de", TimeZone = "Europe/Berlin", Admin = new SetupAdmin { UserName = AdminName, DisplayName = "Anna Admin", Password = Password },
        }, new ClientInfo("127.0.0.1", null, Side.Management));
        fixture.AdminId = session.UserId;
        await fixture.Get<SessionService>().EndAllAsync(fixture.System, session.UserId, null);
        return fixture;
    }

    /// <summary>Startet einen Server, der noch nicht eingerichtet ist.</summary>
    public static async Task<WindfangFixture> StartEmptyAsync(DatabaseKind kind = DatabaseKind.Sqlite, Func<WindfangOptions, WindfangOptions>? configure = null, Action<IServiceCollection>? services = null, ShiftedTime? time = null)
    {
        var options = new WindfangOptions
        {
            DataFolder = Path.Combine(Path.GetTempPath(), "windfang-tests", Guid.NewGuid().ToString("N")),
            OfficeUrls = ["http://127.0.0.1:0"], PlantUrls = ["http://127.0.0.1:0"], // der Testserver bindet nichts; mit https:// wiese jede Anfrage nach Hinweisen auf das fehlende Zertifikat hin
            PasswordIterations = 1000,
            Log = new LogOptions { File = false, Level = "warning" },
        };
        string? schema = null;
        if (kind == DatabaseKind.PostgreSql)
        {
            schema = "t" + Guid.NewGuid().ToString("N");
            await ExecuteAsync($"CREATE SCHEMA {schema}");
            var connection = new NpgsqlConnectionStringBuilder(TestDatabases.Postgres) { SearchPath = schema, MaxPoolSize = 12 };
            options = options with { Database = new DatabaseOptions { Kind = kind, ConnectionString = connection.ToString() } };
        }
        options = configure?.Invoke(options) ?? options;
        var fixture = new WindfangFixture(options, time ?? new ShiftedTime(), schema, ownsFolder: true);
        try
        {
            await fixture.RunAsync(services);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    /// <summary>Startet einen zweiten Knoten auf derselben Datenbank (nur PostgreSQL).</summary>
    public async Task<WindfangFixture> StartNodeAsync(Action<IServiceCollection>? services = null)
    {
        var second = new WindfangFixture(Options with { DataFolder = Options.DataFolder + "-2", MasterKey = File.ReadAllText(Path.Combine(Options.DataFolder, MasterKey.FileName)).Trim() }, Time, null, ownsFolder: true) { AdminId = AdminId };
        await second.RunAsync(services);
        return second;
    }

    /// <summary>Beendet den Server und startet ihn auf denselben Daten neu.</summary>
    public async Task RestartAsync(Func<WindfangOptions, WindfangOptions>? configure = null, Action<IServiceCollection>? services = null)
    {
        await StopAsync();
        Options = configure?.Invoke(Options) ?? Options;
        await RunAsync(services);
    }

    /// <summary>Beendet den Server; die Daten bleiben bis zum Ende des Tests.</summary>
    public async Task StopAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }

    /// <summary>Einrichtungscode, solange der Server nicht eingerichtet ist.</summary>
    public string? SetupCode => Get<ServerStart>().SetupCode;

    /// <summary>Ein Dienst.</summary>
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Browser ohne Anmeldung am Anschluss einer Seite.</summary>
    public TestClient Anonymous(string? address = null, Side side = Side.Management) => new(this, address, side);

    /// <summary>Ändert Einstellungen.</summary>
    public Task ChangeAsync<T>(Func<T, T> change) where T : class, new() => Db.WriteAsync(tx => Get<ISettings>().UpdateAsync(tx, System.Actor, change));

    /// <summary>Führt eine geplante Aufgabe sofort aus.</summary>
    public Task RunAsync(string task) => Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == task).RunAsync(default);

    /// <summary>Angemeldeter Browser.</summary>
    public async Task<TestClient> SignInAsync(string userName = AdminName, string password = Password, string? address = null, Side side = Side.Management)
    {
        var client = Anonymous(address, side);
        await client.PostAsync("/session", new { userName, password }).Ok();
        return client;
    }

    /// <summary>Legt ein Konto mit einer eigenen Rolle an, die genau diese allgemeinen Rechte hat, und meldet es an.</summary>
    public async Task<TestClient> SignInWithAsync(params string[] permissions)
    {
        var name = "u" + Guid.NewGuid().ToString("N")[..10];
        await CreateUserAsync(name, permissions);
        return await SignInAsync(name);
    }

    /// <summary>Legt ein Konto mit einer Rolle und Seiten an, ohne allgemeine Rechte.</summary>
    public async Task<UserDetail> CreatePersonAsync(string name, IReadOnlyList<Side> sides, params string[] roleIds) =>
        await Get<UserService>().CreateAsync(System, new UserCreate { UserName = name, DisplayName = $"Name {name}", Password = Password, PasswordChangeRequired = false, Sides = sides, RoleIds = roleIds });

    /// <summary>Legt eine Strecke unmittelbar in der Datenbank an. Rechte daran kommen über <see cref="GrantAsync"/>.</summary>
    public async Task<string> CreateRouteAsync(string name = "Rezepte", Side from = Side.Office, bool officeDecides = false)
    {
        var id = Ids.New();
        await Db.WriteAsync(tx => tx.ExecuteAsync(
            """
            INSERT INTO routes (id, name, name_key, from_side, to_side, approval, own_allowed, allow_unchecked, emergency_allowed, office_decides, policy, available_days, state, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @name, @key, @from, @to, 'always', 0, 0, 0, @officeDecides, '{}', 14, 'active', 0, '', 0, '', 1)
            """, new { id, name, key = NameKey.Of(name), from = EnumText.Of(from), to = EnumText.Of(from == Side.Office ? Side.Plant : Side.Office), officeDecides }));
        return id;
    }

    /// <summary>Gibt einer Rolle genau diese Rechte an einer Strecke.</summary>
    public Task GrantAsync(string routeId, string roleId, params RouteRight[] rights) => Get<IRouteRights>().SetAsync(System, routeId, [new RouteRoleInput(roleId, rights)]);

    /// <summary>Legt ein Konto mit eigener Rolle an, das in die Verwaltung darf.</summary>
    public async Task<UserDetail> CreateUserAsync(string name, params string[] permissions)
    {
        IReadOnlyList<string> roles = [];
        if (permissions.Length > 0)
        {
            var role = await Get<RoleService>().CreateAsync(System, new RoleInput { Name = $"Rolle {name}", Permissions = new Optional<IReadOnlyList<string>>(permissions, true) });
            roles = [role.Id];
        }
        return await Get<UserService>().CreateAsync(System, new UserCreate { UserName = name, DisplayName = $"Name {name}", Password = Password, PasswordChangeRequired = false, Sides = [Side.Management], RoleIds = roles });
    }

    /// <summary>Kennung einer mitgelieferten Rolle.</summary>
    public async Task<string> BuiltInRoleAsync(string key) => await Db.ReadAsync(r => r.ScalarAsync<string>("SELECT id FROM security_roles WHERE built_in = @key", new { key })) ?? throw new InvalidOperationException(key);

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        if (_schema is not null)
        {
            // Nur die eigenen Verbindungen: Alle zu schließen, nähme sie auch den Tests, die gerade nebenher laufen.
            await using (var own = new NpgsqlConnection(Options.Database.ConnectionString)) NpgsqlConnection.ClearPool(own);
            await ExecuteAsync($"DROP SCHEMA {_schema} CASCADE");
        }
        if (_ownsFolder && Directory.Exists(Options.DataFolder)) Directory.Delete(Options.DataFolder, recursive: true);
    }

    private static async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(TestDatabases.Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task RunAsync(Action<IServiceCollection>? services)
    {
        var app = ServerHost.Build(Options, builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton<TimeProvider>(Time);
            builder.Services.AddSingleton<IStartupFilter, TestAddressFilter>();
            // Geplante Aufgaben laufen nur auf Anforderung: Wer die Uhr vorstellt, soll nicht nebenbei das Aufräumen auslösen. Ein Test kann einen eigenen Takt setzen.
            builder.Services.AddSingleton(new TaskTimes { Poll = TimeSpan.FromHours(1) });
            services?.Invoke(builder.Services);
            builder.Services.AddMissingModules();
        });
        try
        {
            await app.StartAsync();
            _app = app;
        }
        catch
        {
            await app.DisposeAsync(); // nicht anhalten: Was nie lief, verdeckte sonst den eigentlichen Fehler
            throw;
        }
    }

    /// <summary>Setzt die Adresse des Aufrufers aus dem Kopf <c>X-Test-Address</c>.</summary>
    private sealed class TestAddressFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, run) =>
            {
                if (context.Request.Headers.Remove("X-Test-Address", out var address)) context.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
                return run(context);
            });
            next(app);
        };
    }
}

/// <summary>Systemuhr mit einstellbarem Vorsprung; Wartezeiten laufen in echter Zeit.</summary>
public sealed class ShiftedTime : TimeProvider
{
    private long _offsetTicks;

    /// <summary>Geht wie die Systemuhr.</summary>
    public ShiftedTime()
    {
    }

    /// <summary>Beginnt zu einem festen Zeitpunkt.</summary>
    public ShiftedTime(DateTimeOffset start) => _offsetTicks = (start - base.GetUtcNow()).Ticks;

    /// <inheritdoc/>
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offsetTicks));

    /// <summary>Stellt die Uhr vor.</summary>
    public void Advance(TimeSpan time) => Interlocked.Add(ref _offsetTicks, time.Ticks);
}
