// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Hosting;

/// <summary>Wer diese Anfrage stellt. Je Anfrage ein Exemplar; <see cref="IAccess"/> als Parameter eines Endpunkts kommt von hier.</summary>
internal sealed class RequestIdentity
{
    private IAccess? _access;

    /// <summary>Rechte; vor der Anmeldung ohne jedes Recht.</summary>
    public IAccess Access => _access ?? throw new InvalidOperationException("Die Anmeldung dieser Anfrage ist noch nicht geprüft.");

    /// <summary>Angemeldet (Benutzer oder API-Zugang).</summary>
    public bool IsSignedIn { get; private set; }

    /// <summary>Sitzung des Browsers; <c>null</c> bei API-Zugängen.</summary>
    public string? SessionId { get; private set; }

    /// <summary>Erst das Kennwort ändern.</summary>
    public bool PasswordChangeRequired { get; private set; }

    public void SetSignedIn(SignedIn signedIn)
    {
        _access = signedIn.Access;
        SessionId = signedIn.SessionId;
        PasswordChangeRequired = signedIn.PasswordChangeRequired;
        IsSignedIn = true;
    }

    public void SetAnonymous(string? address, Side side)
    {
        _access = new Access(Actor.Anonymous(address), EffectiveRights.None, side, DateTimeOffset.MinValue);
        IsSignedIn = false;
        SessionId = null;
        PasswordChangeRequired = false;
    }
}

/// <summary>Angaben zur Verbindung einer Anfrage.</summary>
internal static class RequestConnection
{
    private static readonly object ForwardedMark = new();

    /// <summary>Adresse des Aufrufers, IPv4 immer in ihrer eigenen Schreibweise. Ohne TCP-Verbindung (Unix-Socket) der eigene Rechner.</summary>
    public static IPAddress Remote(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress ?? IPAddress.Loopback;
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    public static string Address(HttpContext context) => Remote(context).ToString();

    /// <summary>Merkt, dass die Anfrage von einem Reverse-Proxy kommt, bevor dessen Angaben ausgewertet sind: Danach fehlen die Kopfzeilen.</summary>
    public static Task RememberForwarded(HttpContext context, RequestDelegate next)
    {
        if (IsForwarded(context.Request.Headers)) context.Items[ForwardedMark] = true;
        return next(context);
    }

    /// <summary>
    /// Kommt unmittelbar vom eigenen Rechner. Anfragen über einen Reverse-Proxy zählen nie dazu, auch wenn er 127.0.0.1 als Absender nennt:
    /// Diese Angabe kann vom Aufrufer stammen.
    /// </summary>
    public static bool IsLocal(HttpContext context) => IsOwnMachine(context) && !IsForwarded(context.Request.Headers);

    /// <summary>Unverschlüsselt über Rechnergrenzen.</summary>
    public static bool IsInsecure(HttpContext context) => !context.Request.IsHttps && !IsOwnMachine(context);

    public static ClientInfo Client(HttpContext context, string? sessionId = null) => new(Address(context), context.Request.Headers.UserAgent.ToString() is { Length: > 0 } agent ? agent : null, ListenerSide.Of(context), sessionId);

    /// <summary>Adresse, unter der der Browser den Server gerade sieht.</summary>
    public static string Origin(HttpContext context) => $"{context.Request.Scheme}://{context.Request.Host}";

    public static NoticeContext Notices(HttpContext context, IAccess access) => new(access, IsInsecure(context));

    private static bool IsOwnMachine(HttpContext context)
    {
        if (context.Items.ContainsKey(ForwardedMark)) return false;
        var remote = Remote(context);
        var local = context.Connection.LocalIpAddress;
        return IPAddress.IsLoopback(remote) || (local is not null && remote.Equals(local.IsIPv4MappedToIPv6 ? local.MapToIPv4() : local));
    }

    private static bool IsForwarded(IHeaderDictionary headers) => headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("Forwarded") || headers.ContainsKey("Via");
}

/// <summary>
/// Cookie der Sitzung, je Seite mit eigenem Namen: Browser trennen Cookies nicht nach Port, und sonst überschriebe die Anmeldung auf einer Seite die der anderen. Dass eine Sitzung nur auf
/// ihrer Seite gilt, prüft die Datenbank.
/// </summary>
internal static class SessionCookie
{
    public static string Name(Side side) => $"windfang_{EnumText.Of(side)}";

    public static void Set(HttpContext context, StartedSession session) => context.Response.Cookies.Append(Name(ListenerSide.Of(context)), session.Key, Options(context, session.ExpiresAt));

    public static void Clear(HttpContext context) => context.Response.Cookies.Delete(Name(ListenerSide.Of(context)), Options(context, null));

    private static CookieOptions Options(HttpContext context, DateTimeOffset? expires) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        Secure = context.Request.IsHttps,
        Path = "/",
        Expires = expires,
        IsEssential = true,
    };
}
