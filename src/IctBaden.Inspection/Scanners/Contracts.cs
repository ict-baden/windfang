// SPDX-License-Identifier: MIT
using System.Collections.Frozen;

namespace IctBaden.Inspection.Scanners;

/// <summary>Weg zum Virenscanner.</summary>
public enum ScannerKind
{
    /// <summary>ClamAV über <c>clamd</c>.</summary>
    ClamAv,

    /// <summary>ICAP-Server (RESPMOD nach RFC 3507).</summary>
    Icap,

    /// <summary>Programm auf dem Server; welches, steht nur in der Konfigurationsdatei.</summary>
    Command,

    /// <summary>Microsoft Defender auf demselben Windows-Rechner. Experimentell.</summary>
    Defender,

    /// <summary>Nachgestellter Scanner der Demo. Prüft nichts wirklich.</summary>
    Demo,
}

/// <summary>Einstellungen eines Scanners, wie die Oberfläche sie ändern darf. Programme und Pfade gehören nicht dazu, siehe <see cref="ScannerEnvironment"/>.</summary>
public sealed record ScannerSettings
{
    /// <summary>Kennung, z. B. <c>clamav</c>: Kleinbuchstaben, Ziffern, Bindestrich, höchstens 40 Zeichen.</summary>
    public required string Id { get; init; }

    /// <summary>Weg.</summary>
    public required ScannerKind Kind { get; init; }

    /// <summary>
    /// ClamAV: <c>unix:/run/clamav/clamd.sock</c> oder <c>tcp://127.0.0.1:3310</c>. ICAP: <c>icap://host:1344/dienst</c> oder <c>icaps://…</c>.
    /// Befehlszeile: Name des Eintrags in <see cref="ScannerEnvironment.Commands"/>. Sonst leer.
    /// </summary>
    public string Address { get; init; } = "";

    /// <summary>Größte Datei, die der Scanner bekommt. Die Grenzprobe weist genau diese Größe nach; mehr gilt als nicht prüfbar.</summary>
    public long MaxBytes { get; init; } = DefaultMaxBytes;

    /// <summary>So viele Dateien zugleich. Bei Defender immer eine.</summary>
    public int Parallel { get; init; } = 4;

    /// <summary>
    /// Dateien ab dieser Größe prüft er einzeln, eine nach der anderen; kleinere laufen nebenher. ClamAV hält den Inhalt großer Archive im Speicher: Für ein ungepacktes ZIP mit 1,8 GB
    /// kamen 2,1 GB zum Grundbedarf dazu, und zwei zugleich beendeten <c>clamd</c>.
    /// </summary>
    public long LargeBytes { get; init; } = DefaultLargeBytes;

    /// <summary>Längste Prüfung einer Datei, samt Senden. Muss über der Zeitgrenze des Scanners liegen (<c>MaxScanTime</c>).</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Längster Verbindungsaufbau, auch längste Zustandsabfrage.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>So lange darf der Scanner beim Senden nichts abnehmen.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>Ab diesem Alter der Signaturen wird gewarnt.</summary>
    public TimeSpan WarnAge { get; init; } = TimeSpan.FromDays(3);

    /// <summary>Ab diesem Alter der Signaturen ist der Scanner nicht bereit.</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Lässt einen Scanner zu, der überschrittene Grenzen verschweigt (<see cref="ProbeStep.Overrun"/>). Er bleibt dann mit dauernder Warnung bereit.
    /// Bei ClamAV nie nötig: dort <c>AlertExceedsMax yes</c> setzen.
    /// </summary>
    public bool AllowSilentLimits { get; init; }

    /// <summary>2000 MB, wie in <c>packaging/clamav/clamd.conf</c>. Mehr als 2 GB prüft ClamAV nicht.</summary>
    public const long DefaultMaxBytes = 2000L << 20;

    /// <summary>100 MB.</summary>
    public const long DefaultLargeBytes = 100L << 20;
}

/// <summary>Was nur der Betreiber am Server selbst festlegt, nie die Oberfläche.</summary>
public sealed record ScannerEnvironment
{
    /// <summary>
    /// Ordner für Scanner, die eine Datei brauchen (Befehlszeile, Defender). Muss vorhanden und nur dem Dienstkonto zugänglich sein; dort liegt die
    /// Datei während der Prüfung im Klartext unter einem Zufallsnamen.
    /// </summary>
    public string? WorkFolder { get; init; }

    /// <summary>Programme aus der Konfigurationsdatei, nach Namen.</summary>
    public IReadOnlyDictionary<string, CommandProfile> Commands { get; init; } = new Dictionary<string, CommandProfile>();

    /// <summary>Nur mit <c>--demo</c>: erlaubt <see cref="ScannerKind.Demo"/>.</summary>
    public bool Demo { get; init; }
}

/// <summary>Ein Programm als Scanner. Läuft ohne Shell, mit leerer Eingabe und bereinigter Umgebung.</summary>
public sealed record CommandProfile
{
    /// <summary>Vollständiger Pfad des Programms. Stapeldateien (<c>.cmd</c>, <c>.bat</c>) sind nicht erlaubt, sie liefen über eine Shell.</summary>
    public required string Program { get; init; }

    /// <summary>Argumente einzeln; <c>{file}</c> steht für die Datei und muss vorkommen.</summary>
    public required IReadOnlyList<string> Arguments { get; init; }

    /// <summary>Rückgabewerte für „nichts gefunden“. Jeder nicht genannte Wert ist ein Fehler.</summary>
    public required IReadOnlyList<int> CleanExitCodes { get; init; }

    /// <summary>Rückgabewerte für „Fund“.</summary>
    public required IReadOnlyList<int> InfectedExitCodes { get; init; }

    /// <summary>Regulärer Ausdruck für den Namen des Fundes in der Ausgabe, Gruppe 1. Ohne Rückverweise und Vorausschau.</summary>
    public string? ThreatPattern { get; init; }

    /// <summary>Argumente, mit denen das Programm seinen Stand ausgibt, z. B. <c>--version</c>. Die Ausgabe von ClamAV wird samt Signaturalter verstanden.</summary>
    public IReadOnlyList<string>? VersionArguments { get; init; }

    /// <summary>Datei oder Ordner der Signaturen; das jüngste Änderungsdatum gilt als ihr Alter. Hat Vorrang vor der Ausgabe des Programms.</summary>
    public string? SignaturePath { get; init; }
}

/// <summary>Ein Fehler in den Einstellungen.</summary>
/// <param name="Field">Name der Eigenschaft in <see cref="ScannerSettings"/>, <see cref="CommandProfile"/> oder <see cref="ScannerEnvironment"/>.</param>
/// <param name="Id">Kennung aus <see cref="ScannerSettingProblems"/>.</param>
public sealed record ScannerProblem(string Field, string Id);

/// <summary>Kennungen für <see cref="ScannerProblem.Id"/>. In Windfang steht der Satz dazu unter <c>scanners.problem.*</c>.</summary>
public static class ScannerSettingProblems
{
    /// <summary>Kennung ungültig.</summary>
    public const string Id = "settings.id";

    /// <summary>Unbekannte Art von Scanner.</summary>
    public const string Kind = "settings.kind";

    /// <summary>Adresse ungültig.</summary>
    public const string Address = "settings.address";

    /// <summary>Höchstgröße außerhalb des Erlaubten.</summary>
    public const string MaxBytes = "settings.max-bytes";

    /// <summary>Zahl gleichzeitiger Prüfungen außerhalb des Erlaubten.</summary>
    public const string Parallel = "settings.parallel";

    /// <summary>Zeitgrenze außerhalb des Erlaubten.</summary>
    public const string Duration = "settings.duration";

    /// <summary>Alter der Signaturen außerhalb des Erlaubten, oder die Sperre käme vor der Warnung.</summary>
    public const string Age = "settings.age";

    /// <summary>Kein Arbeitsordner festgelegt.</summary>
    public const string WorkFolder = "settings.work-folder";

    /// <summary>Geht nur unter Windows.</summary>
    public const string WindowsOnly = "settings.windows-only";

    /// <summary>Geht nur in der Demo.</summary>
    public const string DemoOnly = "settings.demo-only";

    /// <summary>Kein solches Programm in der Konfigurationsdatei.</summary>
    public const string CommandUnknown = "settings.command-unknown";

    /// <summary>Kein vollständiger Pfad oder eine Stapeldatei.</summary>
    public const string CommandProgram = "settings.command-program";

    /// <summary><c>{file}</c> fehlt in den Argumenten.</summary>
    public const string CommandFile = "settings.command-file";

    /// <summary>Rückgabewerte fehlen oder überschneiden sich.</summary>
    public const string CommandExitCodes = "settings.command-exit-codes";

    /// <summary>Kein vollständiger Pfad der Signaturen.</summary>
    public const string CommandSignatures = "settings.command-signatures";

    /// <summary>Regulärer Ausdruck ungültig.</summary>
    public const string CommandPattern = "settings.command-pattern";

    /// <summary>Alle Kennungen, für die Vollständigkeit der Texte.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Id, Kind, Address, MaxBytes, Parallel, Duration, Age, WorkFolder, WindowsOnly, DemoOnly, CommandUnknown, CommandProgram, CommandFile,
        CommandExitCodes, CommandSignatures, CommandPattern,
    ];
}

/// <summary>Baut Scanner aus Einstellungen.</summary>
public interface IScannerFactory
{
    /// <summary>Prüft Einstellungen, ohne den Scanner anzusprechen. Leer heißt brauchbar.</summary>
    IReadOnlyList<ScannerProblem> Validate(ScannerSettings settings);

    /// <summary>Baut den Scanner. Er ist erst nach einem bestandenen <see cref="ICheckedScanner.CheckAsync"/> bereit.</summary>
    /// <exception cref="ArgumentException">Die Einstellungen sind unbrauchbar, siehe <see cref="Validate"/>.</exception>
    ICheckedScanner Create(ScannerSettings settings);
}

/// <summary>
/// Scanner, der nur mit bestandenen Proben entscheidet: Ohne sie, mit zu alten Signaturen oder nach Ablauf der Proben liefert
/// <see cref="IScanner.ScanAsync"/> immer <see cref="ScanOutcome.Unchecked"/>, ohne etwas zu senden. Je Scanner ein Objekt für die Laufzeit des Servers.
/// </summary>
public interface ICheckedScanner : IScanner
{
    /// <summary>Letztes Ergebnis von <see cref="CheckAsync"/>, <c>null</c> vor dem ersten. Überlebt keinen Neustart: Danach zuerst wieder prüfen.</summary>
    ScannerCheck? LastCheck { get; }

    /// <summary>
    /// Selbsttest und Grenzproben. Beim Start, nach jeder Änderung und täglich aufrufen, bei einem Fehlschlag alle paar Minuten.
    /// Dauert bei 2000 MB mit ClamAV etwa eine Minute. Wirft nur bei Abbruch.
    /// </summary>
    Task<ScannerCheck> CheckAsync(CancellationToken ct);

    /// <summary>Zustand mit Warnungen für Anzeige und Überwachung. Wirft nur bei Abbruch.</summary>
    Task<ScannerHealth> HealthAsync(CancellationToken ct);
}

/// <summary>Zustand eines Scanners samt Warnungen.</summary>
/// <param name="Status">Wie <see cref="IScanner.StatusAsync"/>.</param>
/// <param name="Warnings">Kennungen aus <see cref="ScannerWarnings"/>; der Scanner arbeitet trotzdem.</param>
/// <param name="LastCheck">Letzte Proben.</param>
public sealed record ScannerHealth(ScannerStatus Status, IReadOnlyList<string> Warnings, ScannerCheck? LastCheck);

/// <summary>Eine der Proben.</summary>
public enum ProbeStep
{
    /// <summary>EICAR muss gefunden werden.</summary>
    SelfTest,

    /// <summary>Ein harmloser Text muss durchgehen; sonst lehnt der Scanner einfach alles ab.</summary>
    Harmless,

    /// <summary>Ein ungepacktes ZIP in Höhe der Höchstgröße mit EICAR als letztem Eintrag: Der Fund beweist, dass der Scanner so große Dateien bis zum Ende liest.</summary>
    Limit,

    /// <summary>
    /// EICAR hinter mehr Ebenen, als ein Scanner öffnet: Er darf alles antworten außer „sauber“. Das beweist, dass er überschrittene Grenzen meldet;
    /// die Grenzprobe allein kann das nicht, denn sie bleibt innerhalb der Grenzen.
    /// </summary>
    Overrun,
}

/// <summary>Ergebnis einer Probe.</summary>
/// <param name="Step">Probe.</param>
/// <param name="Passed">Bestanden.</param>
/// <param name="Reason">Kennung, warum nicht.</param>
/// <param name="Outcome">Antwort des Scanners.</param>
/// <param name="Threat">Name des Fundes.</param>
/// <param name="Duration">Dauer.</param>
public sealed record ProbeResult(ProbeStep Step, bool Passed, string? Reason, ScanOutcome Outcome, string? Threat, TimeSpan Duration);

/// <summary>Ergebnis aller Proben.</summary>
/// <param name="Scanner">Kennung des Scanners.</param>
/// <param name="At">Beginn.</param>
/// <param name="Ready">Der Scanner darf entscheiden, soweit seine Signaturen jung genug sind.</param>
/// <param name="Reason">Kennung des ersten Fehlers.</param>
/// <param name="LimitBytes">Nachgewiesene Größe.</param>
/// <param name="EngineVersion">Stand des Programms bei den Proben; ein anderer verlangt neue.</param>
/// <param name="Steps">Die Proben der Reihe nach; nach dem ersten Fehler entfallen die übrigen.</param>
public sealed record ScannerCheck(string Scanner, DateTimeOffset At, bool Ready, string? Reason, long LimitBytes, string? EngineVersion, IReadOnlyList<ProbeResult> Steps)
{
    /// <summary>Selbsttest und harmlose Datei bestanden.</summary>
    public bool SelfTestPassed => Passed(ProbeStep.SelfTest) && Passed(ProbeStep.Harmless);

    /// <summary>Grenzprobe und Überlaufprobe bestanden.</summary>
    public bool LimitTestPassed => Passed(ProbeStep.Limit) && Passed(ProbeStep.Overrun);

    private bool Passed(ProbeStep step) => Steps.Any(s => s.Step == step && s.Passed);
}

/// <summary>Warnungen, mit denen ein Scanner weiterarbeitet. In Windfang steht der Satz dazu unter <c>scanners.warning.*</c>.</summary>
public static class ScannerWarnings
{
    /// <summary>Signaturen älter als <see cref="ScannerSettings.WarnAge"/>.</summary>
    public const string SignaturesAging = "scanner.signatures-aging";

    /// <summary>Der Scanner verrät das Alter seiner Signaturen nicht; jemand muss es dort überwachen.</summary>
    public const string SignatureAgeUnknown = "scanner.signature-age-unknown";

    /// <summary>Der Stand der Signaturen hat sich länger als <see cref="ScannerSettings.MaxAge"/> nicht geändert, seit der Server läuft.</summary>
    public const string SignaturesUnchanged = "scanner.signatures-unchanged";

    /// <summary>Der Scanner verschweigt überschrittene Grenzen, siehe <see cref="ScannerSettings.AllowSilentLimits"/>.</summary>
    public const string SilentLimits = "scanner.silent-limits";

    /// <summary>Dieser Weg ist nicht auf echten Systemen belegt.</summary>
    public const string Experimental = "scanner.experimental";

    /// <summary>Nachgestellter Scanner, prüft nichts wirklich.</summary>
    public const string Demo = "scanner.demo";

    /// <summary>Alle Kennungen, für die Vollständigkeit der Texte.</summary>
    public static IReadOnlyList<string> All { get; } = [SignaturesAging, SignatureAgeUnknown, SignaturesUnchanged, SilentLimits, Experimental, Demo];
}

/// <summary>Gründe für „nicht geprüft“. Fest und nie wiederverwendet. In Windfang stehen Satz und Rat unter <c>scanners.reason.*</c> und <c>scanners.advice.*</c>.</summary>
public static class ScannerReasons
{
    // --- Der Scanner ist gerade nicht brauchbar: wird von selbst wiederholt, niemand darf es übergehen ---

    /// <summary>Keine Verbindung, Programm nicht vorhanden oder nicht zu starten.</summary>
    public const string Unreachable = "scanner.unreachable";

    /// <summary>Zeitgrenze überschritten.</summary>
    public const string Timeout = "scanner.timeout";

    /// <summary>Verbindung mittendrin getrennt.</summary>
    public const string Disconnected = "scanner.disconnected";

    /// <summary>Antwort nicht verstanden, zu früh oder zu lang.</summary>
    public const string UnexpectedReply = "scanner.unexpected-reply";

    /// <summary>Der Scanner meldet selbst einen Fehler.</summary>
    public const string Error = "scanner.error";

    /// <summary>Signaturen älter als erlaubt.</summary>
    public const string SignaturesStale = "scanner.signatures-stale";

    /// <summary>Das Alter der Signaturen müsste erkennbar sein, ist es aber nicht.</summary>
    public const string SignaturesUnknown = "scanner.signatures-unknown";

    /// <summary>Der Scanner ist abgeschaltet oder durch einen anderen ersetzt (Defender).</summary>
    public const string Inactive = "scanner.inactive";

    /// <summary>Noch keine Proben seit dem Start.</summary>
    public const string NotChecked = "scanner.not-checked";

    /// <summary>Letzte Proben zu lange her oder mit einem anderen Stand des Programms.</summary>
    public const string CheckOverdue = "scanner.check-overdue";

    /// <summary>Selbsttest: EICAR nicht gefunden.</summary>
    public const string SelfTestMissed = "scanner.self-test-missed";

    /// <summary>Selbsttest: harmloser Text als Fund gemeldet.</summary>
    public const string HarmlessRejected = "scanner.harmless-rejected";

    /// <summary>Grenzprobe: Fund am Ende einer Datei in Höchstgröße übersehen.</summary>
    public const string LimitTestMissed = "scanner.limit-test-missed";

    /// <summary>Überlaufprobe: „sauber“, obwohl der Scanner nicht alles geöffnet haben kann. Bei ClamAV fehlt <c>AlertExceedsMax yes</c>.</summary>
    public const string LimitsSilent = "scanner.limits-silent";

    /// <summary>Arbeitsordner fehlt, ist voll oder nicht beschreibbar.</summary>
    public const string WorkFolder = "scanner.work-folder";

    /// <summary>Der Inhalt ließ sich nicht lesen; der Fehler liegt nicht beim Scanner.</summary>
    public const string SourceFailed = "scanner.source-failed";

    /// <summary>Unerwarteter Fehler im Programm.</summary>
    public const string Failed = "scanner.failed";

    // --- Diese Datei kann der Scanner nicht prüfen: Wiederholen hilft nicht ---

    /// <summary>Größer als <see cref="IScanner.MaxBytes"/> oder als die Grenze im Scanner.</summary>
    public const string TooLarge = "scanner.too-large";

    /// <summary>Der Scanner hat an einer seiner Grenzen aufgehört (Ebenen, Zahl, Größe, Zeit).</summary>
    public const string LimitExceeded = "scanner.limit-exceeded";

    /// <summary>Verschlüsselter Inhalt.</summary>
    public const string Encrypted = "scanner.encrypted";

    /// <summary>Ein Eintrag im ZIP ist ausgepackt größer als <see cref="IScanner.MaxBytes"/>. ClamAV antwortet hier trotz <c>AlertExceedsMax</c> „OK“.</summary>
    public const string EntryTooLarge = "scanner.entry-too-large";

    /// <summary>Ein ZIP mit einem Packverfahren, das Scanner stillschweigend übergehen, oder ohne lesbares Verzeichnis.</summary>
    public const string ArchiveUnreadable = "scanner.archive-unreadable";

    /// <summary>Der Scanner hält die Datei für beschädigt.</summary>
    public const string FileDamaged = "scanner.file-damaged";

    // --- Zusatz zu einem Fund ---

    /// <summary>Fund ohne Namen: Der Scanner hat den Inhalt ersetzt oder verändert.</summary>
    public const string ContentChanged = "scanner.content-changed";

    /// <summary>Fund ohne Namen: Die Datei verschwand während der Prüfung, vermutlich durch einen Virenschutz des Servers.</summary>
    public const string FileRemoved = "scanner.file-removed";

    private static readonly FrozenSet<string> Lasting = new[] { TooLarge, LimitExceeded, Encrypted, EntryTooLarge, ArchiveUnreadable, FileDamaged }.ToFrozenSet();

    /// <summary>Alle Kennungen, für die Vollständigkeit der Texte.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Unreachable, Timeout, Disconnected, UnexpectedReply, Error, SignaturesStale, SignaturesUnknown, Inactive, NotChecked, CheckOverdue, SelfTestMissed,
        HarmlessRejected, LimitTestMissed, LimitsSilent, WorkFolder, SourceFailed, Failed, TooLarge, LimitExceeded, Encrypted, EntryTooLarge,
        ArchiveUnreadable, FileDamaged, ContentChanged, FileRemoved,
    ];

    /// <summary>Später noch einmal versuchen. Unbekannte Gründe gelten als vorübergehend, damit niemand sie übergehen kann.</summary>
    public static bool IsTransient(string reason) => !Lasting.Contains(reason);
}
