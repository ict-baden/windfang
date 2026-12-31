// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using IctBaden.Inspection.Scanners;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using ScannerKind = Windfang.Core.Inspection.ScannerKind;

namespace Windfang.Tests.Inspection;

/// <summary>Scanner einrichten, proben und überwachen.</summary>
public sealed class ScannerTests
{
    private static readonly string Program = OperatingSystem.IsWindows() ? "C:/scanner/scan.exe" : "/opt/scanner/scan";

    [DbTheory]
    public async Task A_scanner_is_tested_after_every_change_and_reports_what_it_can(DatabaseKind kind)
    {
        await using var s = await InspectionServer.StartAsync(kind);
        var admin = await s.Server.SignInAsync();
        using var events = await admin.EventsAsync("scanners");
        var scanner = (await admin.GetAsync($"/scanners/{s.ScannerId}").Ok()).Json;
        Assert.Equal((true, "clamAv", null, false), ((bool)scanner["ready"]!, (string?)scanner["kind"], (string?)scanner["reason"], (bool)scanner["testing"]!));
        Assert.StartsWith("ClamAV 1.4.7", (string?)scanner["engineVersion"], StringComparison.Ordinal);
        Assert.Equal(["selfTest", "harmless", "limit", "overrun"], scanner["tests"]![0]!["steps"]!.AsArray().Select(x => (string)x!["step"]!));
        Assert.All(scanner["tests"]![0]!["steps"]!.AsArray(), x => Assert.True((bool)x!["passed"]!));

        // Name und Pflicht ändern nichts am Scanner: Er bleibt bereit und wird nicht neu geprobt
        var renamed = (await admin.PatchAsync($"/scanners/{s.ScannerId}", new { name = "ClamAV Keller", version = (int)scanner["version"]! }).Ok()).Json;
        Assert.True((bool)renamed["ready"]!);

        // Andere Einstellungen gelten erst nach neuen Proben
        var settings = scanner["settings"]!.DeepClone();
        settings["maxMegabytes"] = 2;
        var changed = (await admin.PatchAsync($"/scanners/{s.ScannerId}", new JsonObject { ["settings"] = settings, ["version"] = (int)renamed["version"]! }.ToJsonString()).Ok()).Json;
        Assert.Equal((false, "scanners.reason.not-checked"), ((bool)changed["ready"]!, (string?)changed["reason"]));
        await s.UntilReadyAsync(true);
        Assert.NotNull(await events.NextAsync("scanners"));

        await s.Server.Get<ScannerPool>().StartTestAsync(s.ScannerId, default);
        await admin.PatchAsync($"/scanners/{s.ScannerId}", new { name = "Alt", version = 1 }).Fails(CommonErrors.Changed);
        var tested = await admin.GetAsync("/audit?filter.area=inspection").Ok();
        Assert.Contains("scanner.created", tested.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_test_says_which_one_and_why()
    {
        await using var s = await InspectionServer.StartAsync();
        var admin = await s.Server.SignInAsync();
        s.Clamd.Mood = ClamdMood.Blind;
        await s.RenewSignaturesAsync();
        var scanner = (await admin.GetAsync($"/scanners/{s.ScannerId}").Ok()).Json;
        Assert.Equal("scanners.reason.self-test-missed", (string?)scanner["reason"]);
        var step = Assert.Single(scanner["tests"]![0]!["steps"]!.AsArray())!;
        Assert.Equal(("selfTest", false, "scanners.reason.self-test-missed"), ((string)step["step"]!, (bool)step["passed"]!, (string?)step["reason"]));
        // Strecken sind in Betrieb: Der Hinweis ist ernst und steht auch in „windfang status“
        var notices = await s.Server.Get<NoticeService>().GetAsync(new NoticeContext(s.Server.System, false));
        Assert.Contains(notices, n => n is { Key: "scanners.notice.notReady", Severity: NoticeSeverity.Critical });
        Assert.Contains("windfang_scanner_ready{scanner=\"ClamAV\",required=\"yes\"} 0", (await admin.GetAsync("~/metrics").Ok()).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Old_signatures_warn_first_and_then_stop_the_scanner()
    {
        await using var s = await InspectionServer.StartAsync();
        async Task<ScannerDetail> DetailAsync() => await s.Server.Get<ScannerService>().GetAsync(s.Server.System, s.ScannerId);
        // Nur gerechnet aus dem, was in der Datenbank steht: So stimmt es auch, wenn der Scanner gerade schweigt
        async Task AgeAsync(int days) => await s.Server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("DELETE FROM scanner_checks");
            await tx.ExecuteAsync("INSERT INTO scanner_checks (id, scanner_id, at, ready, engine, signatures_at, signature_stamp) VALUES (@id, @scanner, @now, 1, 'x', @at, '1')",
                new { id = Ids.New(), scanner = s.ScannerId, now = s.Server.Get<Clock>().UnixMs, at = s.Server.Get<Clock>().Now.AddDays(-days) });
        });
        await s.Server.Get<ScannerPool>().StopAsync(default);
        await AgeAsync(1);
        Assert.True(await DetailAsync() is { Ready: true, Warnings: [] });
        await AgeAsync(4);
        Assert.True(await DetailAsync() is { Ready: true, Warnings: ["scanners.warning.signatures-aging"] });
        Assert.Contains(await s.Server.Get<NoticeService>().GetAsync(new NoticeContext(s.Server.System, false)), n => n.Key == "scanners.notice.aging" && (int)n.Args["days"]! == 4);
        await AgeAsync(8);
        Assert.True(await DetailAsync() is { Ready: false, Reason: "scanners.reason.signatures-stale" });
        Assert.False(await s.ReadyAsync());
        // Fragt der Server nicht mehr, gilt auch „bereit“ nicht mehr
        await AgeAsync(0);
        Assert.True(await s.ReadyAsync());
        s.Server.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal("scanners.reason.not-checked", (await DetailAsync()).Reason);
    }

    [Fact]
    public async Task The_last_required_scanner_stays_while_routes_are_active()
    {
        await using var s = await InspectionServer.StartAsync();
        var admin = await s.Server.SignInAsync();
        var path = $"/scanners/{s.ScannerId}";
        await admin.DeleteAsync(path + "?version=1").Fails(InspectionErrors.LastScanner);
        await admin.PatchAsync(path, new { enabled = false, version = 1 }).Fails(InspectionErrors.LastScanner);
        await admin.PatchAsync(path, new { required = false, version = 1 }).Fails(InspectionErrors.LastScanner);

        var second = (await admin.PostAsync("/scanners", new { name = "Zweiter", kind = "clamAv", settings = new { address = s.Clamd.Address, maxMegabytes = 1 } }).Ok()).Json;
        await admin.DeleteAsync(path + "?version=1").Ok();
        await s.UntilReadyAsync(true);
        await s.Server.Get<RouteService>().UpdateAsync(s.Server.System, s.Route.Id, new RouteInput { State = RouteState.Paused }, s.Route.Version);
        await admin.DeleteAsync($"/scanners/{second["id"]}?version=1").Ok();
        Assert.Empty((await admin.GetAsync("/scanners").Ok()).Json["items"]!.AsArray());
    }

    [Fact]
    public async Task Settings_are_checked_and_programs_only_come_from_the_file()
    {
        var command = new CommandProfile { Program = Program, Arguments = ["{file}"], CleanExitCodes = [0], InfectedExitCodes = [1] };
        await using var server = await WindfangFixture.StartAsync(configure: o => o with { ScannerCommands = new Dictionary<string, CommandProfile> { ["haus"] = command } }, services: InspectionServer.Replicas);
        var admin = await server.SignInAsync();
        var options = (await admin.GetAsync("/scanners/options").Ok()).Json;
        Assert.Equal(["haus"], options["commands"]!.AsArray().Select(c => (string)c!));
        Assert.DoesNotContain("demo", options["kinds"]!.AsArray().Select(c => (string)c!));

        async Task<Answer> TryAsync(string kind, object settings, string name = "x") => await admin.PostAsync("/scanners", new { name, kind, settings });
        Assert.Equal(["scanners.problem.address"], (await TryAsync("clamAv", new { address = "127.0.0.1:3310" })).Is(CommonErrors.Invalid).FieldErrors("settings.address"));
        Assert.Equal(["scanners.problem.max-bytes"], (await TryAsync("clamAv", new { address = "tcp://127.0.0.1:3310", maxMegabytes = 4000 })).Is(CommonErrors.Invalid).FieldErrors("settings.maxMegabytes"));
        Assert.Equal(["scanners.problem.age"], (await TryAsync("clamAv", new { address = "tcp://127.0.0.1:3310", warnDays = 9 })).Is(CommonErrors.Invalid).FieldErrors("settings.maxDays"));
        Assert.Equal(["scanners.problem.demo-only"], (await TryAsync("demo", new { })).Is(CommonErrors.Invalid).FieldErrors("kind"));
        (await TryAsync("command", new { address = Program })).Is(InspectionErrors.CommandUnknown);
        (await admin.PostAsync("/scanners", new { name = "x", kind = "command", settings = new { address = "haus", program = Program } })).Is(CommonErrors.Invalid);
        (await admin.PostAsync("/scanners", new { name = "x" })).Is(CommonErrors.Invalid);

        // Das Programm gibt es nicht: eingerichtet, aber nie bereit, und ohne ihn beginnt keine Strecke
        var scanner = (await TryAsync("command", new { address = "haus", maxMegabytes = 1 })).IsOk().Json;
        await InspectionServer.WaitAsync(async () => (string?)(await admin.GetAsync($"/scanners/{scanner["id"]}").Ok()).Json["reason"] == "scanners.reason.unreachable", () => "Kein Grund genannt.");
        (await TryAsync("command", new { address = "haus" })).Is(CommonErrors.NameTaken);
        await admin.PostAsync("/routes", new { name = "Rezepte", from = "office", state = "active" }).Fails(RoutesErrors.NoScanner);
        Assert.Equal(["access:open", "scanners:open", "route:waiting", "people:open"], (await admin.GetAsync("/setup/steps").Ok()).Json["items"]!.AsArray().Select(x => $"{x!["id"]}:{x["state"]}"));

        // Verschwindet der Eintrag aus der Datei, bleibt der Scanner sichtbar und gesperrt
        await server.RestartAsync(o => o with { ScannerCommands = new Dictionary<string, CommandProfile>() }, InspectionServer.Replicas);
        await InspectionServer.WaitAsync(async () => (await server.Get<ScannerService>().ListAsync(server.System))[0].Reason == "scanners.reason.settings", () => "Der fehlende Eintrag fiel nicht auf.");
    }

    [Fact]
    public async Task Seeing_is_not_managing()
    {
        await using var s = await InspectionServer.StartAsync();
        var viewer = await s.Server.SignInWithAsync(Permissions.ScannersView);
        await viewer.GetAsync($"/scanners/{s.ScannerId}").Ok();
        await viewer.PostAsync($"/scanners/{s.ScannerId}/test").Fails(CommonErrors.Forbidden);
        await Assert.ThrowsAsync<ApiException>(async () => await s.Server.Get<ScannerService>().DeleteAsync((await s.Server.Get<IAccessFactory>().ForUserAsync((await s.Server.CreateUserAsync("nurlesen", Permissions.ScannersView)).Id, Side.Management))!, s.ScannerId, 1));
    }

    /// <summary>Jeder Grund und jede Warnung der Prüf-Engine hat einen Satz, auch in anderen Sprachen (gleiche Schlüssel prüft tests/ui).</summary>
    [Fact]
    public async Task Every_reason_and_warning_has_a_text()
    {
        await using var server = await WindfangFixture.StartEmptyAsync();
        var texts = server.Get<ITexts>();
        string[] problems = ["id", "max-bytes", "parallel", "duration", "age", "address", "command-unknown", "work-folder", "windows-only", "demo-only", "kind", "command-program", "command-file", "command-exit-codes", "command-signatures", "command-pattern"];
        var keys = ScannerReasons.All.Append(ScannerPool.Misconfigured).Select(r => ScannerTexts.Reason(r)!).Concat(ScannerWarnings.All.Select(ScannerTexts.Warning)).Concat(problems.Select(p => ScannerTexts.Problem("settings." + p)));
        Assert.Equal([], keys.Where(k => !texts.Has(k)));
        var source = string.Concat(Directory.EnumerateFiles(Path.Combine(RepositoryFolder(), "src", "Windfang.Core", "Inspection"), "*.cs").Select(File.ReadAllText));
        Assert.Equal([], System.Text.RegularExpressions.Regex.Matches(source, "\"((?:inspection\\.reason|scanners\\.notice|mail\\.lateThreat)\\.\\w+)\"").Select(m => m.Groups[1].Value).Distinct().Where(k => !texts.Has(k)));
    }

    private static string RepositoryFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder.FullName, "Windfang.slnx"))) folder = folder.Parent!;
        return folder.FullName;
    }
}
