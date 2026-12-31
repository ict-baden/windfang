// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Diagnostics;
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;

namespace Windfang.Core.Inspection;

/// <summary>
/// Arbeitet die Warteschlange der Prüfungen ab: Dateiprüfung im Hilfsprozess, dann alle Scanner, dann das Urteil über die Sendung. Sie steht in der Tabelle <c>inspections</c> und übersteht Abstürze:
/// Ein Lauf gehört seinem Knoten nur, solange der sich meldet. Wiederholt, was technisch scheiterte, sobald alle Pflicht-Scanner bereit sind, und prüft Bereitliegendes neu, wenn es neue
/// Signaturen gibt.
/// </summary>
internal sealed class InspectionQueue(
    Db db, InspectionService inspections, ScannerPool pool, IFileInspector inspector, IRoutes routes, IEventHub events,
    InspectionSignal signal, Clock clock, IServiceProvider services, ILogger<InspectionQueue> log, InspectionTimes? times = null) : BackgroundService
{
    /// <summary>So oft darf der Server bei derselben Prüfung ausfallen; danach gilt die Datei als Ursache.</summary>
    private const int MaxAttempts = 3;

    /// <summary>So viele Sendungen vergleicht eine Abfrage mit dem Stand der Signaturen.</summary>
    private const int SweepSize = 200;

    // Erst beim Aufruf geholt: Diese Module benutzen ihrerseits die Prüfung
    private IVault Vault => services.GetRequiredService<IVault>();

    private IShipments Shipments => services.GetRequiredService<IShipments>();

    private IShipmentFlow Flow => services.GetRequiredService<IShipmentFlow>();

    private IApprovals Approvals => services.GetRequiredService<IApprovals>();

    private readonly InspectionTimes _times = times ?? new InspectionTimes();
    private readonly ConcurrentDictionary<string, Running> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _served = new(StringComparer.Ordinal);
    private long _turn;
    private long _sweptAt;
    private string? _sweptStamps;
    private volatile bool _vaultAway;

    /// <summary>Dateien zugleich. Jede braucht einen Hilfsprozess mit bis zu 1 GB Speicher.</summary>
    private int Slots => _times.Slots;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await HasVaultAsync(stoppingToken))
                {
                    await RetryAsync(stoppingToken);
                    await RenewAsync(stoppingToken);
                    while (_running.Count < Slots && await ClaimAsync(stoppingToken) is { } run) Start(run, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning("Die Warteschlange der Prüfungen ist gerade nicht erreichbar: {Message}", ex.Message);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            await signal.WaitAsync(_times.Poll, stoppingToken);
        }
        await Task.WhenAll(_running.Values.Select(r => r.Work)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// Arbeitet sofort alles ab, was jetzt ansteht, und kehrt erst danach zurück: für Beispieldaten, deren Uhr springt. Läuft, bevor der Server Anfragen annimmt.
    /// </summary>
    /// <param name="ownFiles">Nur selbst erzeugte Dateien: Sie werden in diesem Prozess geprüft, das spart je Datei den Hilfsprozess.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task DrainAsync(bool ownFiles, CancellationToken ct = default)
    {
        await pool.RefreshAsync(ct);
        await RetryAsync(ct);
        await RenewAsync(ct, always: true);
        while (await ClaimAsync(ct) is { } run) await WorkAsync(run, ownFiles ? new FileInspector() : inspector, ct);
    }

    // ---------- Wiederholen und erneuern ----------

    /// <summary>
    /// Ohne den Tresor beginnt nichts: Jeder Versuch scheiterte, und mit jedem würde die Pause bis zum nächsten länger. Ist er wieder da, kommt gleich an die Reihe, was noch auf einen späteren
    /// Versuch wartet, so wie bei der Rückkehr eines Scanners.
    /// </summary>
    private async Task<bool> HasVaultAsync(CancellationToken ct)
    {
        if (!await db.ReadAsync(r => Vault.IsReadyAsync(r), ct))
        {
            if (!_vaultAway) log.LogWarning("Der Tresor ist nicht da. Bis er zurück ist, warten alle Prüfungen.");
            _vaultAway = true;
            return false;
        }
        if (!_vaultAway) return true;
        await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE inspections SET next_at = @now WHERE state = 'failed' AND next_at > @now", new { now = clock.UnixMs }), ct);
        _vaultAway = false;
        log.LogInformation("Der Tresor ist wieder da; die Prüfungen gehen weiter.");
        return true;
    }

    /// <summary>
    /// Versucht wieder, was technisch scheiterte und an der Reihe ist. Solange ein Pflicht-Scanner fehlt, geschieht nichts: Es käme dasselbe heraus, und die Zeitleiste liefe voll.
    /// </summary>
    private async Task RetryAsync(CancellationToken ct)
    {
        var due = await db.ReadAsync(async r => await inspections.IsReadyAsync(r) ? await r.QueryAsync<string>(
            "SELECT DISTINCT shipment_id FROM inspections WHERE state IN ('failed', 'done') AND next_at > 0 AND (next_at <= @now OR next_at > @latest)", new { now = clock.UnixMs, latest = clock.Now + 2 * _times.Retries[^1] }) : [], ct);
        foreach (var id in due) await db.WriteAsync(tx => RetryAsync(tx, id), ct);
    }

    private async Task RetryAsync(DbTx tx, string shipmentId)
    {
        await InspectionService.LockAsync(tx, shipmentId);
        var runs = await InspectionService.LatestAsync(tx, [shipmentId]);
        var due = runs.Where(r => !r.IsOpen && r.NextAt > 0).ToList();
        if (due.Count == 0 || runs.Any(r => r.IsOpen)) return;
        // Ein beendeter Lauf mit Termin stammt aus einer zurückgespielten Sicherung
        var cause = due.Any(r => r.StateValue == InspectionState.Done) ? InspectionCause.Restored : InspectionCause.Retry;
        switch (await Shipments.GetAsync(tx, shipmentId))
        {
            case { State: ShipmentState.Checking }:
                await inspections.EnqueueAsync(tx, shipmentId, cause, urgent: false);
                break;
            case { State: ShipmentState.Held, StateReason: null or { Hold: null or HoldKind.Technical } }:
                await Flow.MoveAsync(tx, shipmentId, ShipmentState.Held, ShipmentState.Checking, Actor.System(), new ShipmentReason("inspection.reason.retry"));
                await inspections.EnqueueAsync(tx, shipmentId, cause, urgent: false);
                break;
            case { State: ShipmentState.AwaitingApproval or ShipmentState.Available or ShipmentState.Collected } when await HasContentAsync(tx, shipmentId):
                await inspections.EnqueueAsync(tx, shipmentId, InspectionCause.NewSignatures, urgent: false);
                break;
            default:
                await tx.ExecuteAsync("UPDATE inspections SET next_at = 0 WHERE shipment_id = @shipmentId AND state IN ('failed', 'done') AND next_at > 0", new { shipmentId });
                break;
        }
    }

    /// <summary>Reiht ein, was auf Freigabe wartet, bereitliegt oder abgeholt und noch vorhanden ist, aber mit einem älteren Stand der Signaturen geprüft wurde.</summary>
    private async Task RenewAsync(CancellationToken ct, bool always = false)
    {
        var scanners = await db.ReadAsync(r => ScannerState.LoadAsync(r, clock), ct);
        var required = InspectionService.Required(scanners);
        if (required.Count == 0 || !required.TrueForAll(s => s.IsReady(clock.Now))) return;
        var stamps = string.Join('|', required.Select(s => $"{s.Row.Id}={s.Good?.SignatureStamp}"));
        if (!always && stamps == _sweptStamps && Stopwatch.GetElapsedTime(_sweptAt) < _times.Sweep) return;

        // Ohne Zeile in „shipments“ entscheidet allein die Auskunft des Moduls (unten)
        var candidates = await db.ReadAsync(r => r.QueryAsync<string>(
            """
            SELECT DISTINCT i.shipment_id FROM inspections i LEFT JOIN shipments s ON s.id = i.shipment_id
            WHERE s.id IS NULL OR (s.state IN ('awaitingApproval', 'available', 'collected')
                AND NOT EXISTS (SELECT 1 FROM shipment_files f JOIN vault_blobs b ON b.id = f.blob_id WHERE f.shipment_id = s.id AND b.state = 'erased'))
            """), ct);
        var outdated = new List<string>();
        foreach (var part in candidates.Chunk(SweepSize))
        {
            outdated.AddRange(await db.ReadAsync(async r =>
            {
                var runs = await InspectionService.LatestAsync(r, part);
                var scans = await InspectionService.ScansAsync(r, runs.Where(x => x.StateValue == InspectionState.Done).Select(x => x.Id));
                return runs.GroupBy(x => x.ShipmentId).Where(g => g.All(x => x.StateValue == InspectionState.Done && x.NextAt == 0) && g.Any(x => !inspections.IsCurrent(x, scans[x.Id], required))).Select(g => g.Key).ToList();
            }, ct));
        }
        foreach (var id in outdated)
        {
            await db.WriteAsync(async tx =>
            {
                if (await Shipments.GetAsync(tx, id) is not { State: ShipmentState.AwaitingApproval or ShipmentState.Available or ShipmentState.Collected } || !await HasContentAsync(tx, id)) return;
                await inspections.EnqueueAsync(tx, id, InspectionCause.NewSignatures, urgent: false);
            }, ct);
        }
        (_sweptStamps, _sweptAt) = (stamps, Stopwatch.GetTimestamp());
    }

    private async Task<bool> HasContentAsync(DbSession session, string shipmentId)
    {
        foreach (var file in await Shipments.FilesAsync(session, shipmentId))
        {
            if ((await Vault.GetAsync(session, file.BlobId))?.State != BlobState.Sealed) return false;
        }
        return true;
    }

    // ---------- Ein Lauf ----------

    private sealed record Claimed(WaitingRow Run, int Attempt);

    private sealed record Running(Task Work, bool Background, bool Large, string Owner);

    /// <summary>Wartender Lauf mit dem, für wen er ist.</summary>
    private sealed record WaitingRow : RunRow
    {
        public string Owner { get; set; } = "";

        public long Size { get; set; }

        /// <summary>0: Jemand wartet darauf. 1: Bereitliegendes, das im Hintergrund erneuert wird. 2: dasselbe für schon Abgeholtes, das selten noch einmal jemand braucht.</summary>
        public int Background { get; set; }
    }

    private async Task<Claimed?> ClaimAsync(CancellationToken ct)
    {
        // Erneuern soll nie alle Plätze belegen
        var reserve = Slots > 1 && _running.Values.Count(r => r.Background) >= Slots - 1;
        // Große Dateien warten am Scanner aufeinander. Belegten sie dabei alle Plätze, stünde auch alles Kleine
        var smaller = _running.Values.Count(r => r.Large) >= Math.Max(1, Slots / 2) ? _times.LargeBytes : long.MaxValue;
        // Je Absender nur seine nächsten: Wer 200 große Dateien schickt, soll niemanden hinter sich stundenlang aufhalten
        var waiting = await db.ReadAsync(r => r.QueryAsync<WaitingRow>(
            """
            SELECT id, shipment_id, shipment_file_id, run, cause, state, attempts, next_at, owner, size, background FROM (
                SELECT i.id, i.shipment_id, i.shipment_file_id, i.run, i.cause, i.state, i.attempts, i.next_at, i.created_at, COALESCE(s.sender_id, i.shipment_id) AS owner, COALESCE(f.size, 0) AS size,
                    CASE WHEN i.cause <> 'newSignatures' OR i.next_at = 0 THEN 0 WHEN s.state = 'collected' THEN 2 ELSE 1 END AS background,
                    ROW_NUMBER() OVER (PARTITION BY COALESCE(s.sender_id, i.shipment_id), CASE WHEN i.cause <> 'newSignatures' OR i.next_at = 0 THEN 0 WHEN s.state = 'collected' THEN 2 ELSE 1 END ORDER BY i.next_at, i.created_at, i.id) AS place
                FROM inspections i LEFT JOIN shipments s ON s.id = i.shipment_id LEFT JOIN shipment_files f ON f.id = i.shipment_file_id
                WHERE (i.state = 'queued' OR (i.state = 'running' AND (i.next_at <= @now OR i.next_at > @latest))) AND COALESCE(f.size, 0) < @smaller
            ) w WHERE place <= @most ORDER BY background, place, next_at, created_at, id LIMIT 200
            """, new { now = clock.UnixMs, latest = clock.Now + 2 * _times.Claim, most = Slots + 1, smaller }), ct);
        // Reihum: zuerst, wer gerade am wenigsten Plätze hat, dann, wer am längsten nicht dran war
        var busy = _running.Values.CountBy(r => r.Owner).ToDictionary(StringComparer.Ordinal);
        var ordered = waiting.OrderBy(r => r.Background).ThenBy(r => busy.GetValueOrDefault(r.Owner)).ThenBy(r => _served.GetValueOrDefault(r.Owner));
        foreach (var run in ordered.Where(r => !_running.ContainsKey(r.Id) && !(reserve && r.Background > 0)))
        {
            var taken = await db.WriteAsync(tx => tx.ExecuteAsync(
                "UPDATE inspections SET state = 'running', started_at = @now, attempts = attempts + 1, next_at = @until WHERE id = @Id AND state = @State AND attempts = @Attempts",
                new { run.Id, run.State, run.Attempts, now = clock.UnixMs, until = clock.Now + _times.Claim }), ct);
            if (taken != 1) continue;
            // Wer fehlt, gilt als lange nicht dran gewesen; vergessen schadet also nicht
            if (_served.Count >= 1000) _served.Clear();
            _served[run.Owner] = ++_turn;
            return new Claimed(run, run.Attempts + 1);
        }
        return null;
    }

    private void Start(Claimed claimed, CancellationToken ct)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _running[claimed.Run.Id] = new Running(RunAsync(), claimed.Run.Background > 0, claimed.Run.Size >= _times.LargeBytes, claimed.Run.Owner);
        ready.SetResult();

        async Task RunAsync()
        {
            await ready.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            try
            {
                await WorkAsync(claimed, inspector, ct);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!ct.IsCancellationRequested) log.LogError(ex, "Eine Prüfung ließ sich nicht abschließen; sie wird später wiederholt.");
            }
            finally
            {
                _running.TryRemove(claimed.Run.Id, out _);
                signal.Wake();
            }
        }
    }

    private async Task WorkAsync(Claimed claimed, IFileInspector fileInspector, CancellationToken ct)
    {
        using var held = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var alive = KeepAsync(claimed, held);
        try
        {
            var work = await db.ReadAsync(r => LoadAsync(r, claimed.Run), held.Token);
            if (work is null)
            {
                await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE inspections SET state = 'failed', verdict = 'unchecked', finished_at = @now, next_at = 0 WHERE id = @Id", new { claimed.Run.Id, now = clock.UnixMs }), held.Token);
                return;
            }
            Announce(work.Shipment);
            var examined = claimed.Attempt > MaxAttempts ? new Examined(Failure(FindingIds.InspectionCrashed), [], clock.Now) : await ExamineAsync(work, fileInspector, held.Token);
            // Ging dabei der Tresor verloren, sagt das nichts über die Datei: kein Fehlversuch, sie wartet auf ihn
            if (Judgement.Of(work.File.Name, examined.Report, examined.Scans).Technical && !await HasVaultAsync(held.Token)) await ReleaseAsync(claimed);
            else await db.WriteAsync(tx => FinishAsync(tx, claimed, work, examined), held.Token);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Der Server hält an: kein Ausfall, der zählt. Nach dem Start geht es von vorn los
            await ReleaseAsync(claimed);
            throw;
        }
        finally
        {
            await held.CancelAsync();
            await alive.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private sealed record Work(ShipmentInfo Shipment, ShipmentFileInfo File, RouteInfo Route, InspectionPolicy Policy, IReadOnlyList<ScannerRow> Scanners);

    /// <summary>Was Prüfung und Scanner sagen.</summary>
    /// <param name="Report">Befund der Prüf-Engine.</param>
    /// <param name="Scans">Antworten der Scanner.</param>
    /// <param name="Began">Bevor der erste Scanner etwas zu sehen bekam. Aus der Dauer der Scans lässt sich das nicht errechnen: Auspacken und Warten auf einen Platz fehlen darin.</param>
    private sealed record Examined(InspectionReport Report, IReadOnlyList<Scan> Scans, DateTimeOffset Began);

    private async Task<Work?> LoadAsync(DbSession session, RunRow run)
    {
        var shipment = await Shipments.GetAsync(session, run.ShipmentId);
        var file = (await Shipments.FilesAsync(session, run.ShipmentId)).FirstOrDefault(f => f.Id == run.ShipmentFileId);
        if (shipment is null || file is null || await routes.GetAsync(session, shipment.RouteId) is not { } route) return null;
        return new Work(shipment, file, route, route.Policy with { CustomTypes = await routes.FileTypesAsync(session) }, await session.QueryAsync<ScannerRow>("SELECT * FROM scanners WHERE enabled = 1 ORDER BY name_key, id"));
    }

    private async Task<Examined> ExamineAsync(Work work, IFileInspector fileInspector, CancellationToken ct)
    {
        await pool.FirstProbesAsync(ct);
        var scanners = await pool.GetAsync(work.Scanners, ct);
        // Kein Eintrag eines Archivs darf größer sein als das, was die Pflicht-Scanner nachweislich ganz lesen
        var policy = ScannerLimits.Apply(work.Policy, work.Scanners.Zip(scanners).Where(s => s.First.Required).Select(s => s.Second).OfType<IScanner>());
        var began = clock.Now;
        InspectionReport report;
        // Was die Prüfung auspackt, sehen die Scanner einzeln: Zu mancher Verpackung sagen sie „nichts gefunden“, ohne sie geöffnet zu haben
        var unpacked = new UnpackedScans(scanners);
        try
        {
            await using var content = await Vault.OpenForInspectionAsync(work.File.BlobId, ct);
            report = await fileInspector.InspectAsync(work.File.Name, content, policy, unpacked, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Der Inhalt einer Datei von {Number} ließ sich nicht öffnen: {Message}", work.Shipment.Number, ex.Message);
            return new Examined(Failure(FindingIds.InspectionReadFailed), [], began);
        }
        // Auch was die Regeln schon sperren, sehen die Scanner: Ein Fund ist etwas anderes als ein verbotener Dateityp
        var scans = await Task.WhenAll(work.Scanners.Select((row, i) => ScanAsync(work, row, scanners[i], result => unpacked.With(i, result), ct)));
        return new Examined(report, scans, began);
    }

    private async Task<Scan> ScanAsync(Work work, ScannerRow row, IScanner? scanner, Func<ScanResult, ScanResult> withUnpacked, CancellationToken ct)
    {
        if (scanner is null) return Unchecked(ScannerPool.Misconfigured);
        try
        {
            // Jeder bekommt seinen eigenen Zugang; sie lesen verschieden schnell
            await using var content = await Vault.OpenForInspectionAsync(work.File.BlobId, ct);
            return new Scan(row.Id, row.Name, row.Required, withUnpacked(await scanner.ScanAsync(content, ct)));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("„{Scanner}“ konnte eine Datei von {Number} nicht prüfen: {Message}", row.Name, work.Shipment.Number, ex.Message);
            return Unchecked(ScannerReasons.SourceFailed);
        }

        Scan Unchecked(string reason) => new(row.Id, row.Name, row.Required, new ScanResult(ScanOutcome.Unchecked, null, reason, true, row.Id, null, null, null, TimeSpan.Zero));
    }

    private static InspectionReport Failure(string finding) => new(Verdict.Unchecked, null, [new Finding(finding, Verdict.Unchecked, "", new Dictionary<string, string>())], false, FileInspector.RulesVersion);

    /// <summary>Meldet den Lauf als lebendig. Hat ihn inzwischen ein anderer Knoten, endet die Arbeit hier.</summary>
    private async Task KeepAsync(Claimed claimed, CancellationTokenSource held)
    {
        using var timer = new PeriodicTimer(_times.Claim / 4);
        while (await timer.WaitForNextTickAsync(held.Token))
        {
            try
            {
                var mine = await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE inspections SET next_at = @until WHERE id = @Id AND state = 'running' AND attempts = @Attempt",
                    new { claimed.Run.Id, claimed.Attempt, until = clock.Now + _times.Claim }), held.Token);
                if (mine == 1) continue;
                await held.CancelAsync();
                return;
            }
            catch (Exception ex) when (!held.IsCancellationRequested)
            {
                log.LogWarning("Eine laufende Prüfung ließ sich nicht verlängern: {Message}", ex.Message);
            }
        }
    }

    private async Task ReleaseAsync(Claimed claimed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await db.WriteAsync(tx => tx.ExecuteAsync("UPDATE inspections SET state = 'queued', attempts = attempts - 1, next_at = @NextAt WHERE id = @Id AND state = 'running' AND attempts = @Attempt",
                new { claimed.Run.Id, claimed.Run.NextAt, claimed.Attempt }), limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException || db.IsUnavailable(ex))
        {
            log.LogWarning("Eine Prüfung ließ sich beim Anhalten nicht zurückgeben; sie läuft nach dem Start weiter.");
        }
    }

    // ---------- Ergebnis ----------

    private async Task FinishAsync(DbTx tx, Claimed claimed, Work work, Examined examined)
    {
        var (report, scans, began) = examined;
        await InspectionService.LockAsync(tx, work.Shipment.Id);
        var judgement = Judgement.Of(work.File.Name, report, scans, await IsFinalAsync(tx, work.File.Id, report));
        var now = clock.Now;
        var done = await tx.ExecuteAsync(
            """
            UPDATE inspections SET state = @state, verdict = @verdict, report = @report, rules_version = @RulesVersion, finished_at = @now, next_at = @next WHERE id = @Id AND state = 'running' AND attempts = @Attempt
            """,
            new
            {
                claimed.Run.Id, claimed.Attempt, state = EnumText.Of(judgement.Technical ? InspectionState.Failed : InspectionState.Done), verdict = EnumText.Of(judgement.Verdict), report = WindfangJson.Write(report), report.RulesVersion, now,
                next = judgement.Technical ? (now + await PauseAsync(tx, work.File.Id)).ToUnixTimeMilliseconds() : 0,
            });
        if (done != 1) return; // gehört inzwischen einem anderen Knoten, sein Ergebnis zählt
        foreach (var scan in scans) await SaveAsync(tx, claimed.Run.Id, scan, began, now);
        if (!judgement.Technical) await Flow.SetResultAsync(tx, work.File.Id, report.TypeId, judgement.Verdict);
        await ConcludeAsync(tx, work);
        events.PublishAfter(tx, ShipmentTopics.Shipments, new { id = work.Shipment.Id }, new EventScope { RouteId = work.Route.Id });
    }

    /// <summary>Auch die Versuche davor scheiterten an Zeit oder Speicher.</summary>
    private async Task<bool> IsFinalAsync(DbTx tx, string fileId, InspectionReport report)
    {
        if (!Judgement.IsExhausted(report)) return false;
        var before = await tx.QueryAsync<string?>("SELECT report FROM inspections WHERE shipment_file_id = @fileId AND state NOT IN ('queued', 'running') ORDER BY run DESC LIMIT @count", new { fileId, count = _times.Exhausted - 1 });
        return before.Count >= _times.Exhausted - 1 && before.All(r => Judgement.IsExhausted(WindfangJson.Read<InspectionReport>(r)));
    }

    /// <summary>Abstand bis zum nächsten Versuch: wächst mit jedem technischen Fehlschlag hintereinander.</summary>
    private async Task<TimeSpan> PauseAsync(DbTx tx, string fileId)
    {
        var before = (await tx.QueryAsync<string>("SELECT state FROM inspections WHERE shipment_file_id = @fileId AND state NOT IN ('queued', 'running') ORDER BY run DESC LIMIT 20", new { fileId })).TakeWhile(s => s == "failed").Count();
        return _times.Retries[Math.Min(before, _times.Retries.Count - 1)];
    }

    private async Task SaveAsync(DbTx tx, string runId, Scan scan, DateTimeOffset began, DateTimeOffset now)
    {
        var r = scan.Result;
        await tx.ExecuteAsync(
            """
            INSERT INTO inspection_scans (inspection_id, scanner, scanner_name, outcome, threat, reason, engine, signatures_at, signature_stamp, duration_ms)
            VALUES (@runId, @Id, @Name, @outcome, @Threat, @Reason, @EngineVersion, @SignaturesAt, @SignatureStamp, @duration)
            """, new { runId, scan.Id, scan.Name, outcome = EnumText.Of(r.Outcome), r.Threat, r.Reason, r.EngineVersion, r.SignaturesAt, r.SignatureStamp, duration = (long)r.Duration.TotalMilliseconds });
        if (r.EngineVersion is null || (r.Outcome == ScanOutcome.Unchecked && r.Transient)) return;
        // Der Scan kann neuere Signaturen gesehen haben als die letzte Abfrage. Ohne diesen Vermerk gälte das frische Ergebnis bis zur nächsten als veraltet. Fragte seit dem Beginn schon jemand,
        // weiß der es besser: Der Stand eines Archivs ist der seines ersten Stücks
        var known = await ScannerChecks.LatestAsync(tx, clock, scan.Id, "x.ready = 1");
        if (known is null || known.SignatureStamp == r.SignatureStamp || known.At >= began) return;
        await tx.ExecuteAsync("INSERT INTO scanner_checks (id, scanner_id, at, ready, engine, signatures_at, signature_stamp) VALUES (@row, @Id, @now, 1, @EngineVersion, @SignaturesAt, @SignatureStamp)",
            new { row = Ids.New(now), scan.Id, now, r.EngineVersion, r.SignaturesAt, r.SignatureStamp });
    }

    /// <summary>Sind alle Dateien geprüft, bewegt sich die Sendung.</summary>
    private async Task ConcludeAsync(DbTx tx, Work work)
    {
        var id = work.Shipment.Id;
        var runs = await InspectionService.LatestAsync(tx, [id]);
        if (runs.Any(r => r.IsOpen) || await Shipments.GetAsync(tx, id) is not { } shipment) return;
        var files = (await Shipments.FilesAsync(tx, id)).ToDictionary(f => f.Id, StringComparer.Ordinal);
        if (runs.Count != files.Count) return;
        var scans = await InspectionService.ScansAsync(tx, runs.Select(r => r.Id));
        var required = work.Scanners.Where(s => s.Required).Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        // Fund vor Regel vor technisch vor inhaltlich; bei gleichem Gewicht die erste Datei. Was sonst noch auffiel, steht bei den Dateien
        var worst = runs.OrderBy(r => files[r.ShipmentFileId].Position).MaxBy(r => scans[r.Id].Any(s => s.Outcome == "infected") ? 10 : r.VerdictValue == Verdict.Blocked ? 9 : r.StateValue == InspectionState.Failed ? 8 : (int)(r.VerdictValue ?? Verdict.Unchecked))!;
        var (failed, verdict) = (worst.StateValue == InspectionState.Failed, worst.VerdictValue ?? Verdict.Unchecked);
        var judgement = Judgement.Of(files[worst.ShipmentFileId].Name, WindfangJson.Read<InspectionReport>(worst.Report) ?? Failure(FindingIds.InspectionFailed), [.. scans[worst.Id].Select(s => Restore(s, required))], final: !failed);
        // Das Urteil steht am Lauf; hieraus kommt nur die Begründung
        var reason = verdict <= Verdict.Notice ? null : verdict == Verdict.Blocked ? judgement.Reason
            : (judgement.Reason ?? new ShipmentReason("inspection.reason.unknown")) with { Hold = failed ? HoldKind.Technical : HoldKind.Content };

        if (shipment.State == ShipmentState.Checking)
        {
            var next = verdict switch { Verdict.Blocked => ShipmentState.Rejected, Verdict.Unchecked => ShipmentState.Held, _ => ShipmentState.AwaitingApproval };
            await Flow.MoveAsync(tx, id, ShipmentState.Checking, next, Actor.System(), reason);
            if (next == ShipmentState.AwaitingApproval) await Approvals.InspectedAsync(tx, id);
            return;
        }
        if (verdict == Verdict.Blocked) await LateAsync(tx, shipment, judgement);
        else if (!failed && shipment.State is ShipmentState.AwaitingApproval or ShipmentState.Available)
        {
            // Nicht prüfbar, und über diesen Befund hat noch niemand entschieden: Das tut wieder eine Person mit dem Recht dazu, nicht nebenbei der Freigeber
            if (verdict == Verdict.Unchecked && !await Approvals.IsExceptedAsync(tx, id)) await Flow.MoveAsync(tx, id, shipment.State, ShipmentState.Held, Actor.System(), reason);
            else if (shipment.State == ShipmentState.Available) await Approvals.InspectedAsync(tx, id);
        }
    }

    private static Scan Restore(ScanRow row, HashSet<string> required) => new(row.Scanner, row.ScannerName, required.Contains(row.Scanner), new ScanResult(EnumText.Parse<ScanOutcome>(row.Outcome), row.Threat, row.Reason,
        row.Reason is null || ScannerReasons.IsTransient(row.Reason), row.Scanner, row.Engine, row.SignaturesAt, row.SignatureStamp, TimeSpan.Zero));

    /// <summary>
    /// Sperrt, was schon weiter war. Ein Regelverstoß kann dabei nur aus inzwischen strengeren Regeln folgen: Er hält Bereitliegendes auf, macht Abgeholtes aber nicht im Nachhinein verdächtig.
    /// </summary>
    private async Task LateAsync(DbTx tx, ShipmentInfo shipment, Judgement judgement)
    {
        if (shipment.State == ShipmentState.Collected && !judgement.Threat) return;
        if (shipment.State is ShipmentState.AwaitingApproval or ShipmentState.Held) // von dort führt der Weg nur über die Prüfung
        {
            await Flow.MoveAsync(tx, shipment.Id, shipment.State, ShipmentState.Checking, Actor.System(), new ShipmentReason("inspection.reason.recheck"));
            await Flow.MoveAsync(tx, shipment.Id, ShipmentState.Checking, ShipmentState.Rejected, Actor.System(), judgement.Reason);
        }
        else if (shipment.State is ShipmentState.Available or ShipmentState.Collected) await Flow.MoveAsync(tx, shipment.Id, shipment.State, ShipmentState.Rejected, Actor.System(), judgement.Reason);
    }

    /// <summary>Wer die Sendung gerade ansieht, sieht die Prüfung vorankommen.</summary>
    private void Announce(ShipmentInfo shipment) => events.Publish(ShipmentTopics.Shipments, new { id = shipment.Id }, new EventScope { RouteId = shipment.RouteId });
}
