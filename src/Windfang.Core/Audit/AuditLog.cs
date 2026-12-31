// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Audit;

/// <summary>
/// Schreibt den Systemverlauf. Die Einträge einer Transaktion werden gesammelt und erst unmittelbar vor dem Commit nummeriert und
/// verkettet: Die Sperre am Kettenende dauert so nur kurz, und die Nummern bleiben lückenlos.
/// </summary>
internal sealed class AuditLog(Db db, Clock clock, NodeInfo node, IEventHub events, AuditSeal seal) : IAuditLog
{
    public Task AppendAsync(DbTx tx, Actor actor, AuditEntry entry)
    {
        if (!tx.Items.TryGetValue(this, out var found))
        {
            tx.Items[this] = found = new List<AuditRow>();
            tx.BeforeCommit(FlushAsync);
        }
        ((List<AuditRow>)found).Add(new AuditRow
        {
            At = clock.UnixMs,
            Area = entry.Area,
            Action = entry.Action,
            Success = entry.Success,
            ActorKind = EnumText.Of(actor.Kind),
            ActorId = actor.Id,
            ActorName = actor.DisplayName,
            Address = actor.Address,
            ApiClientId = actor.ApiClientId,
            TargetType = entry.Target?.Type,
            TargetId = entry.Target?.Id,
            TargetName = entry.Target?.Name,
            Changes = WindfangJson.Write(entry.Changes.Select(c => c.Secret ? new AuditChangeView(c.Field, null, null, true) : new AuditChangeView(c.Field, c.Old, c.New, null))),
            Details = entry.Details is null ? "{}" : WindfangJson.Write(entry.Details),
            Node = node.Id,
        });
        return Task.CompletedTask;
    }

    public Task WriteAsync(Actor actor, AuditEntry entry, CancellationToken ct = default) => db.WriteAsync(tx => AppendAsync(tx, actor, entry), ct);

    private async Task FlushAsync(DbTx tx)
    {
        var rows = (List<AuditRow>)tx.Items[this];
        // Erst sperren, dann lesen; geändert wird die Zeile einmal am Schluss.
        var head = await tx.FirstAsync<HeadRow>("UPDATE audit_head SET number = number WHERE id = 1 RETURNING number, hash, anchor_number, anchor_hash, seal")
            ?? throw new InvalidOperationException("Der Anker des Systemverlaufs fehlt.");
        // Nur ein stimmiges Ende wird weiter versiegelt. Sonst bekäme ein zurückgesetztes Ende mit dem nächsten Eintrag ein gültiges Siegel.
        var trusted = seal.Check(head) == SealState.Valid;
        var number = head.Number;
        var hash = head.Hash;
        foreach (var row in rows)
        {
            row.Number = ++number;
            row.Hash = hash = AuditChain.Hash(hash, row);
            await tx.ExecuteAsync(
                """
                INSERT INTO audit_log (number, at, area, action, success, actor_kind, actor_id, actor_name, address, api_client_id, target_type, target_id, target_name, changes, details, node, hash)
                VALUES (@Number, @At, @Area, @Action, @Success, @ActorKind, @ActorId, @ActorName, @Address, @ApiClientId, @TargetType, @TargetId, @TargetName, @Changes, @Details, @Node, @Hash)
                """, row);
        }
        head.Number = number;
        head.Hash = hash;
        await tx.ExecuteAsync("UPDATE audit_head SET number = @number, hash = @hash, seal = @seal WHERE id = 1", new { number, hash, seal = trusted ? seal.Head(head) : head.Seal });
        events.PublishAfter(tx, "audit", new { number });
    }
}

/// <summary>Zeile von <c>audit_log</c>.</summary>
internal sealed class AuditRow
{
    public long Number { get; set; }
    public long At { get; set; }
    public string Area { get; set; } = "";
    public string Action { get; set; } = "";
    public bool Success { get; set; }
    public string ActorKind { get; set; } = "";
    public string? ActorId { get; set; }
    public string ActorName { get; set; } = "";
    public string? Address { get; set; }
    public string? ApiClientId { get; set; }
    public string? TargetType { get; set; }
    public string? TargetId { get; set; }
    public string? TargetName { get; set; }
    public string Changes { get; set; } = "[]";
    public string Details { get; set; } = "{}";
    public string Node { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>Änderung, wie sie gespeichert und ausgeliefert wird.</summary>
internal sealed record AuditChangeView(
    string Field,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] object? Old,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] object? New,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Secret);

/// <summary>Ergebnis einer Prüfung der Kette.</summary>
/// <param name="Ok">Alles stimmt.</param>
/// <param name="Checked">Geprüfte Einträge.</param>
/// <param name="FirstNumber">Erste vorhandene Nummer.</param>
/// <param name="LastNumber">Letzte vorhandene Nummer.</param>
/// <param name="Problem">Erste Unstimmigkeit.</param>
/// <param name="LastHash">Prüfsumme des letzten Eintrags. Außerhalb des Servers notiert, belegt sie den Stand auch gegenüber dem Betreiber.</param>
public sealed record AuditVerification(bool Ok, long Checked, long? FirstNumber, long? LastNumber, AuditProblem? Problem, string? LastHash = null);

/// <summary>Unstimmigkeit in der Kette.</summary>
/// <param name="Number">Nummer des betroffenen Eintrags.</param>
/// <param name="Kind">
/// <c>changed</c> (Inhalt oder Vorgänger verändert), <c>missing</c> (Nummer fehlt), <c>truncated</c> (Ende fehlt), <c>unsealed</c> (das Siegel
/// am Kettenende stimmt nicht).
/// </param>
public sealed record AuditProblem(long Number, string Kind);

/// <summary>Rechnet und prüft die Kette.</summary>
internal sealed class AuditChain(Db db, AuditSeal seal)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Prüfsumme über den Vorgänger und alle Felder; eindeutig, weil als JSON-Liste geschrieben.</summary>
    public static string Hash(string previous, AuditRow row)
    {
        var fields = new object?[]
        {
            previous, row.Number, row.At, row.Area, row.Action, row.Success ? 1 : 0, row.ActorKind, row.ActorId, row.ActorName, row.Address, row.ApiClientId,
            row.TargetType, row.TargetId, row.TargetName, row.Changes, row.Details, row.Node,
        };
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(fields))));
    }

    /// <summary>Prüft die ganze Kette in Portionen, ohne den Betrieb aufzuhalten.</summary>
    public async Task<AuditVerification> VerifyAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) throw AuditErrors.VerifyRunning.Error();
        try
        {
            return await db.SnapshotAsync(CheckAsync, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AuditVerification> CheckAsync(DbRead session)
    {
        var head = await session.FirstAsync<HeadRow>(HeadRow.Select);
        if (head is null) return new AuditVerification(false, 0, null, null, new AuditProblem(0, "missing"));
        var known = await Checkpoint.ReadAsync(session);
        var knownState = known is null ? SealState.Missing : seal.Check(known);
        if (knownState != SealState.Valid) known = null;
        var number = head.AnchorNumber;
        var hash = head.AnchorHash;
        long count = 0;
        long? first = null;
        while (true)
        {
            var rows = await session.QueryAsync<AuditRow>("SELECT * FROM audit_log WHERE number > @number ORDER BY number LIMIT 1000", new { number });
            foreach (var row in rows)
            {
                first ??= row.Number;
                if (row.Number != number + 1) return Broken(number + 1, "missing");
                hash = Hash(hash, row);
                if (hash != row.Hash || (row.Number == known?.Number && hash != known.Hash)) return Broken(row.Number, "changed");
                number = row.Number;
                count++;
            }
            if (rows.Count == 0) break;
        }
        if (number != head.Number) return Broken(number + 1, "truncated");
        if (hash != head.Hash) return Broken(number, "changed");
        if (known?.Number > number) return Broken(number + 1, "truncated"); // früher reichte der Verlauf nachweislich weiter
        if (seal.Check(head) != SealState.Valid || knownState == SealState.Invalid) return Broken(number, "unsealed");
        return new AuditVerification(true, count, first, count == 0 ? null : number, null, hash);

        AuditVerification Broken(long at, string kind) => new(false, count, first, count == 0 ? null : number, new AuditProblem(at, kind));
    }
}
