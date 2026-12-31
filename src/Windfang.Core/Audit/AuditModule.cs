// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Audit;

/// <summary>Modul <c>audit</c>: Systemverlauf mit Prüfkette.</summary>
public sealed class AuditModule : IModule
{
    /// <inheritdoc/>
    public string Name => "audit";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<AuditSeal>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<IAuditLog>(sp => sp.GetRequiredService<AuditLog>());
        services.AddSingleton<AuditService>();
        services.AddSingleton<AuditChain>();
        services.AddSingleton<AuditVerifications>();
        services.AddStartupStep<AuditSealStep>();
        services.AddScheduledTask<AuditVerifyTask>();
        services.AddNoticeSource<AuditNotices>();
        services.AddEventTopic("audit", Permissions.AuditView);
    }
}

/// <summary>Systemverlauf und Kopf der Prüfkette samt Siegel an ihrem Ende.</summary>
public sealed class M001AuditLog() : Migration("audit", 1, "log", """
    CREATE TABLE audit_log (
        number        BIGINT  NOT NULL PRIMARY KEY,
        at            BIGINT  NOT NULL,
        area          TEXT    NOT NULL,
        action        TEXT    NOT NULL,
        success       INTEGER NOT NULL,
        actor_kind    TEXT    NOT NULL,
        actor_id      TEXT,
        actor_name    TEXT    NOT NULL,
        address       TEXT,
        api_client_id TEXT,
        target_type   TEXT,
        target_id     TEXT,
        target_name   TEXT,
        changes       TEXT    NOT NULL,
        details       TEXT    NOT NULL,
        node          TEXT    NOT NULL,
        hash          TEXT    NOT NULL
    );
    CREATE INDEX ix_audit_log_at ON audit_log (at);
    CREATE INDEX ix_audit_log_target ON audit_log (target_type, target_id);
    CREATE INDEX ix_audit_log_actor ON audit_log (actor_id);
    CREATE INDEX ix_audit_log_action ON audit_log (area, action);

    CREATE TABLE audit_head (
        id            INTEGER NOT NULL PRIMARY KEY,
        number        BIGINT  NOT NULL,
        hash          TEXT    NOT NULL,
        anchor_number BIGINT  NOT NULL,
        anchor_hash   TEXT    NOT NULL,
        seal          TEXT
    );
    INSERT INTO audit_head (id, number, hash, anchor_number, anchor_hash) VALUES (1, 0, '', 0, '');
    """);
