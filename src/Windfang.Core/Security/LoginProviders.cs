// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Security.Ldap;
using Windfang.Core.Security.Oidc;

namespace Windfang.Core.Security;

/// <summary>Anmeldung über ein Verzeichnis (LDAP, Active Directory).</summary>
internal sealed class LdapLoginProvider(ProviderRow row, LdapDirectory directory, ILogger log) : IPasswordLoginProvider
{
    public string Id => row.Id;

    public string Name => row.Name;

    public LoginProviderKind Kind => LoginProviderKind.Password;

    public IReadOnlyList<Side> Sides { get; } = Security.Sides.Read(row.Sides);

    public LdapDirectory Directory => directory;

    public async Task<ExternalIdentity?> AuthenticateAsync(string userName, string password, CancellationToken ct)
    {
        try
        {
            return await directory.AuthenticateAsync(userName, password, ct) is var (person, groups) ? Identity(person, groups) : null;
        }
        catch (DirectoryException ex)
        {
            log.LogError(ex, "Verzeichnis {Provider} ist nicht benutzbar ({Step}): {Reason}", row.Id, ex.Step, ex.Message);
            throw SecurityErrors.ProviderUnavailable.With(("provider", row.Name));
        }
    }

    public ExternalIdentity Identity(LdapPerson person, IReadOnlyList<string> groups) => new()
    {
        ProviderId = row.Id, Subject = person.Subject, UserName = person.UserName, DisplayName = person.DisplayName, Email = person.Email, Groups = groups,
        CreateUser = row.CreateUsers, InitialRoleIds = WindfangJson.ReadList(row.RoleIds),
    };
}

/// <summary>Anmeldung über OpenID Connect: Authorization Code mit PKCE, ID-Token mit Signaturprüfung.</summary>
internal sealed class OidcLoginProvider(ProviderRow row, OidcSettings settings, string? secret, OidcClient client, Clock clock, ILogger log) : IRedirectLoginProvider, ISignOutProvider
{
    public string Id => row.Id;

    public string Name => row.Name;

    public LoginProviderKind Kind => LoginProviderKind.Redirect;

    public IReadOnlyList<Side> Sides { get; } = Security.Sides.Read(row.Sides);

    public async Task<RedirectStart> StartAsync(Uri callback, bool again, CancellationToken ct)
    {
        try
        {
            var metadata = await client.MetadataAsync(settings.Issuer, false, ct);
            var state = new State(Random(), Random(), Random());
            var values = new Dictionary<string, string>
            {
                ["response_type"] = "code", ["client_id"] = settings.ClientId, ["redirect_uri"] = callback.AbsoluteUri, ["scope"] = settings.Scopes, ["state"] = state.Value, ["nonce"] = state.Nonce,
                ["code_challenge"] = System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(state.Verifier))), ["code_challenge_method"] = "S256",
            };
            // max_age verlangt zugleich, dass der Anbieter im Token nennt, wann sich die Person ausgewiesen hat.
            if (again) (values["prompt"], values["max_age"]) = ("login", "0");
            var address = Query(metadata.AuthorizationEndpoint!, values);
            return new RedirectStart(address, WindfangJson.Write(state));
        }
        catch (OidcException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task<ExternalIdentity> CompleteAsync(Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct) => (await ReadAsync(callback, query, state, ct)).Identity;

    /// <summary>Schließt die Anmeldung ab und liefert auch die empfangenen Angaben, für die Probe.</summary>
    public async Task<(ExternalIdentity Identity, JsonElement Claims)> ReadAsync(Uri callback, IReadOnlyDictionary<string, string> query, string state, CancellationToken ct)
    {
        var expected = WindfangJson.Read<State>(state) ?? throw SecurityErrors.ExternalSignInFailed.Error();
        if (query.GetValueOrDefault("state") is not { } given || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(given), System.Text.Encoding.UTF8.GetBytes(expected.Value)))
            throw Failed("Der Rücksprung gehört nicht zu dieser Anmeldung.");
        if (query.TryGetValue("error", out var error)) throw Failed($"{error}: {query.GetValueOrDefault("error_description")}");
        if (query.GetValueOrDefault("code") is not { Length: > 0 } code) throw Failed("Der Rücksprung bringt keinen Code mit.");
        try
        {
            var metadata = await client.MetadataAsync(settings.Issuer, false, ct);
            // Bei mehreren Anbietern könnte sonst einer den Code eines anderen einschleusen (RFC 9207).
            if (query.TryGetValue("iss", out var issuer) ? issuer != settings.Issuer : metadata.SendsIssuer) throw Failed("Der Rücksprung kommt von einem anderen Anbieter.");
            var answer = await client.TokenAsync(metadata, settings, secret, code, expected.Verifier, callback, ct);
            var keys = await client.KeysAsync(metadata, IdToken.KeyId(answer.IdToken!), false, ct);
            var claims = IdToken.Validate(answer.IdToken!, keys, settings.Issuer, settings.ClientId, expected.Nonce, clock.Now);
            if (settings.UserInfo && answer.AccessToken is { } token)
            {
                var more = await client.UserInfoAsync(metadata, token, ct);
                if (IdToken.Text(more, "sub") != IdToken.Text(claims, "sub")) throw Failed("Die abgefragten Angaben gehören zu einer anderen Person.");
                claims = Merge(claims, more);
            }
            return (Identity(claims, answer.IdToken!), claims);
        }
        catch (TokenException ex)
        {
            throw Failed(ex.Message);
        }
        catch (OidcException ex) when (ex.Step == "token")
        {
            throw Failed(ex.Message);
        }
        catch (OidcException ex)
        {
            throw Unavailable(ex);
        }
    }

    public async Task<Uri?> SignOutAsync(string? hint, Uri returnTo, CancellationToken ct)
    {
        if (!settings.SignOut) return null;
        try
        {
            if ((await client.MetadataAsync(settings.Issuer, false, ct)).EndSessionEndpoint is not { } address || !OidcClient.IsAllowed(address)) return null;
            var values = new Dictionary<string, string> { ["client_id"] = settings.ClientId, ["post_logout_redirect_uri"] = returnTo.AbsoluteUri };
            if (hint is not null) values["id_token_hint"] = hint;
            return Query(address, values);
        }
        catch (OidcException ex)
        {
            log.LogWarning("Abmelden bei {Provider} ist nicht möglich: {Reason}", row.Id, ex.Message);
            return null; // hier ist die Person trotzdem abgemeldet
        }
    }

    private ExternalIdentity Identity(JsonElement claims, string token)
    {
        if (IdToken.Text(claims, "sub") is null || IdToken.Text(claims, settings.SubjectClaim) is not { } subject) throw Failed($"Die Angabe „{settings.SubjectClaim}“ fehlt.");
        if (IdToken.Text(claims, settings.UserNameClaim) is not { } userName) throw Failed($"Die Angabe „{settings.UserNameClaim}“ fehlt.");
        // Bei sehr vielen Gruppen schickt Entra ID statt der Liste nur einen Verweis. Das ist nicht „keine Gruppen“ und darf niemandem Rechte nehmen.
        if (settings.GroupClaims.Any(c => IsMissingList(claims, c)))
        {
            log.LogWarning("{Provider} schickt für {User} zu viele Gruppen und deshalb gar keine.", row.Id, userName);
            throw SecurityErrors.TooManyGroups.Error();
        }
        return new ExternalIdentity
        {
            ProviderId = row.Id, Subject = $"{settings.Issuer}|{subject}", UserName = Cut(userName)!, DisplayName = Cut(IdToken.Text(claims, settings.DisplayNameClaim)),
            Email = IdToken.Text(claims, "email_verified") == "false" ? null : IdToken.Text(claims, settings.EmailClaim),
            Groups = [.. settings.GroupClaims.SelectMany(c => IdToken.Values(claims, c)).Distinct(StringComparer.Ordinal).Take(2000)],
            AuthenticatedAt = long.TryParse(IdToken.Text(claims, "auth_time"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var time) && time < 253_402_300_800 ? DateTimeOffset.FromUnixTimeSeconds(time) : null,
            CreateUser = row.CreateUsers, InitialRoleIds = WindfangJson.ReadList(row.RoleIds), SignOutHint = settings.SignOut ? token : null,
        };

        static string? Cut(string? text) => text?.Length > 200 ? text[..200] : text;
    }

    private static bool IsMissingList(JsonElement claims, string name) =>
        !claims.TryGetProperty(name, out _) && ((claims.TryGetProperty("_claim_names", out var names) && names.ValueKind == JsonValueKind.Object && names.TryGetProperty(name, out _))
            || (name == "groups" && IdToken.Text(claims, "hasgroups") == "true"));

    private static JsonElement Merge(JsonElement claims, JsonElement more)
    {
        // Das unterschriebene Token geht vor.
        var all = more.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
        foreach (var claim in claims.EnumerateObject()) all[claim.Name] = claim.Value;
        return JsonSerializer.SerializeToElement(all);
    }

    private ApiException Failed(string reason)
    {
        log.LogWarning("Anmeldung über {Provider} abgewiesen: {Reason}", row.Id, reason);
        return SecurityErrors.ExternalSignInFailed.With(("detail", reason.Length > 500 ? reason[..500] : reason));
    }

    private ApiException Unavailable(OidcException ex)
    {
        log.LogError(ex, "Anmeldeanbieter {Provider} ist nicht benutzbar ({Step}): {Reason}", row.Id, ex.Step, ex.Message);
        return SecurityErrors.ProviderUnavailable.With(("provider", row.Name));
    }

    private static string Random() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static Uri Query(string address, Dictionary<string, string> values) =>
        new(address + (address.Contains('?') ? '&' : '?') + string.Join('&', values.Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value)}")));

    private sealed record State(string Value, string Nonce, string Verifier);
}

/// <summary>Zeile von <c>security_providers</c>.</summary>
internal sealed record ProviderRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool Enabled { get; set; }
    public int Position { get; set; }
    public bool CreateUsers { get; set; }
    public string RoleIds { get; set; } = "[]";
    public string Sides { get; set; } = "[]";
    public string Settings { get; set; } = "{}";
    public string? Secret { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public bool? LastSyncOk { get; set; }
    public string? LastSync { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }
}
