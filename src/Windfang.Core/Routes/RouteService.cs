// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Strecken einrichten und für andere Module nachschlagen.</summary>
internal sealed class RouteService(Db db, IRouteRights rights, IAuditLog audit, IEventHub events, Clock clock, IServiceProvider services) : IRoutes
{
    private const int MaxDescription = 1000, MaxTypes = 200, MaxCertificates = 50;

    /// <summary>Rechte, ohne die auf einer Strecke nichts ankommt.</summary>
    private static readonly RouteRight[] Needed = [RouteRight.Send, RouteRight.Approve, RouteRight.Collect];

    /// <summary>Zustände, in denen eine Sendung noch etwas vor sich hat. Entwürfe zählen nicht: Eine stillgelegte Strecke nimmt sie nicht mehr an.</summary>
    private const string OpenStates = "'checking', 'held', 'awaitingApproval', 'available'";

    // Erst beim Aufruf geholt: Die Prüfung braucht ihrerseits die Strecken
    private IInspections Inspections => services.GetRequiredService<IInspections>();

    // ---------- Für andere Module ----------

    public async Task<RouteInfo?> GetAsync(DbSession session, string routeId) => (await RowAsync(session, routeId))?.ToInfo();

    public async Task<RouteInfo> RequireAsync(DbSession session, IAccess access, string routeId, RouteRight right)
    {
        var route = Enum.GetValues<RouteRight>().Any(r => access.HasOnRoute(routeId, r)) ? await GetAsync(session, routeId) : null;
        if (route is null) throw CommonErrors.NotFound.Error();
        return access.HasOnRoute(routeId, right) ? route : throw CommonErrors.Forbidden.With(("permission", "route." + EnumText.Of(right)));
    }

    public Task<IReadOnlyList<RouteInfo>> ForAsync(IAccess access, RouteRight right, CancellationToken ct = default) => UsableAsync(access.RoutesWith(right), ct);

    public Task<IReadOnlyList<CustomFileType>> FileTypesAsync(DbSession session) => FileTypeRow.AllAsync(session);

    // ---------- Büro und Anlage ----------

    /// <summary>Strecken, an denen der Handelnde auf seiner Seite irgendetwas darf, mit dem, was dort gilt.</summary>
    public async Task<IReadOnlyList<MyRoute>> MineAsync(IAccess access, CancellationToken ct = default)
    {
        access.RequireSide(Side.Office, Side.Plant);
        var granted = Enum.GetValues<RouteRight>().SelectMany(right => access.RoutesWith(right).Select(id => (Id: id, Right: right))).ToLookup(g => g.Id, g => g.Right, StringComparer.Ordinal);
        var routes = await UsableAsync([.. granted.Select(g => g.Key)], ct);
        var custom = (await db.ReadAsync(FileTypeRow.AllAsync, ct)).ToDictionary(t => t.Id, StringComparer.Ordinal);
        return
        [
            .. routes.Select(r => new MyRoute
            {
                Id = r.Id, Name = r.Name, Description = r.Description, From = r.From, To = r.To, State = r.State, Rights = [.. granted[r.Id].Order()], AllowedTypes = [.. r.Policy.AllowedTypes.Select(Named).OfType<RouteFileType>()],
                AllowExecutables = r.Policy.AllowExecutables, AllowActiveContent = r.Policy.AllowActiveContent, MaxBytes = r.MaxBytes, Approval = r.Approval, OwnAllowed = r.OwnAllowed, AllowUnchecked = r.AllowUnchecked,
                EmergencyAllowed = r.EmergencyAllowed, AvailableDays = r.AvailableDays,
            }),
        ];

        RouteFileType? Named(string id) => custom.TryGetValue(id, out var own) ? new(id, own.Name, own.Extensions) : IctBaden.Inspection.Types.FileTypes.Find(id) is { } known ? new(id, null, known.Extensions) : null;
    }

    // ---------- Verwaltung ----------

    public async Task<IReadOnlyList<RouteItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesView);
        return await db.ReadAsync(async r => await ItemsAsync(r, await r.QueryAsync<RouteRow>("SELECT * FROM routes ORDER BY name_key, id")), ct);
    }

    public async Task<RouteItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesView);
        return await db.ReadAsync(r => ItemAsync(r, id), ct);
    }

    /// <summary>Vorschläge für den Assistenten.</summary>
    public async Task<RouteTemplate> TemplateAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        return await db.ReadAsync(async r =>
        {
            var roles = await r.QueryAsync<RoleRow>("SELECT r.id, r.name, r.built_in, r.name_customized, r.status, (SELECT COUNT(*) FROM security_role_members m WHERE m.role_id = r.id) AS member_count FROM security_roles r ORDER BY r.name_key, r.id");
            return new RouteTemplate(
            [
                .. roles.Select(x => new RouteRole
                {
                    RoleId = x.Id, Name = x.Name, NameKey = RoleNames.KeyOf(x.BuiltIn, x.NameCustomized), BuiltIn = x.BuiltIn, Status = x.Status, MemberCount = x.MemberCount,
                    Rights = x.BuiltIn is { } key ? RouteRights.Suggested.GetValueOrDefault(key) ?? [] : [],
                }),
            ], await Inspections.IsReadyAsync(r));
        }, ct);
    }

    public async Task<RouteItem> CreateAsync(IAccess access, RouteInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        return await db.WriteAsync(async tx =>
        {
            // Vor allem anderen: Wer Rechte an Strecken ändert, wartet hier auf andere, die es auch tun
            await rights.ChangedAsync(tx);
            var route = await ApplyAsync(tx, new RouteInfo { Id = Ids.New(), Name = "", From = Side.Office, To = Side.Plant, State = RouteState.Draft }, input);
            if (route.State is not (RouteState.Draft or RouteState.Active)) throw new Validation().Add("state", "common.unknownValue").ToException();
            await RequireFreeNameAsync(tx, route);
            if (route.State == RouteState.Active) await RequireScannerAsync(tx);
            await tx.ExecuteAsync(
                """
                INSERT INTO routes (id, name, name_key, description, from_side, to_side, approval, own_allowed, allow_unchecked, emergency_allowed, office_decides, policy, max_bytes, available_days, state, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Description, @from, @to, @approval, @OwnAllowed, @AllowUnchecked, @EmergencyAllowed, @OfficeDecides, @policy, @MaxBytes, @AvailableDays, @state, @now, @by, @now, @by, 1)
                """, Values(route, access));
            await RecordAsync(tx, access, "route.created", route, Changes(null, route), "created");
            if (input.Roles is { Count: > 0 } roles) await rights.SetAsync(tx, access, route.Id, roles);
            return await ItemAsync(tx, route.Id);
        }, ct);
    }

    public async Task<RouteItem> UpdateAsync(IAccess access, string id, RouteInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        if (input.Roles is not null) throw new Validation().Add("roles", "common.unknownValue").ToException();
        return await db.WriteAsync(async tx =>
        {
            await rights.ChangedAsync(tx);
            var old = await LoadAsync(tx, id, version);
            var route = await ApplyAsync(tx, old, input);
            var changes = Changes(old, route);
            if (!changes.Any) return await ItemAsync(tx, id);
            if (NameKey.Of(route.Name) != NameKey.Of(old.Name)) await RequireFreeNameAsync(tx, route);
            if (route.From != old.From && (await CountAsync(tx, id)).All > 0) throw RoutesErrors.HasShipments.Error();
            if (route.State != old.State) await RequireTransitionAsync(tx, old, route);
            await tx.ExecuteOneAsync(
                """
                UPDATE routes SET name = @Name, name_key = @nameKey, description = @Description, from_side = @from, to_side = @to, approval = @approval, own_allowed = @OwnAllowed, allow_unchecked = @AllowUnchecked,
                    emergency_allowed = @EmergencyAllowed, office_decides = @OfficeDecides, policy = @policy, max_bytes = @MaxBytes, available_days = @AvailableDays, state = @state, updated_at = @now, updated_by = @by, version = version + 1
                WHERE id = @Id AND version = @Version
                """, Values(route, access));
            await RecordAsync(tx, access, "route.updated", route, changes, "updated");
            return await ItemAsync(tx, id);
        }, ct);
    }

    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        await db.WriteAsync(async tx =>
        {
            await rights.ChangedAsync(tx);
            var route = await LoadAsync(tx, id, version);
            if ((await CountAsync(tx, id)).All > 0) throw RoutesErrors.HasShipments.Error();
            await tx.ExecuteOneAsync("DELETE FROM routes WHERE id = @id AND version = @version", new { id, version });
            await RecordAsync(tx, access, "route.deleted", route, new AuditChanges(), "deleted");
        }, ct);
    }

    // ---------- Innen ----------

    private static Task<RouteRow?> RowAsync(DbSession session, string id) => session.FirstAsync<RouteRow>("SELECT * FROM routes WHERE id = @id", new { id });

    private static async Task<RouteInfo> LoadAsync(DbSession session, string id, int version)
    {
        var route = (await RowAsync(session, id))?.ToInfo() ?? throw CommonErrors.NotFound.Error();
        return route.Version == version ? route : throw CommonErrors.Changed.With(("version", route.Version));
    }

    private async Task<IReadOnlyList<RouteInfo>> UsableAsync(IReadOnlyList<string> ids, CancellationToken ct) => ids.Count == 0 ? [] : [.. (await db.ReadAsync(r => r.QueryAsync<RouteRow>(
        "SELECT * FROM routes WHERE id {IN ids} AND state IN ('active', 'paused') ORDER BY name_key, id", new { ids = JsonList.Of(ids) }), ct)).Select(r => r.ToInfo())];

    private static async Task<RouteInfo> ApplyAsync(DbTx tx, RouteInfo old, RouteInput input)
    {
        var validation = new Validation();
        var from = input.From.Or(old.From);
        if (from is not (Side.Office or Side.Plant)) validation.Add("from", "common.unknownValue");
        var policy = old.Policy;
        if (input.Policy.HasValue)
        {
            var known = (await tx.QueryAsync<string>("SELECT id FROM file_types")).ToHashSet(StringComparer.Ordinal);
            policy = Check(input.Policy.Value ?? new RoutePolicy(), id => FileTypeRow.IsBuiltIn(id) || known.Contains(id), validation).ToInspection();
        }
        var route = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Description = input.Description.HasValue ? validation.Text("description", input.Description.Value, MaxDescription, multiline: true) : old.Description,
            From = from, To = from == Side.Office ? Side.Plant : Side.Office,
            Approval = input.Approval.Or(old.Approval), OwnAllowed = input.OwnAllowed.Or(old.OwnAllowed), AllowUnchecked = input.AllowUnchecked.Or(old.AllowUnchecked),
            EmergencyAllowed = input.EmergencyAllowed.Or(old.EmergencyAllowed), OfficeDecides = input.OfficeDecides.Or(old.OfficeDecides), Policy = policy,
            MaxBytes = input.MaxMegabytes.HasValue ? input.MaxMegabytes.Value is { } megabytes ? validation.Range("maxMegabytes", megabytes, 1, 10_000_000) << 20 : null : old.MaxBytes,
            AvailableDays = input.AvailableDays.HasValue ? (int)validation.Range("availableDays", input.AvailableDays.Value, 1, 365) : old.AvailableDays, State = input.State.Or(old.State),
        };
        validation.ThrowIfInvalid();
        return route;
    }

    private static RoutePolicy Check(RoutePolicy policy, Func<string, bool> known, Validation validation)
    {
        var types = (policy.AllowedTypes ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (types.Count > MaxTypes) validation.Add("policy.allowedTypes", "common.tooMany", ("max", MaxTypes));
        else if (!types.All(t => t is not null && known(t))) validation.Add("policy.allowedTypes", "common.unknownValue");
        var certificates = (policy.TrustedCertificates ?? []).Select(c => new string([.. (c ?? "").Where(x => !char.IsWhiteSpace(x) && x != ':')]).ToLowerInvariant()).Where(c => c.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (certificates.Count > MaxCertificates) validation.Add("policy.trustedCertificates", "common.tooMany", ("max", MaxCertificates));
        else if (!certificates.All(c => c.Length == 64 && c.All(char.IsAsciiHexDigit))) validation.Add("policy.trustedCertificates", "routes.certificateInvalid");
        validation.Range("policy.maxDepth", policy.MaxDepth, 1, 20);
        validation.Range("policy.maxEntries", policy.MaxEntries, 1, 1_000_000);
        validation.Range("policy.maxExpandedMegabytes", policy.MaxExpandedMegabytes, 1, 1_000_000);
        validation.Range("policy.maxRatio", policy.MaxRatio, 2, 100_000);
        validation.Range("policy.timeoutMinutes", policy.TimeoutMinutes, 1, 240);
        return policy with { AllowedTypes = types, TrustedCertificates = certificates };
    }

    private async Task RequireTransitionAsync(DbTx tx, RouteInfo old, RouteInfo route)
    {
        switch (route.State)
        {
            case RouteState.Draft: // aus dem Betrieb führt kein Weg zurück in den Entwurf
                throw new Validation().Add("state", "common.unknownValue").ToException();
            case RouteState.Active:
                await RequireScannerAsync(tx);
                break;
            case RouteState.Paused when old.State == RouteState.Draft:
                throw new Validation().Add("state", "common.unknownValue").ToException();
            case RouteState.Archived:
                var open = (await CountAsync(tx, route.Id)).Open;
                if (open > 0) throw RoutesErrors.OpenShipments.With(("count", open));
                break;
        }
    }

    private async Task RequireScannerAsync(DbTx tx)
    {
        if (!await Inspections.IsReadyAsync(tx)) throw RoutesErrors.NoScanner.Error();
    }

    private static async Task RequireFreeNameAsync(DbTx tx, RouteInfo route)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM routes WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(route.Name), route.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    private static async Task<(int All, int Open)> CountAsync(DbSession session, string id)
    {
        var row = await session.FirstAsync<CountRow>($"SELECT @id AS route_id, COUNT(*) AS total, COALESCE(SUM(CASE WHEN state IN ({OpenStates}) THEN 1 ELSE 0 END), 0) AS open FROM shipments WHERE route_id = @id", new { id });
        return (row!.Total, row.Open);
    }

    private async Task<RouteItem> ItemAsync(DbSession session, string id) => (await ItemsAsync(session, [await RowAsync(session, id) ?? throw CommonErrors.NotFound.Error()]))[0];

    private static async Task<IReadOnlyList<RouteItem>> ItemsAsync(DbSession session, IReadOnlyList<RouteRow> rows)
    {
        var ids = JsonList.Of(rows.Select(r => r.Id));
        var counts = (await session.QueryAsync<CountRow>(
            $$"""SELECT route_id, COUNT(*) AS total, SUM(CASE WHEN state IN ({{OpenStates}}) THEN 1 ELSE 0 END) AS open FROM shipments WHERE route_id {IN ids} GROUP BY route_id""", new { ids })).ToDictionary(c => c.RouteId, StringComparer.Ordinal);
        var granted = (await session.QueryAsync<GrantRow>(
            """
            SELECT DISTINCT g.route_id, g.granted FROM route_rights g JOIN security_roles r ON r.id = g.role_id
            WHERE g.route_id {IN ids} AND r.status = 'active' AND EXISTS (SELECT 1 FROM security_role_members m WHERE m.role_id = r.id)
            """, new { ids })).ToLookup(g => g.RouteId, g => EnumText.Parse<RouteRight>(g.Granted), StringComparer.Ordinal);
        return
        [
            .. rows.Select(row =>
            {
                var (route, count) = (row.ToInfo(), counts.GetValueOrDefault(row.Id));
                return new RouteItem
                {
                    Id = route.Id, Name = route.Name, Description = route.Description, From = route.From, To = route.To, Approval = route.Approval, OwnAllowed = route.OwnAllowed, AllowUnchecked = route.AllowUnchecked,
                    EmergencyAllowed = route.EmergencyAllowed, OfficeDecides = route.OfficeDecides, Policy = RoutePolicy.From(route.Policy), MaxMegabytes = (int?)(route.MaxBytes >> 20), AvailableDays = route.AvailableDays,
                    State = route.State, HasShipments = count is { Total: > 0 }, OpenShipments = count?.Open ?? 0, Missing = [.. Needed.Except(granted[route.Id])], CreatedAt = row.CreatedAt,
                    CreatedBy = PrincipalRef.FromColumn(row.CreatedBy), UpdatedAt = row.UpdatedAt, UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = route.Version,
                };
            }),
        ];
    }

    private object Values(RouteInfo r, IAccess access) => new
    {
        r.Id, r.Name, nameKey = NameKey.Of(r.Name), r.Description, from = EnumText.Of(r.From), to = EnumText.Of(r.To), approval = EnumText.Of(r.Approval), r.OwnAllowed, r.AllowUnchecked, r.EmergencyAllowed, r.OfficeDecides,
        policy = WindfangJson.Write(r.Policy with { CustomTypes = [] }), r.MaxBytes, r.AvailableDays, state = EnumText.Of(r.State), now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), r.Version,
    };

    private static AuditChanges Changes(RouteInfo? old, RouteInfo route)
    {
        var (before, after) = (old is null ? null : RoutePolicy.From(old.Policy), RoutePolicy.From(route.Policy));
        var changes = new AuditChanges().Add("name", old?.Name, route.Name).Add("description", old?.Description, route.Description).Add("from", old?.From, (Side?)route.From).Add("state", old?.State, (RouteState?)route.State)
            .Add("approval", old?.Approval, (RouteApproval?)route.Approval).Add("officeDecides", old?.OfficeDecides ?? false, route.OfficeDecides).Add("ownAllowed", old?.OwnAllowed ?? false, route.OwnAllowed)
            .Add("allowUnchecked", old?.AllowUnchecked ?? false, route.AllowUnchecked).Add("emergencyAllowed", old?.EmergencyAllowed ?? false, route.EmergencyAllowed).Add("maxMegabytes", old?.MaxBytes >> 20, route.MaxBytes >> 20)
            .Add("availableDays", old?.AvailableDays, (int?)route.AvailableDays).Add("allowedTypes", before?.AllowedTypes ?? [], after.AllowedTypes).Add("allowExecutables", before?.AllowExecutables ?? false, after.AllowExecutables)
            .Add("allowActiveContent", before?.AllowActiveContent ?? false, after.AllowActiveContent).Add("trustedCertificates", before?.TrustedCertificates ?? [], after.TrustedCertificates);
        var usual = new RoutePolicy();
        return changes.Add("maxDepth", (before ?? usual).MaxDepth, after.MaxDepth).Add("maxEntries", (before ?? usual).MaxEntries, after.MaxEntries).Add("maxExpandedMegabytes", (before ?? usual).MaxExpandedMegabytes, after.MaxExpandedMegabytes)
            .Add("maxRatio", (before ?? usual).MaxRatio, after.MaxRatio).Add("timeoutMinutes", (before ?? usual).TimeoutMinutes, after.TimeoutMinutes);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, RouteInfo route, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("routes", action) { Target = new AuditTarget("route", route.Id, route.Name), Changes = changes.Items });
        events.PublishAfter(tx, RouteTopics.Routes, new { type = "route", id = route.Id, change });
    }

    private sealed class CountRow
    {
        public string RouteId { get; set; } = "";
        public int Total { get; set; }
        public int Open { get; set; }
    }

    private sealed class RoleRow
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string? BuiltIn { get; set; }
        public bool NameCustomized { get; set; }
        public string Status { get; set; } = "";
        public int MemberCount { get; set; }
    }

    private sealed class GrantRow
    {
        public string RouteId { get; set; } = "";
        public string Granted { get; set; } = "";
    }
}

/// <summary>Einrichtung: Es gibt eine Strecke in Betrieb. Vorher muss ein Pflicht-Scanner bereit sein.</summary>
internal sealed class RouteStep(IInspections inspections) : ISetupStep
{
    public string Id => "route";

    public int Order => 30;

    public string Link => "#/strecken";

    public async Task<SetupStepState> StateAsync(DbSession session)
    {
        if (await session.ScalarAsync<long>("SELECT COUNT(*) FROM routes WHERE state = 'active'") > 0) return SetupStepState.Done;
        return await inspections.IsReadyAsync(session) ? SetupStepState.Open : SetupStepState.Waiting;
    }
}
