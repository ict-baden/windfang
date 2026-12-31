// SPDX-License-Identifier: MIT
using System.Net;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Tests.Security;

/// <summary>Erneute Anmeldung vor heiklen Vorgängen, mit Kennwort und beim Anbieter.</summary>
public sealed class ReauthenticationTests
{
    [DbTheory]
    public async Task The_password_is_asked_for_again_with_the_same_limits_as_signing_in(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.ChangeAsync<PasswordSettings>(s => s with { LockAfterFailures = 3, LockMinutes = 10 });
        var user = await server.CreatePersonAsync("frank", [Side.Plant]);
        var again = server.Get<IReauthentication>();
        var access = (await server.Get<IAccessFactory>().ForUserAsync(user.Id, Side.Plant))!;
        Assert.Equal(ReauthenticationMethod.Password, await again.MethodAsync(access));
        Assert.Equal("password", (string)(await (await server.SignInAsync("frank", side: Side.Plant)).GetAsync("/me/confirmation").Ok())["method"]!);
        await again.ConfirmAsync(access, new ReauthenticationProof(WindfangFixture.Password, null));
        await again.ConfirmAsync(access, new ReauthenticationProof(null, null)).Throws(SecurityErrors.InvalidCredentials);
        for (var i = 0; i < 2; i++) await again.ConfirmAsync(access, new ReauthenticationProof("falsch", null)).Throws(SecurityErrors.InvalidCredentials);
        await again.ConfirmAsync(access, new ReauthenticationProof(WindfangFixture.Password, null)).Throws(CommonErrors.TooManyRequests); // auch das richtige muss jetzt warten
        Assert.Contains("reauthentication", (await (await server.SignInAsync()).GetAsync("/audit?filter.action=session.failed").Ok()).Text);

        var client = (await server.Get<ApiClientService>().CreateAsync(server.System, new ApiClientInput { Name = "Programm", Side = Side.Plant })).Client;
        var program = (await server.Get<IAccessFactory>().ForApiClientAsync(client.Id))!;
        Assert.Equal(ReauthenticationMethod.None, await again.MethodAsync(program));
        await again.ConfirmAsync(program, new ReauthenticationProof(WindfangFixture.Password, null)).Throws(SecurityErrors.ReauthenticationUnsupported);
        await again.ConfirmAsync(server.System, new ReauthenticationProof(WindfangFixture.Password, null)).Throws(SecurityErrors.ReauthenticationUnsupported);
    }

    [DbTheory]
    public async Task A_provider_confirms_the_same_person_once_and_for_one_side(DatabaseKind kind)
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync(kind);
        await (await server.SignInAsync()).PostAsync("/providers", OidcTests.Input(provider, sides: ["office", "plant"])).Ok(HttpStatusCode.Created);
        var plant = server.Anonymous(side: Side.Plant);
        await OidcTests.SignInAsync(plant, provider);
        await server.Anonymous(side: Side.Management).GetAsync("/session/external/konto").Fails(CommonErrors.NotFound); // dort gilt der Dienst nicht
        Assert.Empty((await server.Anonymous().GetAsync("/info").Ok())["login"]!["providers"]!.AsArray());
        var id = (string)(await plant.GetAsync("/me").Ok())["id"]!;
        Assert.Equal("redirect", (string)(await plant.GetAsync("/me/confirmation").Ok())["method"]!);

        // Ohne den Zeitpunkt der Anmeldung zählt es nicht: Der Browser könnte das Verlangen danach entfernt haben.
        Assert.Contains("error=security.externalSignInFailed", (await ConfirmAsync()).Text);
        provider.Claims["auth_time"] = DateTimeOffset.UtcNow.AddHours(-2).ToUnixTimeSeconds();
        Assert.Contains("error=security.externalSignInFailed", (await ConfirmAsync()).Text); // alte Anmeldung
        provider.Claims["auth_time"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        provider.Claims["sub"] = "u-2";
        Assert.Contains("error=security.otherIdentity", (await ConfirmAsync()).Text);
        provider.Claims["sub"] = "u-1";
        var good = await ConfirmAsync();
        Assert.Contains("url=/confirmed.html\"", good.Text);
        Assert.Equal(id, (string)(await plant.GetAsync("/me").Ok())["id"]!); // die Sitzung bleibt dieselbe
        var cookie = good.Headers["Set-Cookie"].Split("windfang_confirm_plant=")[1].Split(';')[0];

        var again = server.Get<IReauthentication>();
        var factory = server.Get<IAccessFactory>();
        var proof = new ReauthenticationProof(null, cookie);
        await again.ConfirmAsync((await factory.ForUserAsync(id, Side.Office))!, proof).Throws(SecurityErrors.InvalidCredentials); // andere Seite
        await again.ConfirmAsync((await factory.ForUserAsync(server.AdminId, Side.Management))!, proof).Throws(SecurityErrors.InvalidCredentials); // andere Person
        await again.ConfirmAsync((await factory.ForUserAsync(id, Side.Plant))!, proof);
        await again.ConfirmAsync((await factory.ForUserAsync(id, Side.Plant))!, proof).Throws(SecurityErrors.InvalidCredentials); // gilt einmal

        cookie = (await ConfirmAsync()).Headers["Set-Cookie"].Split("windfang_confirm_plant=")[1].Split(';')[0];
        server.Time.Advance(SignInService.ConfirmationTime + TimeSpan.FromSeconds(1));
        await again.ConfirmAsync((await factory.ForUserAsync(id, Side.Plant))!, new ReauthenticationProof(null, cookie)).Throws(SecurityErrors.InvalidCredentials);

        async Task<Answer> ConfirmAsync()
        {
            var start = await plant.GetAsync("/me/confirmation/start");
            Assert.Equal(HttpStatusCode.Redirect, start.Status);
            Assert.Contains("prompt=login&max_age=0", start.Headers["Location"]);
            return await plant.GetAsync("~" + provider.Authorize(start.Headers["Location"]), ("Sec-Fetch-Site", "cross-site")).Ok();
        }
    }

    [Fact]
    public async Task The_way_back_belongs_to_the_side_it_began_on()
    {
        await using var provider = await OidcTestServer.StartAsync();
        await using var server = await WindfangFixture.StartAsync();
        await (await server.SignInAsync()).PostAsync("/providers", OidcTests.Input(provider, sides: ["office", "plant"])).Ok(HttpStatusCode.Created);
        var office = server.Anonymous(side: Side.Office);
        var start = await office.GetAsync("/session/external/konto");
        var state = start.Headers["Set-Cookie"].Split('=', 2)[1].Split(';')[0];
        var plant = server.Anonymous(side: Side.Plant);
        // Der Stand aus dem Büro, unter dem Namen der Anlagenseite eingereicht.
        Assert.Contains("signInError=", (await plant.GetAsync("~" + provider.Authorize(start.Headers["Location"]), ("Cookie", $"windfang_signin_plant={state}")).Ok()).Text);
        await plant.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
    }
}
