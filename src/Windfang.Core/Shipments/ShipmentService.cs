// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Approval;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Vault;

namespace Windfang.Core.Shipments;

/// <summary>
/// Sendungen: Entwürfe, Hochladen, Abschicken, Zurückziehen, Listen und Einzelansicht. Strecken, Prüfung und Freigabe holt der Dienst erst beim Aufruf, weil sich die Module gegenseitig
/// brauchen.
/// </summary>
internal sealed class ShipmentService(Db db, IServiceProvider services, IVault vault, ShipmentFlow flow, IAuditLog audit, IStamps stamps, Clock clock) : IShipments
{
    /// <summary>So viele Dateien passen in eine Sendung.</summary>
    public const int MaxFiles = 200;

    /// <summary>Wert des Servers: Versatz der Nummern (<see cref="ShipmentRestoreCleanup"/>).</summary>
    public const string NumberOffset = "shipments.numberOffset";

    private const int MaxName = 255;
    private const int MaxPurpose = 2000;
    private const int MaxComment = 1000;

    /// <summary>Absendername aus <c>sender</c> („user|Kennung|Name“), ohne die Kennung mitzusuchen.</summary>
    private const string SenderName = "SUBSTR(s.sender, LENGTH(s.sender_id) + CASE WHEN s.sender LIKE 'user|%' THEN 7 ELSE 12 END)";

    private static readonly ListDefinition Definition = new ListDefinition(
        """
        s.id, s.number, s.route_id, r.name AS route_name, r.from_side, r.to_side, s.sender, s.sender_id, s.subject, s.purpose, s.state, s.state_reason, s.state_since, s.created_at, s.submitted_at, s.expires_at, s.erase_at, s.version,
        (SELECT COUNT(*) FROM shipment_files f WHERE f.shipment_id = s.id) AS file_count,
        (SELECT CAST(COALESCE(SUM(f.size), 0) AS BIGINT) FROM shipment_files f WHERE f.shipment_id = s.id) AS size,
        (SELECT COUNT(*) FROM shipment_files f WHERE f.shipment_id = s.id AND f.verdict IS NULL) AS unjudged,
        (SELECT MAX(CASE f.verdict WHEN 'blocked' THEN 3 WHEN 'unchecked' THEN 2 WHEN 'notice' THEN 1 ELSE 0 END) FROM shipment_files f WHERE f.shipment_id = s.id) AS worst,
        (SELECT d.kind FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind IN ('approved', 'declined', 'emergency') ORDER BY d.decided_at DESC, d.id DESC LIMIT 1) AS released_as,
        (SELECT d.person FROM approval_decisions d WHERE d.shipment_id = s.id AND d.kind IN ('approved', 'declined', 'emergency') ORDER BY d.decided_at DESC, d.id DESC LIMIT 1) AS released_by
        """, "shipments s JOIN routes r ON r.id = s.route_id", id: "s.id")
        .Number("number", "s.number").Token("state", "s.state").Token("route", "s.route_id").Token("from", "r.from_side").Token("to", "r.to_side").Token("sender", "s.sender_id").Text("senderName", SenderName).Text("subject", "s.subject")
        .Flag("own", "CASE WHEN s.sender_id = @me THEN 1 ELSE 0 END").Time("createdAt", "s.created_at").Time("submittedAt", "s.submitted_at", nullable: true).Time("stateSince", "s.state_since").Time("expiresAt", "s.expires_at", nullable: true)
        .Related("verdict", "EXISTS (SELECT 1 FROM shipment_files vf WHERE vf.shipment_id = s.id AND vf.verdict {0})").Related("type", "EXISTS (SELECT 1 FROM shipment_files tf WHERE tf.shipment_id = s.id AND tf.type_id {0})")
        .Related("sha256", "EXISTS (SELECT 1 FROM shipment_files hf WHERE hf.shipment_id = s.id AND hf.sha256 {0})").RelatedText("file", "EXISTS (SELECT 1 FROM shipment_files nf WHERE nf.shipment_id = s.id AND {FOLD nf.name} {0})")
        .Search("s.subject", "'W-' || s.number", SenderName, "r.name").SearchRelated("EXISTS (SELECT 1 FROM shipment_files qf WHERE qf.shipment_id = s.id AND ({FOLD qf.name} {0} OR qf.sha256 {0}))")
        .DefaultSort("-createdAt");

    private IRoutes Routes => services.GetRequiredService<IRoutes>();

    public Task<ShipmentInfo?> GetAsync(DbSession session, string shipmentId) => ShipmentStore.FindAsync(session, shipmentId);

    public async Task<ShipmentInfo> RequireAsync(DbSession session, IAccess access, string shipmentId) => await ShipmentStore.FindVisibleAsync(session, access, shipmentId) ?? throw CommonErrors.NotFound.Error();

    public Task<IReadOnlyList<ShipmentFileInfo>> FilesAsync(DbSession session, string shipmentId) => ShipmentStore.FilesAsync(session, shipmentId);

    public Task<IReadOnlyList<ShipmentEvent>> EventsAsync(DbSession session, string shipmentId) => ShipmentStore.EventsAsync(session, shipmentId);

    /// <summary>Sendungen, die der Handelnde sehen darf.</summary>
    public Task<Page<ShipmentSummary>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var (where, args) = ShipmentStore.VisibleTo(access);
        return (await PageAsync(r, query, where, args)).Select(row => row.ToSummary(access));
    }, ct);

    /// <summary>Was auf dieser Seite für den Handelnden zum Abholen bereitliegt, auch schon Abgeholtes, solange die Frist läuft; mit Dateien.</summary>
    public async Task<Page<PickupCard>> PickupAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        return await db.ReadAsync(async r =>
        {
            var args = new { me = access.Actor.Id ?? "", collect = JsonList.Of(access.RoutesWith(RouteRight.Collect)), now = clock.UnixMs };
            var page = await PageAsync(r, query with { Sort = query.Sort ?? "-stateSince" }, "s.route_id {IN collect} AND s.state IN ('available', 'collected') AND s.expires_at > @now", args);
            var files = await ShipmentStore.FilesAsync(r, page.Items.Select(i => i.Id));
            return page.Select(row => new PickupCard(row.ToSummary(access)) { Files = [.. files[row.Id].Select(f => ShipmentFileView.Of(f, BlobState.Sealed, f.Size))] });
        }, ct);
    }

    /// <summary>Eine Sendung mit Dateien, Prüfungen, Entscheidungen, Abholungen und Zeitleiste.</summary>
    public Task<ShipmentDetail> DetailAsync(IAccess access, string shipmentId, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        var shipment = await RequireAsync(r, access, shipmentId);
        var summary = (await PageAsync(r, new ListQuery(), "s.id = @shipmentId", new { me = access.Actor.Id ?? "", shipmentId })).Items.Single().ToSummary(access);
        var files = new List<ShipmentFileView>();
        foreach (var file in await FilesAsync(r, shipmentId)) files.Add(await ViewAsync(r, file));
        var approvals = services.GetService<IApprovals>();
        return new ShipmentDetail(summary)
        {
            ManifestSha256 = shipment.ManifestSha256, Files = files, Events = await EventsAsync(r, shipmentId), Pickups = await PickupsAsync(r, shipmentId),
            Inspections = services.GetService<IInspections>() is { } inspections ? await inspections.RunsAsync(r, shipmentId) : [], Decisions = approvals is null ? [] : await approvals.DecisionsAsync(r, shipmentId),
            Options = approvals is null ? null : await approvals.OptionsAsync(r, access, shipmentId), CanRecall = RecallRefusal(access, shipment) is null,
            CanCollect = access.HasOnRoute(shipment.RouteId, RouteRight.Collect) && summary.Release is not (null or ReleaseForm.Outdated) && shipment.ExpiresAt > clock.Now,
        };
    }, ct);

    /// <summary>Eine Seite der Liste. Ob eine Ausnahme den heutigen Befund noch deckt, weiß nur das Modul <c>approval</c>; gefragt wird es nur, wo es darauf ankommt, und das ist selten.</summary>
    private async Task<Page<Row>> PageAsync(DbSession session, ListQuery query, string where, object args)
    {
        var page = await Definition.PageAsync<Row>(session, query, where, args);
        if (services.GetService<IApprovals>() is { } approvals) foreach (var row in page.Items.Where(row => row.NeedsException)) row.Excepted = await approvals.IsExceptedAsync(session, row.Id);
        return page;
    }

    public async Task<ShipmentInfo> CreateAsync(IAccess access, ShipmentDraft input, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        var (subject, purpose) = Texts(input);
        return await db.WriteAsync(async tx =>
        {
            var route = await ActiveRouteAsync(tx, access, input.RouteId);
            // Der Stand sperrt seine Zeile: Zwei Sendungen bekommen nie dieselbe Nummer, und keine wird ein zweites Mal vergeben.
            var number = 1000 + await stamps.BumpAsync(tx, "shipments.number") + await OffsetAsync(tx);
            var shipment = new ShipmentInfo
            {
                Id = Ids.New(clock.Now), Number = ShipmentStore.NumberText(number), RouteId = route.Id, Sender = access.Actor.ToRef(), Subject = subject, Purpose = purpose, State = ShipmentState.Draft, StateSince = clock.Now, Version = 1,
            };
            await tx.ExecuteAsync(
                """
                INSERT INTO shipments (id, number, route_id, sender_id, sender, subject, purpose, state, state_since, created_at, version)
                VALUES (@Id, @number, @RouteId, @senderId, @sender, @Subject, @Purpose, @state, @now, @now, 1)
                """,
                new { shipment.Id, number, shipment.RouteId, senderId = access.Actor.Id ?? throw CommonErrors.Forbidden.With(("permission", "route.send")), sender = shipment.Sender.ToColumn(), shipment.Subject, shipment.Purpose, state = EnumText.Of(shipment.State), now = clock.UnixMs });
            await ShipmentStore.AddEventAsync(tx, shipment.Id, access.Actor, "created", null, clock);
            await AuditAsync(tx, access, "created", shipment, new { route = route.Name });
            flow.Announce(tx, shipment);
            return shipment;
        }, ct);
    }

    /// <summary>Ändert Betreff, Zweck oder Strecke eines Entwurfs.</summary>
    public async Task<ShipmentInfo> UpdateAsync(IAccess access, string shipmentId, ShipmentDraft input, int? version, CancellationToken ct = default)
    {
        var (subject, purpose) = Texts(input);
        return await db.WriteAsync(async tx =>
        {
            var old = await OwnDraftAsync(tx, access, shipmentId);
            if (version is not null && version != old.Version) throw CommonErrors.Changed.With(("version", old.Version));
            var routeId = input.RouteId ?? old.RouteId;
            if (routeId != old.RouteId) CheckSize(await ActiveRouteAsync(tx, access, routeId), await ShipmentStore.FilesAsync(tx, shipmentId));
            var changes = new AuditChanges().Add("subject", old.Subject, subject).Add("purpose", old.Purpose, purpose).Add("route", old.RouteId, routeId);
            if (!changes.Any) return old;
            await tx.ExecuteOneAsync("UPDATE shipments SET subject = @subject, purpose = @purpose, route_id = @routeId, version = version + 1 WHERE id = @shipmentId AND state = 'draft'", new { subject, purpose, routeId, shipmentId });
            var shipment = old with { Subject = subject, Purpose = purpose, RouteId = routeId, Version = old.Version + 1 };
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("shipments", "shipment.updated") { Target = ShipmentFlow.TargetOf(shipment), Changes = changes.Items });
            flow.Announce(tx, shipment);
            return shipment;
        }, ct);
    }

    /// <summary>Verwirft einen Entwurf samt Inhalt.</summary>
    public Task DiscardAsync(IAccess access, string shipmentId, CancellationToken ct = default) => db.WriteAsync(async tx => await DiscardAsync(tx, access.Actor, await OwnDraftAsync(tx, access, shipmentId)), ct);

    /// <summary>Löscht einen Entwurf: für den Absender oder, wenn niemand mehr daran arbeitet, für den Aufräumdienst.</summary>
    internal async Task DiscardAsync(DbTx tx, Actor actor, ShipmentInfo draft)
    {
        foreach (var file in await ShipmentStore.FilesAsync(tx, draft.Id)) await vault.EraseAsync(tx, file.BlobId);
        await tx.ExecuteOneAsync("DELETE FROM shipments WHERE id = @Id AND state = 'draft'", new { draft.Id });
        await audit.AppendAsync(tx, actor, new AuditEntry("shipments", "shipment.discarded") { Target = ShipmentFlow.TargetOf(draft) });
        flow.Announce(tx, draft);
    }

    public async Task<ShipmentFileInfo> AddFileAsync(IAccess access, string shipmentId, ShipmentFileInput input, CancellationToken ct = default)
    {
        var validation = new Validation();
        var name = FileName(validation, input.Name);
        if (input.Size is null) validation.Add("size", "common.required");
        else validation.Range("size", input.Size.Value, 0, long.MaxValue / 4);
        var vendor = Checksum(validation, "vendorSha256", input.VendorSha256);
        validation.ThrowIfInvalid();
        var file = await db.WriteAsync(async tx =>
        {
            var shipment = await OwnDraftAsync(tx, access, shipmentId);
            var files = await ShipmentStore.FilesAsync(tx, shipmentId);
            if (files.Count >= MaxFiles) throw ShipmentsErrors.TooManyFiles.With(("max", MaxFiles));
            // Beim Abholen landen alle in einem Ordner; unter Windows sind „A.csv“ und „a.csv“ dort dieselbe Datei.
            if (files.Any(f => NameKey.Of(f.Name) == NameKey.Of(name))) throw CommonErrors.NameTaken.ForField("name");
            var added = new ShipmentFileInfo { Id = Ids.New(clock.Now), ShipmentId = shipmentId, Position = files.Count == 0 ? 1 : files.Max(f => f.Position) + 1, BlobId = "", Name = name, Size = input.Size!.Value, VendorSha256 = vendor };
            CheckSize(await Routes.RequireAsync(tx, access, shipment.RouteId, RouteRight.Send), [.. files, added]);
            added = added with { BlobId = (await vault.BeginAsync(tx, access.Actor.ToRef(), added.Size)).Id };
            await tx.ExecuteAsync("INSERT INTO shipment_files (id, shipment_id, position, blob_id, name, size, vendor_sha256) VALUES (@Id, @ShipmentId, @Position, @BlobId, @Name, @Size, @VendorSha256)", added);
            await AuditAsync(tx, access, "fileAdded", shipment, new { file = name, bytes = added.Size });
            flow.Announce(tx, shipment);
            return added;
        }, ct);
        // Zu einer leeren Datei kommt kein Stück, das sie abschließen könnte.
        return file.Size == 0 ? file with { Sha256 = (await SealAsync(file, ct)).Sha256 } : file;
    }

    /// <summary>Trägt die Prüfsumme des Herstellers nach oder berichtigt sie, ohne die Datei noch einmal hochzuladen.</summary>
    public async Task<ShipmentFileView> UpdateFileAsync(IAccess access, string shipmentId, int position, string? vendorSha256, CancellationToken ct = default)
    {
        var validation = new Validation();
        var vendor = Checksum(validation, "vendorSha256", vendorSha256);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            var shipment = await OwnDraftAsync(tx, access, shipmentId);
            var file = await FileAsync(tx, shipmentId, position);
            var changes = new AuditChanges().Add("vendorSha256", file.VendorSha256, vendor);
            if (!changes.Any) return await ViewAsync(tx, file);
            await tx.ExecuteOneAsync("UPDATE shipment_files SET vendor_sha256 = @vendor WHERE id = @Id", new { vendor, file.Id });
            await audit.AppendAsync(tx, access.Actor, new AuditEntry("shipments", "shipment.fileUpdated") { Target = ShipmentFlow.TargetOf(shipment), Changes = changes.Items, Details = new { file = file.Name } });
            flow.Announce(tx, shipment);
            return await ViewAsync(tx, file with { VendorSha256 = vendor });
        }, ct);
    }

    /// <summary>Nimmt eine Datei aus einem Entwurf.</summary>
    public Task RemoveFileAsync(IAccess access, string shipmentId, int position, CancellationToken ct = default) => db.WriteAsync(async tx =>
    {
        var shipment = await OwnDraftAsync(tx, access, shipmentId);
        var file = await FileAsync(tx, shipmentId, position);
        await vault.EraseAsync(tx, file.BlobId);
        await tx.ExecuteOneAsync("DELETE FROM shipment_files WHERE id = @Id", new { file.Id });
        await AuditAsync(tx, access, "fileRemoved", shipment, new { file = file.Name });
        flow.Announce(tx, shipment);
    }, ct);

    /// <summary>Stand eines Uploads: Hier geht es weiter.</summary>
    public Task<UploadStatus> UploadStatusAsync(IAccess access, string shipmentId, int position, CancellationToken ct = default) => db.ReadAsync(async r =>
    {
        if ((await RequireAsync(r, access, shipmentId)).Sender.Id != access.Actor.Id) throw CommonErrors.NotFound.Error();
        return UploadStatus.Of(await vault.GetAsync(r, (await FileAsync(r, shipmentId, position)).BlobId) ?? throw CommonErrors.NotFound.Error());
    }, ct);

    public async Task<VaultBlob> AppendAsync(IAccess access, string shipmentId, int position, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default)
    {
        var file = await db.ReadAsync(async r =>
        {
            await OwnDraftAsync(r, access, shipmentId);
            return await FileAsync(r, shipmentId, position);
        }, ct);
        var blob = await vault.AppendAsync(file.BlobId, offset, chunk, sha256, ct);
        return blob.Received < blob.Size ? blob : await SealAsync(file, ct);
    }

    public async Task<ShipmentInfo> SubmitAsync(IAccess access, string shipmentId, CancellationToken ct = default)
    {
        // Fiel der Server zwischen dem letzten Stück und dem Versiegeln aus, fehlt nur noch das.
        foreach (var file in await db.ReadAsync(async r =>
        {
            await OwnDraftAsync(r, access, shipmentId);
            return await ShipmentStore.FilesAsync(r, shipmentId);
        }, ct))
        {
            if (file.Sha256 is null && await db.ReadAsync(r => vault.GetAsync(r, file.BlobId), ct) is { } blob && blob.State != BlobState.Erased && blob.Received == blob.Size) await SealAsync(file, ct);
        }
        return await db.WriteAsync(async tx =>
        {
            var draft = await OwnDraftAsync(tx, access, shipmentId);
            var route = await ActiveRouteAsync(tx, access, draft.RouteId);
            var files = await ShipmentStore.FilesAsync(tx, shipmentId);
            if (files.Count == 0) throw ShipmentsErrors.Empty.Error();
            if (files.Count(f => f.Sha256 is null) is > 0 and var open) throw ShipmentsErrors.UploadPending.With(("count", open));
            if (files.FirstOrDefault(f => f.VendorSha256 is not null && f.VendorSha256 != f.Sha256) is { } other) throw ShipmentsErrors.VendorMismatch.With(("name", other.Name));
            CheckSize(route, files);
            // Ab hier steht fest, wofür Prüfung und Freigabe gelten.
            await tx.ExecuteOneAsync("UPDATE shipments SET manifest_sha256 = @manifest, submitted_at = @now WHERE id = @shipmentId AND state = 'draft'", new { manifest = ShipmentManifest.Sha256(draft, files), now = clock.UnixMs, shipmentId });
            await flow.MoveAsync(tx, shipmentId, ShipmentState.Draft, ShipmentState.Checking, access.Actor);
            await services.GetRequiredService<IInspections>().EnqueueAsync(tx, shipmentId, InspectionCause.Submitted);
            return (await GetAsync(tx, shipmentId))!;
        }, ct);
    }

    public async Task<ShipmentInfo> RecallAsync(IAccess access, string shipmentId, string? comment, CancellationToken ct = default)
    {
        var validation = new Validation();
        comment = validation.Text("comment", comment, MaxComment, multiline: true);
        validation.ThrowIfInvalid();
        return await db.WriteAsync(async tx =>
        {
            await ShipmentStore.LockAsync(tx, shipmentId);
            var shipment = await RequireAsync(tx, access, shipmentId);
            if (RecallRefusal(access, shipment) is { } refusal) throw refusal;
            return await flow.MoveAsync(tx, shipmentId, shipment.State, ShipmentState.Recalled, access.Actor, new ShipmentReason(ShipmentReasons.Recalled) { Comment = comment });
        }, ct);
    }

    /// <summary>Der Absender zieht Eigenes zurück, solange es nicht abgeholt ist, ein Freigeber Bereitliegendes; <c>null</c>, wenn es geht.</summary>
    private static ApiException? RecallRefusal(IAccess access, ShipmentInfo shipment)
    {
        var own = shipment.Sender.Id == access.Actor.Id && access.HasOnRoute(shipment.RouteId, RouteRight.Send);
        if (!own && !access.HasOnRoute(shipment.RouteId, RouteRight.Approve)) return CommonErrors.Forbidden.With(("permission", "route.approve"));
        return (own ? ShipmentTransitions.Allows(shipment.State, ShipmentState.Recalled) : shipment.State == ShipmentState.Available) ? null : ShipmentFlow.WrongState(shipment.State);
    }

    /// <summary>Eigener Entwurf; für alle anderen gibt es ihn nicht. In einer Transaktion bleibt er bis zu ihrem Ende für andere Änderungen gesperrt.</summary>
    private async Task<ShipmentInfo> OwnDraftAsync(DbSession session, IAccess access, string shipmentId)
    {
        access.RequireSide(Side.Office, Side.Plant);
        if (session is DbTx tx) await ShipmentStore.LockAsync(tx, shipmentId);
        var shipment = await RequireAsync(session, access, shipmentId);
        if (shipment.Sender.Id != access.Actor.Id || !access.HasOnRoute(shipment.RouteId, RouteRight.Send)) throw CommonErrors.NotFound.Error();
        return shipment.State == ShipmentState.Draft ? shipment : throw ShipmentsErrors.Frozen.Error();
    }

    private async Task<RouteInfo> ActiveRouteAsync(DbSession session, IAccess access, string? routeId)
    {
        if (string.IsNullOrEmpty(routeId)) throw new Validation().Add("routeId", "common.required").ToException();
        var route = await Routes.RequireAsync(session, access, routeId, RouteRight.Send);
        return route.State == RouteState.Active ? route : throw RoutesErrors.NotActive.Error();
    }

    private static void CheckSize(RouteInfo route, IReadOnlyList<ShipmentFileInfo> files)
    {
        if (route.MaxBytes is { } max && files.Sum(f => (decimal)f.Size) > max) throw ShipmentsErrors.TooLarge.With(("max", max >> 20));
    }

    private static async Task<ShipmentFileInfo> FileAsync(DbSession session, string shipmentId, int position) =>
        (await ShipmentStore.FilesAsync(session, shipmentId)).FirstOrDefault(f => f.Position == position) ?? throw CommonErrors.NotFound.Error();

    private async Task<VaultBlob> SealAsync(ShipmentFileInfo file, CancellationToken ct)
    {
        var blob = await vault.SealAsync(file.BlobId, ct);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE shipment_files SET sha256 = @Sha256 WHERE id = @id AND sha256 IS NULL", new { blob.Sha256, id = file.Id });
            if (await GetAsync(tx, file.ShipmentId) is { } shipment) flow.Announce(tx, shipment);
        }, CancellationToken.None);
        return blob;
    }

    private async Task<ShipmentFileView> ViewAsync(DbSession session, ShipmentFileInfo file) =>
        await vault.GetAsync(session, file.BlobId) is { } blob ? ShipmentFileView.Of(file, blob.State, blob.State == BlobState.Uploading ? blob.Received : file.Size) : ShipmentFileView.Of(file, BlobState.Erased, file.Size);

    private static async Task<IReadOnlyList<PickupView>> PickupsAsync(DbSession session, string shipmentId) =>
    [
        .. (await session.QueryAsync<PickupRow>(
            """
            SELECT p.id, p.started_at, p.actor, p.form, COUNT(*) AS files, CAST(SUM(f.complete) AS BIGINT) AS complete, CAST(SUM(f.confirmed) AS BIGINT) AS confirmed
            FROM pickups p JOIN pickup_files f ON f.pickup_id = p.id WHERE p.shipment_id = @shipmentId GROUP BY p.id, p.started_at, p.actor, p.form ORDER BY p.started_at, p.id
            """, new { shipmentId })).Select(p => new PickupView(p.Id, p.StartedAt, PrincipalRef.FromColumn(p.Actor)!, EnumText.Parse<PickupForm>(p.Form), p.Files, p.Complete, p.Confirmed)),
    ];

    private static async Task<long> OffsetAsync(DbSession session) => long.TryParse(await ServerValues.GetAsync(session, NumberOffset), System.Globalization.CultureInfo.InvariantCulture, out var offset) ? offset : 0;

    private Task AuditAsync(DbTx tx, IAccess access, string action, ShipmentInfo shipment, object details) =>
        audit.AppendAsync(tx, access.Actor, new AuditEntry("shipments", "shipment." + action) { Target = ShipmentFlow.TargetOf(shipment), Details = details });

    private static (string Subject, string Purpose) Texts(ShipmentDraft input)
    {
        var validation = new Validation();
        var subject = validation.Required("subject", input.Subject);
        var purpose = validation.Text("purpose", input.Purpose, MaxPurpose, multiline: true);
        if (purpose is null) validation.Add("purpose", "common.required");
        validation.ThrowIfInvalid();
        return (subject, purpose!);
    }

    /// <summary>
    /// Name einer Datei, unverändert: Über Tricks darin urteilt die Prüfung, und sie soll sehen, was der Absender geschickt hat. Abgewiesen wird nur, was sich nicht speichern oder anzeigen lässt.
    /// </summary>
    private static string FileName(Validation validation, string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) validation.Add("name", "common.required");
        else if (name.Length > MaxName) validation.Add("name", "common.tooLong", ("max", MaxName));
        else if (name.Any(char.IsControl)) validation.Add("name", "common.controlCharacters");
        return name ?? "";
    }

    /// <summary>SHA-256, wie Hersteller sie veröffentlichen: groß oder klein, manchmal mit Leerzeichen oder Doppelpunkten.</summary>
    private static string? Checksum(Validation validation, string field, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var plain = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not (':' or '-'))).ToLowerInvariant();
        if (plain.Length != 64 || !plain.All(char.IsAsciiHexDigitLower)) validation.Add(field, "shipments.checksumInvalid");
        return plain;
    }

    private sealed class PickupRow
    {
        public string Id { get; set; } = "";
        public DateTimeOffset StartedAt { get; set; }
        public string Actor { get; set; } = "";
        public string Form { get; set; } = "";
        public int Files { get; set; }
        public int Complete { get; set; }
        public int Confirmed { get; set; }
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public long Number { get; set; }
        public string RouteId { get; set; } = "";
        public string RouteName { get; set; } = "";
        public string FromSide { get; set; } = "";
        public string ToSide { get; set; } = "";
        public string Sender { get; set; } = "";
        public string SenderId { get; set; } = "";
        public string Subject { get; set; } = "";
        public string Purpose { get; set; } = "";
        public string State { get; set; } = "";
        public string? StateReason { get; set; }
        public DateTimeOffset StateSince { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? SubmittedAt { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? EraseAt { get; set; }
        public int Version { get; set; }
        public int FileCount { get; set; }
        public long Size { get; set; }
        public int Unjudged { get; set; }
        public int? Worst { get; set; }
        public string? ReleasedAs { get; set; }
        public string? ReleasedBy { get; set; }

        /// <summary>Jede nicht prüfbare Datei deckt eine Ausnahme; steht nur fest, wenn <see cref="NeedsException"/> gilt.</summary>
        public bool Excepted { get; set; }

        private bool IsOut => EnumText.Parse<ShipmentState>(State) is ShipmentState.Available or ShipmentState.Collected;

        /// <summary>Es ist herausgegeben, und etwas darin ließ sich nicht prüfen.</summary>
        public bool NeedsException => IsOut && Worst == (int)IctBaden.Inspection.Verdict.Unchecked;

        private ReleaseForm? Release => !IsOut ? null
            : ReleasedAs is null || Worst is null || Unjudged > 0 ? ReleaseForm.Outdated
            : ReleaseForms.Of(EnumText.Parse<DecisionKind>(ReleasedAs), PrincipalRef.FromColumn(ReleasedBy)!.Kind == ActorKind.System, Excepted, (Verdict)Worst.Value);

        public ShipmentSummary ToSummary(IAccess access) => new()
        {
            Id = Id, Number = ShipmentStore.NumberText(Number), RouteId = RouteId, RouteName = RouteName, From = EnumText.Parse<Side>(FromSide), To = EnumText.Parse<Side>(ToSide), Sender = PrincipalRef.FromColumn(Sender)!,
            Own = SenderId == access.Actor.Id, Subject = Subject, Purpose = Purpose, State = EnumText.Parse<ShipmentState>(State), StateReason = WindfangJson.Read<ShipmentReason>(StateReason), StateSince = StateSince, CreatedAt = CreatedAt,
            SubmittedAt = SubmittedAt, ExpiresAt = ExpiresAt, EraseAt = EraseAt, FileCount = FileCount, Size = Size, Verdict = Worst is { } worst && FileCount > 0 && (Unjudged == 0 || (Verdict)worst == IctBaden.Inspection.Verdict.Blocked) ? (Verdict)worst : null, Release = Release, Version = Version,
        };
    }
}
