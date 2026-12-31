// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Logging.EventLog;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Baut den Server aus Konfiguration und gefundenen Modulen zusammen.</summary>
internal static class ServerHost
{
    /// <summary>Name des Windows-Dienstes und der systemd-Einheit.</summary>
    public const string ServiceName = ProductInfo.ServiceName;

    /// <summary>Module von Core und Host.</summary>
    public static ModuleCatalog Modules { get; } = new(typeof(IModule).Assembly, typeof(ServerHost).Assembly);

    /// <summary>Baut den Server. <paramref name="customize"/> ist für Tests (TestServer, Uhr, eigene Dienste).</summary>
    public static WebApplication Build(WindfangOptions options, Action<WebApplicationBuilder>? customize = null)
    {
        // Leerer Aufbau: Es gelten nur die eigenen Angaben, keine appsettings.json und keine ASPNETCORE_-Variablen.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ApplicationName = typeof(ServerHost).Assembly.GetName().Name, ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = options.MaxRequestMegabytes * 1024L * 1024L;
            kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(30);
            kestrel.ApplicationServices.GetRequiredService<Listeners>().Bind(kestrel);
        });
        AddLogging(builder.Logging, options);
        if (!options.Demo)
        {
            builder.Services.AddWindowsService(s => s.ServiceName = ServiceName);
            builder.Services.AddSystemd();
        }
        AddCore(builder.Services, options);
        AddWeb(builder.Services, options);
        customize?.Invoke(builder);
        var app = builder.Build();
        Use(app, options);
        return app;
    }

    /// <summary>Dienste ohne Webserver, für die Befehle der Konsole.</summary>
    public static ServiceProvider BuildServices(WindfangOptions options)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            logging.SetMinimumLevel(LogLevel.Warning);
            AddConsole(logging);
        });
        AddCore(services, options);
        return services.BuildServiceProvider();
    }

    private static void AddCore(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton(options);
        services.AddSingleton(Modules);
        services.AddSingleton<WebFiles>();
        services.AddSingleton<ITexts, Texts>();
        foreach (var module in Modules.Modules) module.AddServices(services, options);
    }

    private static void AddWeb(IServiceCollection services, WindfangOptions options)
    {
        services.AddRoutingCore();
        services.AddResponseCompression(compression =>
        {
            compression.EnableForHttps = true; // Antworten spiegeln keine fremden Eingaben neben Geheimnissen; das Cookie ist SameSite=Strict
            compression.MimeTypes = [.. ResponseCompressionDefaults.MimeTypes, "image/svg+xml", "application/x-ndjson", "application/manifest+json"];
        });
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.UnmappedMemberHandling = WindfangJson.Api.UnmappedMemberHandling;
            json.SerializerOptions.NumberHandling = WindfangJson.Api.NumberHandling;
            WindfangJson.Configure(json.SerializerOptions);
        });
        if (options.TrustedProxies.Count > 0)
        {
            services.Configure<ForwardedHeadersOptions>(forwarded =>
            {
                forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
                forwarded.ForwardLimit = options.ProxyHops; // was weiter links steht, hat der Aufrufer selbst geschrieben
                forwarded.KnownProxies.Clear();
                forwarded.KnownIPNetworks.Clear();
                foreach (var proxy in options.TrustedProxies)
                {
                    if (Networks.TryParse(proxy, out var network)) forwarded.KnownIPNetworks.Add(network);
                }
            });
        }
        services.AddWindfangOpenApi();
        services.AddSingleton<RequestAuthentication>();
        services.AddScoped<RequestIdentity>();
        services.AddScoped<IAccess>(sp => sp.GetRequiredService<RequestIdentity>().Access);
        services.AddSingleton<RequestMetrics>();
        services.AddSingleton<IMetricSource>(sp => sp.GetRequiredService<RequestMetrics>());
        services.AddSingleton<EventStreamTimes>();
        services.AddSingleton<EventStream>();
        services.AddSingleton<ServerStart>();
        services.AddHostedService(sp => sp.GetRequiredService<ServerStart>());
        services.AddSingleton(sp => new ServerCertificate(CertificateHolder.Create(options, sp.GetRequiredService<DataFolder>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<CertificateHolder>>())));
        services.AddSingleton<SideTls>();
        services.AddSingleton<Listeners>();
        services.AddSingleton<SideRouting>();
        services.AddNoticeSource<CertificateNotices>();
        services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(20));
    }

    private static void AddLogging(ILoggingBuilder logging, WindfangOptions options)
    {
        var level = Enum.Parse<LogLevel>(options.Log.Level, ignoreCase: true);
        logging.SetMinimumLevel(level);
        logging.AddFilter("Microsoft", level < LogLevel.Information ? LogLevel.Information : LogLevel.Warning);
        logging.AddFilter("System", LogLevel.Warning);
        logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Error);
        AddConsole(logging);
        if (options.Log.File)
        {
            logging.Services.AddSingleton<ILoggerProvider>(sp => new FileLogProvider(sp.GetRequiredService<DataFolder>().Logs, options.Log.RetainDays, options.Log.MaxFileMegabytes * 1024L * 1024L, sp.GetRequiredService<TimeProvider>()));
        }
        if (OperatingSystem.IsWindows()) LimitEventLog(logging);
        // Als Dienst meldet AddWindowsService das Ereignisprotokoll schon selbst an.
        if (OperatingSystem.IsWindows() && options.Log.EventLog && !WindowsServiceHelpers.IsWindowsService()) logging.AddEventLog(new EventLogSettings { SourceName = ServiceName });
    }

    /// <summary>
    /// In die Ereignisanzeige kommen nur Warnungen und Fehler, unter dem Dienstnamen (die Quelle legt <c>service install</c> an, das Dienstkonto selbst dürfte es nicht).
    /// Das Anwendungsprotokoll liest jeder Benutzer des Rechners: Der Einrichtungscode, eine gewöhnliche Meldung, darf dort nie stehen.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void LimitEventLog(ILoggingBuilder logging)
    {
        logging.AddFilter<EventLogLoggerProvider>(null, LogLevel.Warning);
        logging.Services.Configure<EventLogSettings>(SetSource);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void SetSource(EventLogSettings settings) => settings.SourceName = ServiceName;

    private static void AddConsole(ILoggingBuilder logging) => logging.AddSimpleConsole(console =>
    {
        console.SingleLine = true;
        console.TimestampFormat = "HH:mm:ss ";
        console.ColorBehavior = Console.IsOutputRedirected ? LoggerColorBehavior.Disabled : LoggerColorBehavior.Default;
    });

    private static void Use(WebApplication app, WindfangOptions options)
    {
        if (options.TrustedProxies.Count > 0)
        {
            app.Use(RequestConnection.RememberForwarded);
            app.UseForwardedHeaders();
        }
        app.Use(app.Services.GetRequiredService<RequestMetrics>().Measure);
        app.Use(new SecurityHeaders(options).Apply);
        app.UseResponseCompression();
        app.UseMiddleware<ErrorHandling>();
        app.UseMiddleware<HostCheck>();
        app.MapWhenIndex();
        app.Services.GetRequiredService<WebFiles>().Use(app);
        var ways = app.Services.GetRequiredService<SideRouting>().Build(app.Services, endpoints => Map(endpoints, app.Services, options));
        app.Run(ways);
    }

    private static void Map(IEndpointRouteBuilder endpoints, IServiceProvider services, WindfangOptions options)
    {
        endpoints.MapGet("/health/live", () => new HealthState("ok")).OnAllSides().Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).ExcludeFromDescription();
        endpoints.MapGet("/health/ready", ReadyAsync).OnAllSides().Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).ExcludeFromDescription();
        // Wer die Messwerte ohne Anmeldung sieht, entscheidet MetricsAsync: nur Programme auf dem Server selbst.
        if (options.Metrics) endpoints.MapGet("/metrics", MetricsAsync).On(Side.Management).Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).ExcludeFromDescription();
        var api = endpoints.MapGroup("/api/v1");
        api.MapOpenApi(OpenApi.Path).OnAllSides().SignedIn();
        foreach (var module in Modules.Create<IApiModule>().Concat(services.GetServices<IApiModule>())) module.Map(api);
    }

    /// <summary>Liste der Sprachdateien für die Oberfläche; entsteht aus den vorhandenen Dateien.</summary>
    private static void MapWhenIndex(this WebApplication app) => app.Use(async (context, next) =>
    {
        if (context.Request.Path != "/i18n/index.json" || !HttpMethods.IsGet(context.Request.Method))
        {
            await next(context);
            return;
        }
        context.Response.Headers.CacheControl = "no-cache";
        await context.Response.WriteAsJsonAsync(new { modules = context.RequestServices.GetRequiredService<WebFiles>().TextModules() }, WindfangJson.Api);
    });

    /// <summary>
    /// Bereit, wenn die Datenbank antwortet und im Datenordner noch Platz zum Schreiben ist: Auf einem vollen Datenträger gelingt das Lesen weiter, aber keine Anmeldung und keine Abgabe.
    /// Einzelheiten stehen nur im Protokoll.
    /// </summary>
    private static async Task<IResult> ReadyAsync(Db db, DataSpace space, ILogger<ServerStart> log, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await db.ReadAsync(r => r.ScalarAsync<long>("SELECT 1"), limit.Token);
            if (space.IsFull) throw new IOException("Der Datenträger mit dem Datenordner ist voll.");
            return Results.Json(new HealthState("ok"), WindfangJson.Api);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Nicht bereit: {Message}", ex.Message);
            return Results.Json(new HealthState("unavailable"), WindfangJson.Api, statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> MetricsAsync(HttpContext context, RequestAuthentication authentication, IEnumerable<IMetricSource> sources, ILogger<MetricWriter> log, CancellationToken ct)
    {
        if (!RequestConnection.IsLocal(context) || context.Request.Headers.Authorization.Count > 0)
        {
            var signedIn = await authentication.CheckAsync(context, background: true, ct) ?? throw SecurityErrors.SignInRequired.Error();
            if (signedIn.PasswordChangeRequired) throw SecurityErrors.PasswordChangeRequired.Error();
            signedIn.Access.Require(Permissions.OperationsMetrics);
        }
        var writer = new MetricWriter();
        foreach (var source in sources)
        {
            try
            {
                await source.CollectAsync(writer, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Messwerte von {Source} sind nicht lesbar.", source.GetType().Name);
            }
        }
        return Results.Text(writer.ToString(), "text/plain; version=0.0.4; charset=utf-8");
    }

    private sealed record HealthState(string Status);
}
