// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Api;

/// <summary>Platz im Tresor. Inhalte gibt es hier nicht, auch nicht für Administratoren.</summary>
internal sealed class VaultApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var vault = api.MapGroup("/vault").WithTags("Vault").On(Side.Management).Require(Permissions.OperationsSystem);
        vault.MapGet("", (IVault service, CancellationToken ct) => service.SpaceAsync(ct)).WithSummary("Space in the vault: free, announced by running uploads, stored");
        vault.MapGet("/folder", (IAccess access, VaultFolder folder, CancellationToken ct) => folder.InfoAsync(access, ct)).WithSummary("Whether the vault folder is the one that belongs to the database, and what is missing in it");
        vault.MapPost("/give-up", (IAccess access, VaultFolder folder, CancellationToken ct) => folder.GiveUpAsync(access, ct))
            .WithSummary("Give up a vault that is lost for good and go on with the configured folder. Contents that are not in it are lost. Administrators only, and only while the right vault is missing");
    }
}
