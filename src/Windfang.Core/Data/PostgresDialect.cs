// SPDX-License-Identifier: MIT
using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using Npgsql;

namespace Windfang.Core.Data;

/// <summary>PostgreSQL ab Version 14, READ COMMITTED mit Wiederholung bei Konflikten.</summary>
public sealed class PostgresDialect : Dialect
{
    /// <summary>Schlüssel der Schemasperre (<c>pg_advisory_xact_lock</c>), beliebig, aber fest.</summary>
    private const long SchemaLock = 0x5345545A45524549; // „WINDFANG“

    /// <summary>Verbindet über eine Npgsql-Verbindungszeichenfolge.</summary>
    public PostgresDialect(string connectionString)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Ohne die Meldung von Npgsql: Sie wiederholt Teile der Zeichenfolge, und das kann ein Stück des Kennworts sein. Als Windows-Dienst steht dieser Text in der Ereignisanzeige.
            throw new ConfigurationException("Verbindungszeichenfolge für PostgreSQL ist nicht lesbar (database.connectionString). Namen der Angaben prüfen; Werte mit Semikolon oder Gleichheitszeichen brauchen Anführungszeichen.");
        }
        if (string.IsNullOrEmpty(builder.ApplicationName)) builder.ApplicationName = "Windfang";
        if (!builder.ContainsKey("Timezone")) builder.Timezone = "UTC";
        ConnectionString = builder.ConnectionString;
        Source = NpgsqlDataSource.Create(builder);
    }

    /// <summary>Verbindungswindfang, z. B. für LISTEN/NOTIFY.</summary>
    internal NpgsqlDataSource Source { get; }

    /// <summary>Verbindungszeichenfolge samt Kennwort – nie protokollieren.</summary>
    internal string ConnectionString { get; }

    /// <inheritdoc/>
    public override DatabaseKind Kind => DatabaseKind.PostgreSql;

    /// <inheritdoc/>
    protected override string BlobType => "BYTEA";

    /// <inheritdoc/>
    protected override string ShareLock => "FOR SHARE";

    /// <inheritdoc/>
    protected override string InList(string parameter) => $"= ANY(ARRAY(SELECT jsonb_array_elements_text(CAST(@{parameter} AS jsonb))))";

    /// <inheritdoc/>
    protected override string IntegerList(string parameter) => $"= ANY(ARRAY(SELECT CAST(jsonb_array_elements_text(CAST(@{parameter} AS jsonb)) AS INTEGER)))";

    /// <inheritdoc/>
    protected override string Fold(string expression) => $"lower(normalize({expression}, NFKC))";

    internal override async Task<DbConnection> OpenReadAsync(CancellationToken ct) => await Source.OpenConnectionAsync(ct);

    internal override async Task CloseReadAsync(DbConnection connection, bool broken) => await connection.DisposeAsync();

    internal override async Task<(DbConnection, DbTransaction)> BeginWriteAsync(CancellationToken ct)
    {
        var connection = await Source.OpenConnectionAsync(ct);
        try
        {
            return (connection, await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct));
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    internal override async Task EndWriteAsync(DbConnection connection, DbTransaction transaction)
    {
        try
        {
            await transaction.DisposeAsync();
        }
        catch (Exception ex) when (ex is NpgsqlException or IOException or InvalidOperationException)
        {
            // Verbindung ist schon abgerissen; der Server macht die Transaktion von selbst rückgängig
        }
        await connection.DisposeAsync();
    }

    internal override async Task<DbTransaction> BeginSnapshotAsync(DbConnection connection, CancellationToken ct) =>
        await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);

    internal override bool IsTransient(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected };

    internal override string? UniqueViolation(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres ? postgres.ConstraintName ?? "" : null;

    internal override bool IsForeignKeyViolation(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation };

    internal override bool IsInvalidText(Exception exception) =>
        exception is PostgresException { SqlState: PostgresErrorCodes.CharacterNotInRepertoire or PostgresErrorCodes.UntranslatableCharacter };

    /// <inheritdoc/>
    public override Task<bool> FoldsUnicodeAsync(DbSession session) => session.ScalarAsync<bool>("SELECT lower('ÄÖÜÉ') = 'äöüé'");

    internal override bool IsUnavailable(Exception exception) =>
        exception is PostgresException { SqlState: "57P01" or "57P02" or "57P03" or "53300" or "3D000" or "28P01" or "28000" }
        || (exception is NpgsqlException and not PostgresException && exception.InnerException is SocketException or IOException or TimeoutException)
        || exception is SocketException || IsFull(exception);

    internal override bool IsFull(Exception exception) => exception is PostgresException { SqlState: PostgresErrorCodes.DiskFull };

    /// <inheritdoc/>
    public override async Task<string> VersionAsync(DbSession session) => await session.ScalarAsync<string>("SHOW server_version") ?? "";

    /// <inheritdoc/>
    public override async Task<long> SizeAsync(DbSession session) => await session.ScalarAsync<long>("SELECT pg_database_size(current_database())");

    /// <inheritdoc/>
    public override async Task<long> NowAsync(DbSession session, Clock clock) =>
        await session.ScalarAsync<long>("SELECT CAST(EXTRACT(EPOCH FROM clock_timestamp()) * 1000 AS BIGINT)");

    internal override async Task LockSchemaAsync(DbTx tx) => await tx.ExecuteAsync("SELECT pg_advisory_xact_lock(@key)", new { key = SchemaLock });

    internal override async Task<bool> TableExistsAsync(DbSession session, string table) =>
        await session.ScalarAsync<long>("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = @table", new { table }) > 0;

    /// <inheritdoc/>
    public override ValueTask DisposeAsync() => Source.DisposeAsync();
}
