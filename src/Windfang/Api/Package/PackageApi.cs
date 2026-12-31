// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Package;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Api;

/// <summary>Signiertes Paket für den Datenträger.</summary>
internal sealed class PackageApi : IApiModule
{
    /// <summary>Kopf mit der Kennung der Abholung, für <c>POST /pickups/{id}/confirm</c>.</summary>
    public const string PickupHeader = "X-Windfang-Pickup";

    public void Map(IEndpointRouteBuilder api)
    {
        api.MapGet("/shipments/{id}/package", DownloadAsync).WithTags("Package").On(Side.Office, Side.Plant).Require(RouteRight.Collect).WithSummary("Collect a shipment as one signed package that can be checked without a server");
        api.MapGet("/package/identity", (PackageService packages, CancellationToken ct) => packages.IdentityAsync(ct)).WithTags("Package").OnAllSides().SignedIn().WithSummary("Fingerprint and public key this server signs packages with");
    }

    private static async Task<EmptyHttpResult> DownloadAsync(string id, HttpContext context, IAccess access, ReleaseDesk desk, IReleaseGate gate, PackageService packages, [FromServices] IPickups pickups, Db db, CancellationToken ct)
    {
        await using var package = await packages.PrepareAsync(await desk.RequireAsync(access, id, ct), ct);
        // Das Vorbereiten dauert bei großen Dateien. Ob noch herausgegeben werden darf, entscheidet deshalb ein frischer Schein in derselben Transaktion, die die Abholung festhält.
        var (pickup, ticket) = await db.WriteAsync(async tx =>
        {
            var fresh = (await gate.CheckAsync(tx, access, id)).Require();
            return fresh.ManifestSha256 == package.ManifestSha256 ? (await pickups.BeginAsync(tx, fresh, PickupForm.Package), fresh) : throw ApprovalErrors.Outdated.Error();
        }, ct);

        ExportStream.SetAttachment(context, package.FileName);
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = package.Size;
        context.Response.Headers[PickupHeader] = pickup;
        await package.WriteAsync(context.Response.Body, c => pickups.RequireOngoingAsync(pickup, c), ct);
        await context.Response.CompleteAsync();
        // Erst das ganze Paket ist etwas wert: Bricht es vorher ab, bleibt die Abholung als begonnen stehen und die Sendung bereit.
        foreach (var file in ticket.Files) await pickups.ServedAsync(pickup, file.FileId, file.Size, complete: true, CancellationToken.None);
        return TypedResults.Empty;
    }
}
