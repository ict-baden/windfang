// SPDX-License-Identifier: MIT
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Weg zur Anmeldeseite eines Anbieters und zurück. Den Zustand dazwischen hält ein verschlüsseltes, kurzlebiges Cookie.</summary>
internal static class ExternalSignIn
{
    public const string Path = "/api/v1/session/external";
    private const string Purpose = "signin";
    private static readonly TimeSpan Time = TimeSpan.FromMinutes(10);

    /// <summary>Schickt den Browser zum Anbieter.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="provider">Anbieter.</param>
    /// <param name="trial">Nur eine Probe: Danach ist niemand angemeldet.</param>
    /// <param name="settings">Einstellungen.</param>
    /// <param name="secrets">Verschlüsselung.</param>
    /// <param name="clock">Uhr.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="confirms">Nur eine Bestätigung: Dieses schon angemeldete Konto weist sich noch einmal aus.</param>
    public static async Task<IResult> StartAsync(HttpContext context, IRedirectLoginProvider provider, bool trial, ISettings settings, ISecretProtector secrets, Clock clock, CancellationToken ct, string? confirms = null)
    {
        var start = await provider.StartAsync(await CallbackAsync(context, settings, provider.Id), again: confirms is not null, ct);
        var expires = clock.Now + Time;
        context.Response.Cookies.Append(Cookie(context), secrets.Protect(Purpose, WindfangJson.Write(new State(provider.Id, ListenerSide.Of(context), start.State, expires, trial) { Confirms = confirms, StartedAt = clock.Now })), Options(context, expires));
        return Results.Redirect(start.Address.AbsoluteUri);
    }

    /// <summary>Liest den Zustand und verbraucht ihn; <c>null</c>, wenn er fehlt, abgelaufen ist oder zu einem anderen Anbieter oder einer anderen Seite gehört.</summary>
    public static State? Take(HttpContext context, ISecretProtector secrets, string provider, Clock clock)
    {
        if (context.Request.Cookies[Cookie(context)] is not { Length: > 0 } cipher) return null;
        State? state;
        try
        {
            state = WindfangJson.Read<State>(secrets.Unprotect(Purpose, cipher));
        }
        catch (Exception ex) when (ex is ApiException or JsonException or FormatException)
        {
            return null; // verändert oder von einem anderen Server
        }
        if (state is null || state.Provider != provider || state.Side != ListenerSide.Of(context) || state.ExpiresAt <= clock.Now) return null;
        context.Response.Cookies.Delete(Cookie(context), Options(context, null)); // gilt nur einmal
        return state;
    }

    /// <summary>
    /// Weiter zur Oberfläche über eine eigene Seite: Bei einer Umleitung käme die Anfrage noch „von der fremden Seite“, und der Browser
    /// hielte das strenge Sitzungscookie zurück.
    /// </summary>
    public static ContentHttpResult Continue(string address) => TypedResults.Content($"<!doctype html><meta charset=\"utf-8\"><meta http-equiv=\"refresh\" content=\"0;url={address}\"><title>{ProductInfo.Name}</title>", "text/html; charset=utf-8");

    /// <summary>Rücksprungadresse, wie sie beim Anbieter eingetragen sein muss.</summary>
    public static async Task<Uri> CallbackAsync(HttpContext context, ISettings settings, string provider) => new($"{await BaseAsync(context, settings)}{Path}/{Uri.EscapeDataString(provider)}/callback");

    /// <summary>Rücksprungadressen aller Seiten für das Eintragen beim Anbieter. Die der Verwaltung ergibt sich notfalls aus dieser Anfrage, die anderen nur aus den Einstellungen.</summary>
    public static async Task<IReadOnlyDictionary<Side, string?>> CallbacksAsync(HttpContext context, ISettings settings, string provider)
    {
        var general = await settings.GetAsync<GeneralSettings>(context.RequestAborted);
        return Sides.All.ToDictionary(s => s, s => (general.UrlOf(s) ?? (s == ListenerSide.Of(context) ? RequestConnection.Origin(context) : null)) is { } root ? $"{root.TrimEnd('/')}{Path}/{Uri.EscapeDataString(provider)}/callback" : null);
    }

    /// <summary>Adresse dieser Seite ohne Schrägstrich am Ende: die eingetragene, sonst die dieser Anfrage.</summary>
    public static async Task<string> BaseAsync(HttpContext context, ISettings settings) =>
        ((await settings.GetAsync<GeneralSettings>(context.RequestAborted)).UrlOf(ListenerSide.Of(context)) ?? RequestConnection.Origin(context)).TrimEnd('/');

    /// <summary>Je Seite ein eigenes: Browser trennen Cookies nicht nach Port.</summary>
    private static string Cookie(HttpContext context) => $"windfang_signin_{EnumText.Of(ListenerSide.Of(context))}";

    private static CookieOptions Options(HttpContext context, DateTimeOffset? expires) =>
        new() { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = context.Request.IsHttps, Path = Path, Expires = expires, IsEssential = true };

    /// <summary>Zustand zwischen Hin- und Rückweg.</summary>
    internal sealed record State(string Provider, Side Side, string Data, DateTimeOffset ExpiresAt, bool Trial)
    {
        /// <summary>Konto, das sich noch einmal ausweist.</summary>
        public string? Confirms { get; init; }

        /// <summary>Beginn.</summary>
        public DateTimeOffset StartedAt { get; init; }
    }
}

/// <summary>
/// Bestätigung einer beim Anbieter wiederholten Anmeldung, z. B. für eine Notfreigabe. Skripte der Seite sehen sie nicht; der Endpunkt, der sie braucht, liest und löscht sie und gibt sie
/// als <see cref="ReauthenticationProof.Confirmation"/> weiter.
/// </summary>
internal static class ConfirmationCookie
{
    public static void Set(HttpContext context, string token, DateTimeOffset expires) => context.Response.Cookies.Append(Name(context), token, Options(context, expires));

    /// <summary>Liest die Bestätigung und entfernt sie aus dem Browser.</summary>
    public static string? Take(HttpContext context)
    {
        if (context.Request.Cookies[Name(context)] is not { Length: > 0 } token) return null;
        context.Response.Cookies.Delete(Name(context), Options(context, null));
        return token;
    }

    private static string Name(HttpContext context) => $"windfang_confirm_{EnumText.Of(ListenerSide.Of(context))}";

    private static CookieOptions Options(HttpContext context, DateTimeOffset? expires) =>
        new() { HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = context.Request.IsHttps, Path = "/api/v1", Expires = expires, IsEssential = true };
}
