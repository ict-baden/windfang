// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Audit;

/// <summary>Eintrag des Systemverlaufs in der API.</summary>
public sealed record AuditItem
{
    /// <summary>Laufende Nummer.</summary>
    public required long Number { get; init; }

    /// <summary>Zeitpunkt.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>Bereich.</summary>
    public required string Area { get; init; }

    /// <summary>Vorgang.</summary>
    public required string Action { get; init; }

    /// <summary><c>success</c> oder <c>failure</c>.</summary>
    public required string Result { get; init; }

    /// <summary>Handelnder.</summary>
    public required AuditActor Actor { get; init; }

    /// <summary>Betroffenes Ding.</summary>
    public AuditTarget? Target { get; init; }

    /// <summary>Alt- und Neuwerte.</summary>
    public required JsonArray Changes { get; init; }

    /// <summary>Weitere Angaben.</summary>
    public required JsonObject Details { get; init; }

    /// <summary>Knoten.</summary>
    public required string Node { get; init; }
}

/// <summary>Handelnder im Systemverlauf.</summary>
public sealed record AuditActor(string? Id, string Name, ActorKind Kind, string? Address, string? ApiClientId);

/// <summary>Einzelner Eintrag mit Prüfsummen.</summary>
public sealed record AuditDetail(AuditItem Item, string Hash, string PreviousHash);

/// <summary>Vorkommende Werte für die Filter.</summary>
public sealed record AuditFacets(IReadOnlyList<string> Areas, IReadOnlyList<string> Actions, IReadOnlyList<string> TargetTypes);

/// <summary>Abfrage, Prüfung und Export des Systemverlaufs.</summary>
internal sealed class AuditService(Db db, IAuditLog log, AuditChain chain, AuditVerifications verifications)
{
    private static readonly ListDefinition Entries = new ListDefinition("a.*", "audit_log a", "a.number")
        .NumericId()
        .Number("number", "a.number")
        .Time("at", "a.at", sortable: false)
        .Token("area", "a.area", sortable: false)
        .Token("action", "a.action", sortable: false)
        .Token("result", "(CASE WHEN a.success = 1 THEN 'success' ELSE 'failure' END)", sortable: false)
        .Token("actorKind", "a.actor_kind", sortable: false)
        .Token("actor", "a.actor_id", sortable: false)
        .Text("address", "a.address", sortable: false)
        .Token("targetType", "a.target_type", sortable: false)
        .Token("target", "a.target_id", sortable: false)
        .Search("a.actor_name", "COALESCE(a.target_name, '')", "COALESCE(a.address, '')")
        .DefaultSort("-number")
        .CountUpTo(100_000);

    /// <summary>Liste, neueste zuerst.</summary>
    public async Task<Page<AuditItem>> ListAsync(IAccess access, ListQuery query, CancellationToken ct = default)
    {
        access.Require(Permissions.AuditView);
        return (await db.ReadAsync(r => Entries.PageAsync<AuditRow>(r, query), ct)).Select(Map);
    }

    /// <summary>Ein Eintrag mit Prüfsummen.</summary>
    public async Task<AuditDetail> GetAsync(IAccess access, long number, CancellationToken ct = default)
    {
        access.Require(Permissions.AuditView);
        return await db.ReadAsync(async r =>
        {
            var row = await r.FirstAsync<AuditRow>("SELECT * FROM audit_log WHERE number = @number", new { number }) ?? throw CommonErrors.NotFound.Error();
            var previous = await r.ScalarAsync<string>("SELECT hash FROM audit_log WHERE number = @previous", new { previous = number - 1 })
                ?? await r.ScalarAsync<string>("SELECT anchor_hash FROM audit_head WHERE id = 1");
            return new AuditDetail(Map(row), row.Hash, previous ?? "");
        }, ct);
    }

    /// <summary>Vorkommende Bereiche, Vorgänge und Arten.</summary>
    public async Task<AuditFacets> FacetsAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.AuditView);
        return await db.ReadAsync(async r => new AuditFacets(
            await r.QueryAsync<string>("SELECT DISTINCT area FROM audit_log ORDER BY area"),
            await r.QueryAsync<string>("SELECT DISTINCT action FROM audit_log ORDER BY action"),
            await r.QueryAsync<string>("SELECT DISTINCT target_type FROM audit_log WHERE target_type IS NOT NULL ORDER BY target_type")), ct);
    }

    /// <summary>Prüft die Kette und vermerkt Prüfung und Ergebnis.</summary>
    public async Task<AuditVerification> VerifyAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.AuditView);
        var result = await chain.VerifyAsync(ct);
        await verifications.RememberAsync(result, ct);
        await log.WriteAsync(access.Actor, new AuditEntry("audit", "audit.verified") { Success = result.Ok, Details = new { result.Checked, result.Problem } }, ct);
        return result;
    }

    /// <summary>Alle Treffer nacheinander für den Export; der Export selbst steht danach im Verlauf.</summary>
    public async Task ExportAsync(IAccess access, ListQuery query, string format, Func<AuditItem, Task> write, CancellationToken ct = default)
    {
        access.Require(Permissions.AuditExport);
        var count = await db.SnapshotAsync(async r =>
        {
            long written = 0;
            await foreach (var row in Entries.StreamAsync<AuditRow>(r, query).WithCancellation(ct))
            {
                await write(Map(row));
                written++;
            }
            return written;
        }, ct);
        await log.WriteAsync(access.Actor, new AuditEntry("audit", "audit.exported") { Details = new { format, count, filters = query.Filters, text = query.Text } }, ct);
    }

    /// <summary>
    /// Letzte Einträge zu einem Ding, neueste zuerst, für die Detailansicht eines anderen Moduls. Das Recht am Ding prüft der Aufrufer; Adresse,
    /// Knoten und Prüfsummen darf er nicht weitergeben, sie gehören nur dem Systemverlauf.
    /// </summary>
    internal static async Task<IReadOnlyList<AuditItem>> OfTargetAsync(DbSession session, string type, string id, int limit) =>
        [.. (await session.QueryAsync<AuditRow>("SELECT * FROM audit_log WHERE target_type = @type AND target_id = @id ORDER BY number DESC LIMIT @limit", new { type, id, limit })).Select(Map)];

    internal static AuditItem Map(AuditRow row) => new()
    {
        Number = row.Number,
        At = DateTimeOffset.FromUnixTimeMilliseconds(row.At),
        Area = row.Area,
        Action = row.Action,
        Result = row.Success ? "success" : "failure",
        Actor = new AuditActor(row.ActorId, row.ActorName, EnumText.TryParse<ActorKind>(row.ActorKind, out var kind) ? kind : ActorKind.System, row.Address, row.ApiClientId),
        Target = row.TargetType is null ? null : new AuditTarget(row.TargetType, row.TargetId, row.TargetName),
        Changes = Parse(row.Changes) as JsonArray ?? [],
        Details = Parse(row.Details) as JsonObject ?? [],
        Node = row.Node,
    };

    private static JsonNode? Parse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return null; // verfälschter Eintrag: anzeigen, was geht; die Prüfung meldet ihn
        }
    }
}

/// <summary>Prüft die Kette täglich; das Ergebnis erscheint als Hinweis.</summary>
internal sealed class AuditVerifyTask(AuditChain chain, AuditVerifications verifications, IAuditLog log) : IScheduledTask
{
    public string Name => "audit.verify";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public async Task RunAsync(CancellationToken ct)
    {
        var result = await chain.VerifyAsync(ct);
        await verifications.RememberAsync(result, ct);
        if (!result.Ok) await log.WriteAsync(Actor.System(), new AuditEntry("audit", "audit.verified") { Success = false, Details = new { result.Checked, result.Problem } }, ct);
    }

}

/// <summary>Merkt das Ergebnis der letzten Prüfung und den letzten für gut befundenen Stand.</summary>
internal sealed class AuditVerifications(Db db, AuditSeal seal, Clock clock, ILogger<AuditVerifications> logger)
{
    private const string Value = "audit.lastVerification";

    public async Task RememberAsync(AuditVerification result, CancellationToken ct = default)
    {
        await db.WriteAsync(async tx =>
        {
            await ServerValues.SetAsync(tx, Value, WindfangJson.Write(new Remembered(clock.Now, result)), clock);
            if (result is { Ok: true, LastNumber: { } number, LastHash: { } hash }) await Checkpoint.AdvanceAsync(tx, seal, clock, number, hash);
        }, ct);
        if (result.Ok) logger.LogInformation("Systemverlauf geprüft: {Count} Einträge in Ordnung, Ende bei Eintrag {Number}, Prüfsumme {Hash}", result.Checked, result.LastNumber, result.LastHash);
        else logger.LogError("Der Systemverlauf ist nicht in Ordnung: Eintrag {Number}, {Kind}", result.Problem?.Number, result.Problem?.Kind);
    }

    public async Task<Remembered?> LastAsync(CancellationToken ct) => WindfangJson.Read<Remembered>(await db.ReadAsync(r => ServerValues.GetAsync(r, Value), ct));

    public sealed record Remembered(DateTimeOffset At, AuditVerification Result);
}

/// <summary>Hinweis bei beschädigtem Systemverlauf.</summary>
internal sealed class AuditNotices(AuditVerifications verifications) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.AuditView)) return [];
        var last = await verifications.LastAsync(ct);
        return last is not { Result: { Ok: false, Problem: { } problem } }
            ? []
            : [new Notice("audit.broken", NoticeSeverity.Critical, "audit.notice.broken") { Args = new Dictionary<string, object?> { ["number"] = problem.Number }, Since = last.At, Link = "#/verwaltung/verlauf" }];
    }
}
