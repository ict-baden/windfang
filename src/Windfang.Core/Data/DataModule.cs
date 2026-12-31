// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Windfang.Core.Operations;

namespace Windfang.Core.Data;

/// <summary>Modul <c>data</c>: Datenbank, Migrationen, Inhaltsspeicher, Alleinrechte.</summary>
public sealed class DataModule : IModule
{
    /// <inheritdoc/>
    public string Name => "data";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.TryAddSingleton(options.Demo ? new Demo.DemoTime() : TimeProvider.System);
        services.AddSingleton<Clock>();
        services.AddSingleton<NodeInfo>();
        services.AddSingleton(_ => new DataFolder(options.DataFolder));
        services.AddSingleton<Dialect>(sp => options.Database.Kind switch
        {
            DatabaseKind.Sqlite => new SqliteDialect(sp.GetRequiredService<DataFolder>().Path(DatabaseOptions.SqliteFileName)),
            DatabaseKind.PostgreSql when !string.IsNullOrWhiteSpace(options.Database.ConnectionString) => new PostgresDialect(options.Database.ConnectionString),
            _ => throw new ConfigurationException("Für PostgreSQL fehlt die Verbindungszeichenfolge (database.connectionString)."),
        });
        services.AddSingleton<Db>();
        services.AddSingleton<Migrator>();
        services.AddSingleton<IStamps, Stamps>();
        services.AddSingleton<IContentStore, ContentStore>();
        services.AddSingleton<Leases>();
        services.AddSingleton<ILeases>(sp => sp.GetRequiredService<Leases>());
        services.AddHostedService(sp => sp.GetRequiredService<Leases>());
        services.AddScheduledTask<ContentCleanupTask>();
        services.AddScheduledTask<OptimizeTask>();
    }
}

/// <summary>Anmeldungen, die Module gegenüber <c>data</c> machen.</summary>
public static class DataRegistration
{
    /// <summary>Meldet eine Spalte an, die auf den Inhaltsspeicher verweist; sonst gilt ihr Inhalt als unbenutzt.</summary>
    public static IServiceCollection AddContentReference(this IServiceCollection services, string table, string column) =>
        services.AddSingleton(new ContentReference(table, column));
}

/// <summary>Grundtabellen: Inhaltsspeicher, Alleinrechte, Knoten, Stände, Serverwerte.</summary>
public sealed class M001Foundation() : Migration("data", 1, "foundation", """
    CREATE TABLE content (
        sha256     TEXT   NOT NULL PRIMARY KEY,
        size       BIGINT NOT NULL,
        encoding   TEXT   NOT NULL,
        bytes      {BLOB} NOT NULL,
        touched_at BIGINT NOT NULL
    );
    CREATE INDEX ix_content_touched ON content (touched_at);

    CREATE TABLE leases (
        name        TEXT   NOT NULL PRIMARY KEY,
        owner       TEXT   NOT NULL,
        fence       BIGINT NOT NULL,
        acquired_at BIGINT NOT NULL,
        expires_at  BIGINT NOT NULL
    );
    CREATE INDEX ix_leases_owner ON leases (owner);

    CREATE TABLE nodes (
        id         TEXT   NOT NULL PRIMARY KEY,
        version    TEXT   NOT NULL,
        started_at BIGINT NOT NULL,
        seen_at    BIGINT NOT NULL
    );

    CREATE TABLE stamps (
        name  TEXT   NOT NULL PRIMARY KEY,
        value BIGINT NOT NULL
    );

    CREATE TABLE server_values (
        name       TEXT   NOT NULL PRIMARY KEY,
        value      TEXT   NOT NULL,
        updated_at BIGINT NOT NULL
    );
    """);
