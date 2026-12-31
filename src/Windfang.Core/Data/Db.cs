// SPDX-License-Identifier: MIT
using System.Data.Common;
using System.Diagnostics;
using Dapper;
using Microsoft.Extensions.Logging;

namespace Windfang.Core.Data;

/// <summary>
/// Zugang zur Datenbank. Lesen über <see cref="ReadAsync{T}"/>, ändern über <see cref="WriteAsync{T}"/>. SQL ist für SQLite und
/// PostgreSQL gleich (Platzhalter siehe <see cref="Dialect"/>), Werte immer als Parameter. In einer Schreibtransaktion nie rendern,
/// senden oder auf das Netz warten.
/// </summary>
public sealed class Db(Dialect dialect, ILogger<Db> log) : IAsyncDisposable
{
    private const int MaxAttempts = 6;
    private static readonly AsyncLocal<bool> InsideWrite = new();
    private long _writes;
    private long _retries;
    private long _writeTicks;

    /// <summary>Art der Datenbank.</summary>
    public DatabaseKind Kind => dialect.Kind;

    /// <summary>Besonderheiten der Datenbank.</summary>
    public Dialect Dialect => dialect;

    /// <summary>Bestätigte Schreibtransaktionen seit dem Start.</summary>
    public long Writes => Interlocked.Read(ref _writes);

    /// <summary>Wiederholte Schreibtransaktionen seit dem Start.</summary>
    public long Retries => Interlocked.Read(ref _retries);

    /// <summary>Gesamtdauer der Schreibtransaktionen seit dem Start.</summary>
    public TimeSpan WriteTime => TimeSpan.FromTicks(Interlocked.Read(ref _writeTicks));

    /// <summary>Liest über eine Verbindung. Mehrere Abfragen sehen dabei nicht zwingend denselben Stand (dafür <see cref="SnapshotAsync{T}"/>).</summary>
    public Task<T> ReadAsync<T>(Func<DbRead, Task<T>> read, CancellationToken ct = default) => ReadCoreAsync(read, snapshot: false, ct);

    /// <summary>Liest mehrere Abfragen mit demselben Stand, z. B. für Exporte.</summary>
    public Task<T> SnapshotAsync<T>(Func<DbRead, Task<T>> read, CancellationToken ct = default) => ReadCoreAsync(read, snapshot: true, ct);

    /// <summary>Führt eine Schreibtransaktion ohne Ergebnis aus.</summary>
    public Task WriteAsync(Func<DbTx, Task> write, CancellationToken ct = default, string nameField = "name") =>
        WriteAsync(async tx =>
        {
            await write(tx);
            return true;
        }, ct, nameField);

    /// <summary>
    /// Führt eine Schreibtransaktion aus. Eine Ausnahme macht alles rückgängig. Bei Konflikten mit anderen Transaktionen wird
    /// <paramref name="write"/> erneut aufgerufen; es darf deshalb nur Datenbank und eigene lokale Werte ändern. Meldungen nach außen
    /// gehören in <see cref="DbTx.AfterCommit"/>.
    /// </summary>
    /// <param name="write">Änderungen.</param>
    /// <param name="ct">Abbruch.</param>
    /// <param name="nameField">Feld der Anfrage, an dem ein inzwischen vergebener Name gemeldet wird.</param>
    public async Task<T> WriteAsync<T>(Func<DbTx, Task<T>> write, CancellationToken ct = default, string nameField = "name")
    {
        if (InsideWrite.Value) throw new InvalidOperationException("Schreibtransaktionen dürfen nicht verschachtelt werden; die laufende Transaktion (tx) weiterreichen.");
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await WriteOnceAsync(write, ct);
            }
            catch (Exception ex) when (dialect.IsTransient(ex) && attempt < MaxAttempts && !ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref _retries);
                log.LogDebug("Schreibtransaktion wird wiederholt (Versuch {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(Random.Shared.Next(5, 25) * attempt, ct);
            }
            catch (DbException ex) when (dialect.UniqueViolation(ex) is { } index)
            {
                // Zwei gleichzeitige Anlagen: Die Vorabprüfung im Dienst konnte den Namen der anderen noch nicht sehen.
                if (index.Contains("name_key", StringComparison.Ordinal)) throw CommonErrors.NameTaken.ForField(nameField);
                log.LogInformation("Gleichzeitige Änderung abgewiesen: {Message}", ex.Message);
                throw CommonErrors.Changed.Error();
            }
            catch (DbException ex) when (dialect.IsForeignKeyViolation(ex))
            {
                log.LogInformation("Verweis fehlt oder wird noch benutzt: {Message}", ex.Message);
                throw CommonErrors.InUse.Error();
            }
            catch (DbException ex) when (dialect.IsInvalidText(ex))
            {
                throw Unstorable(ex);
            }
        }
    }

    /// <summary>Die Ausnahme bedeutet, dass die Datenbank gerade nicht erreichbar oder nicht beschreibbar ist.</summary>
    public bool IsUnavailable(Exception exception) => dialect.IsUnavailable(exception);

    /// <summary>Der Datenbank fehlt Platz auf dem Datenträger; ein Sonderfall von <see cref="IsUnavailable"/>.</summary>
    public bool IsFull(Exception exception) => dialect.IsFull(exception);

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => dialect.DisposeAsync();

    private async Task<T> ReadCoreAsync<T>(Func<DbRead, Task<T>> read, bool snapshot, CancellationToken ct)
    {
        if (InsideWrite.Value) throw new InvalidOperationException("Innerhalb einer Schreibtransaktion nur über die Transaktion (tx) lesen.");
        var connection = await dialect.OpenReadAsync(ct);
        var broken = true;
        try
        {
            var transaction = snapshot ? await dialect.BeginSnapshotAsync(connection, ct) : null;
            try
            {
                var result = await read(new DbRead(connection, transaction, dialect, ct));
                broken = false;
                return result;
            }
            finally
            {
                if (transaction is not null) await transaction.DisposeAsync();
            }
        }
        catch (ApiException)
        {
            broken = false;
            throw;
        }
        catch (DbException ex) when (dialect.IsInvalidText(ex))
        {
            throw Unstorable(ex);
        }
        finally
        {
            await dialect.CloseReadAsync(connection, broken);
        }
    }

    /// <summary>Netz für Zeichen, die PostgreSQL nicht annimmt (NUL); eigentlich weist sie schon die Prüfung der Eingaben ab.</summary>
    private ApiException Unstorable(DbException ex)
    {
        log.LogInformation("Eingabe mit unzulässigen Zeichen abgewiesen: {Message}", ex.Message);
        return CommonErrors.BadRequest.Error();
    }

    private async Task<T> WriteOnceAsync<T>(Func<DbTx, Task<T>> write, CancellationToken ct)
    {
        var (connection, transaction) = await dialect.BeginWriteAsync(ct);
        var started = Stopwatch.GetTimestamp();
        DbTx tx;
        T result;
        try
        {
            tx = new DbTx(connection, transaction, dialect, ct);
            InsideWrite.Value = true;
            result = await write(tx);
            await tx.RunBeforeCommitAsync();
            tx.Close();
            await transaction.CommitAsync(CancellationToken.None);
        }
        finally
        {
            InsideWrite.Value = false;
            await dialect.EndWriteAsync(connection, transaction);
            Interlocked.Add(ref _writeTicks, Stopwatch.GetElapsedTime(started).Ticks);
        }
        Interlocked.Increment(ref _writes);
        foreach (var action in tx.AfterCommitActions)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Meldung nach einer gespeicherten Änderung ist fehlgeschlagen.");
            }
        }
        return result;
    }
}

/// <summary>Gemeinsames Lesen in Lese- und Schreibsitzungen. Spalten <c>like_this</c> landen in Eigenschaften <c>LikeThis</c>.</summary>
/// <remarks>Zeilentypen sind Klassen mit setzbaren Eigenschaften, keine Datensätze mit Konstruktor: Ganzzahlen kommen je Datenbank als int oder long.</remarks>
public abstract class DbSession
{
    private readonly DbConnection _connection;
    private readonly DbTransaction? _transaction;
    private bool _closed;

    internal DbSession(DbConnection connection, DbTransaction? transaction, Dialect dialect, CancellationToken ct)
    {
        _connection = connection;
        _transaction = transaction;
        Dialect = dialect;
        Ct = ct;
    }

    /// <summary>Besonderheiten der Datenbank.</summary>
    public Dialect Dialect { get; }

    /// <summary>Abbruch des Aufrufers; gilt für alle Befehle dieser Sitzung.</summary>
    public CancellationToken Ct { get; }

    /// <summary>Alle Zeilen.</summary>
    public async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, object? args = null) => (await _connection.QueryAsync<T>(Command(sql, args))).AsList();

    /// <summary>Erste Zeile oder <c>default</c>.</summary>
    public Task<T?> FirstAsync<T>(string sql, object? args = null) => _connection.QueryFirstOrDefaultAsync<T>(Command(sql, args));

    /// <summary>Einzelner Wert oder <c>default</c>.</summary>
    public Task<T?> ScalarAsync<T>(string sql, object? args = null) => _connection.ExecuteScalarAsync<T>(Command(sql, args));

    /// <summary>Zeilen nacheinander, ohne alle im Speicher zu halten.</summary>
    public IAsyncEnumerable<T> StreamAsync<T>(string sql, object? args = null) =>
        _connection.QueryUnbufferedAsync<T>(Dialect.Translate(sql), args, _transaction);

    /// <summary>Zeilen aus zwei Teilen; der zweite beginnt bei der Spalte <paramref name="splitOn"/>.</summary>
    internal async Task<IReadOnlyList<(T1 First, T2 Second)>> QueryPairsAsync<T1, T2>(string sql, object? args, string splitOn) =>
        (await _connection.QueryAsync<T1, T2, (T1, T2)>(Command(sql, args), (a, b) => (a, b), splitOn)).AsList();

    internal void Close() => _closed = true;

    private protected CommandDefinition Command(string sql, object? args)
    {
        if (_closed) throw new InvalidOperationException("Die Datenbanksitzung ist schon beendet.");
        return new CommandDefinition(Dialect.Translate(sql), args, _transaction, cancellationToken: Ct);
    }

    private protected Task<int> RunAsync(string sql, object? args) => _connection.ExecuteAsync(Command(sql, args));
}

/// <summary>Lesesitzung.</summary>
public sealed class DbRead : DbSession
{
    internal DbRead(DbConnection connection, DbTransaction? transaction, Dialect dialect, CancellationToken ct)
        : base(connection, transaction, dialect, ct)
    {
    }
}

/// <summary>Schreibtransaktion.</summary>
public sealed class DbTx : DbSession
{
    private readonly List<Func<DbTx, Task>> _beforeCommit = [];
    private readonly List<Action> _afterCommit = [];

    internal DbTx(DbConnection connection, DbTransaction transaction, Dialect dialect, CancellationToken ct)
        : base(connection, transaction, dialect, ct)
    {
    }

    internal IReadOnlyList<Action> AfterCommitActions => _afterCommit;

    /// <summary>Merkzettel der Grundbausteine für diese Transaktion.</summary>
    internal Dictionary<object, object> Items { get; } = [];

    /// <summary>Führt eine Änderung aus und liefert die Zahl der betroffenen Zeilen.</summary>
    public Task<int> ExecuteAsync(string sql, object? args = null) => RunAsync(sql, args);

    /// <summary>
    /// Führt eine Änderung aus, die genau eine Zeile treffen muss (<c>… WHERE id = @id AND version = @version</c>). Trifft sie keine,
    /// hat inzwischen jemand anders geändert: 409 <c>common.changed</c>.
    /// </summary>
    public async Task ExecuteOneAsync(string sql, object? args = null)
    {
        if (await ExecuteAsync(sql, args) != 1) throw CommonErrors.Changed.Error();
    }

    /// <summary>Wird nach erfolgreichem Commit ausgeführt (Ereignisse melden, Zwischenspeicher leeren). Darf nicht auf die Datenbank warten.</summary>
    public void AfterCommit(Action action) => _afterCommit.Add(action);

    /// <summary>Wird als Letztes vor dem Commit in derselben Transaktion ausgeführt.</summary>
    internal void BeforeCommit(Func<DbTx, Task> action) => _beforeCommit.Add(action);

    internal async Task RunBeforeCommitAsync()
    {
        for (var i = 0; i < _beforeCommit.Count; i++) await _beforeCommit[i](this);
    }
}
