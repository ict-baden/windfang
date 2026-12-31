// SPDX-License-Identifier: MIT
namespace Windfang.Core.Data;

/// <summary>Unterstützte Datenbanken.</summary>
public enum DatabaseKind
{
    /// <summary>SQLite im Datenordner: ein Server, keine Vorarbeit.</summary>
    Sqlite,

    /// <summary>PostgreSQL: größere Umgebungen, mehrere Knoten.</summary>
    PostgreSql,
}

/// <summary>
/// Eine Schemaänderung. Je Modul fortlaufend ab 1 nummeriert, nur anfügen, nie ändern. Klassen mit leerem Konstruktor werden gefunden.
/// Im SQL steht <c>{BLOB}</c> für den Binärtyp der Datenbank.
/// </summary>
public interface IMigration
{
    /// <summary>Modulname, z. B. <c>routes</c>.</summary>
    string Module { get; }

    /// <summary>Nummer innerhalb des Moduls.</summary>
    int Number { get; }

    /// <summary>Kurzname für Protokoll und Tabelle.</summary>
    string Name { get; }

    /// <summary>Anweisungen, durch Semikolon getrennt; laufen in einer Transaktion.</summary>
    string Sql { get; }
}

/// <summary>Bequeme Grundklasse für Migrationen: <c>public sealed class M1() : Migration("routes", 1, "routes", "CREATE TABLE …");</c></summary>
public abstract class Migration(string module, int number, string name, string sql) : IMigration
{
    /// <inheritdoc/>
    public string Module { get; } = module;

    /// <inheritdoc/>
    public int Number { get; } = number;

    /// <inheritdoc/>
    public string Name { get; } = name;

    /// <inheritdoc/>
    public string Sql { get; } = sql;
}

/// <summary>Vorbereiteter Inhalt: Prüfsumme und Packen geschehen vor der Schreibtransaktion.</summary>
public sealed class PreparedContent
{
    internal PreparedContent(string sha256, long size, string encoding, byte[] stored)
    {
        Sha256 = sha256;
        Size = size;
        Encoding = encoding;
        Stored = stored;
    }

    /// <summary>SHA-256 des ungepackten Inhalts (hexadezimal, klein) – die Kennung im Speicher.</summary>
    public string Sha256 { get; }

    /// <summary>Größe des ungepackten Inhalts.</summary>
    public long Size { get; }

    internal string Encoding { get; }

    internal byte[] Stored { get; }
}

/// <summary>
/// Unveränderlicher Speicher für kleinere Inhalte, abgelegt nach SHA-256. Hochgeladene Dateien liegen nie hier, sondern verschlüsselt im Tresor. Wer eine Prüfsumme in eine eigene Tabelle schreibt,
/// meldet die Spalte über <see cref="ContentReference"/> an, sonst räumt die Aufgabe <c>data.content.cleanup</c> den Inhalt weg.
/// </summary>
public interface IContentStore
{
    /// <summary>Rechnet Prüfsumme und Packen – vor der Transaktion aufrufen.</summary>
    PreparedContent Prepare(byte[] bytes);

    /// <summary>Legt vorbereiteten Inhalt ab; gleicher Inhalt wird nur einmal gespeichert.</summary>
    Task<string> PutAsync(DbTx tx, PreparedContent content);

    /// <summary>Legt kleinen Inhalt ab. Für große Inhalte <see cref="Prepare"/> vor der Transaktion benutzen.</summary>
    Task<string> PutAsync(DbTx tx, byte[] bytes);

    /// <summary>Inhalt zur Prüfsumme oder <c>null</c>. Beschädigter Inhalt ist ein Fehler.</summary>
    Task<byte[]?> GetAsync(string sha256, CancellationToken ct = default);

    /// <summary>Inhalt innerhalb einer laufenden Lese- oder Schreibsitzung.</summary>
    Task<byte[]?> GetAsync(DbSession session, string sha256);

    /// <summary>Mehrere Inhalte auf einmal; Unbekannte fehlen im Ergebnis.</summary>
    Task<IReadOnlyDictionary<string, byte[]>> GetManyAsync(DbSession session, IReadOnlyCollection<string> sha256);

    /// <summary>Anzahl und gespeicherte Bytes.</summary>
    Task<ContentUsage> UsageAsync(CancellationToken ct = default);

    /// <summary>Löscht Inhalte ohne Verweis, die älter als die Schonfrist sind; liefert die Anzahl.</summary>
    Task<int> CleanupAsync(TimeSpan grace, CancellationToken ct = default);
}

/// <summary>Belegung des Inhaltsspeichers.</summary>
public sealed record ContentUsage(long Objects, long Bytes);

/// <summary>Spalte, die auf den Inhaltsspeicher verweist. Anmelden mit <c>services.AddContentReference("tabelle", "spalte_sha256")</c>.</summary>
public sealed record ContentReference(string Table, string Column);

/// <summary>
/// Alleinrecht an einer Arbeit über alle Knoten, mit Ablauf. Der Halter verlängert von selbst; fällt der Knoten aus, wird es nach Ablauf frei.
/// </summary>
public interface ILeases
{
    /// <summary>Versucht das Alleinrecht zu bekommen; <c>null</c>, wenn es ein anderer hat. Namen: <c>modul.zweck:kennung</c>.</summary>
    Task<ILease?> TryAcquireAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Wie <see cref="TryAcquireAsync"/>, liefert aber auch dann einen Anteil, wenn dieser Knoten das Alleinrecht schon hält: für mehrere
    /// Abläufe, die unter den Knoten zusammengehören und sich innerhalb des Knotens selbst
    /// abstimmen. Zurückgegeben wird es mit dem letzten Anteil.
    /// </summary>
    Task<ILease?> TryShareAsync(string name, CancellationToken ct = default) => TryAcquireAsync(name, ct);
}

/// <summary>Gehaltenes Alleinrecht; <c>DisposeAsync</c> gibt es zurück.</summary>
public interface ILease : IAsyncDisposable
{
    /// <summary>Name.</summary>
    string Name { get; }

    /// <summary>
    /// Steigende Nummer der Vergabe. Wer etwas Unumkehrbares tut, schreibt sie mit und prüft in derselben Transaktion
    /// <see cref="AssertHeldAsync"/>; so kann ein abgehängter Halter nichts mehr ändern.
    /// </summary>
    long Fence { get; }

    /// <summary>
    /// Wird ausgelöst, sobald das Alleinrecht verloren ist oder nicht rechtzeitig verlängert werden konnte. Das geschieht mit Abstand vor dem
    /// Ablauf in der Datenbank, auch wenn sie gar nicht mehr antwortet; bis dahin muss die Arbeit beendet sein.
    /// </summary>
    CancellationToken Lost { get; }

    /// <summary>
    /// Wirft, wenn das Alleinrecht verloren ist oder inzwischen ein anderer es hat. Hält die Zeile bis zum Ende der Transaktion. Wer etwas
    /// Unumkehrbares tut, ruft es unmittelbar davor in einer Transaktion auf und bricht bei <see cref="Lost"/> ab.
    /// </summary>
    Task AssertHeldAsync(DbTx tx);
}

/// <summary>
/// Zähler je Thema in der Datenbank. Wer Daten ändert, die andere zwischenspeichern, erhöht den Stand in derselben Transaktion;
/// so merken es alle Knoten sofort.
/// </summary>
public interface IStamps
{
    /// <summary>Erhöht den Stand. Sperrt die Zeile bis zum Ende der Transaktion und reiht damit gleichartige Änderungen hintereinander.</summary>
    Task<long> BumpAsync(DbTx tx, string name);

    /// <summary>Aktueller Stand, 0 wenn nie geändert.</summary>
    Task<long> GetAsync(DbSession session, string name);
}
