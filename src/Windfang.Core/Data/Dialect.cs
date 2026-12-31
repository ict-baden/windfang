// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Text.RegularExpressions;
using Dapper;

namespace Windfang.Core.Data;

/// <summary>
/// Unterschiede der Datenbanken an einer Stelle. SQL-Texte sind für beide gleich; nur diese Platzhalter werden übersetzt:
/// <list type="bullet">
/// <item><c>{BLOB}</c> – Typ für Binärdaten (DDL)</item>
/// <item><c>spalte {IN ids}</c> – Wert steht in der JSON-Liste <c>@ids</c> (<see cref="JsonList"/>); auch für tausende Werte</item>
/// <item><c>spalte {INTS ids}</c> – dasselbe für Ganzzahlspalten mit einer Liste von Zahlen</item>
/// <item><c>{FOLD ausdruck}</c> – Kleinschreibung nach Unicode für die Suche: <c>{FOLD name} LIKE @q ESCAPE '\'</c></item>
/// <item><c>{SHARE}</c> – am Ende eines SELECT in einer Schreibtransaktion: Die Zeile ändert bis zu deren Ende niemand; andere dürfen sie ebenso halten</item>
/// </list>
/// </summary>
public abstract partial class Dialect : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, string> _translated = new(StringComparer.Ordinal);

    static Dialect() => DapperSetup.Apply();

    /// <summary>Art der Datenbank.</summary>
    public abstract DatabaseKind Kind { get; }

    /// <summary>Typ für Binärdaten.</summary>
    protected abstract string BlobType { get; }

    /// <summary>Verbindung nur zum Lesen aus dem Windfang.</summary>
    internal abstract Task<DbConnection> OpenReadAsync(CancellationToken ct);

    /// <summary>Gibt eine Leseverbindung zurück.</summary>
    internal abstract Task CloseReadAsync(DbConnection connection, bool broken);

    /// <summary>Verbindung zum Schreiben samt begonnener Transaktion.</summary>
    internal abstract Task<(DbConnection Connection, DbTransaction Transaction)> BeginWriteAsync(CancellationToken ct);

    /// <summary>Beendet das Schreiben (nach Commit oder Rollback).</summary>
    internal abstract Task EndWriteAsync(DbConnection connection, DbTransaction transaction);

    /// <summary>Verbindung mit gleichbleibendem Stand über mehrere Abfragen.</summary>
    internal abstract Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken ct);

    /// <summary>Vorübergehender Konflikt: Die Transaktion darf wiederholt werden.</summary>
    internal abstract bool IsTransient(Exception exception);

    /// <summary>Verletzter eindeutiger Index; Name oder Spalten des Index, sonst <c>null</c>.</summary>
    internal abstract string? UniqueViolation(Exception exception);

    /// <summary>Verletzter Fremdschlüssel.</summary>
    internal abstract bool IsForeignKeyViolation(Exception exception);

    /// <summary>Text enthält Zeichen, die die Datenbank nicht annimmt.</summary>
    internal virtual bool IsInvalidText(Exception exception) => false;

    /// <summary>Groß- und Kleinschreibung gilt auch für Umlaute und andere Schriften als ASCII; sonst findet die Suche sie nicht.</summary>
    public virtual Task<bool> FoldsUnicodeAsync(DbSession session) => Task.FromResult(true);

    /// <summary>Datenbank nicht erreichbar.</summary>
    internal abstract bool IsUnavailable(Exception exception);

    /// <summary>Kein Platz mehr auf dem Datenträger der Datenbank. Lesen geht dann noch.</summary>
    internal abstract bool IsFull(Exception exception);

    /// <summary>Version des Datenbankservers bzw. der Bibliothek.</summary>
    public abstract Task<string> VersionAsync(DbSession session);

    /// <summary>Belegter Platz in Bytes.</summary>
    public abstract Task<long> SizeAsync(DbSession session);

    /// <summary>Zeit in Unix-Millisekunden, die für alle Knoten gilt: bei PostgreSQL die des Datenbankservers, sonst die eigene.</summary>
    public abstract Task<long> NowAsync(DbSession session, Clock clock);

    /// <summary>Sperrt das Schema für die Migration (über Knoten hinweg).</summary>
    internal abstract Task LockSchemaAsync(DbTx tx);

    /// <summary>
    /// Entfernt aus den Dateien der Datenbank, was nur noch als frühere Fassung darin steht, etwa einen vernichteten Schlüssel. <c>false</c>: Gerade liest jemand, später noch einmal. PostgreSQL
    /// räumt selbst auf.
    /// </summary>
    internal virtual Task<bool> ForgetAsync(CancellationToken ct) => Task.FromResult(true);

    /// <summary>Tabelle vorhanden.</summary>
    internal abstract Task<bool> TableExistsAsync(DbSession session, string table);

    /// <summary>Ausdruck für „in der JSON-Liste enthalten“.</summary>
    protected abstract string InList(string parameter);

    /// <summary>Ausdruck für „in der JSON-Liste von Ganzzahlen enthalten“.</summary>
    protected abstract string IntegerList(string parameter);

    /// <summary>Zusatz, mit dem ein SELECT seine Zeilen gegen Änderungen sperrt; leer, wenn ohnehin nur einer schreibt.</summary>
    protected abstract string ShareLock { get; }

    /// <summary>Ausdruck für Kleinschreibung nach Unicode.</summary>
    protected abstract string Fold(string expression);

    /// <summary>Setzt die Platzhalter ein.</summary>
    public string Translate(string sql) => sql.Contains('{') ? _translated.GetOrAdd(sql, TranslateCore) : sql;

    /// <inheritdoc/>
    public abstract ValueTask DisposeAsync();

    private string TranslateCore(string sql)
    {
        var text = sql.Replace("{BLOB}", BlobType, StringComparison.Ordinal).Replace("{SHARE}", ShareLock, StringComparison.Ordinal);
        text = InPattern().Replace(text, m => InList(m.Groups[1].Value));
        text = IntegersPattern().Replace(text, m => IntegerList(m.Groups[1].Value));
        return FoldPattern().Replace(text, m => Fold(m.Groups[1].Value));
    }

    [GeneratedRegex(@"\{IN (\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex InPattern();

    [GeneratedRegex(@"\{INTS (\w+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex IntegersPattern();

    [GeneratedRegex(@"\{FOLD ([^{}]+)\}", RegexOptions.CultureInvariant)]
    private static partial Regex FoldPattern();
}

/// <summary>Werte für <c>{IN name}</c> und <c>{INTS name}</c>.</summary>
public static class JsonList
{
    /// <summary>JSON-Liste als Parameter.</summary>
    public static string Of(IEnumerable<string> values) => WindfangJson.Write(values as string[] ?? [.. values]);

    /// <summary>JSON-Liste von Zahlen als Parameter.</summary>
    public static string OfNumbers(IEnumerable<int> values) => WindfangJson.Write(values as int[] ?? [.. values]);
}

/// <summary>Hilfen für <c>LIKE</c>.</summary>
public static class Like
{
    /// <summary>Muster „enthält“ für <c>{FOLD …} LIKE @x ESCAPE '\'</c>.</summary>
    public static string Contains(string text) => "%" + Escape(NameKey.Fold(text)) + "%";

    /// <summary>Muster „beginnt mit“ für <c>{FOLD …} LIKE @x ESCAPE '\'</c>.</summary>
    public static string StartsWith(string text) => Escape(NameKey.Fold(text)) + "%";

    private static string Escape(string text) => text.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
}

/// <summary>Einstellungen für Dapper: Spalten mit Unterstrich, Wahrheitswerte als 0/1, Zeiten als Unix-Millisekunden.</summary>
internal static class DapperSetup
{
    private static readonly Lock Gate = new();
    private static bool _done;

    public static void Apply()
    {
        lock (Gate)
        {
            if (_done) return;
            DefaultTypeMap.MatchNamesWithUnderscores = true;
            SqlMapper.RemoveTypeMap(typeof(bool));
            SqlMapper.RemoveTypeMap(typeof(bool?));
            SqlMapper.AddTypeHandler(new BoolHandler());
            SqlMapper.RemoveTypeMap(typeof(DateTimeOffset));
            SqlMapper.RemoveTypeMap(typeof(DateTimeOffset?));
            SqlMapper.AddTypeHandler(new TimeHandler());
            _done = true;
        }
    }

    private sealed class BoolHandler : SqlMapper.TypeHandler<bool>
    {
        public override bool Parse(object value) => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) != 0;

        public override void SetValue(IDbDataParameter parameter, bool value)
        {
            parameter.DbType = DbType.Int32;
            parameter.Value = value ? 1 : 0;
        }
    }

    private sealed class TimeHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override DateTimeOffset Parse(object value) =>
            DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture));

        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
        {
            parameter.DbType = DbType.Int64;
            parameter.Value = value.ToUnixTimeMilliseconds();
        }
    }
}
