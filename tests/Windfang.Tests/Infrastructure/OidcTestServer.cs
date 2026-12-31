// SPDX-License-Identifier: MIT
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Windfang.Tests;

/// <summary>Kleiner OpenID-Connect-Anbieter auf 127.0.0.1. Wer die Anmeldeseite öffnet, ist sofort als <see cref="Claims"/> angemeldet.</summary>
public sealed class OidcTestServer : IAsyncDisposable
{
    /// <summary>Kennung der Anwendung.</summary>
    public const string ClientId = "windfang-test";

    /// <summary>Geheimnis der Anwendung.</summary>
    public const string Secret = "a+b/c d%e";

    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, (string Challenge, string Nonce, string Redirect)> _codes = new();
    private RSA _key = RSA.Create(2048);

    private OidcTestServer(WebApplication app) => _app = app;

    /// <summary>Aussteller.</summary>
    public string Issuer { get; private set; } = "";

    /// <summary>Angaben im ID-Token zusätzlich zu den vorgeschriebenen.</summary>
    public Dictionary<string, object> Claims { get; } = new() { ["sub"] = "u-1", ["preferred_username"] = "erika@example.com", ["name"] = "Erika Muster", ["email"] = "erika@example.com", ["groups"] = new[] { "g-lager" } };

    /// <summary>Weitere Angaben der Abfrage <c>userinfo</c>.</summary>
    public Dictionary<string, object> UserInfo { get; } = [];

    /// <summary>Kennung des Schlüssels.</summary>
    public string KeyId { get; private set; } = "k1";

    /// <summary>Verändert ID-Token vor der Unterschrift.</summary>
    public Action<Dictionary<string, object>, Dictionary<string, object>>? Tamper { get; set; }

    /// <summary>Verändert das fertige Token.</summary>
    public Func<string, string>? Forge { get; set; }

    /// <summary>Anfragen je Weg.</summary>
    public ConcurrentDictionary<string, int> Requests { get; } = new();

    /// <summary>Letztes ausgegebenes ID-Token.</summary>
    public string? LastToken { get; private set; }

    /// <summary>Startet den Anbieter.</summary>
    public static async Task<OidcTestServer> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        var server = new OidcTestServer(app);
        app.Use((context, next) =>
        {
            server.Requests.AddOrUpdate(context.Request.Path.Value!, 1, (_, n) => n + 1);
            return next(context);
        });
        app.MapGet("/realm/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = server.Issuer, ["authorization_endpoint"] = $"{server.Issuer}/authorize?p=1", ["token_endpoint"] = $"{server.Issuer}/token", ["jwks_uri"] = $"{server.Issuer}/keys",
            ["userinfo_endpoint"] = $"{server.Issuer}/userinfo", ["end_session_endpoint"] = $"{server.Issuer}/logout",
        }));
        app.MapGet("/realm/keys", () =>
        {
            var key = server._key.ExportParameters(false);
            return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", kid = server.KeyId, n = Base64Url.EncodeToString(key.Modulus!), e = Base64Url.EncodeToString(key.Exponent!) } } });
        });
        app.MapPost("/realm/token", (Delegate)server.TokenAsync);
        app.MapGet("/realm/userinfo", (HttpContext context) => context.Request.Headers.Authorization == "Bearer zugriff" ? Results.Json(server.UserInfo) : Results.Unauthorized());
        await app.StartAsync();
        server.Issuer = app.Urls.First() + "/realm";
        return server;
    }

    /// <summary>Spielt den Browser auf der Anmeldeseite: prüft die Anfrage und liefert die Rücksprungadresse (Weg und Werte).</summary>
    public string Authorize(string location)
    {
        var uri = new Uri(location);
        Assert.StartsWith($"{Issuer}/authorize?p=1&", location, StringComparison.Ordinal);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
        Assert.Equal(("code", ClientId, "S256"), ((string)query["response_type"]!, (string)query["client_id"]!, (string)query["code_challenge_method"]!));
        var code = Guid.NewGuid().ToString("N");
        _codes[code] = (query["code_challenge"]!, query["nonce"]!, query["redirect_uri"]!);
        return $"{new Uri(query["redirect_uri"]!).PathAndQuery}?code={code}&state={Uri.EscapeDataString(query["state"]!)}";
    }

    /// <summary>Wechselt den Schlüssel, wie es Anbieter regelmäßig tun.</summary>
    public void RotateKey()
    {
        _key = RSA.Create(2048);
        KeyId = "k2";
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<IResult> TokenAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync();
        var pair = $"{WebUtility.UrlEncode(ClientId)}:{WebUtility.UrlEncode(Secret)}";
        if (context.Request.Headers.Authorization != $"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes(pair))}") return Results.Json(new { error = "invalid_client", error_description = "Geheimnis stimmt nicht" }, statusCode: 401);
        if (!_codes.TryRemove(form["code"].ToString(), out var code) || code.Redirect != form["redirect_uri"] || Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != code.Challenge)
            return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = new Dictionary<string, object> { ["alg"] = "RS256", ["kid"] = KeyId };
        var claims = new Dictionary<string, object>(Claims) { ["iss"] = Issuer, ["aud"] = ClientId, ["iat"] = now, ["exp"] = now + 300, ["nonce"] = code.Nonce };
        Tamper?.Invoke(header, claims);
        var data = $"{Part(header)}.{Part(claims)}";
        LastToken = $"{data}.{Base64Url.EncodeToString(_key.SignData(Encoding.ASCII.GetBytes(data), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
        if (Forge is not null) LastToken = Forge(LastToken);
        return Results.Json(new { id_token = LastToken, access_token = "zugriff", token_type = "Bearer" });

        static string Part(object value) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(value));
    }
}
