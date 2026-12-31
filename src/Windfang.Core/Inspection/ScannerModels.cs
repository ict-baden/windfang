// SPDX-License-Identifier: MIT
using IctBaden.Inspection.Scanners;
using Windfang.Core.Data;
using Engine = IctBaden.Inspection.Scanners;

namespace Windfang.Core.Inspection;

/// <summary>Takt der Prüfung und der Überwachung der Scanner.</summary>
public sealed record InspectionTimes
{
    /// <summary>So oft wird nach fälliger Arbeit gesehen, wenn niemand sie meldet.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>So oft wird der Zustand eines Scanners abgefragt.</summary>
    public TimeSpan Status { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>So bald nach einem Ausfall wird wieder gefragt und geprobt.</summary>
    public TimeSpan Again { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Nächster Versuch nach durchgefallenen Proben; sie dauern lange, und ohne neue Einstellung ändert sich selten etwas.</summary>
    public TimeSpan Failed { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>So alt dürfen die Proben werden.</summary>
    public TimeSpan Probes { get; init; } = TimeSpan.FromDays(1);

    /// <summary>So lange wartet eine Prüfung nach dem Start auf die ersten Proben, statt gleich zu scheitern.</summary>
    public TimeSpan FirstProbes { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Dateien, die ein Server zugleich prüft.</summary>
    public int Slots { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);

    /// <summary>
    /// So oft darf dieselbe Datei an Zeit oder Speicher scheitern. Danach liegt es an ihr und nicht am Server: Sie gilt als nicht prüfbar, statt für immer einen Platz zu belegen.
    /// </summary>
    public int Exhausted { get; init; } = 3;

    /// <summary>So oft wird nachgesehen, ob Bereitliegendes noch auf dem Stand der Signaturen ist.</summary>
    public TimeSpan Sweep { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>So lange gehört eine laufende Prüfung ihrem Knoten ohne Lebenszeichen.</summary>
    public TimeSpan Claim { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Abstände der Versuche nach technischen Gründen; der letzte gilt weiter.</summary>
    public IReadOnlyList<TimeSpan> Retries { get; init; } = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(3), TimeSpan.FromHours(6)];

    /// <summary>Ab dieser Größe wartet eine Datei am Scanner, bis keine andere so große mehr läuft (<see cref="ScannerSettings.LargeBytes"/>). Deshalb bekommen solche nur die Hälfte der Plätze.</summary>
    public long LargeBytes { get; init; } = ScannerSettings.DefaultLargeBytes;
}

/// <summary>Einstellungen eines Scanners, wie die Verwaltung sie zeigt und ändert.</summary>
public sealed record ScannerConfig
{
    /// <summary>Adresse, siehe docs/scanners.md; bei <see cref="ScannerKind.Command"/> der Name des Programms in <c>scannerCommands</c>.</summary>
    public string Address { get; init; } = "";

    /// <summary>Größte Datei in MB; die Grenzprobe weist genau diese Größe nach.</summary>
    public int MaxMegabytes { get; init; } = (int)(ScannerSettings.DefaultMaxBytes >> 20);

    /// <summary>Dateien zugleich.</summary>
    public int Parallel { get; init; } = 4;

    /// <summary>Längste Prüfung einer Datei in Sekunden, samt Senden.</summary>
    public int TimeoutSeconds { get; init; } = 900;

    /// <summary>Längster Verbindungsaufbau in Sekunden.</summary>
    public int ConnectSeconds { get; init; } = 10;

    /// <summary>Längster Stillstand beim Senden in Sekunden.</summary>
    public int StallSeconds { get; init; } = 60;

    /// <summary>Ab diesem Alter der Signaturen in Tagen wird gewarnt.</summary>
    public int WarnDays { get; init; } = 3;

    /// <summary>Ab diesem Alter der Signaturen in Tagen ist der Scanner nicht bereit.</summary>
    public int MaxDays { get; init; } = 7;

    /// <summary>Auch zulassen, wenn er überschrittene Grenzen verschweigt.</summary>
    public bool AllowSilentLimits { get; init; }

    internal ScannerSettings ToSettings(string id, ScannerKind kind) => new()
    {
        Id = id, Kind = EnumText.Parse<Engine.ScannerKind>(EnumText.Of(kind)), Address = Address, MaxBytes = (long)MaxMegabytes << 20, Parallel = Parallel, Timeout = TimeSpan.FromSeconds(TimeoutSeconds),
        ConnectTimeout = TimeSpan.FromSeconds(ConnectSeconds), StallTimeout = TimeSpan.FromSeconds(StallSeconds), WarnAge = TimeSpan.FromDays(WarnDays), MaxAge = TimeSpan.FromDays(MaxDays), AllowSilentLimits = AllowSilentLimits,
    };

    /// <summary>Feld der API zu einem Feld der Prüf-Engine.</summary>
    internal static string FieldOf(string property) => property switch
    {
        nameof(ScannerSettings.MaxBytes) => "maxMegabytes", nameof(ScannerSettings.Timeout) => "timeoutSeconds", nameof(ScannerSettings.ConnectTimeout) => "connectSeconds", nameof(ScannerSettings.StallTimeout) => "stallSeconds",
        nameof(ScannerSettings.WarnAge) => "warnDays", nameof(ScannerSettings.MaxAge) => "maxDays", nameof(ScannerSettings.Parallel) => "parallel", nameof(ScannerSettings.Kind) => "kind", _ => "address",
    };
}

/// <summary>Ergebnis einer Probe an einem Scanner.</summary>
/// <param name="Step"><c>selfTest</c>, <c>harmless</c>, <c>limit</c> oder <c>overrun</c>.</param>
/// <param name="Passed">Bestanden.</param>
/// <param name="Reason">Textschlüssel, warum nicht.</param>
/// <param name="Milliseconds">Dauer.</param>
public sealed record ScannerProbeInfo(ProbeStep Step, bool Passed, string? Reason, long Milliseconds);

/// <summary>Ein Durchgang aller Proben.</summary>
/// <param name="At">Beginn.</param>
/// <param name="Ready">Bestanden.</param>
/// <param name="Reason">Textschlüssel des ersten Fehlers.</param>
/// <param name="Steps">Die Proben; nach dem ersten Fehler entfallen die übrigen.</param>
public sealed record ScannerTestInfo(DateTimeOffset At, bool Ready, string? Reason, IReadOnlyList<ScannerProbeInfo> Steps);

/// <summary>Scanner für die Verwaltung.</summary>
public sealed record ScannerDetail
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Name.</summary>
    public required string Name { get; init; }

    /// <summary>Art.</summary>
    public required ScannerKind Kind { get; init; }

    /// <summary>Pflicht.</summary>
    public required bool Required { get; init; }

    /// <summary>Eingeschaltet.</summary>
    public required bool Enabled { get; init; }

    /// <summary>Bereit.</summary>
    public required bool Ready { get; init; }

    /// <summary>Warum nicht bereit, als Textschlüssel.</summary>
    public string? Reason { get; init; }

    /// <summary>Warnungen, mit denen er weiterarbeitet, als Textschlüssel <c>scanners.warning.…</c>.</summary>
    public required IReadOnlyList<string> Warnings { get; init; }

    /// <summary>Stand des Programms.</summary>
    public string? EngineVersion { get; init; }

    /// <summary>Stand der Signaturen; <c>null</c>, wenn er ihn nicht verrät.</summary>
    public DateTimeOffset? SignaturesAt { get; init; }

    /// <summary>Letzte Abfrage.</summary>
    public DateTimeOffset? CheckedAt { get; init; }

    /// <summary>Wird gerade getestet.</summary>
    public required bool Testing { get; init; }

    /// <summary>Letzte Durchgänge der Proben, der neueste zuerst.</summary>
    public required IReadOnlyList<ScannerTestInfo> Tests { get; init; }

    /// <summary>Einstellungen.</summary>
    public required ScannerConfig Settings { get; init; }

    /// <summary>Geändert.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Geändert von.</summary>
    public PrincipalRef? UpdatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neuer oder geänderter Scanner; beim Ändern gelten nur angegebene Felder.</summary>
public sealed record ScannerInput
{
    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }

    /// <summary>Name.</summary>
    public Optional<string> Name { get; init; }

    /// <summary>Art; nur beim Anlegen.</summary>
    public Optional<ScannerKind> Kind { get; init; }

    /// <summary>Pflicht; Vorgabe ja.</summary>
    public Optional<bool> Required { get; init; }

    /// <summary>Eingeschaltet; Vorgabe ja.</summary>
    public Optional<bool> Enabled { get; init; }

    /// <summary>Einstellungen, immer vollständig.</summary>
    public Optional<ScannerConfig> Settings { get; init; }
}

/// <summary>Was sich auf diesem Server einrichten lässt.</summary>
/// <param name="Kinds">Mögliche Arten.</param>
/// <param name="Commands">Namen der Programme in <c>scannerCommands</c>.</param>
/// <param name="Found">Adressen von ClamAV, deren Socket auf diesem Rechner liegt.</param>
public sealed record ScannerOptions(IReadOnlyList<ScannerKind> Kinds, IReadOnlyList<string> Commands, IReadOnlyList<string> Found);

/// <summary>Textschlüssel zu den Kennungen der Prüf-Engine. In der Datenbank steht die Kennung selbst.</summary>
internal static class ScannerTexts
{
    /// <summary>Es gibt keinen Pflicht-Scanner.</summary>
    public const string None = "scanners.reason.none";

    private const string ReasonPrefix = "scanners.reason.";

    public static string? Reason(string? id) => id is null ? null : ReasonPrefix + Tail(id);

    /// <summary>Der Grund aus <see cref="Reason"/> sagt nur, dass der Scanner gerade nicht konnte, und nichts über die Datei. Ohne lesbaren Grund: nein.</summary>
    public static bool IsTransient(string? reason) => reason?.StartsWith(ReasonPrefix, StringComparison.Ordinal) == true && ScannerReasons.IsTransient("scanner." + reason[ReasonPrefix.Length..]);

    public static string Warning(string id) => "scanners.warning." + Tail(id);

    public static string Problem(string id) => "scanners.problem." + Tail(id);

    private static string Tail(string id) => id[(id.IndexOf('.') + 1)..];
}

/// <summary>Zeile der Tabelle <c>scanners</c>.</summary>
internal sealed record ScannerRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Settings { get; set; } = "{}";
    public bool Required { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public int Version { get; set; }

    public ScannerKind KindValue => EnumText.Parse<ScannerKind>(Kind);

    public ScannerConfig Config => WindfangJson.Read<ScannerConfig>(Settings) ?? new ScannerConfig();
}

/// <summary>Zeile der Tabelle <c>scanner_checks</c>.</summary>
internal sealed record CheckRow
{
    public string Id { get; set; } = "";
    public string ScannerId { get; set; } = "";
    public DateTimeOffset At { get; set; }
    public bool Ready { get; set; }
    public string? Reason { get; set; }
    public string? Engine { get; set; }
    public DateTimeOffset? SignaturesAt { get; set; }
    public string? SignatureStamp { get; set; }
    public bool? SelfTest { get; set; }
    public bool? LimitTest { get; set; }
    public string? Steps { get; set; }
}

/// <summary>
/// Die einzige Stelle, die sagt, was die Datenbank zuletzt von einem Scanner weiß. Zeilen aus der Zukunft zählen nie: Sie entstanden, als die Uhr des Servers vorging, und blieben sonst die
/// neuesten, bis ihr Datum erreicht ist. Ein ausgefallener Scanner sähe so lange bereit aus und alte Signaturen aktuell.
/// </summary>
internal static class ScannerChecks
{
    /// <summary>Die neueste Zeile je Scanner, auf die <paramref name="condition"/> zutrifft (Alias <c>x</c>).</summary>
    public static async Task<Dictionary<string, CheckRow>> LatestAsync(DbSession session, Clock clock, string condition) => (await session.QueryAsync<CheckRow>(
        $"SELECT c.* FROM scanners s JOIN scanner_checks c ON c.id = {Newest("s.id", condition)}", new { ahead = clock.Ahead })).ToDictionary(c => c.ScannerId, StringComparer.Ordinal);

    /// <summary>Die neueste Zeile eines Scanners.</summary>
    public static Task<CheckRow?> LatestAsync(DbSession session, Clock clock, string scannerId, string condition) =>
        session.FirstAsync<CheckRow>($"SELECT c.* FROM scanner_checks c WHERE c.id = {Newest("@scannerId", condition)}", new { scannerId, ahead = clock.Ahead });

    /// <summary>Vergisst Zeilen aus der Zukunft. Jeder Vermerk beginnt damit, sonst gälten sie wieder, sobald ihr Datum da ist.</summary>
    public static Task ForgetFutureAsync(DbTx tx, Clock clock, string scannerId) =>
        tx.ExecuteAsync("DELETE FROM scanner_checks WHERE scanner_id = @scannerId AND at > @ahead", new { scannerId, ahead = clock.Ahead });

    private static string Newest(string scanner, string condition) =>
        $"(SELECT x.id FROM scanner_checks x WHERE x.scanner_id = {scanner} AND x.at <= @ahead AND {condition} ORDER BY x.at DESC, x.id DESC LIMIT 1)";
}

/// <summary>Ein Scanner mit dem, was die Datenbank zuletzt von ihm weiß. Alle Aussagen „bereit“ und „aktuell“ entstehen hier, auch für die Befehlszeile und andere Knoten.</summary>
internal sealed record ScannerState(ScannerRow Row, CheckRow? Last, CheckRow? Good, CheckRow? Test, DateTimeOffset? StampSince)
{
    /// <summary>Ohne neue Abfrage gilt „bereit“ nicht länger; der Server fragt jede Minute und schreibt spätestens alle fünf mit.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(15);

    /// <summary>So lange darf ein Scanner fehlen, bevor niemand mehr sagen kann, was der heutige Stand seiner Signaturen ist.</summary>
    public static readonly TimeSpan Known = TimeSpan.FromDays(1);

    public ScannerConfig Config { get; } = Row.Config;

    public string? Reason(DateTimeOffset now) => Last switch
    {
        null => ScannerReasons.NotChecked,
        { Ready: false } => Last.Reason ?? ScannerReasons.Failed,
        _ when now - Last.At > Fresh => ScannerReasons.NotChecked,
        { SignaturesAt: { } at } when now - at >= TimeSpan.FromDays(Config.MaxDays) => ScannerReasons.SignaturesStale,
        _ => null,
    };

    /// <summary>Darf entscheiden.</summary>
    public bool IsReady(DateTimeOffset now) => Row.Enabled && Reason(now) is null;

    /// <summary>Diese Antwort ist so gut wie eine von heute.</summary>
    public bool Matches(string? stamp, DateTimeOffset? scannedAt, DateTimeOffset now)
    {
        if (Good is null || now - Good.At > Known) return false;
        if (Good.SignaturesAt is { } at && now - at >= TimeSpan.FromDays(Config.MaxDays)) return false;
        // Wer seinen Stand nicht verrät, prüft täglich neu
        return Good.SignatureStamp is null ? stamp is null && now - scannedAt < Known && scannedAt <= now.AddMinutes(5) : stamp == Good.SignatureStamp;
    }

    /// <summary>Warnungen, mit denen er weiterarbeitet, als Kennungen aus <see cref="ScannerWarnings"/>.</summary>
    public IReadOnlyList<string> Warnings(DateTimeOffset now)
    {
        var warnings = new List<string>();
        if (Row.KindValue == ScannerKind.Demo) warnings.Add(ScannerWarnings.Demo);
        if (Row.KindValue == ScannerKind.Defender) warnings.Add(ScannerWarnings.Experimental);
        if (Last?.SignaturesAt is { } at && now - at >= TimeSpan.FromDays(Config.WarnDays) && now - at < TimeSpan.FromDays(Config.MaxDays)) warnings.Add(ScannerWarnings.SignaturesAging);
        if (Good is { SignaturesAt: null })
        {
            warnings.Add(ScannerWarnings.SignatureAgeUnknown);
            if (StampSince is { } since && now - since >= TimeSpan.FromDays(Config.MaxDays)) warnings.Add(ScannerWarnings.SignaturesUnchanged);
        }
        if (Config.AllowSilentLimits && Test is { Ready: true, LimitTest: false }) warnings.Add(ScannerWarnings.SilentLimits);
        return warnings;
    }

    public ScannerInfo ToInfo(DateTimeOffset now) => new()
    {
        Id = Row.Id, Name = Row.Name, Kind = Row.KindValue, Required = Row.Required, Enabled = Row.Enabled, Ready = IsReady(now), Reason = ScannerTexts.Reason(Reason(now)), EngineVersion = (Last?.Engine is null ? Good : Last)?.Engine,
        SignaturesAt = (Last?.SignaturesAt is null ? Good : Last)?.SignaturesAt, CheckedAt = Last?.At,
    };

    public static async Task<IReadOnlyList<ScannerState>> LoadAsync(DbSession session, Clock clock, string? id = null)
    {
        var rows = await session.QueryAsync<ScannerRow>(id is null ? "SELECT * FROM scanners ORDER BY name_key, id" : "SELECT * FROM scanners WHERE id = @id", new { id });
        if (rows.Count == 0) return [];
        var (last, good, test) = (await ScannerChecks.LatestAsync(session, clock, "1 = 1"), await ScannerChecks.LatestAsync(session, clock, "x.ready = 1"), await ScannerChecks.LatestAsync(session, clock, "x.self_test IS NOT NULL"));
        var result = new List<ScannerState>();
        foreach (var row in rows)
        {
            var known = good.GetValueOrDefault(row.Id);
            DateTimeOffset? since = known is { SignaturesAt: null, SignatureStamp: { } stamp }
                ? await session.ScalarAsync<long?>("SELECT MIN(at) FROM scanner_checks WHERE scanner_id = @Id AND signature_stamp = @stamp", new { row.Id, stamp }) is { } first ? DateTimeOffset.FromUnixTimeMilliseconds(first) : null
                : null;
            result.Add(new ScannerState(row, last.GetValueOrDefault(row.Id), known, test.GetValueOrDefault(row.Id), since));
        }
        return result;
    }
}
