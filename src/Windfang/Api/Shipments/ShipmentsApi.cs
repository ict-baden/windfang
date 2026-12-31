// SPDX-License-Identifier: MIT
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Api;

/// <summary>Sendungen: abgeben, ansehen, zurückziehen, abholen.</summary>
internal sealed class ShipmentsApi : IApiModule
{
    /// <summary>Kopf mit der Prüfsumme eines Stücks (hexadezimal).</summary>
    public const string ChecksumHeader = "X-Content-SHA256";

    /// <summary>Kopf der Antwort beim Abholen: Kennung der Abholung, mit der <c>fetch</c> bestätigt.</summary>
    public const string PickupHeader = "X-Windfang-Pickup";

    /// <summary>Kopf der Antwort beim Abholen: Kennung der Datei, ebenfalls zum Bestätigen.</summary>
    public const string FileHeader = "X-Windfang-File";

    private static readonly RouteRight[] Seeing = [RouteRight.View, RouteRight.Send, RouteRight.Collect, RouteRight.Approve, RouteRight.Inspect, RouteRight.Emergency];

    public void Map(IEndpointRouteBuilder api)
    {
        var shipments = api.MapGroup("/shipments").WithTags("Shipments");
        shipments.MapGet("", (IAccess access, ShipmentService service, ListRequest list, CancellationToken ct) => service.ListAsync(access, list.Query, ct)).OnAllSides().Require(Seeing).WithSummary("List shipments the caller may see");
        shipments.MapGet("/{id}", async (string id, HttpContext context, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            var shipment = await service.DetailAsync(access, id, ct);
            return Versions.Ok(context, shipment, shipment.Version);
        }).OnAllSides().Require(Seeing).WithSummary("Get a shipment with files, inspections, decisions, pickups and timeline");

        // Je Seite ein eigener Vorrat: Das Büro soll das Abgeben in der Anlage nicht aufhalten können, und umgekehrt.
        var options = api.ServiceProvider.GetRequiredService<WindfangOptions>();
        var memory = new Dictionary<Side, ChunkMemory> { [Side.Office] = new(options), [Side.Plant] = new(options) };
        var drafts = api.MapGroup("/shipments").WithTags("Shipments").On(Side.Office, Side.Plant).Require(RouteRight.Send);
        drafts.MapPost("", async (ShipmentDraft input, HttpContext context, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            var shipment = await service.CreateAsync(access, input, ct);
            return Versions.Created(context, $"/shipments/{shipment.Id}", shipment, shipment.Version);
        }).WithSummary("Create a draft");
        drafts.MapPut("/{id}", async (string id, ShipmentDraft input, HttpContext context, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            var shipment = await service.UpdateAsync(access, id, input, Versions.Optional(context), ct);
            return Versions.Ok(context, shipment, shipment.Version);
        }).WithSummary("Change subject, purpose or route of a draft");
        drafts.MapDelete("/{id}", async (string id, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            await service.DiscardAsync(access, id, ct);
            return TypedResults.NoContent();
        }).WithSummary("Discard a draft and its contents");
        drafts.MapPost("/{id}/files", async (string id, ShipmentFileInput input, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            var file = await service.AddFileAsync(access, id, input, ct);
            return TypedResults.Created($"/api/v1/shipments/{id}/files/{file.Position}/content", new AddedFile(file.Id, file.Position, file.Name, file.Size, 0, file.Sha256, file.VendorSha256));
        }).WithSummary("Announce a file; its contents follow in chunks");
        drafts.MapPut("/{id}/files/{number:int}", (string id, int number, FileUpdate input, IAccess access, ShipmentService service, CancellationToken ct) =>
            service.UpdateFileAsync(access, id, number, input.VendorSha256, ct)).WithSummary("Set the checksum published by the manufacturer");
        drafts.MapDelete("/{id}/files/{number:int}", async (string id, int number, IAccess access, ShipmentService service, CancellationToken ct) =>
        {
            await service.RemoveFileAsync(access, id, number, ct);
            return TypedResults.NoContent();
        }).WithSummary("Remove a file from a draft");
        drafts.MapGet("/{id}/files/{number:int}/content", (string id, int number, IAccess access, ShipmentService service, CancellationToken ct) =>
            service.UploadStatusAsync(access, id, number, ct)).WithSummary("How much of a file has arrived; the upload continues there");
        drafts.MapPatch("/{id}/files/{number:int}/content", (string id, int number, HttpContext context, IAccess access, ShipmentService service, CancellationToken ct, long? offset = null) =>
            AppendAsync(id, number, context, access, service, memory[access.Side!.Value], offset, ct)).LargeBody().WithSummary($"Send the next chunk (body: raw bytes, header {ChecksumHeader}: SHA-256 of the chunk in hexadecimal)");
        drafts.MapPost("/{id}/submit", (string id, IAccess access, ShipmentService service, CancellationToken ct) => service.SubmitAsync(access, id, ct)).WithSummary("Hand in a draft; from now on its contents are fixed");

        shipments.MapPost("/{id}/recall", (string id, RecallInput input, IAccess access, ShipmentService service, CancellationToken ct) =>
            service.RecallAsync(access, id, input.Comment, ct)).On(Side.Office, Side.Plant).Require(RouteRight.Send, RouteRight.Approve).WithSummary("Recall a shipment: senders their own, approvers what is available");

        shipments.MapGet("/{id}/files/{number:int}/download", DownloadAsync).On(Side.Office, Side.Plant).Require(RouteRight.Collect).WithSummary($"Collect a file (Range and ETag supported; the header {PickupHeader} names the pickup)");
        api.MapGet("/pickup", (IAccess access, ShipmentService service, ListRequest list, CancellationToken ct) => service.PickupAsync(access, list.Query, ct))
            .WithTags("Pickup").On(Side.Office, Side.Plant).Require(RouteRight.Collect).WithSummary("What is ready to be collected on this side, with files");
        api.MapPost("/pickups/{id}/confirm", async (string id, ConfirmInput input, IAccess access, IPickups pickups, CancellationToken ct) =>
        {
            var validation = new Validation();
            var (file, sha256) = (validation.Required("fileId", input.FileId), validation.Required("sha256", input.Sha256));
            validation.ThrowIfInvalid();
            await pickups.ConfirmAsync(access, id, file, sha256, ct);
            return TypedResults.NoContent();
        }).WithTags("Pickup").On(Side.Office, Side.Plant).Require(RouteRight.Collect).WithSummary("Confirm that a file is stored at the receiver with this checksum");
    }

    private static async Task<UploadStatus> AppendAsync(string id, int number, HttpContext context, IAccess access, ShipmentService service, ChunkMemory memory, long? offset, CancellationToken ct)
    {
        if (offset is not >= 0) throw ListRequest.BadParameter("offset");
        if (context.Request.Headers[ChecksumHeader] is not [{ Length: 64 } sha256]) throw ListRequest.BadParameter(ChecksumHeader);
        // Erst nachsehen, dann annehmen: Wer hier nichts darf oder falsch liegt, soll nicht erst Megabytes schicken.
        var status = await service.UploadStatusAsync(access, id, number, ct);
        if (offset != status.Received) throw Core.Vault.VaultErrors.OffsetMismatch.With(("expected", status.Received));
        return await memory.ReadAsync(context, $"{access.Actor.Kind}:{access.Actor.Id}", async chunk => UploadStatus.Of(await service.AppendAsync(access, id, number, offset.Value, chunk, sha256, ct)));
    }

    private static async Task<EmptyHttpResult> DownloadAsync(string id, int number, HttpContext context, IAccess access, PickupService pickups, CancellationToken ct)
    {
        await using var delivery = await pickups.OpenAsync(access, id, number, ct);
        var (request, response, file) = (context.Request.GetTypedHeaders(), context.Response, delivery.File);
        var etag = new EntityTagHeaderValue($"\"{file.Sha256}\"");
        response.Headers.ETag = etag.ToString();
        response.Headers.AcceptRanges = "bytes";
        response.Headers.CacheControl = "no-store";
        if (request.IfMatch.Count > 0 && !request.IfMatch.Any(Same))
        {
            throw new ApiException(StatusCodes.Status412PreconditionFailed, CommonErrors.Changed.Code, CommonErrors.Changed.Key);
        }
        if (request.IfNoneMatch.Any(Same))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return TypedResults.Empty;
        }
        var (from, length) = (0L, file.Size);
        // Ein anderer Stand als der, den der Empfänger schon hat: dann alles von vorn.
        if (request.Range is { } range && range.Unit == "bytes" && range.Ranges.Count == 1 && (request.IfRange is null || (request.IfRange.EntityTag is { } wanted && Same(wanted))))
        {
            var part = range.Ranges.Single();
            var last = part.From is null || part.To is null ? file.Size - 1 : Math.Min(part.To.Value, file.Size - 1);
            from = part.From ?? Math.Max(0, file.Size - part.To!.Value); // „-500“: die letzten 500
            if (from > last || (part.From is null && part.To == 0))
            {
                response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                response.Headers.ContentRange = new ContentRangeHeaderValue(file.Size).ToString();
                response.ContentLength = 0;
                return TypedResults.Empty;
            }
            length = last - from + 1;
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.Headers.ContentRange = new ContentRangeHeaderValue(from, last, file.Size).ToString();
        }
        await delivery.BeginAsync(from, ct);
        ExportStream.SetAttachment(context, file.Name);
        response.ContentType = "application/octet-stream";
        response.ContentLength = length;
        response.Headers[PickupHeader] = delivery.PickupId;
        response.Headers[FileHeader] = file.FileId;
        await delivery.SendAsync(from, length, response.Body, ct);
        return TypedResults.Empty;

        bool Same(EntityTagHeaderValue tag) => tag.Tag == "*" || tag.Compare(etag, useStrongComparison: true);
    }

    /// <summary>Angekündigte Datei.</summary>
    internal sealed record AddedFile(string Id, int Position, string Name, long Size, long Received, string? Sha256, string? VendorSha256);

    /// <summary>Änderung an einer Datei eines Entwurfs.</summary>
    internal sealed record FileUpdate(string? VendorSha256);

    /// <summary>Zurückziehen.</summary>
    internal sealed record RecallInput(string? Comment);

    /// <summary>Bestätigung des Empfängers.</summary>
    internal sealed record ConfirmInput(string? FileId, string? Sha256);
}
