// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Audit;

/// <summary>Zustand eines Siegels.</summary>
internal enum SealState
{
    /// <summary>Stimmt.</summary>
    Valid,

    /// <summary>Fehlt.</summary>
    Missing,

    /// <summary>Mit einem anderen Hauptschlüssel erstellt; hier nicht prüfbar.</summary>
    OtherKey,

    /// <summary>Passt nicht zum Inhalt.</summary>
    Invalid,
}

/// <summary>
/// Siegel (HMAC-SHA256 mit einem Teilschlüssel des Hauptschlüssels) für das Ende der Kette und den zuletzt geprüften Stand. Die Kette selbst
/// kann jeder nachrechnen, der in die Datenbank schreiben darf; das Siegel nur, wer auch den Hauptschlüssel hat.
/// </summary>
internal sealed class AuditSeal(MasterKey key)
{
    private readonly byte[] _key = key.Derive("audit-head");

    public string Head(HeadRow head) => Create("head", head.Number, head.Hash, head.AnchorNumber, head.AnchorHash);

    public SealState Check(HeadRow head) => Check(head.Seal, "head", head.Number, head.Hash, head.AnchorNumber, head.AnchorHash);

    public string Checkpoint(Checkpoint point) => Create("checkpoint", point.Number, point.Hash);

    public SealState Check(Checkpoint point) => Check(point.Seal, "checkpoint", point.Number, point.Hash);

    private string Create(params object[] parts)
    {
        var text = string.Join('|', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));
        return $"{key.Id}.{Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(text)))}";
    }

    private SealState Check(string? seal, params object[] parts)
    {
        if (string.IsNullOrEmpty(seal)) return SealState.Missing;
        if (!seal.StartsWith(key.Id + ".", StringComparison.Ordinal)) return SealState.OtherKey;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(seal), Encoding.UTF8.GetBytes(Create(parts))) ? SealState.Valid : SealState.Invalid;
    }
}

/// <summary>Zeile von <c>audit_head</c>: Ende der Kette und Anker vor ihrem ersten Eintrag.</summary>
internal sealed class HeadRow
{
    public const string Select = "SELECT number, hash, anchor_number, anchor_hash, seal FROM audit_head WHERE id = 1";

    public long Number { get; set; }
    public string Hash { get; set; } = "";
    public long AnchorNumber { get; set; }
    public string AnchorHash { get; set; } = "";
    public string? Seal { get; set; }
}

/// <summary>Letzter für gut befundener Stand; liegt gesiegelt neben dem Verlauf und deckt auf, wenn dessen Ende auf einen älteren Stand zurückgesetzt wurde.</summary>
internal sealed record Checkpoint(long Number, string Hash, string? Seal)
{
    private const string Value = "audit.checkpoint";

    public static async Task<Checkpoint?> ReadAsync(DbSession session) => WindfangJson.Read<Checkpoint>(await ServerValues.GetAsync(session, Value));

    /// <summary>Merkt einen neueren Stand; ein älterer ersetzt nie einen neueren.</summary>
    public static async Task AdvanceAsync(DbTx tx, AuditSeal seal, Clock clock, long number, string hash)
    {
        if (await ReadAsync(tx) is { } old && old.Number >= number && seal.Check(old) == SealState.Valid) return;
        var point = new Checkpoint(number, hash, null);
        await ServerValues.SetAsync(tx, Value, WindfangJson.Write(point with { Seal = seal.Checkpoint(point) }), clock);
    }
}

/// <summary>
/// Versiegelt beim Start ein Kettenende ohne Siegel oder mit dem Siegel eines anderen Hauptschlüssels (Aktualisierung, neuer Schlüssel).
/// Ein falsches Siegel bleibt falsch: Es soll bei der Prüfung auffallen und nicht mit dem nächsten Start verschwinden.
/// </summary>
internal sealed class AuditSealStep(Db db, AuditSeal seal, IAuditLog audit, ILogger<AuditSealStep> log) : IStartupStep
{
    public async Task RunAsync(CancellationToken ct)
    {
        var head = await db.ReadAsync(r => r.FirstAsync<HeadRow>(HeadRow.Select), ct);
        if (head is not null && seal.Check(head) is SealState.Missing or SealState.OtherKey) head = await SealAsync(ct);
        // Außerhalb der Datenbank festgehalten: Wer sie ganz austauscht, hinterlässt hier einen Widerspruch.
        if (head is { Number: > 0 }) log.LogInformation("Ende des Systemverlaufs: Eintrag {Number}, Prüfsumme {Hash}", head.Number, head.Hash);
    }

    private Task<HeadRow?> SealAsync(CancellationToken ct) => db.WriteAsync(async tx =>
    {
        // Sperrt das Kettenende wie ein neuer Eintrag; ein anderer Knoten kann gerade dasselbe tun.
        var head = await tx.FirstAsync<HeadRow>("UPDATE audit_head SET number = number WHERE id = 1 RETURNING number, hash, anchor_number, anchor_hash, seal");
        if (head is null) return null;
        var state = seal.Check(head);
        if (state is not (SealState.Missing or SealState.OtherKey)) return head;
        await tx.ExecuteAsync("UPDATE audit_head SET seal = @seal WHERE id = 1", new { seal = seal.Head(head) });
        if (head.Number == 0) return head;
        var reason = state == SealState.Missing ? "unsealed" : "otherKey";
        log.LogWarning("Das Ende des Systemverlaufs (Eintrag {Number}, Prüfsumme {Hash}) wurde neu versiegelt: {Reason}. Zu erwarten nach einer Aktualisierung oder mit neuem Hauptschlüssel, sonst ein Zeichen für Eingriffe.",
            head.Number, head.Hash, state == SealState.Missing ? "Es hatte kein Siegel" : "Das Siegel stammte von einem anderen Hauptschlüssel");
        await audit.AppendAsync(tx, Actor.System(), new AuditEntry("audit", "audit.sealed") { Details = new { head.Number, reason } });
        return head;
    }, ct);
}
