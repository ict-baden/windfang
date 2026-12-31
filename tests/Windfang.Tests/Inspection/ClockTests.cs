// SPDX-License-Identifier: MIT
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Shipments;

namespace Windfang.Tests.Inspection;

/// <summary>Die Uhr des Servers ging eine Zeit lang vor und ist wieder gestellt: Was er in dieser Zeit über Scanner vermerkt hat, zählt nicht mehr.</summary>
public sealed class ClockTests
{
    private const string Recipe = "Menge;Zutat\n5;Hefe\n12;Wasser\n";

    /// <summary>Vermerke, deren Zeit noch nicht gekommen ist.</summary>
    private static Task<long> FutureAsync(InspectionServer s) =>
        s.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM scanner_checks WHERE at > @ahead", new { ahead = s.Server.Get<Clock>().Ahead }));

    [DbTheory]
    public async Task A_scanner_that_failed_while_the_clock_was_ahead_is_ready_again_at_once(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind);
        s.Server.Time.Advance(TimeSpan.FromDays(40));
        s.Clamd.Mood = ClamdMood.Stale;
        await s.RenewSignaturesAsync();
        await s.UntilReadyAsync(false);

        s.Clamd.Mood = ClamdMood.Careful;
        s.Server.Time.Advance(TimeSpan.FromDays(-40));
        await s.RenewSignaturesAsync();

        await s.UntilReadyAsync(true);
        Assert.Equal(0, await FutureAsync(s)); // vergessen, sonst gälten sie an ihrem Tag wieder
        await s.UntilAsync(await s.SubmitAsync("rezept.csv", Recipe), ShipmentState.AwaitingApproval);
    }

    [Fact]
    public async Task A_missing_scanner_does_not_look_ready_because_of_a_later_date()
    {
        await using var s = await InspectionServer.StartAsync();
        s.Server.Time.Advance(TimeSpan.FromDays(2));
        await s.RenewSignaturesAsync();
        await s.UntilReadyAsync(true);

        s.Clamd.Mood = ClamdMood.Off;
        s.Server.Time.Advance(TimeSpan.FromDays(-2));
        await s.RenewSignaturesAsync();

        await s.UntilReadyAsync(false);
        Assert.Contains(await s.Server.Get<NoticeService>().GetAsync(new NoticeContext(s.Server.System, false)), n => n is { Key: "scanners.notice.notReady", Severity: NoticeSeverity.Critical });
    }

    [Fact]
    public async Task New_signatures_count_although_older_ones_carry_a_later_date()
    {
        await using var s = await InspectionServer.StartAsync();
        s.Server.Time.Advance(TimeSpan.FromDays(1));
        await s.RenewSignaturesAsync();
        var id = await s.SubmitAsync("rezept.csv", Recipe);
        await s.UntilAsync(id, ShipmentState.AwaitingApproval);
        // Ab hier von Hand, damit zu sehen ist, was vor der Nachprüfung gilt
        await s.Server.Get<InspectionQueue>().StopAsync(default);
        await s.Server.Get<ScannerPool>().StopAsync(default);

        s.Server.Time.Advance(TimeSpan.FromDays(-1));
        await s.RenewSignaturesAsync();
        Assert.False(await s.CurrentAsync(id)); // geprüft mit den alten: So geht sie nicht hinaus

        await s.Server.Get<InspectionQueue>().DrainAsync(ownFiles: true);
        Assert.True(await s.CurrentAsync(id));
        Assert.Equal([InspectionCause.NewSignatures, InspectionCause.Submitted], (await s.RunsAsync(id)).Select(r => r.Cause));
    }
}
