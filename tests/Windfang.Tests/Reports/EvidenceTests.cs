// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text.Json.Nodes;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Reports;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Tests.Approval;

namespace Windfang.Tests.Reports;

/// <summary>Nachweis je Sendung und Zeitraum, Begleitzettel, CSV und XLSX.</summary>
public sealed class EvidenceTests
{
    [DbTheory]
    public async Task A_period_counts_and_lists_what_happened_in_it(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind, r => r with { EmergencyAllowed = true, AllowUnchecked = true });
        var before = gate.Server.Time.GetUtcNow().AddSeconds(-1);
        var first = await gate.SendAsync(("a.csv", "1"), ("=b.csv", "22"));
        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), first.Id, new DecisionInput(first.Version, "=1+1"));
        await (await gate.Server.SignInAsync("paul", side: Side.Plant, address: "10.9.8.7")).GetAsync($"/shipments/{first.Id}/package").Ok();
        gate.Inspections.Judge = _ => Verdict.Unchecked;
        gate.Server.Time.Advance(TimeSpan.FromHours(1));
        var second = await gate.SendAsync(("p.zap", "PK"));
        var waiting = await gate.Approvals.ExceptAsync(await gate.AsAsync("ivo"), second.Id, new DecisionInput(second.Version, "Projekt"));
        await gate.Approvals.EmergencyAsync(await gate.AsAsync("nora"), second.Id, new DecisionInput(waiting.Version, "Linie steht"), new ReauthenticationProof(WindfangFixture.Password, null));
        gate.Inspections.Judge = _ => Verdict.Blocked;
        gate.Server.Time.Advance(TimeSpan.FromHours(1));
        var third = await gate.SendAsync(("fund.csv", "x"));
        await gate.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO inspections (id, shipment_id, shipment_file_id, run, cause, state, created_at, attempts, next_at) VALUES ('i', @Id, 'f', 1, 'submitted', 'done', 0, 0, 0)", new { third.Id });
            foreach (var scanner in new[] { "a", "b" }) await tx.ExecuteAsync("INSERT INTO inspection_scans (inspection_id, scanner, scanner_name, outcome, threat, duration_ms) VALUES ('i', @scanner, 'Scanner', 'infected', 'Fund', 0)", new { scanner });
        });
        var after = gate.Server.Time.GetUtcNow().AddSeconds(1);

        var admin = await gate.Server.SignInAsync();
        string Query(DateTimeOffset from, DateTimeOffset until, string more = "") => $"?from={Uri.EscapeDataString(Times.Format(from))}&until={Uri.EscapeDataString(Times.Format(until))}{more}";
        var summary = (await admin.GetAsync("/reports/summary" + Query(before, after)).Ok()).Json;
        Assert.Equal((3, 4, 6L, 1, 1, 1, 1), ((int)summary["shipments"]!, (int)summary["files"]!, (long)summary["bytes"]!, (int)summary["threats"]!, (int)summary["exceptions"]!, (int)summary["emergencies"]!, (int)summary["unacknowledged"]!));
        Assert.Equal((1, 1, 1), ((int)summary["states"]!["collected"]!, (int)summary["states"]!["available"]!, (int)summary["states"]!["rejected"]!));
        await gate.Approvals.AcknowledgeAsync(await gate.AsAsync("frank"), second.Id, new DecisionInput(0));
        Assert.Equal(0, (int)(await admin.GetAsync("/reports/summary" + Query(before, after, "&route=" + gate.Route.Id)).Ok())["unacknowledged"]!);
        Assert.Equal(0, (int)(await admin.GetAsync("/reports/summary" + Query(before, after, "&route=andere")).Ok())["shipments"]!);
        Assert.Equal(1, (int)(await admin.GetAsync("/reports/summary" + Query(before.AddMinutes(30), after.AddMinutes(-30))).Ok())["shipments"]!);

        var page = (await admin.GetAsync("/reports/shipments" + Query(before, after)).Ok()).Json;
        Assert.Equal([first.Number, second.Number, third.Number], page["items"]!.AsArray().Select(i => (string)i!["number"]!));
        Assert.Equal(("Name paul", "package", 2, "10.9.8.7"), page["items"]![0]!["pickups"]![0] is { } p ? ((string)p["actor"]!["name"]!, (string)p["form"]!, (int)p["complete"]!, (string)p["address"]!) : default);
        Assert.Equal(["exception", "emergency", "acknowledged"], page["items"]![1]!["decisions"]!.AsArray().Select(d => (string)d!["kind"]!));
        Assert.Equal(second.Number, (string)(await admin.GetAsync("/reports/shipments" + Query(before, after, "&cursor=" + first.Id)).Ok())["items"]![0]!["number"]!);
        Assert.Equal("Rezepte", (string)(await admin.GetAsync("/reports/routes").Ok())["items"]![0]!["name"]!);

        // Tabelle: eine Zeile je Datei; was wie eine Formel aussieht, bleibt Text.
        var csv = (await admin.GetAsync("/reports/export" + Query(before, after, "&format=csv&language=de")).Ok()).Text;
        var lines = csv.TrimEnd().Split("\r\n");
        Assert.Equal(5, lines.Length);
        Assert.StartsWith("\uFEFFNummer;Abgegeben;Strecke;Von;Nach;Absender;", lines[0]);
        Assert.Contains("'=b.csv", lines[2]);
        Assert.Contains("Freigegeben: Name frank, =1+1", lines[1]); // steht mitten im Text, dort beginnt keine Zelle
        Assert.Contains("Testscanner: nichts gefunden", lines[1]);
        Assert.Contains("(10.9.8.7), 2 von 2 vollständig, 0 bestätigt", lines[1]);
        Assert.Contains("Notfreigabe: Name nora, Linie steht", lines[3]);
        var book = await admin.GetAsync("/reports/export" + Query(before, after, "&format=xlsx&language=en")).Ok();
        using var zip = new ZipArchive(new MemoryStream(book.Bytes));
        var sheet = await new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEndAsync();
        Assert.Contains("Emergency release: Name nora, Linie steht", sheet);
        Assert.Equal(5, sheet.Split("<row ").Length - 1);
        var json = (await admin.GetAsync("/reports/export" + Query(before, after, "&format=jsonl")).Ok()).Text.TrimEnd().Split('\n').Select(l => JsonNode.Parse(l)!).ToList();
        Assert.Equal(["a.csv", "=b.csv", "p.zap", "fund.csv"], json.Select(j => (string)j["file"]!));
        Assert.Equal(3L, await gate.Server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE area = 'reports' AND action = 'list.exported'")));

        foreach (var bad in new[] { Query(after, before), Query(before, before), Query(before, before.AddDays(367)) })
        {
            foreach (var path in new[] { "/reports/summary", "/reports/shipments", "/reports/export" }) await admin.GetAsync(path + bad).Fails(ReportsErrors.PeriodInvalid);
        }
        await admin.GetAsync("/reports/summary?from=gestern&until=heute").Fails(CommonErrors.BadRequest);
        await admin.GetAsync("/reports/shipments" + Query(before, after, "&cursor=x")).Fails(CommonErrors.BadRequest);
        await (await gate.Server.SignInWithAsync(Permissions.UsersView)).GetAsync("/reports/summary" + Query(before, after)).Fails(CommonErrors.Forbidden);
        await gate.Server.Get<IEvidence>().SummaryAsync(await gate.AsAsync("viktor"), new EvidencePeriod(before, after)).Throws(CommonErrors.Forbidden); // Betrachter der Anlage: Den Nachweis gibt es nur in der Verwaltung
    }

    [DbTheory]
    public async Task A_long_period_is_read_in_parts_without_gaps(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        var numbers = new List<string>();
        var start = gate.Server.Time.GetUtcNow().AddMinutes(-1);
        for (var i = 0; i < 120; i++) numbers.Add((await gate.SendAsync(("a.csv", $"{i}"))).Number);
        // Gleiche Zeit bei vielen: Dann entscheidet die Kennung, und keine fällt zwischen zwei Stücke.
        await gate.Server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE shipments SET submitted_at = (SELECT MIN(submitted_at) FROM shipments) WHERE number < 2140"));
        var found = new List<string>();
        await foreach (var item in gate.Server.Get<IEvidence>().PeriodAsync(gate.Server.System, new EvidencePeriod(start, gate.Server.Time.GetUtcNow().AddMinutes(1)))) found.Add(item.Shipment.Number);
        Assert.Equal(numbers.Order(), found.Order());
        var service = gate.Server.Get<EvidenceService>();
        var pages = new List<string>();
        string? cursor = null;
        do
        {
            var page = await service.PageAsync(gate.Server.System, new EvidencePeriod(start, gate.Server.Time.GetUtcNow().AddMinutes(1)), cursor, 40);
            pages.AddRange(page.Items.Select(i => i.Shipment.Number));
            cursor = page.Next;
        }
        while (cursor is not null);
        Assert.Equal(found, pages);
    }

    [DbTheory]
    public async Task The_slip_belongs_to_those_who_may_see_the_shipment(DatabaseKind kind)
    {
        await using var gate = await Gate.OpenAsync(kind);
        var sent = await gate.SendAsync();
        async Task<Answer> SlipAsync(string name, Side side) => await (await gate.Server.SignInAsync(name, side: side)).GetAsync($"/shipments/{sent.Id}/slip");
        foreach (var name in new[] { "frank", "ivo", "viktor" }) (await SlipAsync(name, Side.Plant)).IsOk();
        (await SlipAsync("lena", Side.Office)).IsOk();
        (await SlipAsync("lena", Side.Plant)).Is(CommonErrors.Forbidden); // abgeben kann sie nur im Büro
        (await SlipAsync("paul", Side.Plant)).Is(CommonErrors.NotFound); // noch nicht bereit
        await (await gate.Server.SignInAsync()).GetAsync($"/shipments/{sent.Id}/slip").Fails(CommonErrors.Forbidden); // Administrator ohne Recht an der Strecke

        await gate.Approvals.ApproveAsync(await gate.AsAsync("frank"), sent.Id, new DecisionInput(sent.Version));
        await (await gate.Server.SignInAsync("paul", side: Side.Plant, address: "10.9.8.7")).GetAsync($"/shipments/{sent.Id}/package").Ok();
        var slip = (await SlipAsync("paul", Side.Plant)).IsOk();
        Assert.Equal((sent.Number, "Rezepte", "office", "plant", "collected"), ((string)slip["number"]!, (string)slip["route"]!["name"]!, (string)slip["from"]!, (string)slip["to"]!, (string)slip["state"]!));
        Assert.DoesNotContain("10.9.8.7", slip.Text); // Adressen sieht nur die Verwaltung
        Assert.DoesNotContain("blob", slip.Text, StringComparison.OrdinalIgnoreCase);
    }
}
