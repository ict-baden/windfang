// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Fehler einer Antwort.</summary>
internal sealed record ErrorBody(ErrorDetail Error);

/// <summary>Einzelheiten eines Fehlers.</summary>
internal sealed record ErrorDetail(string Code, string Key, IReadOnlyDictionary<string, object?> Args, string RequestId)
{
    /// <summary>Text für Programme, die keine eigenen Texte zu den Schlüsseln haben, in der Sprache der Anfrage.</summary>
    public string? Message { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, IReadOnlyList<FieldErrorView>>? Fields { get; init; }
}

/// <summary>Fehler an einem Feld.</summary>
internal sealed record FieldErrorView(string Key, IReadOnlyDictionary<string, object?> Args, string? Message);

/// <summary>Macht aus Ausnahmen und leeren Fehlerantworten die einheitliche JSON-Form.</summary>
internal sealed partial class ErrorHandling(RequestDelegate next, Db db, ILogger<ErrorHandling> log)
{
    private static readonly IReadOnlyDictionary<string, object?> NoArgs = new Dictionary<string, object?>();

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
            if (context.Response.StatusCode >= 400 && !context.Response.HasStarted && IsApi(context) && context.Response is { ContentLength: null, ContentType: null })
            {
                await WriteAsync(context, FromStatus(context.Response.StatusCode));
            }
        }
        catch (Exception ex) when (context.RequestAborted.IsCancellationRequested)
        {
            log.LogDebug("Anfrage {Path} abgebrochen: {Message}", context.Request.Path, ex.Message);
        }
        catch (Exception ex)
        {
            var error = Translate(context, ex);
            if (context.Response.HasStarted)
            {
                log.LogError(ex, "Antwort auf {Method} {Path} brach nach ihrem Beginn ab.", context.Request.Method, context.Request.Path);
                context.Abort(); // Der Aufrufer darf eine halbe Antwort nicht für vollständig halten.
                return;
            }
            context.Response.Clear();
            await WriteAsync(context, error);
        }
    }

    /// <summary>Schreibt einen Fehler.</summary>
    public static async Task WriteAsync(HttpContext context, ApiException error)
    {
        context.Response.StatusCode = error.Status;
        context.Response.Headers.CacheControl = "no-store";
        if (error.Args.TryGetValue("retryAfter", out var wait) && wait is int seconds) context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (error.Status == 401 && context.Request.Headers.ContainsKey("Authorization")) context.Response.Headers.WWWAuthenticate = "Bearer";
        var texts = context.RequestServices.GetService<ITexts>();
        var language = RequestLanguage.Of(context);
        var body = new ErrorBody(new ErrorDetail(error.Code, error.Key, error.Args, context.TraceIdentifier)
        {
            Message = texts?.Get(language, error.Key, error.Args),
            Fields = error.Fields?.ToDictionary(f => f.Key, f => (IReadOnlyList<FieldErrorView>)[.. f.Value.Select(v => new FieldErrorView(v.Key, v.Args ?? NoArgs, texts?.Get(language, v.Key, v.Args)))]),
        });
        await context.Response.WriteAsJsonAsync(body, WindfangJson.Api, context.RequestAborted);
    }

    private static bool IsApi(HttpContext context) => context.Request.Path.StartsWithSegments("/api");

    private static ApiException FromStatus(int status) => status switch
    {
        404 => CommonErrors.NotFound.Error(),
        405 => CommonErrors.NotAllowed.Error(),
        413 => CommonErrors.TooLarge.Error(),
        415 => CommonErrors.UnsupportedMedia.Error(),
        _ => new ApiException(status, CommonErrors.BadRequest.Code, CommonErrors.BadRequest.Key),
    };

    private ApiException Translate(HttpContext context, Exception exception)
    {
        switch (exception)
        {
            case ApiException { Status: >= 500 } api when api.Code != CommonErrors.SetupRequired.Code:
                log.LogError(exception, "{Method} {Path}: {Message}", context.Request.Method, context.Request.Path, api.Message);
                return api;
            case ApiException api:
                return api;
            case BadHttpRequestException bad:
                return FromBadRequest(bad);
            case JsonException json:
                return FromJson(json);
        }
        if (db.IsFull(exception))
        {
            log.LogError("{Method} {Path}: Der Datenträger der Datenbank ist voll: {Message}", context.Request.Method, context.Request.Path, exception.Message);
            return CommonErrors.DiskFull.Error();
        }
        if (db.IsUnavailable(exception))
        {
            log.LogWarning("{Method} {Path}: Datenbank nicht verfügbar: {Message}", context.Request.Method, context.Request.Path, exception.Message);
            return CommonErrors.Unavailable.Error();
        }
        log.LogError(exception, "{Method} {Path} ist gescheitert (Anfrage {RequestId}).", context.Request.Method, context.Request.Path, context.TraceIdentifier);
        return CommonErrors.Internal.Error();
    }

    private static ApiException FromBadRequest(BadHttpRequestException exception) => exception switch
    {
        { StatusCode: StatusCodes.Status413PayloadTooLarge } => CommonErrors.TooLarge.Error(),
        { StatusCode: StatusCodes.Status415UnsupportedMediaType } => CommonErrors.UnsupportedMedia.Error(),
        { InnerException: JsonException json } => FromJson(json),
        _ => ParameterPattern().Match(exception.Message) is { Success: true } match ? ListRequest.BadParameter(match.Groups[1].Value) : CommonErrors.BadRequest.Error(),
    };

    private static ApiException FromJson(JsonException exception)
    {
        var path = WindfangJson.PathOf(exception);
        if (UnmappedPattern().Match(exception.Message) is { Success: true } unmapped)
        {
            var name = unmapped.Groups[1].Value;
            // Der Pfad nennt je nach Stelle schon das Feld oder erst das umgebende Objekt.
            var field = path == name || path.EndsWith("." + name, StringComparison.Ordinal) ? path : path.Length == 0 ? name : $"{path}.{name}";
            var error = CommonErrors.Invalid;
            return new ApiException(error.Status, error.Code, error.Key) { Fields = new Dictionary<string, IReadOnlyList<FieldError>> { [field] = [new FieldError("common.unknownField", new Dictionary<string, object?> { ["name"] = name })] } };
        }
        return path.Length == 0 ? CommonErrors.BadRequest.Error() : ListRequest.BadParameter(path);
    }

    [GeneratedRegex("JSON property '([^']+)' could not be mapped", RegexOptions.CultureInvariant)]
    private static partial Regex UnmappedPattern();

    [GeneratedRegex("""parameter "[^" ]+ ([A-Za-z0-9_]+)" """, RegexOptions.CultureInvariant)]
    private static partial Regex ParameterPattern();
}

/// <summary>Kopfzeilen jeder Antwort (ARCHITEKTUR.md Abschnitt 5).</summary>
internal sealed class SecurityHeaders(WindfangOptions options)
{
    private const string TransportSecurity = "max-age=15552000"; // ein halbes Jahr; ohne includeSubDomains, andere Rechner gehen Windfang nichts an

    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' blob: data:; connect-src 'self'; font-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";

    public Task Apply(HttpContext context, RequestDelegate next)
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = ContentSecurityPolicy;
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Resource-Policy"] = "same-origin";
            headers.XFrameOptions = "DENY";
            if (options.HttpsOf(ListenerSide.Of(context)).Hsts && context.Request.IsHttps) headers.StrictTransportSecurity = TransportSecurity;
            if (headers.CacheControl.Count == 0) headers.CacheControl = "no-store"; // Antworten der API gehören nicht in Zwischenspeicher
            return Task.CompletedTask;
        });
        return next(context);
    }
}

/// <summary>
/// Prüft vor jedem Endpunkt der API: eingerichtet, angemeldet, Herkunft, Kennwortwechsel, Recht, Größe. Endpunkte ohne Angabe zum Zugang
/// gibt es nicht (<see cref="EndpointCheck"/>).
/// </summary>
internal sealed class RequestGate(RequestDelegate next, WindfangOptions options, SetupService setup, RequestAuthentication authentication, ISettings settings)
{
    public const string MarkerHeader = "X-Windfang";
    public const string BackgroundHeader = "X-Windfang-Background";
    private const long SmallBody = 1024 * 1024;

    public async Task InvokeAsync(HttpContext context, RequestIdentity identity)
    {
        var endpoint = context.GetEndpoint();
        var rule = endpoint?.Metadata.GetMetadata<EndpointAccess>();
        if (endpoint is null || rule is null)
        {
            identity.SetAnonymous(RequestConnection.Address(context), ListenerSide.Of(context));
            if (context.Request.Path.StartsWithSegments("/api") && await setup.IsRequiredAsync(context.RequestAborted)) throw CommonErrors.SetupRequired.Error();
            await next(context); // 404 und 405 aus dem Routing, Zustandsabfragen
            return;
        }
        LimitBody(context, endpoint);
        if (!endpoint.Allows(EndpointExceptionKind.DuringSetup) && await setup.IsRequiredAsync(context.RequestAborted)) throw CommonErrors.SetupRequired.Error();
        await AuthenticateAsync(context, identity);
        if (!endpoint.Allows(EndpointExceptionKind.CrossSite)) await CheckOriginAsync(context);
        if (!rule.AllowAnonymous && !identity.IsSignedIn) throw SecurityErrors.SignInRequired.Error();
        if (identity.PasswordChangeRequired && !endpoint.Allows(EndpointExceptionKind.PasswordPending)) throw SecurityErrors.PasswordChangeRequired.Error();
        if (!rule.AllowAnonymous && !rule.AnySignedIn && !rule.AnyOf.Any(identity.Access.Has) && !rule.OnRoute.Any(r => identity.Access.RoutesWith(r).Count > 0))
        {
            throw CommonErrors.Forbidden.With(("permission", rule.AnyOf.Count > 0 ? rule.AnyOf[0] : "route." + EnumText.Of(rule.OnRoute[0])));
        }
        await next(context);
    }

    /// <summary>Meldet die Anfrage an. Ein API-Schlüssel muss gültig sein; ein abgelaufenes Cookie zählt wie keins.</summary>
    private async Task AuthenticateAsync(HttpContext context, RequestIdentity identity)
    {
        if (await authentication.CheckAsync(context, IsBackground(context), context.RequestAborted) is { } signedIn) identity.SetSignedIn(signedIn);
        else identity.SetAnonymous(RequestConnection.Address(context), ListenerSide.Of(context));
    }

    public static bool IsBackground(HttpContext context) => context.Request.Headers[BackgroundHeader] == "1";

    /// <summary>
    /// Schreibende Browseranfragen: Den eigenen Kopf kann eine fremde Seite nicht setzen, ohne dass der Browser vorher fragt, und
    /// <c>Origin</c> kann sie nicht fälschen. API-Zugänge und Programme schicken kein Cookie und sind davon nicht betroffen.
    /// </summary>
    private async Task CheckOriginAsync(HttpContext context)
    {
        if (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) || context.Request.Headers.Authorization.Count > 0) return;
        if (context.Request.Headers[MarkerHeader] != "1") throw CommonErrors.CrossSite.Error();
        if (context.Request.Headers.Origin is not [{ Length: > 0 } origin, ..]) return;
        if (string.Equals(origin, RequestConnection.Origin(context), StringComparison.OrdinalIgnoreCase)) return;
        // Hinter einem Proxy kann der Server sich selbst unter anderem Namen sehen; die eingetragene Adresse dieser Seite gilt immer. Die der anderen Seiten nicht: Cookies trennen
        // Browser nicht nach Port, deshalb hält nur diese Prüfung eine Seite davon ab, im Namen der anderen zu schreiben.
        var publicUrl = (await settings.GetAsync<GeneralSettings>(context.RequestAborted)).UrlOf(ListenerSide.Of(context));
        if (Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) && string.Equals(origin, uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase)) return;
        throw CommonErrors.CrossSite.Error();
    }

    private void LimitBody(HttpContext context, Endpoint endpoint)
    {
        var limit = endpoint.Allows(EndpointExceptionKind.LargeBody) ? options.MaxRequestMegabytes * 1024L * 1024L : SmallBody;
        if (context.Request.ContentLength > limit) throw CommonErrors.TooLarge.Error();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature) feature.MaxRequestBodySize = limit;
    }
}

/// <summary>Zählt Anfragen und Dauer aller Seiten für <c>/metrics</c>.</summary>
internal sealed class RequestMetrics : IMetricSource
{
    private readonly Dictionary<Side, long[]> _byClass = Sides.All.ToDictionary(s => s, _ => new long[6]);
    private long _ticks;
    private long _active;
    private long _streams;

    /// <summary>Offene Ereignisverbindungen.</summary>
    public long Streams => Interlocked.Read(ref _streams);

    public async Task Measure(HttpContext context, RequestDelegate next)
    {
        var start = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _active);
        try
        {
            await next(context);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            Interlocked.Increment(ref _byClass[ListenerSide.Of(context)][Math.Clamp(context.Response.StatusCode / 100, 0, 5)]);
            // Ereignisverbindungen bleiben stundenlang offen und würden jede Durchschnittszeit verfälschen.
            if (context.Response.ContentType != EventStream.ContentType) Interlocked.Add(ref _ticks, Stopwatch.GetElapsedTime(start).Ticks);
        }
    }

    public void StreamOpened() => Interlocked.Increment(ref _streams);

    public void StreamClosed() => Interlocked.Decrement(ref _streams);

    public Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        foreach (var (side, counts) in _byClass)
        {
            for (var i = 1; i < counts.Length; i++) writer.Counter("windfang_http_requests_total", "HTTP requests by side and status class.", Interlocked.Read(ref counts[i]), ("side", EnumText.Of(side)), ("status", $"{i}xx"));
        }
        writer.Counter("windfang_http_request_seconds_total", "Time spent on HTTP requests without event streams.", TimeSpan.FromTicks(Interlocked.Read(ref _ticks)).TotalSeconds);
        writer.Gauge("windfang_http_requests_active", "HTTP requests being processed.", Interlocked.Read(ref _active));
        writer.Gauge("windfang_event_streams", "Open event streams.", Streams);
        return Task.CompletedTask;
    }
}
