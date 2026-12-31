// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;
using IctBaden.Inspection.Scanners;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Inspection;

/// <summary>Scanner einrichten, ansehen und testen.</summary>
internal sealed partial class ScannerService(Db db, IScannerFactory factory, ScannerPool pool, WindfangOptions options, IAuditLog audit, IEventHub events, Clock clock)
{
    /// <summary>So viele frühere Durchgänge der Proben zeigt die Verwaltung.</summary>
    private const int ShownTests = 10;

    private const int MaxScanners = 20;

    /// <summary>Übliche Sockets von <c>clamd</c>: Debian, Fedora, eigene Vorgabe.</summary>
    private static readonly string[] Sockets = ["/run/clamav/clamd.ctl", "/run/clamd.scan/clamd.sock", "/run/clamav/clamd.sock"];

    public async Task<IReadOnlyList<ScannerDetail>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersView);
        return await db.ReadAsync(r => DetailsAsync(r, null), ct);
    }

    public async Task<ScannerDetail> GetAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersView);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    /// <summary>Was sich hier einrichten lässt.</summary>
    public ScannerOptions Options(IAccess access)
    {
        access.Require(Permissions.ScannersManage);
        List<ScannerKind> kinds = [ScannerKind.ClamAv, ScannerKind.Icap];
        if (options.ScannerCommands.Count > 0) kinds.Add(ScannerKind.Command);
        if (OperatingSystem.IsWindows()) kinds.Add(ScannerKind.Defender);
        if (options.Demo) kinds.Insert(0, ScannerKind.Demo);
        return new ScannerOptions(kinds, [.. options.ScannerCommands.Keys.Order(StringComparer.Ordinal)], options.Demo ? [] : [.. Sockets.Where(File.Exists).Select(s => "unix:" + s)]);
    }

    public async Task<ScannerDetail> CreateAsync(IAccess access, ScannerInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersManage);
        if (!input.Kind.HasValue) throw new Validation().Add("kind", "common.required").ToException();
        var row = Apply(new ScannerRow { Id = Ids.New(), Kind = EnumText.Of(input.Kind.Value), Required = true, Enabled = true, Settings = WindfangJson.Write(new ScannerConfig()) }, input);
        var detail = await db.WriteAsync(async tx =>
        {
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM scanners") >= MaxScanners) throw new Validation().Add("name", "common.tooMany", ("max", MaxScanners)).ToException();
            await RequireFreeNameAsync(tx, row);
            await tx.ExecuteAsync(
                """
                INSERT INTO scanners (id, name, name_key, kind, settings, required, enabled, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Name, @nameKey, @Kind, @Settings, @Required, @Enabled, @now, @by, @now, @by, 1)
                """, Values(row, access));
            await RecordAsync(tx, access, "scanner.created", row, Changes(null, row));
            return await DetailAsync(tx, row.Id);
        }, ct);
        pool.Wake();
        return detail;
    }

    public async Task<ScannerDetail> UpdateAsync(IAccess access, string id, ScannerInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersManage);
        var detail = await db.WriteAsync(async tx =>
        {
            var old = await LoadAsync(tx, id, version);
            if (input.Kind.HasValue && input.Kind.Value != old.KindValue) throw new Validation().Add("kind", "scanners.kindFixed").ToException();
            var row = Apply(old, input);
            var changes = Changes(old, row);
            if (!changes.Any) return await DetailAsync(tx, id);
            await RequireFreeNameAsync(tx, row);
            await tx.ExecuteOneAsync(
                "UPDATE scanners SET name = @Name, name_key = @nameKey, settings = @Settings, required = @Required, enabled = @Enabled, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @Version",
                Values(row, access));
            if (old is { Required: true, Enabled: true } && row is not { Required: true, Enabled: true }) await RequireAnotherAsync(tx);
            // Was die alten Einstellungen konnten, sagt nichts über die neuen: Bis zu den nächsten Proben ist er nicht bereit
            if (row.Settings != old.Settings) await tx.ExecuteAsync("INSERT INTO scanner_checks (id, scanner_id, at, ready, reason) VALUES (@row, @id, @now, 0, @reason)", new { row = Ids.New(clock.Now), id, now = clock.UnixMs, reason = ScannerReasons.NotChecked });
            await RecordAsync(tx, access, "scanner.updated", row, changes);
            return await DetailAsync(tx, id);
        }, ct);
        pool.Wake();
        return detail;
    }

    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersManage);
        await db.WriteAsync(async tx =>
        {
            var row = await LoadAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM scanners WHERE id = @id AND version = @version", new { id, version });
            if (row is { Required: true, Enabled: true }) await RequireAnotherAsync(tx);
            await RecordAsync(tx, access, "scanner.deleted", row, new AuditChanges());
        }, ct);
        pool.Wake();
    }

    /// <summary>Beginnt die Proben. Sie dauern je nach Größe bis zu einigen Minuten; das Ergebnis meldet das Thema <c>scanners</c>.</summary>
    public async Task<ScannerDetail> TestAsync(IAccess access, string id, CancellationToken ct = default)
    {
        access.Require(Permissions.ScannersManage);
        var row = await db.ReadAsync(r => LoadAsync(r, id, null), ct);
        await pool.StartTestAsync(id, ct);
        await audit.WriteAsync(access.Actor, new AuditEntry("inspection", "scanner.tested") { Target = new AuditTarget("scanner", row.Id, row.Name) }, ct);
        return await db.ReadAsync(r => DetailAsync(r, id), ct);
    }

    // ---------- Innen ----------

    private static async Task<ScannerRow> LoadAsync(DbSession session, string id, int? version)
    {
        var row = await session.FirstAsync<ScannerRow>("SELECT * FROM scanners WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return version is null || row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private ScannerRow Apply(ScannerRow old, ScannerInput input)
    {
        var validation = new Validation();
        var config = input.Settings.HasValue ? input.Settings.Value ?? new ScannerConfig() : old.Config;
        config = config with { Address = (config.Address ?? "").Trim() };
        var row = old with
        {
            Name = input.Name.HasValue || old.Name.Length == 0 ? validation.Required("name", input.Name.Value, 100) : old.Name, Required = input.Required.Or(old.Required), Enabled = input.Enabled.Or(old.Enabled),
            Settings = WindfangJson.Write(config),
        };
        if (!Enum.IsDefined(row.KindValue)) validation.Add("kind", "common.unknownValue");
        // Geprüft wird nur, was jemand eingibt: Abschalten oder umbenennen geht auch, wenn das Programm inzwischen fehlt
        if (input.Settings.HasValue || old.Name.Length == 0) Check(row, config, validation);
        validation.ThrowIfInvalid();
        return row;
    }

    private void Check(ScannerRow row, ScannerConfig config, Validation validation)
    {
        var kind = row.KindValue;
        if (kind == ScannerKind.Command && !options.ScannerCommands.ContainsKey(config.Address)) throw InspectionErrors.CommandUnknown.ForField("settings.address", null, ("id", config.Address));
        if (kind is ScannerKind.Defender or ScannerKind.Demo && config.Address.Length > 0) validation.Add("settings.address", "common.unknownValue");
        foreach (var problem in factory.Validate(config.ToSettings(row.Id, kind)))
        {
            var field = ScannerConfig.FieldOf(problem.Field);
            validation.Add(field == "kind" ? field : "settings." + field, ScannerTexts.Problem(problem.Id));
        }
        if (options.Demo && HostPattern().Match(config.Address) is { Success: true } host)
        {
            try
            {
                options.RequireReachable(host.Groups[1].Value);
            }
            catch (IOException)
            {
                validation.Add("settings.address", "scanners.demoLocal");
            }
        }
    }

    private static async Task RequireFreeNameAsync(DbTx tx, ScannerRow row)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM scanners WHERE name_key = @key AND id <> @Id", new { key = NameKey.Of(row.Name), row.Id }) > 0) throw CommonErrors.NameTaken.ForField("name");
    }

    /// <summary>Nach der Änderung aufrufen: Solange Strecken in Betrieb sind, bleibt ein Pflicht-Scanner.</summary>
    private static async Task RequireAnotherAsync(DbTx tx)
    {
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM scanners WHERE required = 1 AND enabled = 1") > 0) return;
        if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM routes WHERE state = 'active'") > 0) throw InspectionErrors.LastScanner.Error();
    }

    private async Task<ScannerDetail> DetailAsync(DbSession session, string id) => (await DetailsAsync(session, id)).FirstOrDefault() ?? throw CommonErrors.NotFound.Error();

    private async Task<IReadOnlyList<ScannerDetail>> DetailsAsync(DbSession session, string? id)
    {
        var now = clock.Now;
        var result = new List<ScannerDetail>();
        foreach (var state in await ScannerState.LoadAsync(session, clock, id))
        {
            var (row, info) = (state.Row, state.ToInfo(now));
            var tests = await session.QueryAsync<CheckRow>("SELECT * FROM scanner_checks WHERE scanner_id = @Id AND self_test IS NOT NULL AND at <= @ahead ORDER BY at DESC, id DESC LIMIT @ShownTests", new { row.Id, ShownTests, ahead = clock.Ahead });
            result.Add(new ScannerDetail
            {
                Id = row.Id, Name = row.Name, Kind = row.KindValue, Required = row.Required, Enabled = row.Enabled, Ready = info.Ready, Reason = info.Reason, Warnings = [.. state.Warnings(now).Select(ScannerTexts.Warning)],
                EngineVersion = info.EngineVersion, SignaturesAt = info.SignaturesAt, CheckedAt = info.CheckedAt, Testing = pool.IsTesting(row.Id), Tests = [.. tests.Select(TestOf)], Settings = state.Config, UpdatedAt = row.UpdatedAt,
                UpdatedBy = PrincipalRef.FromColumn(row.UpdatedBy), Version = row.Version,
            });
        }
        return result;
    }

    private static ScannerTestInfo TestOf(CheckRow row)
    {
        var steps = WindfangJson.Read<ScannerProbeInfo[]>(row.Steps) ?? [];
        // Zu alte Signaturen halten den Scanner auf, obwohl er alle Proben bestanden hat
        var passed = row.Ready || row is { SelfTest: true, LimitTest: true };
        return new ScannerTestInfo(row.At, passed, passed ? null : ScannerTexts.Reason(row.Reason), [.. steps.Select(s => s with { Reason = ScannerTexts.Reason(s.Reason) })]);
    }

    private object Values(ScannerRow r, IAccess access) => new { r.Id, r.Name, nameKey = NameKey.Of(r.Name), r.Kind, r.Settings, r.Required, r.Enabled, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), r.Version };

    private static AuditChanges Changes(ScannerRow? old, ScannerRow row)
    {
        var (before, after) = (old?.Config ?? new ScannerConfig(), row.Config);
        return new AuditChanges().Add("name", old?.Name, row.Name).Add("kind", old?.Kind, row.Kind).Add("required", old?.Required, (bool?)row.Required).Add("enabled", old?.Enabled, (bool?)row.Enabled).Add("address", before.Address, after.Address)
            .Add("maxMegabytes", before.MaxMegabytes, after.MaxMegabytes).Add("parallel", before.Parallel, after.Parallel).Add("timeoutSeconds", before.TimeoutSeconds, after.TimeoutSeconds).Add("connectSeconds", before.ConnectSeconds, after.ConnectSeconds)
            .Add("stallSeconds", before.StallSeconds, after.StallSeconds).Add("warnDays", before.WarnDays, after.WarnDays).Add("maxDays", before.MaxDays, after.MaxDays).Add("allowSilentLimits", before.AllowSilentLimits, after.AllowSilentLimits);
    }

    private async Task RecordAsync(DbTx tx, IAccess access, string action, ScannerRow row, AuditChanges changes)
    {
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("inspection", action) { Target = new AuditTarget("scanner", row.Id, row.Name), Changes = changes.Items });
        events.PublishAfter(tx, InspectionTopics.Scanners, new { id = row.Id });
        events.PublishAfter(tx, "notices", new { refresh = true });
    }

    /// <summary>Rechner in <c>tcp://…</c>, <c>icap://…</c> und <c>icaps://…</c>.</summary>
    [GeneratedRegex(@"\A(?:tcp|icaps?)://(\[[^\]]+\]|[^:/]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();
}

/// <summary>Einrichtung: Mindestens ein Pflicht-Scanner hat seine Proben bestanden.</summary>
internal sealed class ScannerStep(IInspections inspections) : ISetupStep
{
    public string Id => "scanners";

    public int Order => 20;

    public string Link => "#/scanner";

    public async Task<SetupStepState> StateAsync(DbSession session) => await inspections.IsReadyAsync(session) ? SetupStepState.Done : SetupStepState.Open;
}
