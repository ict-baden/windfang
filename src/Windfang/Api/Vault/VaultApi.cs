// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Api;

/// <summary>Platz im Tresor. Inhalte gibt es hier nicht, auch nicht für Administratoren.</summary>
internal sealed class VaultApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api) =>
        api.MapGet("/vault", (IVault vault, CancellationToken ct) => vault.SpaceAsync(ct)).WithTags("Vault").On(Side.Management).Require(Permissions.OperationsSystem).WithSummary("Space in the vault: free, announced by running uploads, stored");
}
