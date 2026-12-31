// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Core.Security.Ldap;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Anmeldeanbieter: Pflege, Probe, Gruppen, Abgleich.</summary>
internal sealed class ProvidersApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var providers = api.MapGroup("/providers").WithTags("Sign-in providers").On(Side.Management).Require(Permissions.UsersAuthentication);
        providers.MapGet("", async (IAccess access, ProviderService service, CancellationToken ct) => new ItemList<ProviderItem>(await service.ListAsync(access, ct))).WithSummary("List sign-in providers");
        providers.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            var provider = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, provider, provider.Version);
        }).WithSummary("Get a sign-in provider");
        providers.MapPost("", async (ProviderInput input, HttpContext context, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            var provider = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/providers/{provider.Id}", provider, provider.Version);
        }).WithSummary("Add a sign-in provider");
        providers.MapPatch("/{id}", async (string id, ProviderInput input, HttpContext context, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            var provider = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, provider, provider.Version);
        }).WithSummary("Change a sign-in provider");
        providers.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Delete a sign-in provider without users");

        providers.MapPost("/test", (ProviderTestRequest input, IAccess access, ProviderService service, CancellationToken ct) => service.TestAsync(access, input, ct))
            .WithSummary("Check a sign-in provider step by step, saved or not");
        providers.MapGet("/{id}/try", TryAsync).WithSummary("Sign in at an external provider without starting a session");
        providers.MapPost("/{id}/trial", (string id, TrialResult input, IAccess access, ProviderService service) => service.ReadTrial(access, id, input.Result)).WithSummary("Read what the provider returned");
        providers.MapPost("/{id}/sync", (string id, IAccess access, DirectorySync service, CancellationToken ct) => service.RunAsync(access, id, ct)).WithSummary("Compare all accounts with the directory now");
        providers.MapGet("/{id}/callback-url", async (string id, HttpContext context, ISettings settings) => new CallbackUrls(await ExternalSignIn.CallbacksAsync(context, settings, id)))
            .WithSummary("Redirect addresses to register at the provider, one per side; null while the public address of a side is not set");

        providers.MapGet("/{id}/directory-groups", async (string id, string? q, IAccess access, ProviderService service, CancellationToken ct) => new ItemList<DirectoryGroup>(await service.SearchGroupsAsync(access, id, q, ct)))
            .WithSummary("Search groups in a directory");
        providers.MapGet("/{id}/groups", async (string id, IAccess access, ProviderService service, CancellationToken ct) => new ItemList<LinkedGroup>(await service.GroupsAsync(access, id, ct)))
            .WithSummary("Groups of the provider that are linked");
        providers.MapPost("/{id}/groups", async (string id, GroupLink input, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            var group = await service.LinkAsync(access, id, input, ct);
            return TypedResults.Created($"/api/v1/groups/{group.Id}", group);
        }).WithSummary("Link a group of the provider");
        providers.MapDelete("/{id}/groups/{groupId}", async (string id, string groupId, IAccess access, ProviderService service, CancellationToken ct) =>
        {
            await service.UnlinkAsync(access, id, groupId, ct);
            return TypedResults.NoContent();
        }).WithSummary("Unlink a group of the provider");
    }

    private static async Task<IResult> TryAsync(string id, HttpContext context, IAccess access, ProviderService service, ISettings settings, ISecretProtector secrets, Clock clock, CancellationToken ct)
    {
        access.Require(Permissions.UsersAuthentication);
        return await ExternalSignIn.StartAsync(context, await service.ForTrialAsync(id, ct), trial: true, settings, secrets, clock, ct);
    }
}

/// <summary>Ergebnis einer Probeanmeldung aus der Adresse der Seite.</summary>
internal sealed record TrialResult(string? Result);

/// <summary>Rücksprungadressen je Seite; <c>null</c>, solange die öffentliche Adresse der Seite fehlt.</summary>
internal sealed record CallbackUrls(IReadOnlyDictionary<Side, string?> Urls);
