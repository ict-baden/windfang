// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Types;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Routes;

/// <summary>Eigener Dateityp für die Verwaltung.</summary>
public sealed record FileTypeItem
{
    /// <summary>Kennung, beginnt mit <c>custom.</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Endungen ohne Punkt.</summary>
    public required IReadOnlyList<string> Extensions { get; init; }

    /// <summary>Bytes am Anfang als Hex, leer wenn keine.</summary>
    public required string Magic { get; init; }

    /// <summary>Behälter, z. B. <c>zip</c>.</summary>
    public string? Container { get; init; }

    /// <summary>Kleinste Größe in Byte.</summary>
    public long? MinBytes { get; init; }

    /// <summary>Größte Größe in Byte.</summary>
    public long? MaxBytes { get; init; }

    /// <summary>Strecken, die ihn ausdrücklich erlauben.</summary>
    public required IReadOnlyList<NamedRef> Routes { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neuer oder geänderter Dateityp; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record FileTypeInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Endungen, mit oder ohne Punkt.</summary>
    public Optional<IReadOnlyList<string>> Extensions { get; init; }

    /// <summary>Bytes am Anfang als Hex, Leerzeichen sind erlaubt.</summary>
    public Optional<string?> Magic { get; init; }

    /// <summary>Behälter aus <see cref="FileTypeService.Containers"/>.</summary>
    public Optional<string?> Container { get; init; }

    /// <summary>Kleinste Größe in Byte.</summary>
    public Optional<long?> MinBytes { get; init; }

    /// <summary>Größte Größe in Byte.</summary>
    public Optional<long?> MaxBytes { get; init; }
}

/// <summary>Eigene Dateitypen pflegen.</summary>
internal sealed class FileTypeService(Db db, IAuditLog audit, IEventHub events, Clock clock)
{
    private const int MaxExtensions = 20, MaxExtension = 20, MaxMagic = 64;

    /// <summary>Behälter, die ein eigener Typ verlangen kann.</summary>
    public static IReadOnlyList<string> Containers { get; } = ["zip", "ole", "xml", "gzip", "tar", "7z", "sqlite", "access"];

    public async Task<IReadOnlyList<FileTypeItem>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesView);
        return await db.ReadAsync(r => ItemsAsync(r, null), ct);
    }

    public async Task<FileTypeItem> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesView);
        return await db.ReadAsync(r => ItemAsync(r, id), ct);
    }

    public async Task<FileTypeItem> CreateAsync(IAccess access, FileTypeInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        var type = Apply(new FileTypeRow { Id = "custom." + Ids.New() }, input);
        return await db.WriteAsync(async tx =>
        {
            await RequireFreeNameAsync(tx, type);
            await tx.ExecuteAsync(
                """
                INSERT INTO file_types (id, name, name_key, extensions, magic, container, min_bytes, max_bytes, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Extensions, @Magic, @Container, @MinBytes, @MaxBytes, @now, @by, @now, @by, 1)
                """, Values(type, access));
            await RecordAsync(tx, access, "fileType.created", type, Changes(new FileTypeRow(), type), "created");
            return await ItemAsync(tx, type.Id);
        }, ct);
    }

    public async Task<FileTypeItem> UpdateAsync(IAccess access, string id, FileTypeInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        return await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            var type = Apply(old, input);
            var changes = Changes(old, type);
            if (!changes.Any) return await ItemAsync(tx, id);
            await RequireFreeNameAsync(tx, type);
            await tx.ExecuteOneAsync(
                """
                UPDATE file_types SET name = @Name, name_key = @nameKey, extensions = @Extensions, magic = @Magic, container = @Container, min_bytes = @MinBytes, max_bytes = @MaxBytes, updated_at = @now, updated_by = @by,
                    version = version + 1 WHERE id = @Id AND version = @Version
                """, Values(type, access));
            await RecordAsync(tx, access, "fileType.updated", type, changes, "updated");
            return await ItemAsync(tx, id);
        }, ct);
    }

    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.RoutesManage);
        await db.WriteAsync(async tx =>
        {
            var type = await LoadAsync(tx, id, version);
            if ((await UsesAsync(tx))[id].Any()) throw RoutesErrors.FileTypeInUse.Error();
            await tx.ExecuteOneAsync("DELETE FROM file_types WHERE id = @id AND version = @version", new { id, version });
            await RecordAsync(tx, access, "fileType.deleted", type, new AuditChanges(), "deleted");
        }, ct);
    }

    private static async Task<FileTypeRow> LoadAsync(DbSession session, string id, int version)
    {
        var type = await session.FirstAsync<FileTypeRow>("SELECT * FROM file_types WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return type.Version == version ? type : throw CommonErrors.Changed.With(("version", type.Version));
    }

    private static FileTypeRow Apply(FileTypeRow old, FileTypeInput input)
    {
        var validation = new Validation();
        var fresh = old.Name.Length == 0;
        var type = old with
        {
            Name = input.Name.HasValue || fresh ? validation.Required("name", input.Name.Value, 100) : old.Name,
            Extensions = input.Extensions.HasValue || fresh ? WindfangJson.Write(CheckExtensions(input.Extensions.Value ?? [], validation)) : old.Extensions,
            Magic = input.Magic.HasValue ? CheckMagic(input.Magic.Value, validation) : old.Magic, Container = input.Container.HasValue ? NullIfEmpty(input.Container.Value) : old.Container,
            MinBytes = input.MinBytes.Or(old.MinBytes), MaxBytes = input.MaxBytes.Or(old.MaxBytes),
        };
        if (type.Container is not null && !Containers.Contains(type.Container)) validation.Add("container", "common.unknownValue");
        if (type.MinBytes is { } min) validation.Range("minBytes", min, 0, 1L << 50);
        if (type.MaxBytes is { } max) validation.Range("maxBytes", max, Math.Max(1, type.MinBytes ?? 1), 1L << 50);
        validation.ThrowIfInvalid();
        return type;
    }

    private static List<string> CheckExtensions(IReadOnlyList<string> extensions, Validation validation)
    {
        var clean = extensions.Select(e => (e ?? "").Trim().TrimStart('*').TrimStart('.').ToLowerInvariant()).Where(e => e.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (clean.Count == 0) validation.Add("extensions", "common.required");
        else if (clean.Count > MaxExtensions) validation.Add("extensions", "common.tooMany", ("max", MaxExtensions));
        // Verglichen wird mit der letzten Endung: „tar.gz“ träfe nie zu
        else if (!clean.All(e => e.Length <= MaxExtension && e.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) validation.Add("extensions", "filetypes.extensionInvalid");
        return clean;
    }

    private static string CheckMagic(string? magic, Validation validation)
    {
        var hex = new string([.. (magic ?? "").Where(c => !char.IsWhiteSpace(c))]).ToLowerInvariant();
        if (hex.Length % 2 != 0 || !hex.All(char.IsAsciiHexDigit)) validation.Add("magic", "filetypes.magicInvalid");
        else if (hex.Length > MaxMagic * 2) validation.Add("magic", "filetypes.magicTooLong", ("max", MaxMagic));
        return hex;
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;

    private static async Task RequireFreeNameAsync(DbTx tx, FileTypeRow type)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM file_types WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(type.Name), type.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    /// <summary>Strecken je Typ, die ihn ausdrücklich erlauben. Stillgelegte zählen mit: Ihre Regeln bleiben lesbar.</summary>
    private static async Task<ILookup<string, NamedRef>> UsesAsync(DbSession session) =>
        (await session.QueryAsync<RouteRow>("SELECT * FROM routes ORDER BY name_key, id")).Select(r => r.ToInfo()).SelectMany(r => r.Policy.AllowedTypes.Select(t => (Type: t, Route: new NamedRef(r.Id, r.Name)))).ToLookup(u => u.Type, u => u.Route, StringComparer.Ordinal);

    private static async Task<FileTypeItem> ItemAsync(DbSession session, string id) => (await ItemsAsync(session, id)).FirstOrDefault() ?? throw CommonErrors.NotFound.Error();

    private static async Task<IReadOnlyList<FileTypeItem>> ItemsAsync(DbSession session, string? id)
    {
        var rows = await session.QueryAsync<FileTypeRow>(id is null ? "SELECT * FROM file_types ORDER BY name_key, id" : "SELECT * FROM file_types WHERE id = @id", new { id });
        var uses = await UsesAsync(session);
        return
        [
            .. rows.Select(t => new FileTypeItem
            {
                Id = t.Id, Name = t.Name, Extensions = WindfangJson.ReadList(t.Extensions), Magic = t.Magic, Container = t.Container, MinBytes = t.MinBytes, MaxBytes = t.MaxBytes, Routes = [.. uses[t.Id]], UpdatedAt = t.UpdatedAt,
                UpdatedBy = PrincipalRef.FromColumn(t.UpdatedBy), Version = t.Version,
            }),
        ];
    }

    private object Values(FileTypeRow t, IAccess access) => new
    {
        t.Id, t.Name, nameKey = NameKey.Of(t.Name), t.Extensions, t.Magic, t.Container, t.MinBytes, t.MaxBytes, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), t.Version,
    };

    private static AuditChanges Changes(FileTypeRow old, FileTypeRow type) => new AuditChanges().Add("name", old.Name, type.Name).Add("extensions", WindfangJson.ReadList(old.Extensions), WindfangJson.ReadList(type.Extensions)).Add("magic", old.Magic, type.Magic)
        .Add("container", old.Container, type.Container).Add("minBytes", old.MinBytes, type.MinBytes).Add("maxBytes", old.MaxBytes, type.MaxBytes);

    private async Task RecordAsync(DbTx tx, IAccess access, string action, FileTypeRow type, AuditChanges changes, string change)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("routes", action) { Target = new AuditTarget("fileType", type.Id, type.Name), Changes = changes.Items });
        events.PublishAfter(tx, RouteTopics.Routes, new { type = "fileType", id = type.Id, change });
    }
}
