// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Package;
using Windfang.Core.Reports;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;

namespace Windfang.Tests.Fakes;

/// <summary>
/// Nachbauten der fachlichen Module im Speicher. Ein Test meldet die an, die er braucht, und lässt sein eigenes Modul echt:
/// <c>WindfangFixture.StartAsync(services: s =&gt; s.AddFakeRoutes().AddFakeVault())</c>. Sie halten sich an die Verträge, auch an Übergänge und Scheine, prüfen aber nur das Nötigste.
/// Eine angemeldete Nachbildung geht dem echten Dienst vor.
/// </summary>
public static class FakeModules
{
    /// <summary>Alle Nachbauten zusammen: Eine Sendung kommt damit vom Abgeben bis zum Abholen.</summary>
    public static IServiceCollection AddFakeModules(this IServiceCollection services) =>
        services.AddFakeRoutes().AddFakeVault().AddFakeShipments().AddFakeInspections().AddFakeApprovals().AddFakePackages().AddFakeEvidence();

    /// <summary>
    /// Nachbauten nur für Module, deren echte Dienste es noch nicht gibt. <see cref="WindfangFixture"/> ruft das bei jedem Start: Endpunkte eines fertigen Moduls antworten so auch, bevor seine
    /// Nachbarn da sind. Sind alle Module echt, geschieht nichts.
    /// </summary>
    public static IServiceCollection AddMissingModules(this IServiceCollection services)
    {
        bool Lacks<T>() => services.All(s => s.ServiceType != typeof(T));
        if (Lacks<IRoutes>()) services.AddFakeRoutes();
        if (Lacks<IVault>()) services.AddFakeVault();
        if (Lacks<IShipments>()) services.AddFakeShipments();
        if (Lacks<IInspections>()) services.AddFakeInspections();
        return services;
    }

    /// <summary>Strecken.</summary>
    public static IServiceCollection AddFakeRoutes(this IServiceCollection services) => services.AddSingleton<FakeRoutes>().AddSingleton<IRoutes>(s => s.GetRequiredService<FakeRoutes>());

    /// <summary>Tresor.</summary>
    public static IServiceCollection AddFakeVault(this IServiceCollection services) => services.AddSingleton<FakeVault>().AddSingleton<IVault>(s => s.GetRequiredService<FakeVault>());

    /// <summary>Sendungen, ihre Zustände und Abholungen.</summary>
    public static IServiceCollection AddFakeShipments(this IServiceCollection services) => services.AddSingleton<FakeShipments>().AddSingleton<IShipments>(s => s.GetRequiredService<FakeShipments>())
        .AddSingleton<IShipmentFlow>(s => s.GetRequiredService<FakeShipments>()).AddSingleton<IPickups>(s => s.GetRequiredService<FakeShipments>());

    /// <summary>Prüfung mit vorgegebenen Urteilen.</summary>
    public static IServiceCollection AddFakeInspections(this IServiceCollection services) => services.AddSingleton<FakeInspections>().AddSingleton<IInspections>(s => s.GetRequiredService<FakeInspections>());

    /// <summary>Entscheidungen und Freigabestelle.</summary>
    public static IServiceCollection AddFakeApprovals(this IServiceCollection services) =>
        services.AddSingleton<FakeApprovals>().AddSingleton<IApprovals>(s => s.GetRequiredService<FakeApprovals>()).AddSingleton<IReleaseGate>(s => s.GetRequiredService<FakeApprovals>());

    /// <summary>Pakete ohne Signatur.</summary>
    public static IServiceCollection AddFakePackages(this IServiceCollection services) => services.AddSingleton<IPackages, FakePackages>();

    /// <summary>Nachweis aus den anderen Nachbauten.</summary>
    public static IServiceCollection AddFakeEvidence(this IServiceCollection services) => services.AddSingleton<IEvidence, FakeEvidence>();
}

/// <summary>Strecken im Speicher. Eine Zeile in <c>routes</c> gibt es trotzdem, weil daraus die Rechte von Angemeldeten folgen.</summary>
public sealed class FakeRoutes : IRoutes
{
    private readonly Dictionary<string, RouteInfo> _routes = new(StringComparer.Ordinal);

    /// <summary>Eigene Dateitypen.</summary>
    public List<CustomFileType> FileTypes { get; } = [];

    /// <summary>Legt eine Strecke vom Büro in die Anlage an, mit den üblichen Rechten der mitgelieferten Rollen; <paramref name="change"/> passt sie an.</summary>
    public async Task<RouteInfo> AddAsync(WindfangFixture server, string name = "Rezepte", Func<RouteInfo, RouteInfo>? change = null)
    {
        var route = new RouteInfo { Id = "", Name = name, From = Side.Office, To = Side.Plant, State = RouteState.Active };
        route = change?.Invoke(route) ?? route;
        route = route with { Id = await server.CreateRouteAsync(route.Name, route.From, route.OfficeDecides) };
        foreach (var (role, rights) in RouteRights.Suggested) await server.GrantAsync(route.Id, await server.BuiltInRoleAsync(role), [.. rights]);
        lock (_routes) _routes[route.Id] = route;
        return route;
    }

    /// <summary>Ändert eine Strecke; Seiten und <c>OfficeDecides</c> bleiben, wie sie angelegt sind.</summary>
    public void Change(string id, Func<RouteInfo, RouteInfo> change)
    {
        lock (_routes) _routes[id] = change(_routes[id]);
    }

    public Task<RouteInfo?> GetAsync(DbSession session, string routeId)
    {
        lock (_routes) return Task.FromResult(_routes.GetValueOrDefault(routeId));
    }

    public async Task<RouteInfo> RequireAsync(DbSession session, IAccess access, string routeId, RouteRight right)
    {
        var route = await GetAsync(session, routeId);
        if (route is null || !Enum.GetValues<RouteRight>().Any(r => access.HasOnRoute(routeId, r))) throw CommonErrors.NotFound.Error();
        return access.HasOnRoute(routeId, right) ? route : throw CommonErrors.Forbidden.With(("permission", "route." + EnumText.Of(right)));
    }

    public Task<IReadOnlyList<RouteInfo>> ForAsync(IAccess access, RouteRight right, CancellationToken ct = default)
    {
        lock (_routes) return Task.FromResult<IReadOnlyList<RouteInfo>>([.. _routes.Values.Where(r => r.State is RouteState.Active or RouteState.Paused && access.HasOnRoute(r.Id, right)).OrderBy(r => r.Name, StringComparer.Ordinal)]);
    }

    public Task<IReadOnlyList<CustomFileType>> FileTypesAsync(DbSession session) => Task.FromResult<IReadOnlyList<CustomFileType>>([.. FileTypes]);
}

/// <summary>Tresor im Speicher, unverschlüsselt.</summary>
public sealed class FakeVault(TimeProvider time) : IVault
{
    private readonly Dictionary<string, (VaultBlob Blob, MemoryStream Content)> _blobs = new(StringComparer.Ordinal);

    /// <summary>Freier Platz; was darüber hinausgeht, weist er ab.</summary>
    public long FreeBytes { get; set; } = long.MaxValue / 2;

    /// <summary>Legt einen fertigen Inhalt ab.</summary>
    public VaultBlob Store(byte[] content)
    {
        var blob = new VaultBlob(Ids.New(), BlobState.Sealed, content.Length, content.Length, Sha(content));
        lock (_blobs) _blobs[blob.Id] = (blob, new MemoryStream(content));
        return blob;
    }

    public async Task<VaultBlob> BeginAsync(DbTx tx, PrincipalRef owner, long size)
    {
        await Task.CompletedTask; // Fehler kommen wie beim echten Dienst aus der Aufgabe, nicht schon aus dem Aufruf
        lock (_blobs)
        {
            var announced = _blobs.Values.Where(b => b.Blob.State == BlobState.Uploading).Sum(b => b.Blob.Size - b.Blob.Received);
            if (size + announced > FreeBytes) throw VaultErrors.DiskFull.With(("needed", (size >> 20) + 1), ("free", (FreeBytes - announced) >> 20), ("reserve", 0));
            var blob = new VaultBlob(Ids.New(), BlobState.Uploading, size, 0, null);
            _blobs[blob.Id] = (blob, new MemoryStream());
            return blob;
        }
    }

    public Task<VaultBlob?> GetAsync(DbSession session, string blobId)
    {
        lock (_blobs) return Task.FromResult(_blobs.TryGetValue(blobId, out var found) ? found.Blob : null);
    }

    public Task<VaultBlob> AppendAsync(string blobId, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default) => Change(blobId, (blob, content) =>
    {
        if (blob.State != BlobState.Uploading || offset != blob.Received) throw VaultErrors.OffsetMismatch.With(("expected", blob.Received));
        if (blob.Received + chunk.Length > blob.Size) throw VaultErrors.TooMuch.With(("size", blob.Size));
        if (Sha(chunk.Span) != sha256) throw VaultErrors.ChunkCorrupt.Error();
        content.Position = content.Length;
        content.Write(chunk.Span);
        return blob with { Received = content.Length };
    });

    public Task<VaultBlob> SealAsync(string blobId, CancellationToken ct = default) => Change(blobId, (blob, content) => blob switch
    {
        { State: BlobState.Sealed } => blob,
        { State: BlobState.Erased } => throw VaultErrors.Erased.Error(),
        _ when blob.Received < blob.Size => throw VaultErrors.Incomplete.With(("received", blob.Received), ("size", blob.Size)),
        _ => blob with { State = BlobState.Sealed, Sha256 = Sha(content.ToArray()) },
    });

    public async Task<IVaultContent> OpenForInspectionAsync(string blobId, CancellationToken ct = default) => await Task.FromResult(Open(blobId));

    public async Task<IVaultContent> OpenForPickupAsync(ReleaseTicket ticket, string fileId, CancellationToken ct = default)
    {
        await Task.CompletedTask;
        return ticket.IsValid(time.GetUtcNow()) && ticket.Files.FirstOrDefault(f => f.FileId == fileId) is { } file ? Open(file.BlobId) : throw ApprovalErrors.NotReleased.With(("reason", "ticket"));
    }

    public Task EraseAsync(DbTx tx, string blobId) => Change(blobId, (blob, content) =>
    {
        content.SetLength(0);
        return blob with { State = BlobState.Erased };
    });

    public Task<bool> IsReadyAsync(DbSession session) => Task.FromResult(true);

    public Task<VaultSpace> SpaceAsync(CancellationToken ct = default)
    {
        lock (_blobs) return Task.FromResult(new VaultSpace(FreeBytes, _blobs.Values.Where(b => b.Blob.State == BlobState.Uploading).Sum(b => b.Blob.Size - b.Blob.Received), _blobs.Values.Sum(b => b.Content.Length)));
    }

    internal static string Sha(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content));

    private async Task<VaultBlob> Change(string id, Func<VaultBlob, MemoryStream, VaultBlob> change)
    {
        await Task.CompletedTask;
        lock (_blobs)
        {
            if (!_blobs.TryGetValue(id, out var found)) throw CommonErrors.NotFound.Error();
            var next = change(found.Blob, found.Content);
            _blobs[id] = (next, found.Content);
            return next;
        }
    }

    private IVaultContent Open(string id)
    {
        lock (_blobs) return _blobs.TryGetValue(id, out var found) && found.Blob.State == BlobState.Sealed ? new Content(found.Content.ToArray()) : throw VaultErrors.Erased.Error();
    }

    private sealed class Content(byte[] bytes) : IVaultContent
    {
        public long Length => bytes.Length;

        public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
        {
            var count = (int)Math.Min(buffer.Length, Math.Max(0, bytes.Length - offset));
            bytes.AsMemory((int)Math.Min(offset, bytes.Length), count).CopyTo(buffer);
            return ValueTask.FromResult(count);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>Sendungen im Speicher, mit denselben Übergängen wie echte.</summary>
public sealed class FakeShipments(IServiceProvider services, TimeProvider time) : IShipments, IShipmentFlow, IPickups
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ShipmentInfo> _shipments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ShipmentFileInfo>> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<ShipmentEvent>> _events = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakePickup> _pickups = new(StringComparer.Ordinal);
    private int _number = 2040;

    /// <summary>Alle Abholungen.</summary>
    public IReadOnlyList<FakePickup> Pickups
    {
        get
        {
            lock (_lock) return [.. _pickups.Values];
        }
    }

    /// <summary>Alle Sendungen.</summary>
    public IReadOnlyList<ShipmentInfo> All
    {
        get
        {
            lock (_lock) return [.. _shipments.Values];
        }
    }

    /// <summary>Legt eine Sendung unmittelbar in einem Zustand an, ohne Prüfung und Rechte; Inhalte kommen in den angemeldeten Tresor.</summary>
    public ShipmentInfo Put(string routeId, ShipmentState state, PrincipalRef sender, params (string Name, byte[] Content)[] files)
    {
        var now = time.GetUtcNow();
        var id = Ids.New();
        var shipment = new ShipmentInfo { Id = id, Number = Number(), RouteId = routeId, Sender = sender, Subject = "Rezepte", Purpose = "Umstellung der Linie", State = state, StateSince = now, Version = 1 };
        var stored = files.Select((f, i) => FileOf(id, i + 1, f.Name, f.Content.Length) with { BlobId = services.GetService<FakeVault>()?.Store(f.Content).Id ?? Ids.New(), Sha256 = FakeVault.Sha(f.Content), Verdict = Verdict.Allowed }).ToList();
        if (state != ShipmentState.Draft) shipment = shipment with { SubmittedAt = now, ManifestSha256 = ShipmentManifest.Sha256(shipment, stored), ExpiresAt = state == ShipmentState.Available ? now.AddDays(14) : null };
        lock (_lock) (_shipments[id], _files[id], _events[id]) = (shipment, stored, []);
        return shipment;
    }

    /// <summary>Ändert eine Sendung an allen Regeln vorbei, z. B. ihre Frist.</summary>
    public void Change(string id, Func<ShipmentInfo, ShipmentInfo> change)
    {
        lock (_lock) _shipments[id] = change(_shipments[id]);
    }

    public Task<ShipmentInfo?> GetAsync(DbSession session, string shipmentId)
    {
        lock (_lock) return Task.FromResult(_shipments.GetValueOrDefault(shipmentId));
    }

    public async Task<ShipmentInfo> RequireAsync(DbSession session, IAccess access, string shipmentId)
    {
        var shipment = await GetAsync(session, shipmentId);
        bool Has(RouteRight right) => access.HasOnRoute(shipment!.RouteId, right);
        return shipment is not null && ((shipment.Sender.Id == access.Actor.Id && Has(RouteRight.Send)) || Has(RouteRight.View) || Has(RouteRight.Approve) || Has(RouteRight.Inspect) || Has(RouteRight.Emergency)
            || (Has(RouteRight.Collect) && shipment.State is ShipmentState.Available or ShipmentState.Collected)) ? shipment : throw CommonErrors.NotFound.Error();
    }

    public Task<IReadOnlyList<ShipmentFileInfo>> FilesAsync(DbSession session, string shipmentId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<ShipmentFileInfo>>([.. _files.GetValueOrDefault(shipmentId) ?? []]);
    }

    public Task<IReadOnlyList<ShipmentEvent>> EventsAsync(DbSession session, string shipmentId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<ShipmentEvent>>([.. _events.GetValueOrDefault(shipmentId) ?? []]);
    }

    public async Task<ShipmentInfo> CreateAsync(IAccess access, ShipmentDraft input, CancellationToken ct = default)
    {
        var validation = new Validation();
        var (subject, purpose) = (validation.Required("subject", input.Subject), validation.Required("purpose", input.Purpose, 2000));
        validation.ThrowIfInvalid();
        var route = await Db.ReadAsync(r => services.GetRequiredService<IRoutes>().RequireAsync(r, access, input.RouteId ?? "", RouteRight.Send), ct);
        if (route.State != RouteState.Active) throw RoutesErrors.NotActive.Error();
        var shipment = new ShipmentInfo { Id = Ids.New(), Number = Number(), RouteId = route.Id, Sender = access.Actor.ToRef(), Subject = subject, Purpose = purpose, State = ShipmentState.Draft, StateSince = time.GetUtcNow(), Version = 1 };
        lock (_lock) (_shipments[shipment.Id], _files[shipment.Id], _events[shipment.Id]) = (shipment, [], []);
        return shipment;
    }

    public async Task<ShipmentFileInfo> AddFileAsync(IAccess access, string shipmentId, ShipmentFileInput input, CancellationToken ct = default)
    {
        await OwnDraftAsync(access, shipmentId, ct);
        var blob = await Db.WriteAsync(tx => Vault.BeginAsync(tx, access.Actor.ToRef(), input.Size ?? 0), ct);
        lock (_lock)
        {
            var file = FileOf(shipmentId, _files[shipmentId].Count + 1, input.Name ?? "", input.Size ?? 0) with { BlobId = blob.Id, VendorSha256 = input.VendorSha256 };
            _files[shipmentId].Add(file);
            return file;
        }
    }

    public async Task<VaultBlob> AppendAsync(IAccess access, string shipmentId, int position, long offset, ReadOnlyMemory<byte> chunk, string sha256, CancellationToken ct = default)
    {
        await OwnDraftAsync(access, shipmentId, ct);
        ShipmentFileInfo file;
        lock (_lock) file = _files[shipmentId].FirstOrDefault(f => f.Position == position) ?? throw CommonErrors.NotFound.Error();
        var blob = await Vault.AppendAsync(file.BlobId, offset, chunk, sha256, ct);
        if (blob.Received < blob.Size) return blob;
        blob = await Vault.SealAsync(file.BlobId, ct);
        lock (_lock) _files[shipmentId][position - 1] = file with { Sha256 = blob.Sha256 };
        return blob;
    }

    public async Task<ShipmentInfo> SubmitAsync(IAccess access, string shipmentId, CancellationToken ct = default)
    {
        await OwnDraftAsync(access, shipmentId, ct);
        lock (_lock)
        {
            var files = _files[shipmentId];
            if (files.Count == 0) throw ShipmentsErrors.Empty.Error();
            if (files.Count(f => f.Sha256 is null) is > 0 and var open) throw ShipmentsErrors.UploadPending.With(("count", open));
            _shipments[shipmentId] = _shipments[shipmentId] with { ManifestSha256 = ShipmentManifest.Sha256(_shipments[shipmentId], files), SubmittedAt = time.GetUtcNow() };
        }
        return await Db.WriteAsync(async tx =>
        {
            await MoveAsync(tx, shipmentId, ShipmentState.Draft, ShipmentState.Checking, access.Actor);
            if (services.GetService<IInspections>() is { } inspections) await inspections.EnqueueAsync(tx, shipmentId, InspectionCause.Submitted);
            return (await GetAsync(tx, shipmentId))!;
        }, ct);
    }

    public Task<ShipmentInfo> RecallAsync(IAccess access, string shipmentId, string? comment, CancellationToken ct = default) => Db.WriteAsync(async tx =>
    {
        var shipment = await RequireAsync(tx, access, shipmentId);
        if (shipment.Sender.Id != access.Actor.Id && !access.HasOnRoute(shipment.RouteId, RouteRight.Approve)) throw CommonErrors.Forbidden.With(("permission", "route.approve"));
        return await MoveAsync(tx, shipmentId, shipment.State, ShipmentState.Recalled, access.Actor, new ShipmentReason("shipments.reason.recalled") { Comment = comment });
    }, ct);

    public async Task<ShipmentInfo> MoveAsync(DbTx tx, string shipmentId, ShipmentState from, ShipmentState to, Actor actor, ShipmentReason? reason = null)
    {
        await Task.CompletedTask;
        lock (_lock)
        {
            var shipment = _shipments.GetValueOrDefault(shipmentId) ?? throw CommonErrors.NotFound.Error();
            if (shipment.State != from || !ShipmentTransitions.Allows(from, to)) throw ShipmentsErrors.State.With(("state", EnumText.Of(shipment.State)));
            var now = time.GetUtcNow();
            _shipments[shipmentId] = shipment with { State = to, StateReason = reason, StateSince = now, ExpiresAt = to == ShipmentState.Available ? now.AddDays(14) : shipment.ExpiresAt, Version = shipment.Version + 1 };
            _events[shipmentId].Add(new ShipmentEvent(now, actor.ToRef(), EnumText.Of(to), new Dictionary<string, object?>()));
            return _shipments[shipmentId];
        }
    }

    public Task NoteAsync(DbTx tx, string shipmentId, Actor actor, string kind, IReadOnlyDictionary<string, object?>? args = null)
    {
        lock (_lock) _events[shipmentId].Add(new ShipmentEvent(time.GetUtcNow(), actor.ToRef(), kind, args ?? new Dictionary<string, object?>()));
        return Task.CompletedTask;
    }

    public Task SetResultAsync(DbTx tx, string fileId, string? typeId, Verdict verdict)
    {
        lock (_lock)
        {
            foreach (var (shipmentId, files) in _files)
            {
                var index = files.FindIndex(f => f.Id == fileId);
                if (index < 0) continue;
                files[index] = files[index] with { TypeId = typeId, Verdict = verdict };
                _shipments[shipmentId] = _shipments[shipmentId] with { Version = _shipments[shipmentId].Version + 1 };
            }
        }
        return Task.CompletedTask;
    }

    public Task<string> BeginAsync(DbTx tx, ReleaseTicket ticket, PickupForm form)
    {
        var pickup = new FakePickup(Ids.New(), ticket, form, new Dictionary<string, (long, bool, bool)>());
        lock (_lock) _pickups[pickup.Id] = pickup;
        return Task.FromResult(pickup.Id);
    }

    public Task RequireOngoingAsync(string pickupId, CancellationToken ct = default) => Task.CompletedTask;

    public async Task ServedAsync(string pickupId, string fileId, long bytes, bool complete, CancellationToken ct = default)
    {
        FakePickup pickup;
        bool all;
        lock (_lock)
        {
            pickup = _pickups[pickupId];
            pickup.Files[fileId] = (bytes, complete, false);
            all = pickup.Ticket.Files.All(f => pickup.Files.TryGetValue(f.FileId, out var served) && served.Complete);
        }
        await Db.WriteAsync(async tx =>
        {
            if (all && (await GetAsync(tx, pickup.Ticket.ShipmentId))!.State == ShipmentState.Available) await MoveAsync(tx, pickup.Ticket.ShipmentId, ShipmentState.Available, ShipmentState.Collected, pickup.Ticket.Actor);
        }, ct);
    }

    public async Task ConfirmAsync(IAccess access, string pickupId, string fileId, string sha256, CancellationToken ct = default)
    {
        await Task.CompletedTask;
        lock (_lock)
        {
            if (!_pickups.TryGetValue(pickupId, out var pickup) || pickup.Ticket.Actor.Id != access.Actor.Id || !pickup.Files.TryGetValue(fileId, out var served)) throw CommonErrors.NotFound.Error();
            if (pickup.Ticket.Files.First(f => f.FileId == fileId).Sha256 != sha256) throw ShipmentsErrors.ConfirmMismatch.Error();
            pickup.Files[fileId] = served with { Confirmed = true };
        }
    }

    private Db Db => services.GetRequiredService<Db>();

    private IVault Vault => services.GetRequiredService<IVault>();

    private string Number() => $"W-{Interlocked.Increment(ref _number)}";

    private static ShipmentFileInfo FileOf(string shipmentId, int position, string name, long size) => new() { Id = Ids.New(), ShipmentId = shipmentId, Position = position, BlobId = "", Name = name, Size = size };

    private async Task OwnDraftAsync(IAccess access, string shipmentId, CancellationToken ct)
    {
        var shipment = await Db.ReadAsync(r => RequireAsync(r, access, shipmentId), ct);
        if (shipment.Sender.Id != access.Actor.Id) throw CommonErrors.NotFound.Error();
        if (shipment.State != ShipmentState.Draft) throw ShipmentsErrors.Frozen.Error();
    }
}

/// <summary>Abholung im Speicher: je Datei gesendete Bytes, vollständig, bestätigt.</summary>
public sealed record FakePickup(string Id, ReleaseTicket Ticket, PickupForm Form, Dictionary<string, (long Bytes, bool Complete, bool Confirmed)> Files);

/// <summary>Prüfung, die sofort in derselben Transaktion fertig ist. Das Urteil gibt <see cref="Judge"/> vor.</summary>
public sealed class FakeInspections(IServiceProvider services, TimeProvider time) : IInspections
{
    private readonly Dictionary<string, List<InspectionInfo>> _runs = new(StringComparer.Ordinal);

    /// <summary>Urteil je Datei; Vorgabe: alles erlaubt.</summary>
    public Func<ShipmentFileInfo, Verdict> Judge { get; set; } = _ => Verdict.Allowed;

    /// <summary>Hält Sendungen technisch an, als wäre kein Scanner da.</summary>
    public bool ScannerMissing { get; set; }

    /// <summary>Antwort von <see cref="IsCurrentAsync"/> für geprüfte Sendungen; <c>false</c> steht für neue Signaturen.</summary>
    public bool Current { get; set; } = true;

    /// <summary>Bearbeitet Eingereihtes nicht; die Sendung bleibt in Prüfung.</summary>
    public bool Paused { get; set; }

    /// <summary>Eingereihte Sendungen mit ihrem Anlass.</summary>
    public List<(string ShipmentId, InspectionCause Cause)> Enqueued { get; } = [];

    public async Task EnqueueAsync(DbTx tx, string shipmentId, InspectionCause cause)
    {
        Enqueued.Add((shipmentId, cause));
        if (Paused) return;
        var (shipments, flow, server) = (services.GetRequiredService<IShipments>(), services.GetRequiredService<IShipmentFlow>(), Actor.System());
        var runs = _runs.TryGetValue(shipmentId, out var known) ? known : _runs[shipmentId] = [];
        var worst = Verdict.Allowed;
        foreach (var file in await shipments.FilesAsync(tx, shipmentId))
        {
            var verdict = ScannerMissing ? Verdict.Unchecked : Judge(file);
            if (verdict > worst) worst = verdict;
            if (!ScannerMissing) await flow.SetResultAsync(tx, file.Id, "test", verdict);
            var now = time.GetUtcNow();
            runs.Insert(0, new InspectionInfo
            {
                Id = Ids.New(), FileId = file.Id, Run = runs.Count(r => r.FileId == file.Id) + 1, Cause = cause, State = ScannerMissing ? InspectionState.Failed : InspectionState.Done, Verdict = verdict, StartedAt = now, FinishedAt = now,
                Report = new InspectionReport(verdict, "test", [], !ScannerMissing, "test"), Scans = [new ScanInfo("test", "Testscanner", ScannerMissing ? ScanOutcome.Unchecked : ScanOutcome.Clean, null, ScannerMissing ? "scanner.unavailable" : null, "1", now)],
            });
        }
        var state = (await shipments.GetAsync(tx, shipmentId))!.State;
        // Neue Signaturen: Der Zustand bleibt, außer die Freigabe trägt nicht mehr
        if (state == ShipmentState.Available && !ScannerMissing && worst <= Verdict.Notice && services.GetService<IApprovals>() is { } approval) await approval.InspectedAsync(tx, shipmentId);
        if (state != ShipmentState.Checking) return;
        var (next, reason) = worst switch
        {
            _ when ScannerMissing => (ShipmentState.Held, new ShipmentReason("inspection.reason.noScanner") { Hold = HoldKind.Technical }),
            Verdict.Blocked => (ShipmentState.Rejected, new ShipmentReason("shipments.reason.blocked")),
            Verdict.Unchecked => (ShipmentState.Held, new ShipmentReason("shipments.reason.unchecked") { Hold = HoldKind.Content }),
            _ => (ShipmentState.AwaitingApproval, (ShipmentReason?)null),
        };
        await flow.MoveAsync(tx, shipmentId, ShipmentState.Checking, next, server, reason);
        if (next == ShipmentState.AwaitingApproval && services.GetService<IApprovals>() is { } approvals) await approvals.InspectedAsync(tx, shipmentId);
    }

    public Task RenewAsync(DbTx tx, string shipmentId) => EnqueueAsync(tx, shipmentId, InspectionCause.NewSignatures);

    public async Task<bool> IsCurrentAsync(DbSession session, string shipmentId) =>
        Current && (await services.GetRequiredService<IShipments>().FilesAsync(session, shipmentId)).All(f => f.Verdict is not (null or Verdict.Blocked));

    public Task<IReadOnlyList<InspectionInfo>> RunsAsync(DbSession session, string shipmentId) => Task.FromResult<IReadOnlyList<InspectionInfo>>([.. _runs.GetValueOrDefault(shipmentId) ?? []]);

    public Task<IReadOnlyList<ScannerInfo>> ScannersAsync(DbSession session) => Task.FromResult<IReadOnlyList<ScannerInfo>>(
        [new ScannerInfo { Id = "test", Name = "Testscanner", Kind = ScannerKind.Demo, Required = true, Enabled = true, Ready = !ScannerMissing, Reason = ScannerMissing ? "scanner.unavailable" : null, SignaturesAt = time.GetUtcNow(), CheckedAt = time.GetUtcNow() }]);

    public Task<bool> IsReadyAsync(DbSession session) => Task.FromResult(!ScannerMissing);
}

/// <summary>Entscheidungen und Freigabestelle im Speicher.</summary>
public sealed class FakeApprovals(IServiceProvider services, TimeProvider time) : IApprovals, IReleaseGate
{
    private readonly Dictionary<string, List<DecisionInfo>> _decisions = new(StringComparer.Ordinal);

    /// <summary>Gibt eine wartende Sendung frei, ohne Rechte zu prüfen.</summary>
    public Task ApproveAsync(string shipmentId, Actor person, DecisionKind kind = DecisionKind.Approved) => services.GetRequiredService<Db>().WriteAsync(async tx =>
    {
        await DecideAsync(tx, shipmentId, person, kind);
        await services.GetRequiredService<IShipmentFlow>().MoveAsync(tx, shipmentId, ShipmentState.AwaitingApproval, ShipmentState.Available, person);
    });

    public async Task InspectedAsync(DbTx tx, string shipmentId)
    {
        var shipments = services.GetRequiredService<IShipments>();
        var shipment = (await shipments.GetAsync(tx, shipmentId))!;
        if (shipment.State != ShipmentState.AwaitingApproval) return;
        var route = await services.GetRequiredService<IRoutes>().GetAsync(tx, shipment.RouteId);
        if (route?.Approval != RouteApproval.WhenNotice || (await shipments.FilesAsync(tx, shipmentId)).Any(f => f.Verdict != Verdict.Allowed)) return;
        await DecideAsync(tx, shipmentId, Actor.System(), DecisionKind.Approved);
        await services.GetRequiredService<IShipmentFlow>().MoveAsync(tx, shipmentId, ShipmentState.AwaitingApproval, ShipmentState.Available, Actor.System());
    }

    /// <summary>Hier gilt eine Freigabe, bis der Zustand etwas anderes sagt.</summary>
    public Task<bool> IsReleasedAsync(DbSession session, string shipmentId) => Task.FromResult(true);

    /// <summary>Hier entscheidet nie jemand über nicht Prüfbares.</summary>
    public async Task<bool> IsExceptedAsync(DbSession session, string shipmentId) => (await services.GetRequiredService<IShipments>().FilesAsync(session, shipmentId)).All(f => f.Verdict != Verdict.Unchecked);

    public Task<IReadOnlyList<DecisionInfo>> DecisionsAsync(DbSession session, string shipmentId) => Task.FromResult<IReadOnlyList<DecisionInfo>>([.. _decisions.GetValueOrDefault(shipmentId) ?? []]);

    public async Task<DecisionOptions> OptionsAsync(DbSession session, IAccess access, string shipmentId)
    {
        var shipment = await services.GetRequiredService<IShipments>().GetAsync(session, shipmentId) ?? throw CommonErrors.NotFound.Error();
        bool Has(RouteRight right) => access.HasOnRoute(shipment.RouteId, right);
        var waiting = shipment.State == ShipmentState.AwaitingApproval;
        var own = shipment.Sender.Id == access.Actor.Id;
        return new DecisionOptions(waiting && Has(RouteRight.Approve) && !own, waiting && Has(RouteRight.Approve), false, false, false, false, own ? ApprovalErrors.OwnShipment.Key : null);
    }

    public async Task<ReleaseResult> CheckAsync(DbSession session, IAccess access, string shipmentId)
    {
        var shipments = services.GetRequiredService<IShipments>();
        var shipment = await shipments.GetAsync(session, shipmentId);
        if (shipment is null || access.Side is not { } side || !access.HasOnRoute(shipment.RouteId, RouteRight.Collect)) return ReleaseResult.Refused(ReleaseRefusal.NotFound);
        if (shipment.State is not (ShipmentState.Available or ShipmentState.Collected)) return ReleaseResult.Refused(ReleaseRefusal.NotAvailable);
        if (shipment.ExpiresAt <= time.GetUtcNow()) return ReleaseResult.Refused(ReleaseRefusal.Expired);
        if ((await DecisionsAsync(session, shipmentId)).All(d => d.ManifestSha256 != shipment.ManifestSha256 || d.Kind is not (DecisionKind.Approved or DecisionKind.Emergency))) return ReleaseResult.Refused(ReleaseRefusal.NotApproved);
        if (services.GetService<IInspections>() is { } inspections && !await inspections.IsCurrentAsync(session, shipmentId)) return ReleaseResult.Refused(ReleaseRefusal.Outdated);
        var files = await shipments.FilesAsync(session, shipmentId);
        return ReleaseResult.Released(TicketFor(shipment, files, access.Actor, side, time.GetUtcNow()));
    }

    /// <summary>Schein für Tests, die nur etwas abholen wollen.</summary>
    public static ReleaseTicket TicketFor(ShipmentInfo shipment, IReadOnlyList<ShipmentFileInfo> files, Actor actor, Side side, DateTimeOffset at) =>
        new(shipment.Id, shipment.Number, shipment.ManifestSha256!, actor, side, [.. files.Select(f => new ReleasedFile(f.Id, f.Position, f.BlobId, f.Name, f.Size, f.Sha256!))], at);

    private async Task DecideAsync(DbTx tx, string shipmentId, Actor person, DecisionKind kind)
    {
        var shipment = (await services.GetRequiredService<IShipments>().GetAsync(tx, shipmentId))!;
        var list = _decisions.TryGetValue(shipmentId, out var known) ? known : _decisions[shipmentId] = [];
        list.Add(new DecisionInfo { Id = Ids.New(), At = time.GetUtcNow(), Person = person.ToRef(), Kind = kind, ManifestSha256 = shipment.ManifestSha256!, Side = Side.Plant, Own = person.Id is not null && person.Id == shipment.Sender.Id });
    }
}

/// <summary>Paket ohne Signatur: ein einfaches Tar der Dateien.</summary>
public sealed class FakePackages(IVault vault) : IPackages
{
    public async Task WriteAsync(ReleaseTicket ticket, Stream target, CancellationToken ct = default)
    {
        await using var tar = new System.Formats.Tar.TarWriter(target, leaveOpen: true);
        foreach (var file in ticket.Files)
        {
            await using var content = await vault.OpenForPickupAsync(ticket, file.FileId, ct);
            var bytes = new byte[content.Length];
            await content.ReadAsync(0, bytes, ct);
            await tar.WriteEntryAsync(new System.Formats.Tar.PaxTarEntry(System.Formats.Tar.TarEntryType.RegularFile, $"files/{file.Position}") { DataStream = new MemoryStream(bytes) }, ct);
        }
    }

    public async Task<long> SizeAsync(ReleaseTicket ticket, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await WriteAsync(ticket, buffer, ct);
        return buffer.Length;
    }

    public Task<PackageIdentity> IdentityAsync(CancellationToken ct = default) => Task.FromResult(new PackageIdentity("Test", "00000 11111 22222 33333 44444 55555 66666 77777", "", DateTimeOffset.UnixEpoch));
}

/// <summary>Nachweis aus den anderen Nachbauten.</summary>
public sealed class FakeEvidence(Db db, IShipments shipments, IRoutes routes, IInspections inspections, IApprovals approvals, FakeShipments all) : IEvidence
{
    public Task<ShipmentEvidence> ShipmentAsync(IAccess access, string shipmentId, CancellationToken ct = default) => db.ReadAsync(async r => await OfAsync(r, await shipments.RequireAsync(r, access, shipmentId)), ct);

    public async Task<EvidenceSummary> SummaryAsync(IAccess access, EvidencePeriod period, CancellationToken ct = default)
    {
        var found = new List<ShipmentEvidence>();
        await foreach (var item in PeriodAsync(access, period, ct)) found.Add(item);
        return new EvidenceSummary
        {
            Shipments = found.Count, Files = found.Sum(e => e.Files.Count), Bytes = found.Sum(e => e.Files.Sum(f => f.Size)), States = found.GroupBy(e => e.Shipment.State).ToDictionary(g => g.Key, g => g.Count()),
            Threats = found.Count(e => e.Inspections.Any(i => i.Scans.Any(s => s.Outcome == ScanOutcome.Infected))), Exceptions = found.Count(e => e.Decisions.Any(d => d.Kind == DecisionKind.Exception)),
            Emergencies = found.Count(e => e.Decisions.Any(d => d.Kind == DecisionKind.Emergency)), Unacknowledged = found.Count(e => e.Decisions.Any(d => d.Kind == DecisionKind.Emergency) && e.Decisions.All(d => d.Kind != DecisionKind.Acknowledged)),
        };
    }

    public async IAsyncEnumerable<ShipmentEvidence> PeriodAsync(IAccess access, EvidencePeriod period, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        access.Require(Permissions.ReportsView);
        foreach (var shipment in all.All.Where(s => s.SubmittedAt >= period.From && s.SubmittedAt < period.Until && (period.RouteId is null || s.RouteId == period.RouteId)).OrderBy(s => s.SubmittedAt)) yield return await db.ReadAsync(r => OfAsync(r, shipment), ct);
    }

    private async Task<ShipmentEvidence> OfAsync(DbSession session, ShipmentInfo shipment)
    {
        var route = (await routes.GetAsync(session, shipment.RouteId))!;
        return new ShipmentEvidence
        {
            Shipment = shipment, RouteName = route.Name, From = route.From, To = route.To, Files = await shipments.FilesAsync(session, shipment.Id), Inspections = await inspections.RunsAsync(session, shipment.Id),
            Decisions = await approvals.DecisionsAsync(session, shipment.Id), Excepted = await approvals.IsExceptedAsync(session, shipment.Id), Events = await shipments.EventsAsync(session, shipment.Id),
            Pickups = [.. all.Pickups.Where(p => p.Ticket.ShipmentId == shipment.Id).Select(p => new EvidencePickup(p.Ticket.IssuedAt, p.Ticket.Actor.ToRef(), p.Ticket.Actor.Address, p.Form, p.Ticket.Files.Count, p.Files.Values.Count(f => f.Complete), p.Files.Values.Count(f => f.Confirmed)))],
        };
    }
}

/// <summary>Prüf-Engine mit vorgegebenem Ergebnis; liest den Inhalt trotzdem ganz.</summary>
public sealed class FakeInspector : IFileInspector
{
    /// <summary>Befunde je Dateiname; Vorgabe: keine.</summary>
    public Func<string, IReadOnlyList<Finding>> Findings { get; set; } = _ => [];

    /// <summary>Geprüfte Namen mit den Regeln, die galten.</summary>
    public List<(string Name, InspectionPolicy Policy)> Seen { get; } = [];

    public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
    {
        lock (Seen) Seen.Add((fileName, policy));
        var buffer = new byte[64 * 1024];
        for (long offset = 0; await content.ReadAsync(offset, buffer, ct) is > 0 and var read; offset += read) ct.ThrowIfCancellationRequested();
        var findings = Findings(fileName);
        return new InspectionReport(findings.Select(f => f.Verdict).DefaultIfEmpty(Verdict.Allowed).Max(), "test", findings, true, "test-1");
    }
}

/// <summary>Prüf-Engine, die jede Datei festhält, bis der Test sie weiterlässt.</summary>
public sealed class GatedInspector : IFileInspector
{
    /// <summary>Begonnene Prüfungen in ihrer Reihenfolge.</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Seen { get; } = [];

    /// <summary>Diese Datei darf weiter; Vorgabe: jede.</summary>
    public Func<string, bool> IsOpen { get; set; } = _ => true;

    /// <summary>Befunde je Dateiname, festgestellt nach dem Warten; Vorgabe: keine.</summary>
    public Func<string, IReadOnlyList<Finding>> Findings { get; set; } = _ => [];

    /// <summary>Gibt den Inhalt vor dem Warten auch als ausgepacktes Stück an die Scanner.</summary>
    public bool Unpacks { get; set; }

    public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
    {
        if (Unpacks && unpacked is not null) await unpacked.ReceiveAsync(content, ct);
        Seen.Enqueue(fileName);
        while (!IsOpen(fileName)) await Task.Delay(10, ct);
        var findings = Findings(fileName);
        return new InspectionReport(findings.Select(f => f.Verdict).DefaultIfEmpty(Verdict.Allowed).Max(), "test", findings, true, "test-1");
    }
}

/// <summary>Virenscanner mit vorgegebenen Antworten.</summary>
public sealed class FakeScanner(string id = "test") : IScanner
{
    public string Id => id;

    public int Parallel { get; set; } = 2;

    public long? MaxBytes { get; set; }

    /// <summary>Zustand.</summary>
    public ScannerStatus Status { get; set; } = new(true, null, "1.0", DateTimeOffset.UtcNow, "1");

    /// <summary>Antwort auf eine Datei; Vorgabe: sauber. Darf warten, um einen langsamen Scanner nachzustellen.</summary>
    public Func<IInspectionSource, CancellationToken, Task<(ScanOutcome Outcome, string? Threat, string? Reason, bool Transient)>> Answer { get; set; } = (_, _) => Task.FromResult((ScanOutcome.Clean, (string?)null, (string?)null, false));

    /// <summary>Zahl der Scans.</summary>
    public int Scans;

    public Task<ScannerStatus> StatusAsync(CancellationToken ct) => Task.FromResult(Status);

    public async Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct)
    {
        Interlocked.Increment(ref Scans);
        if (!Status.Ready) return new ScanResult(ScanOutcome.Unchecked, null, Status.Reason ?? "scanner.unavailable", true, id, null, null, null, TimeSpan.Zero);
        var (outcome, threat, reason, transient) = await Answer(content, ct);
        return new ScanResult(outcome, threat, reason, transient, id, Status.EngineVersion, Status.SignaturesAt, Status.SignatureStamp, TimeSpan.Zero);
    }
}
