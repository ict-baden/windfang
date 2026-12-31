// SPDX-License-Identifier: MIT
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Stellt fest, wer eine Anfrage schickt: Browser mit Cookie oder Fremdprogramm mit API-Schlüssel.</summary>
internal sealed class RequestAuthentication(SessionService sessions, ApiClientService clients)
{
    private const string Scheme = "Bearer ";

    /// <summary>Prüft Schlüssel oder Cookie. Ein Schlüssel muss gültig sein; ein abgelaufenes Cookie zählt wie keins.</summary>
    /// <param name="context">Anfrage.</param>
    /// <param name="background">Verlängert die Sitzung nicht.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="recheck">Wiederholte Prüfung einer offenen Verbindung; zählt nicht als Anfrage des API-Zugangs.</param>
    public async Task<SignedIn?> CheckAsync(HttpContext context, bool background, CancellationToken ct, bool recheck = false)
    {
        var address = RequestConnection.Address(context);
        var side = ListenerSide.Of(context);
        if (context.Request.Headers.Authorization is { Count: > 0 } authorization)
        {
            var text = authorization.ToString();
            var key = text.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) ? text[Scheme.Length..].Trim() : "";
            return await clients.AuthenticateAsync(key, side, address, recheck, ct);
        }
        return context.Request.Cookies[SessionCookie.Name(side)] is { Length: > 0 } cookie ? await sessions.AuthenticateAsync(cookie, side, address, background, ct) : null;
    }
}
