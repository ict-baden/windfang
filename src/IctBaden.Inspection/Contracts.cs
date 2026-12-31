// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection;

/// <summary>Inhalt einer Datei, lesbar an jeder Stelle. Woher er kommt (Datei, Tresor, Speicher), weiß nur der Aufrufer.</summary>
public interface IInspectionSource
{
    /// <summary>Länge in Byte.</summary>
    long Length { get; }

    /// <summary>Liest ab <paramref name="offset"/>; 0 nur am Ende.</summary>
    ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct);
}

/// <summary>Urteil über eine Datei. Das schlechteste gewinnt; „sicher“ gibt es nicht.</summary>
public enum Verdict
{
    /// <summary>Keine Auffälligkeiten nach diesen Regeln.</summary>
    Allowed,

    /// <summary>Etwas, das ein Mensch wissen soll.</summary>
    Notice,

    /// <summary>Nicht oder nicht vollständig prüfbar.</summary>
    Unchecked,

    /// <summary>Verstößt gegen eine Regel oder enthält einen Fund.</summary>
    Blocked,
}

/// <summary>Ein Befund. Den Klartext zu <see cref="Id"/> liefert die Oberfläche.</summary>
/// <param name="Id">Fest und nie wiederverwendet, z. B. <c>name.bidi</c>, <c>archive.appended</c>, <c>office.macros</c>.</param>
/// <param name="Verdict">Was daraus folgt.</param>
/// <param name="Path">Ort in verschachtelten Archiven, leer für die Datei selbst. Nur Text, nie ein Pfad auf der Platte.</param>
/// <param name="Values">Werte für den Klartext.</param>
public sealed record Finding(string Id, Verdict Verdict, string Path, IReadOnlyDictionary<string, string> Values);

/// <summary>Ergebnis einer Prüfung.</summary>
/// <param name="Verdict">Schlechtestes Urteil aller Befunde.</param>
/// <param name="TypeId">Erkannter Typ, <c>null</c> wenn unbekannt.</param>
/// <param name="Findings">Alle Befunde.</param>
/// <param name="Complete"><c>false</c>, wenn die Prüfung vorzeitig endete; dann ist das Urteil mindestens <see cref="Verdict.Unchecked"/>.</param>
/// <param name="RulesVersion">Stand der Regeln.</param>
public sealed record InspectionReport(Verdict Verdict, string? TypeId, IReadOnlyList<Finding> Findings, bool Complete, string RulesVersion);

/// <summary>Regeln einer Strecke für die Prüfung. Eine erreichte Grenze sperrt, sie überspringt nie den Rest; nur <see cref="MaxEntryBytes"/> meldet „nicht prüfbar“.</summary>
public sealed record InspectionPolicy
{
    /// <summary>
    /// Erlaubte Typen (<see cref="InspectionReport.TypeId"/>, Auswahl in <see cref="Types.FileTypes"/>); leer erlaubt alle erkannten. Gilt auch für Dateien
    /// in Archiven: Wer CSV im ZIP erlauben will, nennt beide.
    /// </summary>
    public IReadOnlyList<string> AllowedTypes { get; init; } = [];

    /// <summary>Eigene Dateitypen des Betreibers.</summary>
    public IReadOnlyList<CustomFileType> CustomTypes { get; init; } = [];

    /// <summary>Ausführbare Programme zulassen (Firmware-Werkzeuge); sonst gesperrt.</summary>
    public bool AllowExecutables { get; init; }

    /// <summary>Makros und aktive Inhalte: Hinweis statt Sperre.</summary>
    public bool AllowActiveContent { get; init; }

    /// <summary>
    /// Herausgeber, denen der Betreiber vertraut: SHA-256 (Hex) des Zertifikats, mit dem signiert wurde, oder einer ausstellenden Stelle. Sie gelten
    /// zusätzlich zum Zertifikatsspeicher des Rechners.
    /// </summary>
    public IReadOnlyList<string> TrustedCertificates { get; init; } = [];

    /// <summary>Größte Verschachtelung von Archiven.</summary>
    public int MaxDepth { get; init; } = 5;

    /// <summary>Meiste Einträge, über alle Ebenen.</summary>
    public int MaxEntries { get; init; } = 10_000;

    /// <summary>Meiste entpackte Bytes, über alle Ebenen.</summary>
    public long MaxExpandedBytes { get; init; } = 4L << 30;

    /// <summary>
    /// Größter einzelner Eintrag eines Archivs oder Dokuments, entpackt; <c>null</c> ohne Grenze. Sie sagt, was die Virenscanner schaffen: Anders als die
    /// übrigen Grenzen sperrt sie nicht, der Eintrag gilt als <see cref="Verdict.Unchecked"/> und wird hier trotzdem ganz untersucht. Setzt
    /// <see cref="Scanners.ScannerLimits.Apply"/>.
    /// </summary>
    public long? MaxEntryBytes { get; init; }

    /// <summary>Größtes Verhältnis entpackt zu gepackt, ab 100 MB entpackt.</summary>
    public int MaxRatio { get; init; } = 200;

    /// <summary>Längste Prüfung einer Datei ohne Virenscanner.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
}

/// <summary>Eigener Dateityp des Betreibers, z. B. ein Projektarchiv einer Steuerung.</summary>
/// <param name="Id">Kennung, beginnt mit <c>custom.</c>.</param>
/// <param name="Name">Anzeigename.</param>
/// <param name="Extensions">Endungen ohne Punkt, klein geschrieben.</param>
/// <param name="Magic">Bytes am Anfang als Hex, leer wenn keine.</param>
/// <param name="Container">Behälter als Kennung aus <see cref="Types.FileTypes"/>, z. B. <c>zip</c>; dessen Regeln gelten zusätzlich.</param>
/// <param name="MinBytes">Kleinste Größe.</param>
/// <param name="MaxBytes">Größte Größe.</param>
public sealed record CustomFileType(string Id, string Name, IReadOnlyList<string> Extensions, string Magic, string? Container, long? MinBytes, long? MaxBytes);

/// <summary>Prüft eine Datei ohne Virenscanner. Wirft nur bei Abbruch; alles andere wird zum Befund.</summary>
public interface IFileInspector
{
    /// <summary>Prüft Name und Inhalt.</summary>
    /// <param name="fileName">Name der Datei.</param>
    /// <param name="content">Inhalt.</param>
    /// <param name="policy">Regeln.</param>
    /// <param name="unpacked">
    /// Bekommt nebenbei alles Ausgepackte, für die Virenscanner (<see cref="Scanners.UnpackedScans"/>). <c>null</c>: Sie sehen nur die Verpackung, und ob sie die öffnen können, weiß niemand.
    /// </param>
    /// <param name="ct">Abbruch.</param>
    Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct);
}

/// <summary>Kurzformen.</summary>
public static class FileInspectorExtensions
{
    /// <summary>Prüft nur mit den eigenen Regeln. Über Dateien von außen darf so niemand entscheiden: Kein Virenscanner bekommt das Ausgepackte.</summary>
    public static Task<InspectionReport> InspectAsync(this IFileInspector inspector, string fileName, IInspectionSource content, InspectionPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(inspector);
        return inspector.InspectAsync(fileName, content, policy, null, ct);
    }
}

/// <summary>
/// Nimmt an, was die Prüfung auspackt. ClamAV antwortet zu mancher Verpackung „OK“, ohne hineinzusehen; was die Prüfung herausholt, sieht es so unabhängig davon.
/// </summary>
public interface IUnpackedReceiver
{
    /// <summary>
    /// Kleine Dateien gesammelt statt einzeln: als ungepacktes ZIP, gebaut wie die Grenzprobe. Für Empfänger, bei denen jeder Aufruf Sekunden kostet, gleich wie wenig darin steht.
    /// </summary>
    bool Together { get; }

    /// <summary>
    /// Ein Stück: eine ausgepackte Datei oder ein ZIP mit mehreren (<see cref="Together"/>). Nur bis zur Rückkehr lesbar, dafür von mehreren Threads; die Prüfung wartet so lange, und ihre Zeitgrenze
    /// steht still.
    /// </summary>
    Task ReceiveAsync(IInspectionSource content, CancellationToken ct);
}

/// <summary>Antwort auf eine Bitte um Platz.</summary>
public enum SpaceAnswer
{
    /// <summary>Genehmigt.</summary>
    Granted,

    /// <summary>Gerade ist zu wenig frei; später kann es reichen.</summary>
    Busy,

    /// <summary>So viel bekommt eine einzelne Prüfung hier nie.</summary>
    TooLarge,
}

/// <summary>
/// Genehmigt einer Prüfung Platz für entpackte Daten auf dem Datenträger, Stück für Stück und bevor etwas geschrieben wird. Beim Verwerfen gilt alles als zurückgegeben.
/// </summary>
public interface ITempSpace : IDisposable
{
    /// <summary>Bittet um weitere Bytes. Was vorher genehmigt wurde, ist dann schon geschrieben.</summary>
    ValueTask<SpaceAnswer> TakeAsync(long bytes, CancellationToken ct);

    /// <summary>Gibt Platz zurück; die Daten sind gelöscht.</summary>
    void Return(long bytes);
}

/// <summary>Antwort eines Virenscanners. Alles, was nicht ausdrücklich erkannt ist, heißt <see cref="Unchecked"/>.</summary>
public enum ScanOutcome
{
    /// <summary>Der Scanner hat die ganze Datei geprüft und nichts gefunden.</summary>
    Clean,

    /// <summary>Fund.</summary>
    Infected,

    /// <summary>Kein verlässliches Ergebnis.</summary>
    Unchecked,
}

/// <summary>Ergebnis eines Scans.</summary>
/// <param name="Outcome">Antwort.</param>
/// <param name="Threat">Name des Fundes.</param>
/// <param name="Reason">Kennung des Grundes bei <see cref="ScanOutcome.Unchecked"/>, z. B. <c>scanner.timeout</c>.</param>
/// <param name="Transient">Der Scanner ist gerade nicht bereit; später noch einmal. <c>false</c>: Diese Datei kann er nicht prüfen.</param>
/// <param name="Scanner">Kennung des Scanners.</param>
/// <param name="EngineVersion">Stand des Programms.</param>
/// <param name="SignaturesAt">Alter der Signaturen.</param>
/// <param name="SignatureStamp">Stand der Signaturen, nur zum Vergleichen.</param>
/// <param name="Duration">Dauer.</param>
public sealed record ScanResult(ScanOutcome Outcome, string? Threat, string? Reason, bool Transient, string Scanner, string? EngineVersion, DateTimeOffset? SignaturesAt, string? SignatureStamp, TimeSpan Duration);

/// <summary>Zustand eines Scanners.</summary>
/// <param name="Ready">Er darf über Dateien entscheiden.</param>
/// <param name="Reason">Kennung, warum nicht.</param>
/// <param name="EngineVersion">Stand des Programms.</param>
/// <param name="SignaturesAt">Alter der Signaturen; <c>null</c>, wenn er es nicht verrät.</param>
/// <param name="SignatureStamp">Stand der Signaturen, nur zum Vergleichen.</param>
public sealed record ScannerStatus(bool Ready, string? Reason, string? EngineVersion, DateTimeOffset? SignaturesAt, string? SignatureStamp);

/// <summary>Ein Virenscanner. Er bekommt immer die ganze Datei, dazu alles Ausgepackte (<see cref="IUnpackedReceiver"/>).</summary>
public interface IScanner
{
    /// <summary>Kennung.</summary>
    string Id { get; }

    /// <summary>So viele Dateien prüft er zugleich.</summary>
    int Parallel { get; }

    /// <summary>Größte Datei, die er vollständig prüft; <c>null</c> ohne Grenze.</summary>
    long? MaxBytes { get; }

    /// <summary>Startet für jede Datei ein Programm, das erst seine Signaturen lädt. Kleines bekommt er deshalb gesammelt.</summary>
    bool StartsProgram => false;

    /// <summary>Fragt den Zustand ab. Wirft nur bei Abbruch.</summary>
    Task<ScannerStatus> StatusAsync(CancellationToken ct);

    /// <summary>Prüft eine Datei. Wirft nur bei Abbruch; jeder Fehler wird zu <see cref="ScanOutcome.Unchecked"/>.</summary>
    Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct);
}
