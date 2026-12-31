// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Windfang.Core.Data;

/// <summary>SQLite: eine Datei, WAL, genau ein Schreiber je Prozess, beliebig viele Leser.</summary>
public sealed class SqliteDialect : Dialect
{
    private const int MaxIdleReaders = 16;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _writer;
    private volatile bool _disposed;
    private int _reading;

    /// <summary>Endungen der Dateien, die SQLite neben der Datenbank anlegt.</summary>
    public static IReadOnlyList<string> SideFiles { get; } = ["-wal", "-shm"];

    /// <summary>Datenbankdatei; sie entsteht beim ersten Schreiben.</summary>
    public SqliteDialect(string path) => Path = System.IO.Path.GetFullPath(path);

    /// <summary>Datenbankdatei.</summary>
    public string Path { get; }

    /// <inheritdoc/>
    public override DatabaseKind Kind => DatabaseKind.Sqlite;

    /// <inheritdoc/>
    protected override string BlobType => "BLOB";

    /// <inheritdoc/>
    protected override string ShareLock => ""; // es schreibt immer nur einer

    /// <inheritdoc/>
    protected override string InList(string parameter) => $"IN (SELECT value FROM json_each(@{parameter}))";

    /// <inheritdoc/>
    protected override string IntegerList(string parameter) => InList(parameter); // JSON-Zahlen kommen schon als Ganzzahlen

    /// <inheritdoc/>
    protected override string Fold(string expression) => $"windfang_fold({expression})";

    internal override async Task<DbConnection> OpenReadAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _reading); // zuerst: Wer schließt, setzt erst _disposed und zählt dann
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await ReaderAsync(ct);
        }
        catch
        {
            Interlocked.Decrement(ref _reading);
            throw;
        }
    }

    private async Task<SqliteConnection> ReaderAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_readers.TryTake(out var idle)) return idle;
        // Die Datei muss es geben, bevor ein Leser sie öffnet: Der Schreiber legt sie samt WAL an.
        if (!File.Exists(Path))
        {
            await _writeGate.WaitAsync(ct);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _writer ??= Open(readOnly: false);
            }
            finally
            {
                _writeGate.Release();
            }
        }
        return Open(readOnly: true);
    }

    internal override Task CloseReadAsync(DbConnection connection, bool broken)
    {
        var sqlite = (SqliteConnection)connection;
        if (broken || _disposed || _readers.Count >= MaxIdleReaders) sqlite.Dispose();
        else _readers.Add(sqlite);
        Interlocked.Decrement(ref _reading);
        return Task.CompletedTask;
    }

    internal override async Task<(DbConnection, DbTransaction)> BeginWriteAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _writeGate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this); // geschlossen, während wir warteten: Eine neue Verbindung schlösse niemand mehr
            _writer ??= Open(readOnly: false);
            return (_writer, _writer.BeginTransaction(IsolationLevel.Serializable, deferred: false)); // BEGIN IMMEDIATE
        }
        catch
        {
            _writeGate.Release();
            throw;
        }
    }

    internal override Task EndWriteAsync(DbConnection connection, DbTransaction transaction)
    {
        try
        {
            transaction.Dispose(); // macht rückgängig, was nicht bestätigt wurde
        }
        catch (SqliteException)
        {
            _writer?.Dispose(); // Zustand unbekannt: nächste Transaktion mit neuer Verbindung
            _writer = null;
        }
        finally
        {
            _writeGate.Release();
        }
        return Task.CompletedTask;
    }

    internal override Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken ct) =>
        Task.FromResult<DbTransaction>(((SqliteConnection)connection).BeginTransaction(IsolationLevel.Serializable, deferred: true));

    internal override bool IsTransient(Exception exception) =>
        exception is SqliteException { SqliteErrorCode: 5 or 6 }; // SQLITE_BUSY, SQLITE_LOCKED: anderer Prozess schreibt

    internal override string? UniqueViolation(Exception exception) =>
        exception is SqliteException { SqliteExtendedErrorCode: 2067 or 1555 } sqlite ? sqlite.Message : null;

    internal override bool IsForeignKeyViolation(Exception exception) => exception is SqliteException { SqliteExtendedErrorCode: 787 };

    internal override bool IsUnavailable(Exception exception) =>
        exception is SqliteException { SqliteErrorCode: 5 or 6 or 8 or 10 or 13 or 14 }; // busy, locked, readonly, ioerr, full, cantopen

    internal override bool IsFull(Exception exception) => exception is SqliteException { SqliteErrorCode: 13 }; // SQLITE_FULL

    /// <inheritdoc/>
    public override async Task<string> VersionAsync(DbSession session) => await session.ScalarAsync<string>("SELECT sqlite_version()") ?? "";

    /// <inheritdoc/>
    public override Task<long> SizeAsync(DbSession session)
    {
        long size = 0;
        foreach (var file in new[] { Path, Path + "-wal" })
        {
            var info = new FileInfo(file);
            if (info.Exists) size += info.Length;
        }
        return Task.FromResult(size);
    }

    /// <inheritdoc/>
    public override Task<long> NowAsync(DbSession session, Clock clock) => Task.FromResult(clock.UnixMs);

    internal override Task LockSchemaAsync(DbTx tx) => Task.CompletedTask; // BEGIN IMMEDIATE sperrt schon

    internal override async Task<bool> TableExistsAsync(DbSession session, string table) =>
        await session.ScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @table", new { table }) > 0;

    /// <summary>
    /// Schreibt den Stand der Datenbank im laufenden Betrieb in eine neue Datei: ein in sich stimmiger Stand, ohne Schreiber aufzuhalten.
    /// </summary>
    public async Task CopyToAsync(string target, CancellationToken ct = default)
    {
        await Task.Run(() =>
        {
            using var connection = Open(readOnly: false);
            using var cancel = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
            using var command = connection.CreateCommand();
            command.CommandText = "VACUUM INTO $target";
            command.CommandTimeout = 0;
            command.Parameters.AddWithValue("$target", target);
            command.ExecuteNonQuery();
        }, ct);
    }

    /// <summary>Prüft eine Datenbankdatei auf Schäden; leer, wenn alles stimmt.</summary>
    public static IReadOnlyList<string> CheckFile(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check(20)";
        using var reader = command.ExecuteReader();
        var problems = new List<string>();
        while (reader.Read())
        {
            if (reader.GetString(0) is not "ok" and var problem) problems.Add(problem);
        }
        return problems;
    }

    /// <summary>Pflege im Leerlauf: Statistik für den Abfrageplaner und Verkleinern der WAL-Datei.</summary>
    public async Task OptimizeAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this); // geschlossen, während wir warteten: Eine neue Verbindung schlösse niemand mehr
            _writer ??= Open(readOnly: false);
            using var command = _writer.CreateCommand();
            command.CommandText = "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);";
            command.ExecuteNonQuery();
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>
    /// Schreibt die WAL-Datei zurück und leert sie. In der Datenbank selbst überschreibt <c>secure_delete</c>; in der WAL-Datei stünde die alte Seite sonst, bis sie zufällig wieder benutzt wird.
    /// </summary>
    internal override async Task<bool> ForgetAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _writer ??= Open(readOnly: false);
            using var command = _writer.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            // Erste Spalte: 1, wenn eine noch lesende Verbindung das Leeren verhindert hat
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) == 0;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc/>
    public override async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await _writeGate.WaitAsync();
        _disposed = true;
        // Eine abgebrochene Anfrage kann noch lesen. Ihre Verbindung hielte die Datei offen, auch wenn der Server schon als beendet gilt.
        for (var i = 0; i < 100 && Volatile.Read(ref _reading) > 0; i++) await Task.Delay(50);
        while (_readers.TryTake(out var reader)) reader.Dispose();
        _writer?.Dispose(); // die letzte Verbindung räumt die WAL-Datei auf
        _writer = null;
        _writeGate.Release();
    }

    private SqliteConnection Open(bool readOnly)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path,
            Mode = SqliteOpenMode.ReadWriteCreate, // auch Leser brauchen Schreibzugriff auf -shm; query_only schützt sie
            Pooling = false,
            ForeignKeys = true,
            DefaultTimeout = 30,
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // synchronous=FULL: Was bestätigt ist, übersteht einen Stromausfall. Sonst fehlten womöglich Entscheidungen und Abholungen, die schon jemand gesehen hat.
            // secure_delete: Ein vernichteter Dateischlüssel soll nicht in freien Seiten stehen bleiben, auch nicht verpackt.
            command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL; PRAGMA secure_delete = ON; PRAGMA busy_timeout = 10000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -16000;"
                + (readOnly ? " PRAGMA query_only = 1;" : "");
            command.ExecuteNonQuery();
            connection.CreateFunction("windfang_fold", (string? text) => text is null ? null : NameKey.Fold(text), isDeterministic: true);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
