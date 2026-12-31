// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;
using Windfang.Core.Security.Oidc;

namespace Windfang.Tests.Security;

/// <summary>Anmeldung über OpenID Connect gegen einen eigenen Anbieter.</summary>
public sealed class OidcTests
{
    [DbTheory]
    public async Task The_code_flow_signs_in_with_groups_and_out_again(DatabaseKind kind)
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var created = await admin.PostAsync("/providers", Input(provider, signOut: true)).Ok(HttpStatusCode.Created);
        Assert.DoesNotContain(OidcTestServer.Secret, created.Text);
        await server.ChangeAsync<Core.Operations.GeneralSettings>(s => s with { PlantUrl = "https://schleuse.example:9342/" });
        var callbacks = (await admin.GetAsync("/providers/konto/callback-url").Ok())["urls"]!;
        Assert.Equal(("http://localhost/api/v1/session/external/konto/callback", "https://schleuse.example:9342/api/v1/session/external/konto/callback", null), ((string?)callbacks["management"], (string?)callbacks["plant"], (string?)callbacks["office"]));
        var group = await admin.PostAsync("/providers/konto/groups", new { externalId = "g-lager", name = "Lager" }).Ok(HttpStatusCode.Created);

        var user = server.Anonymous();
        Assert.Equal("redirect", (string)(await user.GetAsync("/info").Ok())["login"]!["providers"]![0]!["kind"]!);
        await SignInAsync(user, provider);
        var me = await user.GetAsync("/me").Ok();
        Assert.Equal(("erika@example.com", "Erika Muster", "konto", false), ((string)me["userName"]!, (string)me["displayName"]!, (string)me["source"]!, (bool)me["canChangePassword"]!));
        Assert.Equal((string)group["id"]!, (string)me["groups"]![0]!["id"]!);

        // Abmelden führt weiter zum Anbieter und nennt ihm die Anmeldung.
        var end = await user.DeleteAsync("/session").Ok(HttpStatusCode.OK);
        var url = (string)end["signOutUrl"]!;
        Assert.StartsWith($"{provider.Issuer}/logout?client_id={OidcTestServer.ClientId}&post_logout_redirect_uri=http%3A%2F%2Flocalhost%2F&id_token_hint=", url, StringComparison.Ordinal);
        Assert.EndsWith(provider.LastToken!, url, StringComparison.Ordinal);
        await user.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/session")).Status); // eigenes Konto

        // Derselbe Mensch bleibt dasselbe Konto, auch mit neuem Namen und ohne Gruppe.
        provider.Claims["preferred_username"] = "erika.neu@example.com";
        provider.Claims.Remove("groups");
        await SignInAsync(user, provider);
        var again = await user.GetAsync("/me").Ok();
        Assert.Equal((string)me["id"]!, (string)again["id"]!);
        Assert.Equal("erika.neu@example.com", (string)again["userName"]!);
        Assert.Empty(again["groups"]!.AsArray());
    }

    [Fact]
    public async Task Several_providers_work_side_by_side()
    {
        await using var one = await OidcTestServer.StartAsync();
        await using var two = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Input(one, id: "eins", position: 20)).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/providers", Input(two, id: "zwei", position: 5)).Ok(HttpStatusCode.Created);
        two.Claims["preferred_username"] = "zweite@example.com";
        var user = server.Anonymous();
        Assert.Equal(["zwei", "eins"], (await user.GetAsync("/info").Ok())["login"]!["providers"]!.AsArray().Select(p => (string)p!["id"]!));
        await SignInAsync(user, one, "eins");
        var first = (string)(await user.GetAsync("/me").Ok())["id"]!;
        await SignInAsync(user, two, "zwei"); // dieselbe Kennung beim anderen Anbieter ist eine andere Person
        Assert.NotEqual(first, (string)(await user.GetAsync("/me").Ok())["id"]!);

        // Der Rücksprung des einen gilt nicht beim anderen.
        var start = await user.GetAsync("/session/external/eins");
        var back = one.Authorize(start.Headers["Location"]).Replace("/eins/", "/zwei/", StringComparison.Ordinal);
        Assert.Contains("signInError=", (await user.GetAsync("~" + back).Ok()).Text);
    }

    [Fact]
    public async Task Tokens_that_are_not_for_us_are_refused()
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Input(provider)).Ok(HttpStatusCode.Created);
        var user = server.Anonymous();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await Refused((_, c) => c["iss"] = "https://boese.example");
        await Refused((_, c) => c["aud"] = "andere-anwendung");
        await Refused((_, c) => c["aud"] = new[] { OidcTestServer.ClientId, "andere" }); // mehrere Empfänger ohne azp
        await Refused((_, c) => c["azp"] = "andere");
        await Refused((_, c) => c["nonce"] = "fremd");
        await Refused((_, c) => c.Remove("nonce"));
        await Refused((_, c) => c["exp"] = now - 600);
        await Refused((_, c) => c.Remove("exp"));
        await Refused((_, c) => c["nbf"] = now + 600);
        await Refused((_, c) => c["iat"] = now + 600);
        await Refused((_, c) => c.Remove("preferred_username"));
        await Refused((h, _) => h["alg"] = "none");
        await Refused((h, _) => h["alg"] = "HS256");
        await Refused((h, _) => h["alg"] = "RS512");
        await Refused((h, _) => h["kid"] = "unbekannt");
        await Refused((h, _) => h["crit"] = new[] { "x" });
        provider.Tamper = null;
        provider.Forge = token => token[..(token.LastIndexOf('.') + 1)];
        Assert.Contains("signInError=", await BackAsync());
        provider.Forge = token => token.Split('.') is var p ? $"{p[0]}.{Encode(Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(p[1])).Replace("erika@", "admin@", StringComparison.Ordinal))}.{p[2]}" : "";
        Assert.Contains("signInError=", await BackAsync());
        provider.Forge = null;

        // Ein geänderter Zustand oder eine Absage des Anbieters.
        var start = await user.GetAsync("/session/external/konto");
        Assert.Contains("signInError=", (await user.GetAsync("~" + provider.Authorize(start.Headers["Location"]) + "x").Ok()).Text);
        start = await user.GetAsync("/session/external/konto");
        provider.Authorize(start.Headers["Location"]);
        var state = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(new Uri(start.Headers["Location"]).Query)["state"];
        Assert.Contains("signInError=", (await user.GetAsync($"/session/external/konto/callback?error=access_denied&state={Uri.EscapeDataString(state!)}").Ok()).Text);
        Assert.Contains("signInError=", await BackAsync("&iss=https%3A%2F%2Fboese.example"));
        await user.GetAsync("/me").Fails(SecurityErrors.SignInRequired);

        // zu viele Gruppen: absagen statt Rechte nehmen
        provider.Tamper = (_, c) =>
        {
            c.Remove("groups");
            c["_claim_names"] = new Dictionary<string, string> { ["groups"] = "src1" };
        };
        Assert.Contains("signInError=security.tooManyGroups", await BackAsync());

        provider.Tamper = null;
        Assert.Contains("url=/\"", await BackAsync());

        async Task Refused(Action<Dictionary<string, object>, Dictionary<string, object>> tamper)
        {
            provider.Tamper = tamper;
            Assert.Contains("signInError=security.externalSignInFailed", await BackAsync());
        }

        async Task<string> BackAsync(string more = "")
        {
            var begin = await user.GetAsync("/session/external/konto");
            return (await user.GetAsync("~" + provider.Authorize(begin.Headers["Location"]) + more).Ok()).Text;
        }

        static string Encode(string text) => System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(text));
    }

    [Fact]
    public async Task New_keys_are_fetched_and_the_provider_is_not_asked_every_time()
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Input(provider)).Ok(HttpStatusCode.Created);
        var user = server.Anonymous();
        await SignInAsync(user, provider);
        await SignInAsync(user, provider);
        Assert.Equal((1, 1), (provider.Requests["/realm/.well-known/openid-configuration"], provider.Requests["/realm/keys"]));
        provider.RotateKey();
        server.Time.Advance(TimeSpan.FromMinutes(2)); // höchstens einmal je Minute
        await SignInAsync(user, provider);
        Assert.Equal(2, provider.Requests["/realm/keys"]);
    }

    [Fact]
    public async Task A_trial_shows_the_received_claims_and_signs_nobody_in()
    {
        await using var provider = await OidcTestServer.StartAsync();
        provider.UserInfo["sub"] = "u-1";
        provider.UserInfo["department"] = "Versand";
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Input(provider, enabled: false, userInfo: true)).Ok(HttpStatusCode.Created);
        var steps = await admin.PostAsync("/providers/test", new { id = "konto" }).Ok();
        Assert.Equal((true, "discovery", "keys"), ((bool)steps["ok"]!, (string)steps["steps"]![0]!["step"]!, (string)steps["steps"]![1]!["step"]!));
        await admin.GetAsync("/session/external/konto").Fails(CommonErrors.NotFound); // noch ausgeschaltet

        var result = await TrialAsync();
        var person = result["person"]!;
        Assert.Equal(("erika@example.com", "create"), ((string)person["userName"]!, (string)person["outcome"]!));
        Assert.Contains(person["claims"]!.AsArray(), c => (string)c!["name"]! == "department" && (string)c["value"]! == "Versand");
        Assert.Equal("admin", (string)(await admin.GetAsync("/me").Ok())["userName"]!);
        Assert.Empty((await admin.GetAsync("/users?filter.source=konto").Ok())["items"]!.AsArray());

        provider.UserInfo["sub"] = "jemand-anders";
        result = await TrialAsync();
        Assert.Null(result["person"]);
        Assert.Contains("anderen Person", (string)result["error"]!["args"]!["detail"]!);
        await admin.PostAsync("/providers/konto/trial", new { result = "v1.abc.unsinn" }).Fails(SecurityErrors.ExternalSignInFailed);

        var wrong = await admin.PostAsync("/providers/test", new { provider = Input(provider, id: "x", issuer: provider.Issuer + "/") }).Ok();
        Assert.False((bool)wrong["ok"]!);

        async Task<Answer> TrialAsync()
        {
            var start = await admin.GetAsync("/providers/konto/try");
            Assert.Equal(HttpStatusCode.Redirect, start.Status);
            var back = await admin.GetAsync("~" + provider.Authorize(start.Headers["Location"])).Ok();
            var from = back.Text.IndexOf("?probe=", StringComparison.Ordinal) + 7;
            return await admin.PostAsync("/providers/konto/trial", new { result = Uri.UnescapeDataString(back.Text[from..back.Text.IndexOf('"', from)]) }).Ok();
        }
    }

    [Fact]
    public async Task Settings_of_a_provider_are_checked()
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        async Task<IReadOnlyList<string>> Issuer(string issuer) => (await admin.PostAsync("/providers", Input(provider, issuer: issuer)).Fails(CommonErrors.Invalid)).FieldErrors("oidc.issuer");
        Assert.Equal(["security.issuerInvalid"], await Issuer("http://login.example"));
        Assert.Equal(["security.issuerInvalid"], await Issuer("login.example"));
        Assert.Equal(["security.issuerTenant"], await Issuer("https://login.microsoftonline.com/common/v2.0"));
        await admin.PostAsync("/providers", Input(provider)).Ok(HttpStatusCode.Created);
        var moved = await admin.PatchAsync("/providers/konto", new { version = 1, oidc = new { issuer = "https://login.example", clientId = OidcTestServer.ClientId } }).Fails(CommonErrors.Invalid);
        Assert.Equal(["security.secretAgain"], moved.FieldErrors("secret"));
        await admin.PatchAsync("/providers/konto", new { version = 1, secret = "falsch" }).Ok();
        var user = server.Anonymous();
        var start = await user.GetAsync("/session/external/konto");
        Assert.Contains("signInError=", (await user.GetAsync("~" + provider.Authorize(start.Headers["Location"])).Ok()).Text);
        await provider.DisposeAsync();
        server.Time.Advance(TimeSpan.FromHours(7));
        Assert.Contains("signInError=security.providerUnavailable", (await user.GetAsync("/session/external/konto").Ok()).Text);
    }

    [Fact]
    public void Elliptic_curves_and_pss_are_checked_with_their_own_curve_and_padding()
    {
        var now = DateTimeOffset.UtcNow;
        var claims = JsonSerializer.Serialize(new Dictionary<string, object> { ["iss"] = "i", ["aud"] = new[] { "c" }, ["exp"] = now.AddMinutes(5).ToUnixTimeSeconds(), ["nonce"] = "n", ["sub"] = "s" });
        foreach (var (algorithm, curve, name, hash) in new[] { ("ES256", ECCurve.NamedCurves.nistP256, "P-256", HashAlgorithmName.SHA256), ("ES384", ECCurve.NamedCurves.nistP384, "P-384", HashAlgorithmName.SHA384), ("ES512", ECCurve.NamedCurves.nistP521, "P-521", HashAlgorithmName.SHA512) })
        {
            using var key = ECDsa.Create(curve);
            var point = key.ExportParameters(false).Q;
            var jwk = new JsonWebKey { Kty = "EC", Crv = name, X = Text(point.X!), Y = Text(point.Y!) };
            var token = Sign(algorithm, claims, d => key.SignData(d, hash));
            Assert.Equal("s", IdToken.Text(IdToken.Validate(token, [jwk], "i", "c", "n", now), "sub"));
            Assert.Throws<TokenException>(() => IdToken.Validate(token, [jwk with { Crv = "P-000" }], "i", "c", "n", now));
            Assert.Throws<TokenException>(() => IdToken.Validate(token, [jwk with { Use = "enc" }], "i", "c", "n", now));
        }
        using var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(false);
        var rsaKey = new JsonWebKey { Kty = "RSA", N = Text(parameters.Modulus!), E = Text(parameters.Exponent!) };
        var pss = Sign("PS256", claims, d => rsa.SignData(d, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        IdToken.Validate(pss, [rsaKey], "i", "c", "n", now);
        Assert.Throws<TokenException>(() => IdToken.Validate(Sign("RS256", claims, d => rsa.SignData(d, HashAlgorithmName.SHA256, RSASignaturePadding.Pss)), [rsaKey], "i", "c", "n", now));
        using var weak = RSA.Create(1024);
        var small = weak.ExportParameters(false);
        Assert.Throws<TokenException>(() => IdToken.Validate(Sign("RS256", claims, d => weak.SignData(d, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)), [new JsonWebKey { Kty = "RSA", N = Text(small.Modulus!), E = Text(small.Exponent!) }], "i", "c", "n", now));

        static string Text(byte[] bytes) => System.Buffers.Text.Base64Url.EncodeToString(bytes);
        static string Sign(string algorithm, string claims, Func<byte[], byte[]> sign)
        {
            var data = $"{Text(Encoding.UTF8.GetBytes($"{{\"alg\":\"{algorithm}\"}}"))}.{Text(Encoding.UTF8.GetBytes(claims))}";
            return $"{data}.{Text(sign(Encoding.ASCII.GetBytes(data)))}";
        }
    }

    internal static object Input(OidcTestServer provider, string id = "konto", bool enabled = true, bool signOut = false, bool userInfo = false, int position = 10, string? issuer = null, string[]? sides = null) => new
    {
        id, name = $"Firmenkonto {id}", kind = "oidc", enabled, position, sides = sides ?? ["management"], secret = OidcTestServer.Secret,
        oidc = new { issuer = issuer ?? provider.Issuer, clientId = OidcTestServer.ClientId, signOut, userInfo },
    };

    internal static async Task SignInAsync(TestClient user, OidcTestServer provider, string id = "konto")
    {
        var start = await user.GetAsync($"/session/external/{id}");
        Assert.Equal(HttpStatusCode.Redirect, start.Status);
        var back = await user.GetAsync("~" + provider.Authorize(start.Headers["Location"]), ("Sec-Fetch-Site", "cross-site")).Ok();
        Assert.True(back.Text.Contains("url=/\"", StringComparison.Ordinal), back.Text);
    }
}
