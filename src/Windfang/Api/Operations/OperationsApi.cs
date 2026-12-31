// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Serverangaben, Einstellungen, Ereignisse, Hinweise, Mitteilungen, Aufgaben.</summary>
internal sealed class OperationsApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/info", InfoAsync).WithTags("Server").OnAllSides().Anonymous().Except(EndpointExceptionKind.DuringSetup).Except(EndpointExceptionKind.PasswordPending).WithSummary("Server information for the sign-in page");
        api.MapGet("/system", (IAccess access, SystemInfoService system, CancellationToken ct) => system.GetAsync(access, ct)).WithTags("Server").On(Side.Management).Require(Permissions.OperationsSystem).WithSummary("Versions, nodes and storage");
        api.MapGet("/third-party-notices", () => TypedResults.Text(WebFiles.ThirdPartyNotices())).WithTags("Server").OnAllSides().SignedIn().WithSummary("Licences of third-party components");
        api.MapGet("/events", (HttpContext context, RequestIdentity identity, EventStream stream, string? topics) => stream.RunAsync(context, identity, topics))
            .WithTags("Events").OnAllSides().SignedIn().Produces<string>(200, EventStream.ContentType).WithSummary("Server-sent events");

        MapSettings(api.MapGroup("/settings").WithTags("Settings").On(Side.Management).SignedIn());
        MapNotices(api);

        var log = api.MapGroup("/operations/events").WithTags("Events").On(Side.Management).Require(Permissions.OperationsAlertsView);
        log.MapGet("", (IAccess access, EventHistory service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).WithSummary("List operational events and errors, newest first");
        log.MapGet("/export", (HttpContext context, IAccess access, EventHistory service, CancellationToken ct) =>
            ExportFile.WriteAsync(context, "events", EventColumns, (query, format, write) => service.ExportAsync(access, query, format, write, ct))).WithSummary("Export operational events as CSV, XLSX or JSON lines");
        log.MapGet("/{id}", (string id, IAccess access, EventHistory service, CancellationToken ct) => service.GetAsync(access, id, ct)).WithSummary("Get an operational event");
        log.MapPost("/{id}/resolve", (string id, EventResolution input, IAccess access, EventHistory service, CancellationToken ct) => service.ResolveAsync(access, id, input.Comment, ct))
            .Require(Permissions.OperationsAlerts).WithSummary("Mark an open event as resolved");

        var sides = api.MapGroup("/operations/access").WithTags("Access").On(Side.Management).Require(Permissions.OperationsSystem);
        sides.MapGet("", AccessAsync).WithSummary("Addresses and certificates of the office and the plant side");
        sides.MapPost("/certificate", async (AccessCertificateInput input, IAccess access, ClientAuthorityService service, WindfangOptions options, Listeners listeners, SideTls tls, ClientAuthority authority, ISettings settings, CancellationToken ct) =>
        {
            await service.CreateAsync(access, input, ct);
            return await AccessAsync(options, listeners, tls, authority, settings, ct);
        }).Require(Permissions.OperationsSettings).WithSummary("Issue a certificate for these names with the server's own certificate authority; it is used at once");
        sides.MapGet("/authority", (IAccess access, ClientAuthorityService service) => TypedResults.File(service.Download(access), "application/pkix-cert", "windfang-ca.crt")).WithSummary("Download the certificate of the certificate authority for the computers on both sides");

        var backups = api.MapGroup("/operations/backups").WithTags("Backups").On(Side.Management).Require(Permissions.OperationsBackup);
        backups.MapGet("", (IAccess access, BackupSchedule service, CancellationToken ct) => service.GetAsync(access, ct)).WithSummary("Schedule, state and files of the backups on the server");
        backups.MapPost("", async (IAccess access, BackupSchedule service, CancellationToken ct) =>
        {
            await service.RequestAsync(access, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Make a backup now, in the background");

        var tasks = api.MapGroup("/tasks").WithTags("Tasks").On(Side.Management).Require(Permissions.OperationsTasks);
        tasks.MapGet("", async (IAccess access, TaskRunner runner, CancellationToken ct) => new ItemList<TaskState>(await runner.ListAsync(access, ct))).WithSummary("List scheduled tasks");
        tasks.MapPost("/{name}/run", async (string name, IAccess access, TaskRunner runner, CancellationToken ct) =>
        {
            await runner.RequestAsync(access, name, ct);
            return TypedResults.Accepted((string?)null);
        }).WithSummary("Run a task now");
    }

    private static async Task<AccessView> AccessAsync(WindfangOptions options, Listeners listeners, SideTls tls, ClientAuthority authority, ISettings settings, CancellationToken ct)
    {
        using var ca = options.IssuesCertificate ? authority.Authority() : null;
        var general = await settings.GetAsync<GeneralSettings>(ct);
        return new AccessView(
            [.. new[] { Side.Office, Side.Plant }.Select(side => new AccessSide(side, listeners.Addresses(side), general.UrlOf(side), options.UrlsOf(side).Any(Listeners.IsHttps) && tls.IsOwn(side), tls.Certificate(side) is { } certificate ? CertificateView.Of(certificate) : null))],
            Editable: options.IssuesCertificate && options.AccessNames.Count == 0, ca is null ? null : CertificateView.Of(ca), HostNames(Environment.MachineName, System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName));
    }

    /// <summary>Namen dieses Rechners, der vollständige zuerst. Gefragt wird nur das Betriebssystem, nicht das Netz.</summary>
    internal static IReadOnlyList<string> HostNames(string machine, string domain)
    {
        var host = machine.Split('.')[0].ToLowerInvariant();
        var full = machine.Contains('.', StringComparison.Ordinal) ? machine.ToLowerInvariant() : domain.Trim('.') is { Length: > 0 } suffix and not "(none)" ? $"{host}.{suffix.ToLowerInvariant()}" : host;
        return [.. new[] { full, host }.Distinct().Where(n => n.Length > 0 && n != "localhost" && Uri.CheckHostName(n) == UriHostNameType.Dns)];
    }

    private static IReadOnlyList<ExportColumn<EventItem>> EventColumns(ExportTexts texts) =>
    [
        new("events.column.at", e => e.At), new("events.column.severity", e => texts.Of("events.severity.", EnumText.Of(e.Severity))), new("events.column.status", e => texts.Of("events.status.", EnumText.Of(e.Status))),
        new("events.column.source", e => texts.Of("audit.area.", e.Source)), new("events.column.message", e => texts.Get(e.Message.Key, e.Message.Args)), new("events.column.subject", e => e.Subject?.Name),
        new("events.column.code", e => e.Error?.Code), new("events.column.detail", e => e.Detail), new("events.column.id", e => e.Id),
    ];

    /// <summary>Jeder Bereich hat sein eigenes Recht; das prüft der Dienst.</summary>
    private static void MapSettings(RouteGroupBuilder settings)
    {
        settings.MapGet("", async (IAccess access, SettingsService service, CancellationToken ct) => new ItemList<SettingsSummary>(await service.ListAsync(access, ct))).WithSummary("Settings sections the caller may change");
        settings.MapGet("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ReadAsync(access, key, ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Get a settings section");
        settings.MapPut("/{key}", async (string key, SettingsInput input, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            if (input.Value is null) throw new Validation().Add("value", "common.required").ToException();
            var state = await service.WriteAsync(access, key, input.Value, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Change a settings section");
        settings.MapDelete("/{key}", async (string key, HttpContext context, IAccess access, SettingsService service, CancellationToken ct) =>
        {
            var state = await service.ResetAsync(access, key, Versions.Required(context), ct);
            return Versions.Ok(context, state, state.Version);
        }).WithSummary("Reset a settings section to its defaults");
    }

    private static void MapNotices(IEndpointRouteBuilder api)
    {
        var notices = api.MapGroup("/notices").WithTags("Notices").OnAllSides().SignedIn();
        notices.MapGet("", async (HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
            new ItemList<Notice>(await service.GetAsync(RequestConnection.Notices(context, access), ct))).WithSummary("Current notices for the caller");
        notices.MapPost("/{id}/dismiss", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DismissAsync(RequestConnection.Notices(context, access), id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Hide a notice for the caller");

        var announcements = api.MapGroup("/announcements").WithTags("Notices").On(Side.Management).Require(Permissions.OperationsNotices);
        announcements.MapGet("", async (IAccess access, NoticeService service, CancellationToken ct) => new ItemList<Announcement>(await service.ListAsync(access, ct))).WithSummary("List announcements");
        announcements.MapPost("", async (AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/announcements/{announcement.Id}", announcement, announcement.Version);
        }).WithSummary("Create an announcement");
        announcements.MapPatch("/{id}", async (string id, AnnouncementInput input, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            var announcement = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, announcement, announcement.Version);
        }).WithSummary("Change an announcement");
        announcements.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, NoticeService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete an announcement");
    }

    private static async Task<ServerInfo> InfoAsync(
        HttpContext context, RequestIdentity identity, WindfangOptions options, SetupService setup, SignInService signIn, ISettings settings, ILogger<OperationsApi> log, CancellationToken ct)
    {
        var general = await settings.GetAsync<GeneralSettings>(ct);
        IReadOnlyList<ILoginProvider> providers = [];
        IReadOnlyList<NamedRef>? sources = null;
        try
        {
            providers = await signIn.ProvidersAsync(ListenerSide.Of(context), ct);
            // Die Verwaltung zeigt auch Konten, deren Anmeldedienst nur auf einer anderen Seite gilt.
            if (identity.IsSignedIn && ListenerSide.Of(context) == Side.Management) sources = [.. (await signIn.ProvidersAsync(null, ct)).Select(p => new NamedRef(p.Id, p.Name))];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Anmeldeanbieter sind nicht lesbar; eigene Konten gehen weiter."); // die Anmeldeseite muss trotzdem erscheinen
        }
        return new ServerInfo
        {
            Side = ListenerSide.Of(context),
            Version = identity.IsSignedIn ? ProductInfo.Version : null,
            SetupRequired = await setup.IsRequiredAsync(ct),
            Demo = options.Demo,
            InstanceName = general.InstanceName,
            Environment = new ServerEnvironment(general.EnvironmentKind, general.EnvironmentName, general.EnvironmentColor),
            DefaultLanguage = general.DefaultLanguage,
            InsecureTransport = RequestConnection.IsInsecure(context),
            Sources = sources,
            Login = new ServerLogin(true, [.. providers.Select(p => new ServerLoginProvider(p.Id, p.Name, p.Kind, p.Kind == LoginProviderKind.Redirect ? $"/api/v1/session/external/{Uri.EscapeDataString(p.Id)}" : null))]),
        };
    }
}

/// <summary>Bemerkung zum erledigten Ereignis.</summary>
internal sealed record EventResolution(string? Comment);

/// <summary>Büro- oder Anlagenseite.</summary>
/// <param name="Side">Seite.</param>
/// <param name="Addresses">Adressen, auf denen sie hört; leer, wenn sie geschlossen ist.</param>
/// <param name="PublicUrl">Eingetragene öffentliche Adresse.</param>
/// <param name="OwnAuthority">Ihr Zertifikat stellt dieser Server aus.</param>
/// <param name="Certificate">Zertifikat; <c>null</c>, wenn es fehlt oder keines nötig ist.</param>
internal sealed record AccessSide(Side Side, IReadOnlyList<string> Addresses, string? PublicUrl, bool OwnAuthority, CertificateView? Certificate);

/// <summary>Zugänge für Büro und Anlage.</summary>
/// <param name="Sides">Beide Seiten.</param>
/// <param name="Editable">Das Zertifikat lässt sich hier ausstellen; sonst steht es in der Konfiguration, oder keine Seite braucht eines.</param>
/// <param name="Authority">Zertifizierungsstelle dieses Servers.</param>
/// <param name="SuggestedNames">Namen dieses Rechners als Vorschlag für das Zertifikat.</param>
internal sealed record AccessView(IReadOnlyList<AccessSide> Sides, bool Editable, CertificateView? Authority, IReadOnlyList<string> SuggestedNames);

/// <summary>Neue Werte eines Bereichs.</summary>
internal sealed record SettingsInput(int? Version, JsonObject? Value);

/// <summary>Angaben ohne Anmeldung.</summary>
internal sealed record ServerInfo
{
    public string Product { get; init; } = ProductInfo.Name;

    public int ApiVersion { get; init; } = ProductInfo.ApiVersion;

    /// <summary>Seite, an deren Anschluss diese Anfrage ankam.</summary>
    public required Side Side { get; init; }

    public string? Version { get; init; }

    public required bool SetupRequired { get; init; }

    public required bool Demo { get; init; }

    public required string InstanceName { get; init; }

    public required ServerEnvironment Environment { get; init; }

    public IReadOnlyList<string> Languages { get; init; } = ProductInfo.Languages;

    public required string DefaultLanguage { get; init; }

    public required bool InsecureTransport { get; init; }

    public required ServerLogin Login { get; init; }

    /// <summary>Alle eingeschalteten Anmeldedienste; nur in der Verwaltung und nach der Anmeldung.</summary>
    public IReadOnlyList<NamedRef>? Sources { get; init; }
}

/// <summary>Wege der Anmeldung.</summary>
internal sealed record ServerLogin(bool Local, IReadOnlyList<ServerLoginProvider> Providers);

/// <summary>Anmeldeanbieter.</summary>
internal sealed record ServerLoginProvider(string Id, string Name, LoginProviderKind Kind, string? StartUrl);
