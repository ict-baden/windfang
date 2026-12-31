// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>Hinweis, solange eine Notfreigabe niemand zur Kenntnis genommen hat: für die Freigeber der Strecke und für die Verwaltung.</summary>
internal sealed class ApprovalNotices(Db db) : INoticeSource
{
    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        var access = context.Access;
        var manages = access.Has(Permissions.ReportsView);
        IReadOnlyList<string> routes = manages ? [] : access.RoutesWith(RouteRight.Approve);
        if (!manages && routes.Count == 0) return [];
        var open = await db.ReadAsync(r => r.QueryAsync<Row>(
            $"""
            SELECT s.number, MAX(d.decided_at) AS decided_at FROM approval_decisions d JOIN shipments s ON s.id = d.shipment_id
            WHERE d.kind = 'emergency' AND NOT EXISTS (SELECT 1 FROM approval_decisions a WHERE a.shipment_id = d.shipment_id AND a.kind = 'acknowledged' AND a.decided_at >= d.decided_at) {(manages ? "" : "AND s.route_id {IN routes}")}
            GROUP BY s.number ORDER BY s.number
            """, new { routes = JsonList.Of(routes) }), ct);
        if (open.Count == 0) return [];
        // Die Nummer der jüngsten steht in der Kennung: Eine neue Notfreigabe erscheint auch dem, der die vorige ausgeblendet hat.
        return
        [
            new Notice($"approval.emergency.{open[^1].Number}", NoticeSeverity.Warning, "approval.notice.emergency")
            {
                Args = new Dictionary<string, object?> { ["count"] = open.Count }, Since = open.Min(o => o.DecidedAt), Link = access.Side is Side.Office or Side.Plant ? "#/freigeben" : "#/nachweis",
            },
        ];
    }

    private sealed class Row
    {
        public long Number { get; set; }
        public DateTimeOffset DecidedAt { get; set; }
    }
}
