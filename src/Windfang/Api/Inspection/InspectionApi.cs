// SPDX-License-Identifier: MIT
using Windfang.Core.Inspection;
using Windfang.Core.Security;

namespace Windfang.Api;

/// <summary>Scanner in der Verwaltung und das erneute Prüfen einer Sendung.</summary>
internal sealed class InspectionApi : IApiModule
{
    public void Map(IEndpointRouteBuilder api)
    {
        var scanners = api.MapGroup("/scanners").WithTags("Scanners").On(Side.Management).Require(Permissions.ScannersManage);
        scanners.MapGet("", async (IAccess access, ScannerService service, CancellationToken ct) => new ItemList<ScannerDetail>(await service.ListAsync(access, ct))).Require(Permissions.ScannersView).WithSummary("List scanners with their state and last tests");
        scanners.MapGet("/options", (IAccess access, ScannerService service) => service.Options(access)).WithSummary("What can be set up on this server");
        scanners.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ScannerService service, CancellationToken ct) =>
        {
            var scanner = await service.GetAsync(access, id, ct);
            return Versions.Ok(context, scanner, scanner.Version);
        }).Require(Permissions.ScannersView).WithSummary("Get a scanner");
        scanners.MapPost("", async (ScannerInput input, HttpContext context, IAccess access, ScannerService service, CancellationToken ct) =>
        {
            var scanner = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/scanners/{scanner.Id}", scanner, scanner.Version);
        }).WithSummary("Add a scanner; its tests begin at once");
        scanners.MapPatch("/{id}", async (string id, ScannerInput input, HttpContext context, IAccess access, ScannerService service, CancellationToken ct) =>
        {
            var scanner = await service.UpdateAsync(access, id, input, Versions.Required(context, input.Version), ct);
            return Versions.Ok(context, scanner, scanner.Version);
        }).WithSummary("Change a scanner; new settings are tested at once");
        scanners.MapDelete("/{id}", async (string id, HttpContext context, IAccess access, ScannerService service, CancellationToken ct) =>
        {
            await service.DeleteAsync(access, id, Versions.Required(context), ct);
            return TypedResults.NoContent();
        }).WithSummary("Remove a scanner");
        scanners.MapPost("/{id}/test", async (string id, IAccess access, ScannerService service, CancellationToken ct) => TypedResults.Accepted((string?)null, await service.TestAsync(access, id, ct)))
            .WithSummary("Start all tests of a scanner; the topic scanners reports the result");

        api.MapPost("/shipments/{id}/recheck", async (string id, IAccess access, InspectionService service, CancellationToken ct) =>
        {
            await service.RecheckAsync(access, id, ct);
            return TypedResults.Accepted((string?)null);
        }).WithTags("Shipments").On(Side.Office, Side.Plant).Require(RouteRight.Inspect).WithSummary("Check a shipment once more");
    }
}
