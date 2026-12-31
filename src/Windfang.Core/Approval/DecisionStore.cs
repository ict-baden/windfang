// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>Tabelle <c>approval_decisions</c>: lesen und anfügen, sonst nichts.</summary>
internal static class DecisionStore
{
    /// <summary>Entscheidungen zu einer Sendung nach Zeit.</summary>
    public static async Task<IReadOnlyList<DecisionInfo>> OfAsync(DbSession session, string shipmentId) =>
        [.. (await session.QueryAsync<Row>("SELECT * FROM approval_decisions WHERE shipment_id = @shipmentId ORDER BY decided_at, id", new { shipmentId })).Select(Map)];

    /// <summary>Fügt eine Entscheidung an.</summary>
    public static Task AddAsync(DbTx tx, string shipmentId, DecisionInfo decision) => tx.ExecuteAsync(
        """
        INSERT INTO approval_decisions (id, shipment_id, decided_at, person_id, person, on_behalf_of, kind, reason, manifest_sha256, side, own, covers)
        VALUES (@Id, @shipmentId, @At, @personId, @person, @onBehalfOf, @kind, @Reason, @ManifestSha256, @side, @Own, @covers)
        """,
        new
        {
            decision.Id, shipmentId, decision.At, personId = decision.Person.Id ?? "", person = decision.Person.ToColumn(), onBehalfOf = decision.OnBehalfOf?.ToColumn(), kind = EnumText.Of(decision.Kind), decision.Reason,
            decision.ManifestSha256, side = EnumText.Of(decision.Side), decision.Own, covers = decision.Covers.Count == 0 ? null : WindfangJson.Write(decision.Covers),
        });

    private static DecisionInfo Map(Row row) => new()
    {
        Id = row.Id, At = row.DecidedAt, Person = PrincipalRef.FromColumn(row.Person)!, OnBehalfOf = PrincipalRef.FromColumn(row.OnBehalfOf), Kind = EnumText.Parse<DecisionKind>(row.Kind), Reason = row.Reason,
        ManifestSha256 = row.ManifestSha256, Side = EnumText.Parse<Side>(row.Side), Own = row.Own, Covers = WindfangJson.Read<List<CoveredFile>>(row.Covers) ?? [],
    };

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public DateTimeOffset DecidedAt { get; set; }
        public string Person { get; set; } = "";
        public string? OnBehalfOf { get; set; }
        public string Kind { get; set; } = "";
        public string? Reason { get; set; }
        public string ManifestSha256 { get; set; } = "";
        public string Side { get; set; } = "";
        public bool Own { get; set; }
        public string? Covers { get; set; }
    }
}
