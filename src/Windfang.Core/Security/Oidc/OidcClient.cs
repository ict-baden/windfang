// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Windfang.Core.Data;

namespace Windfang.Core.Security.Oidc;

/// <summary>Art des Anbieters; bestimmt nur Vorschläge in der Oberfläche.</summary>
public enum OidcKind
{
    /// <summary>Microsoft Entra ID.</summary>
    EntraId,

    /// <summary>Anderer Anbieter, z. B. Keycloak.</summary>
    Generic,
}

/// <summary>Einstellungen eines OpenID-Connect-Anbieters, ohne Geheimnis.</summary>
public sealed record OidcSettings
{
    /// <summary>Art.</summary>
    public OidcKind Service { get; init; }

    /// <summary>Aussteller, z. B. <c>https://login.microsoftonline.com/{mandant}/v2.0</c>.</summary>
    public string Issuer { get; init; } = "";

    /// <summary>Kennung dieser Anwendung beim Anbieter.</summary>
    public string ClientId { get; init; } = "";

    /// <summary>Angeforderte Bereiche.</summary>
    public string Scopes { get; init; } = "openid profile email";

    /// <summary>Angabe mit der unveränderlichen Kennung einer Person.</summary>
    public string SubjectClaim { get; init; } = "sub";

    /// <summary>Angabe mit dem Anmeldenamen.</summary>
    public string UserNameClaim { get; init; } = "preferred_username";

    /// <summary>Angabe mit dem Anzeigenamen.</summary>
    public string DisplayNameClaim { get; init; } = "name";

    /// <summary>Angabe mit der E-Mail.</summary>
    public string EmailClaim { get; init; } = "email";

    /// <summary>Angaben mit Gruppen oder Rollen.</summary>
    public IReadOnlyList<string> GroupClaims { get; init; } = ["groups", "roles"];

    /// <summary>Angaben zusätzlich beim Anbieter abfragen (<c>userinfo</c>).</summary>
    public bool UserInfo { get; init; }

    /// <summary>Beim Abmelden auch beim Anbieter abmelden.</summary>
    public bool SignOut { get; init; }
}

/// <summary>Der Anbieter ist nicht erreichbar, antwortet falsch oder lehnt ab.</summary>
/// <param name="step"><c>discovery</c>, <c>keys</c>, <c>token</c>, <c>idToken</c> oder <c>userInfo</c>.</param>
/// <param name="message">Einzelheit für Protokoll und Probe.</param>
/// <param name="inner">Ursache.</param>
internal sealed class OidcException(string step, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Step => step;
}

/// <summary>Angaben des Anbieters über sich selbst.</summary>
internal sealed record OidcMetadata
{
    [JsonPropertyName("issuer")]
    public string? Issuer { get; init; }

    [JsonPropertyName("authorization_endpoint")]
    public string? AuthorizationEndpoint { get; init; }

    [JsonPropertyName("token_endpoint")]
    public string? TokenEndpoint { get; init; }

    [JsonPropertyName("jwks_uri")]
    public string? JwksUri { get; init; }

    [JsonPropertyName("userinfo_endpoint")]
    public string? UserInfoEndpoint { get; init; }

    [JsonPropertyName("end_session_endpoint")]
    public string? EndSessionEndpoint { get; init; }

    [JsonPropertyName("token_endpoint_auth_methods_supported")]
    public IReadOnlyList<string>? TokenAuthMethods { get; init; }

    [JsonPropertyName("authorization_response_iss_parameter_supported")]
    public bool SendsIssuer { get; init; }
}

/// <summary>Antwort auf den Austausch des Codes.</summary>
internal sealed record TokenAnswer
{
    [JsonPropertyName("id_token")]
    public string? IdToken { get; init; }

    [JsonPropertyName("access_token")]
    public string? AccessToken { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("error_description")]
    public string? ErrorDescription { get; init; }
}

/// <summary>Spricht mit den Servern der Anbieter. Folgt keinen Umleitungen, liest höchstens 1 MB und nur über HTTPS (außer am eigenen Rechner).</summary>
internal sealed class OidcClient : IDisposable
{
    private static readonly TimeSpan MetadataTime = TimeSpan.FromHours(6);
    private static readonly TimeSpan KeysAgain = TimeSpan.FromMinutes(1);
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, MaxDepth = 16 };

    private readonly Clock _clock;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, OidcMetadata Metadata)> _metadata = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<JsonWebKey> Keys)> _keys = new(StringComparer.Ordinal);

    private readonly WindfangOptions _options;

    public OidcClient(WindfangOptions options, Clock clock)
    {
        (_options, _clock) = (options, clock);
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5), ConnectTimeout = TimeSpan.FromSeconds(10) })
        {
            Timeout = TimeSpan.FromSeconds(20), MaxResponseContentBufferSize = 1024 * 1024,
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Name, ProductInfo.Version.Split('+', '-')[0]));
    }

    /// <summary>HTTPS, oder HTTP zum eigenen Rechner (Tests).</summary>
    public static bool IsAllowed(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.UserInfo.Length == 0 && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));

    /// <summary>Selbstauskunft des Anbieters, sechs Stunden lang gemerkt.</summary>
    public async Task<OidcMetadata> MetadataAsync(string issuer, bool fresh, CancellationToken ct)
    {
        if (!fresh && _metadata.TryGetValue(issuer, out var known) && _clock.Now - known.At < MetadataTime) return known.Metadata;
        var metadata = await GetAsync<OidcMetadata>("discovery", $"{issuer.TrimEnd('/')}/.well-known/openid-configuration", null, ct);
        // Sonst könnte ein Server für einen anderen Aussteller sprechen.
        if (metadata.Issuer != issuer) throw new OidcException("discovery", $"Der Anbieter nennt sich „{metadata.Issuer}“, eingetragen ist „{issuer}“.");
        foreach (var address in new[] { metadata.AuthorizationEndpoint, metadata.TokenEndpoint, metadata.JwksUri })
        {
            if (!IsAllowed(address)) throw new OidcException("discovery", $"Der Anbieter nennt eine unbrauchbare Adresse: „{address}“.");
        }
        _metadata[issuer] = (_clock.Now, metadata);
        return metadata;
    }

    /// <summary>Schlüssel des Anbieters. Fehlt <paramref name="kid"/>, werden sie neu geholt, aber höchstens einmal je Minute.</summary>
    public async Task<IReadOnlyList<JsonWebKey>> KeysAsync(OidcMetadata metadata, string? kid, bool fresh, CancellationToken ct)
    {
        var uri = metadata.JwksUri!;
        if (!fresh && _keys.TryGetValue(uri, out var known))
        {
            var age = _clock.Now - known.At;
            if (age < MetadataTime && (kid is null || known.Keys.Any(k => k.Kid == kid) || age < KeysAgain)) return known.Keys;
        }
        var set = await GetAsync<KeySet>("keys", uri, null, ct);
        var keys = set.Keys ?? [];
        if (keys.Count == 0) throw new OidcException("keys", "Der Anbieter nennt keine Schlüssel.");
        _keys[uri] = (_clock.Now, keys);
        return keys;
    }

    /// <summary>Tauscht den Code gegen Token.</summary>
    public async Task<TokenAnswer> TokenAsync(OidcMetadata metadata, OidcSettings settings, string? secret, string code, string verifier, Uri callback, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = callback.AbsoluteUri, ["code_verifier"] = verifier,
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, metadata.TokenEndpoint);
        if (string.IsNullOrEmpty(secret)) form["client_id"] = settings.ClientId;
        else if (metadata.TokenAuthMethods is { } methods && !methods.Contains("client_secret_basic") && methods.Contains("client_secret_post"))
        {
            form["client_id"] = settings.ClientId;
            form["client_secret"] = secret;
        }
        else
        {
            var pair = $"{WebUtility.UrlEncode(settings.ClientId)}:{WebUtility.UrlEncode(secret)}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }
        request.Content = new FormUrlEncodedContent(form);
        var (status, answer) = await SendAsync<TokenAnswer>("token", request, ct);
        if (answer?.Error is { } error) throw new OidcException("token", Short($"{error}: {answer.ErrorDescription}"));
        if (status != HttpStatusCode.OK || answer?.IdToken is null) throw new OidcException("token", $"Der Anbieter hat kein ID-Token geliefert (HTTP {(int)status}).");
        return answer;
    }

    /// <summary>Fragt die Angaben zur Person ab.</summary>
    public Task<JsonElement> UserInfoAsync(OidcMetadata metadata, string accessToken, CancellationToken ct) =>
        IsAllowed(metadata.UserInfoEndpoint) ? GetAsync<JsonElement>("userInfo", metadata.UserInfoEndpoint!, accessToken, ct) : throw new OidcException("userInfo", "Der Anbieter bietet keine Abfrage der Angaben an.");

    public void Dispose() => _http.Dispose();

    private async Task<T> GetAsync<T>(string step, string address, string? bearer, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var (status, value) = await SendAsync<T>(step, request, ct);
        return status == HttpStatusCode.OK && value is not null ? value : throw new OidcException(step, $"{address}: HTTP {(int)status}");
    }

    private async Task<(HttpStatusCode Status, T? Value)> SendAsync<T>(string step, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            _options.RequireReachable(request.RequestUri!.Host);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await _http.SendAsync(request, ct);
            var json = response.Content.Headers.ContentType?.MediaType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
            return (response.StatusCode, json ? await response.Content.ReadFromJsonAsync<T>(Json, ct) : default);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw new OidcException(step, Short($"{request.RequestUri!.GetLeftPart(UriPartial.Authority)}: {(ex.InnerException ?? ex).Message}"), ex);
        }
    }

    private static string Short(string text) => text.Length > 500 ? text[..500] + "…" : text;

    private sealed record KeySet
    {
        public IReadOnlyList<JsonWebKey>? Keys { get; init; }
    }
}
