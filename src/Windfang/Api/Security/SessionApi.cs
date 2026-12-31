// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Einrichtung, Anmeldung, eigenes Konto.</summary>
internal sealed class SessionApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var setup = api.MapGroup("/setup").WithTags("Setup").On(Side.Management).Anonymous().Except(EndpointExceptionKind.DuringSetup);
        setup.MapGet("", SetupAsync).WithSummary("Whether setup is required, with suggestions for the assistant");
        setup.MapPost("/verify", VerifyAsync).WithSummary("Check the setup code");
        setup.MapPost("", CompleteAsync).WithSummary("Set up the server and sign in as the first administrator");

        api.MapGet("/setup/steps", async (IAccess access, SetupGuide guide, CancellationToken ct) => new ItemList<SetupStepView>(await guide.GetAsync(access, ct))).WithTags("Setup").On(Side.Management).Require(Permissions.OperationsSettings)
            .WithSummary("What is left to do after the first sign-in, in order");

        var session = api.MapGroup("/session").WithTags("Session").OnAllSides().Anonymous().Except(EndpointExceptionKind.PasswordPending);
        session.MapGet("", CurrentAsync).WithSummary("Current session");
        session.MapPost("", SignInAsync).WithSummary("Sign in");
        session.MapDelete("", SignOutAsync).WithSummary("Sign out");
        session.MapGet("/external/{provider}", StartExternalAsync).WithSummary("Start signing in at an external provider");
        session.MapGet("/external/{provider}/callback", CompleteExternalAsync).Except(EndpointExceptionKind.CrossSite).WithSummary("Return from an external provider");
        api.MapGet("/password-policy", (ProfileService profile, CancellationToken ct) => profile.PolicyAsync(ct))
            .WithTags("Session").OnAllSides().Anonymous().Except(EndpointExceptionKind.PasswordPending).WithSummary("Password rules");

        var me = api.MapGroup("/me").WithTags("Me").OnAllSides().SignedIn();
        me.MapGet("", MeAsync).Except(EndpointExceptionKind.PasswordPending).WithSummary("The signed-in user with effective rights");
        me.MapPatch("", UpdateMeAsync).WithSummary("Change own profile and preferences");
        me.MapPut("/password", ChangePasswordAsync).Except(EndpointExceptionKind.PasswordPending).WithSummary("Change own password; ends all other sessions");
        me.MapGet("/sessions", async (IAccess access, RequestIdentity identity, SessionService sessions, CancellationToken ct) =>
            new ItemList<SessionInfo>(await sessions.OfUserAsync(access, Own(access), identity.SessionId, ct))).WithSummary("Own sessions");
        me.MapGet("/confirmation", async (IAccess access, IReauthentication reauthentication, CancellationToken ct) => new ConfirmationInfo(await reauthentication.MethodAsync(access, ct)))
            .WithSummary("How the signed-in user can confirm their identity, e.g. for an emergency release");
        me.MapGet("/confirmation/start", StartConfirmationAsync).WithSummary("Confirm the identity by signing in at the external provider again; opened in a window of its own");
        me.MapDelete("/sessions", async (IAccess access, RequestIdentity identity, SessionService sessions, CancellationToken ct) =>
            new EndedSessions(await sessions.EndAllAsync(access, Own(access), identity.SessionId, ct))).WithSummary("End all other own sessions");
        me.MapDelete("/sessions/{id}", async (string id, IAccess access, SessionService sessions, CancellationToken ct) =>
        {
            await sessions.EndAsync(access, id, ownOnly: true, ct);
            return TypedResults.NoContent();
        }).WithSummary("End one of the own sessions");
    }

    private static async Task<Ok<SetupInfo>> SetupAsync(HttpContext context, SetupService setup, CancellationToken ct) =>
        TypedResults.Ok(await setup.GetAsync(RequestConnection.Origin(context), ExportStream.RequestLanguage(context), ct));

    private static async Task<NoContent> VerifyAsync(SetupCode input, HttpContext context, SetupService setup, CancellationToken ct)
    {
        await setup.VerifyAsync(input.Code, RequestConnection.Address(context), ct);
        return TypedResults.NoContent();
    }

    private static async Task<Ok<MeInfo>> CompleteAsync(SetupInput input, HttpContext context, SetupService setup, ProfileService profile, IAccessFactory factory, CancellationToken ct)
    {
        RefuseApiClient(context);
        return TypedResults.Ok(await BeginAsync(context, await setup.CompleteAsync(input, RequestConnection.Client(context), ct), profile, factory, ct));
    }

    private static async Task<Ok<CurrentSession>> CurrentAsync(HttpContext context, RequestIdentity identity, ProfileService profile, CancellationToken ct)
    {
        if (identity.IsSignedIn) return TypedResults.Ok(new CurrentSession(true) { Me = await profile.GetAsync(identity.Access, identity.SessionId, ct) });
        if (context.Request.Cookies.ContainsKey(SessionCookie.Name(ListenerSide.Of(context)))) SessionCookie.Clear(context);
        return TypedResults.Ok(new CurrentSession(false));
    }

    private static async Task<Ok<MeInfo>> SignInAsync(SignInInput input, HttpContext context, RequestIdentity identity, SignInService signIn, ProfileService profile, IAccessFactory factory, CancellationToken ct)
    {
        RefuseApiClient(context);
        var session = await signIn.SignInAsync(input.UserName, input.Password, input.Provider, RequestConnection.Client(context, identity.SessionId), ct);
        return TypedResults.Ok(await BeginAsync(context, session, profile, factory, ct));
    }

    private static async Task<Results<NoContent, Ok<SignedOut>>> SignOutAsync(HttpContext context, RequestIdentity identity, SignInService signIn, ISettings settings, CancellationToken ct)
    {
        SessionCookie.Clear(context);
        if (identity.SessionId is not { } id) return TypedResults.NoContent();
        var next = await signIn.SignOutAsync(identity.Access, id, new Uri(await ExternalSignIn.BaseAsync(context, settings) + "/"), ct);
        return next is null ? TypedResults.NoContent() : TypedResults.Ok(new SignedOut(next.AbsoluteUri));
    }

    private static async Task<Ok<MeInfo>> MeAsync(HttpContext context, RequestIdentity identity, ProfileService profile, CancellationToken ct)
    {
        var me = await profile.GetAsync(identity.Access, identity.SessionId, ct);
        return Versions.Ok(context, me, me.Version);
    }

    private static async Task<Ok<MeInfo>> UpdateMeAsync(ProfileUpdate input, HttpContext context, RequestIdentity identity, ProfileService profile, CancellationToken ct)
    {
        await profile.UpdateAsync(identity.Access, input, Versions.Optional(context, input.Version), ct);
        // Der Name steht auch in den Rechten dieser Anfrage; gelesen wird deshalb der gespeicherte Stand.
        return await MeAsync(context, identity, profile, ct);
    }

    private static async Task<Ok<MeInfo>> ChangePasswordAsync(PasswordChange input, HttpContext context, RequestIdentity identity, ProfileService profile, CancellationToken ct)
    {
        await profile.ChangePasswordAsync(identity.Access, input, identity.SessionId, ct);
        return await MeAsync(context, identity, profile, ct);
    }

    private static async Task<IResult> StartExternalAsync(
        string provider, HttpContext context, SignInService signIn, ISettings settings, ISecretProtector secrets, Clock clock, CancellationToken ct)
    {
        var target = (await signIn.ProvidersAsync(ListenerSide.Of(context), ct)).OfType<IRedirectLoginProvider>().FirstOrDefault(p => p.Id == provider) ?? throw CommonErrors.NotFound.Error();
        try
        {
            return await ExternalSignIn.StartAsync(context, target, trial: false, settings, secrets, clock, ct);
        }
        catch (ApiException ex)
        {
            return Failed(ex); // Hierher führt ein Knopf im Browser; eine Fehlermeldung als JSON hülfe niemandem.
        }
    }

    private static async Task<IResult> StartConfirmationAsync(HttpContext context, IAccess access, SignInService signIn, ISettings settings, ISecretProtector secrets, Clock clock, CancellationToken ct)
    {
        try
        {
            return await ExternalSignIn.StartAsync(context, await signIn.ConfirmingProviderAsync(access, ct), trial: false, settings, secrets, clock, ct, confirms: access.Actor.UserId);
        }
        catch (ApiException ex)
        {
            return Confirmed(ex);
        }
    }

    private static async Task<IResult> CompleteExternalAsync(
        string provider, HttpContext context, RequestIdentity identity, SignInService signIn, ProviderService providers, ISettings settings, ISecretProtector secrets, Clock clock, ILogger<SessionApi> log, CancellationToken ct)
    {
        ExternalSignIn.State? state = null;
        try
        {
            state = ExternalSignIn.Take(context, secrets, provider, clock) ?? throw SecurityErrors.ExternalSignInFailed.Error();
            var callback = await ExternalSignIn.CallbackAsync(context, settings, provider);
            var query = context.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString(), StringComparer.Ordinal);
            if (state.Trial) return ExternalSignIn.Continue($"/#/benutzer/anmeldedienste/{Uri.EscapeDataString(provider)}?probe={Uri.EscapeDataString(await providers.CompleteTrialAsync(provider, callback, query, state.Data, ct))}");
            var target = (await signIn.ProvidersAsync(state.Side, ct)).OfType<IRedirectLoginProvider>().FirstOrDefault(p => p.Id == provider) ?? throw SecurityErrors.ExternalSignInFailed.Error();
            var person = await target.CompleteAsync(callback, query, state.Data, ct);
            if (state.Confirms is { } userId)
            {
                ConfirmationCookie.Set(context, await signIn.ConfirmIdentityAsync(userId, state.Side, person, state.StartedAt, ct), clock.Now + SignInService.ConfirmationTime);
                return Confirmed(null);
            }
            SessionCookie.Set(context, await signIn.SignInAsync(person, RequestConnection.Client(context, identity.SessionId), ct));
            return ExternalSignIn.Continue("/");
        }
        catch (ApiException ex)
        {
            log.LogWarning("Anmeldung über {Provider} gescheitert: {Reason}", provider, ex.Message);
            return state?.Confirms is null ? Failed(ex) : Confirmed(ex);
        }
    }

    /// <summary>Kleine Seite, die dem wartenden Fenster das Ergebnis meldet und sich schließt.</summary>
    private static ContentHttpResult Confirmed(ApiException? error) => ExternalSignIn.Continue("/confirmed.html" + (error is null ? "" : $"?error={Uri.EscapeDataString(error.Key)}"));

    private static ContentHttpResult Failed(ApiException error) => ExternalSignIn.Continue($"/#/?signInError={Uri.EscapeDataString(error.Key)}");

    private static async Task<MeInfo> BeginAsync(HttpContext context, StartedSession session, ProfileService profile, IAccessFactory factory, CancellationToken ct)
    {
        SessionCookie.Set(context, session);
        var access = await factory.ForUserAsync(session.UserId, ListenerSide.Of(context), ct) ?? throw SecurityErrors.SignInRequired.Error();
        return await profile.GetAsync(access, session.SessionId, ct);
    }

    /// <summary>Ein Fremdprogramm mit Schlüssel braucht keine Sitzung; ein Cookie für es wäre immer ein Versehen.</summary>
    private static void RefuseApiClient(HttpContext context)
    {
        if (context.Request.Headers.Authorization.Count > 0) throw SecurityErrors.BrowserOnly.Error();
    }

    private static string Own(IAccess access) => access.Actor.UserId ?? throw SecurityErrors.BrowserOnly.Error();
}

/// <summary>Einrichtungscode.</summary>
internal sealed record SetupCode(string? Code);

/// <summary>Anmeldung.</summary>
internal sealed record SignInInput
{
    /// <summary>Anmeldename.</summary>
    public string? UserName { get; init; }

    /// <summary>Kennwort.</summary>
    public string? Password { get; init; }

    /// <summary>Anbieter; <c>null</c> für eigene Konten.</summary>
    public string? Provider { get; init; }
}

/// <summary>Stand der Anmeldung.</summary>
internal sealed record CurrentSession(bool Authenticated)
{
    /// <summary>Angemeldeter.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public MeInfo? Me { get; init; }
}

/// <summary>Abgemeldet; beim Anbieter meldet sich der Browser unter dieser Adresse ab.</summary>
internal sealed record SignedOut(string SignOutUrl);

/// <summary>Weg der erneuten Anmeldung.</summary>
internal sealed record ConfirmationInfo(ReauthenticationMethod Method);

/// <summary>Zahl beendeter Sitzungen.</summary>
internal sealed record EndedSessions(int Ended);
