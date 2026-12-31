// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using IctBaden.Inspection.Worker;
using Microsoft.Extensions.Logging;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Inspection;

/// <summary>Ordner und Programm, mit denen geprüft wird.</summary>
internal sealed class InspectionPlaces(DataFolder folder, WindfangOptions options)
{
    /// <summary>Große entpackte Dateien während der Prüfung, immer mit Wegwerfschlüssel.</summary>
    public string Unpacked { get; } = folder.Path(options.InspectionFolder);

    /// <summary>Der Ordner liegt nicht im Datenordner: Dann hat er sein eigenes Laufwerk und teilt sich den Platz mit niemandem.</summary>
    public bool IsApart => Path.GetRelativePath(folder.Root, Unpacked) is var relative && (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal));

    /// <summary>Klartext für Scanner, die eine Datei brauchen (Befehlszeile, Defender), nur solange sie lesen.</summary>
    public string Scanner { get; } = folder.Path(Path.Combine("tmp", "scanner"));

    public void Create()
    {
        folder.CreateFolder(Unpacked);
        folder.CreateFolder(Scanner);
    }

    /// <summary>
    /// Der Hilfsprozess ist dieses Programm selbst. Läuft es über <c>dotnet</c> (Entwicklung, Tests), steht es als <c>windfang.dll</c> im eigenen Ordner.
    /// </summary>
    public static IsolatedInspectorOptions Worker(string unpacked, Func<ITempSpace> space)
    {
        const string command = "inspect-worker", name = "windfang";
        var own = Environment.ProcessPath;
        if (own is not null && Path.GetFileNameWithoutExtension(own).Equals(name, StringComparison.OrdinalIgnoreCase)) return new() { Program = own, Arguments = [command], TempFolder = unpacked, TempSpace = space };
        var dotnet = own is not null && Path.GetFileNameWithoutExtension(own).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? own
            : Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root ? Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet") : "dotnet";
        return new() { Program = dotnet, Arguments = [Path.Combine(AppContext.BaseDirectory, name + ".dll"), command], TempFolder = unpacked, TempSpace = space };
    }
}

/// <summary>Räumt beim Start weg, was ein harter Abbruch liegen ließ: entpackte Teile und vor allem Klartext für Scanner.</summary>
internal sealed class InspectionStart(InspectionPlaces places, IsolatedInspector inspector, ILogger<InspectionStart> log) : IStartupStep
{
    public Task RunAsync(CancellationToken ct)
    {
        places.Create();
        try
        {
            inspector.RemoveLeftovers();
            foreach (var file in Directory.EnumerateFiles(places.Scanner)) File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Reste früherer Prüfungen ließen sich nicht löschen: {Message}", ex.Message);
        }
        return Task.CompletedTask;
    }
}

/// <summary>
/// Nach dem Zurückspielen einer Sicherung gilt keine Prüfung mehr: Der Inhalt kann ein anderer Stand sein, und die Signaturen sind es bestimmt. Alles, was noch unterwegs ist, kommt noch einmal an
/// die Reihe, sobald die Scanner bereit sind. Den Zustand der Sendungen selbst stellt deren Modul um.
/// </summary>
internal sealed class InspectionRestore(Clock clock) : IRestoreCleanup
{
    public async Task RunAsync(DbTx tx, CancellationToken ct)
    {
        var now = clock.UnixMs;
        await tx.ExecuteAsync("UPDATE inspections SET state = 'queued', next_at = @now WHERE state = 'running'", new { now });
        await tx.ExecuteAsync(
            """
            UPDATE inspections SET next_at = @now WHERE state IN ('done', 'failed') AND run = (SELECT MAX(x.run) FROM inspections x WHERE x.shipment_file_id = inspections.shipment_file_id)
                AND shipment_id IN (SELECT id FROM shipments WHERE state IN ('checking', 'held', 'awaitingApproval', 'available'))
            """, new { now });
        await tx.ExecuteAsync("DELETE FROM scanner_checks"); // erzählen von einem Server, den es so nicht mehr gibt
    }
}

/// <summary>Hinweise zu Scannern; <c>windfang status</c> leitet daraus seinen Rückgabewert ab. Alles aus der Datenbank, damit es auch dort stimmt.</summary>
internal sealed class InspectionNotices(Db db, Clock clock) : INoticeSource
{
    private const string Link = "#/scanner";

    /// <summary>So lange nach einer Änderung laufen die Proben womöglich noch.</summary>
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(15);

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        if (!context.Access.Has(Permissions.ScannersView)) return [];
        var now = clock.Now;
        var (scanners, active) = await db.ReadAsync(async r => (await ScannerState.LoadAsync(r), await r.ScalarAsync<long>("SELECT COUNT(*) FROM routes WHERE state = 'active'")), ct);
        var notices = new List<Notice>();
        if (active > 0 && InspectionService.Required(scanners).Count == 0) notices.Add(new Notice("scanner.none", NoticeSeverity.Critical, "scanners.notice.none") { Link = Link });
        foreach (var state in scanners.Where(s => s.Row.Enabled))
        {
            var reason = state.Reason(now);
            if (reason == ScannerReasons.NotChecked && now - state.Row.UpdatedAt < Settling) continue;
            var args = new Dictionary<string, object?> { ["scanner"] = state.Row.Name };
            if (reason is not null)
            {
                args["reason"] = new LocalizedText(ScannerTexts.Reason(reason)!);
                notices.Add(new Notice("scanner.notReady." + state.Row.Id, state.Row.Required && active > 0 ? NoticeSeverity.Critical : NoticeSeverity.Warning, state.Row.Required ? "scanners.notice.notReady" : "scanners.notice.optionalNotReady")
                {
                    Args = args, Link = Link, Since = state.Last?.At,
                });
            }
            else if (state.Warnings(now).Contains(ScannerWarnings.SignaturesAging))
            {
                args["days"] = (int)(now - state.Last!.SignaturesAt!.Value).TotalDays;
                args["max"] = state.Config.MaxDays;
                notices.Add(new Notice($"scanner.aging.{state.Row.Id}.{state.Last.SignaturesAt:yyyyMMdd}", NoticeSeverity.Warning, "scanners.notice.aging") { Args = args, Link = Link });
            }
        }
        return notices;
    }
}

/// <summary>Messwerte der Prüfung.</summary>
internal sealed class InspectionMetrics(Db db, Clock clock) : IMetricSource
{
    public async Task CollectAsync(MetricWriter writer, CancellationToken ct)
    {
        var now = clock.Now;
        var (scanners, waiting, running, retrying) = await db.ReadAsync(async r => (await ScannerState.LoadAsync(r), await r.ScalarAsync<long>("SELECT COUNT(*) FROM inspections WHERE state = 'queued'"),
            await r.ScalarAsync<long>("SELECT COUNT(*) FROM inspections WHERE state = 'running'"), await r.ScalarAsync<long>("SELECT COUNT(*) FROM inspections WHERE state = 'failed' AND next_at > 0")), ct);
        writer.Gauge("windfang_inspections_waiting", "Files waiting for their inspection.", waiting);
        writer.Gauge("windfang_inspections_running", "Files being inspected.", running);
        writer.Gauge("windfang_inspections_retrying", "Files held for a technical reason; the server tries again.", retrying);
        foreach (var state in scanners.Where(s => s.Row.Enabled))
        {
            (string, string)[] labels = [("scanner", state.Row.Name), ("required", state.Row.Required ? "yes" : "no")];
            writer.Gauge("windfang_scanner_ready", "1 if the scanner may decide about files.", state.IsReady(now) ? 1 : 0, labels);
            if (state.Last?.SignaturesAt is { } at) writer.Gauge("windfang_scanner_signature_age_seconds", "Age of the signatures.", (now - at).TotalSeconds, labels);
        }
    }
}
