// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>
/// Konten, Gruppen, Rollen, Sitzungen, API-Zugänge, Anmeldeanbieter. Fehlversuche zählen je Konto und Adresse: Wer nur einen Anmeldenamen
/// kennt, sperrt damit höchstens sich selbst aus, nicht den Inhaber an seinem eigenen Rechner.
/// <c>sides</c> nennt die Seiten als JSON-Liste (<see cref="Sides"/>); bei Konten eines Anmeldedienstes gelten dessen Seiten, ihre eigene Spalte bleibt leer. Sitzungen und
/// API-Zugänge gehören zu genau einer.
/// </summary>
public sealed class M001Accounts() : Migration("security", 1, "accounts", """
    CREATE TABLE security_users (
        id                       TEXT    NOT NULL PRIMARY KEY,
        user_name                TEXT    NOT NULL,
        name_key                 TEXT    NOT NULL,
        display_name             TEXT    NOT NULL,
        display_key              TEXT    NOT NULL,
        email                    TEXT,
        description              TEXT,
        source                   TEXT    NOT NULL,
        external_id              TEXT,
        sides                    TEXT    NOT NULL,
        status                   TEXT    NOT NULL,
        lock_reason              TEXT,
        password_hash            TEXT,
        password_changed_at      BIGINT,
        password_change_required INTEGER NOT NULL,
        language                 TEXT,
        theme                    TEXT    NOT NULL,
        time_zone                TEXT,
        preferences              TEXT    NOT NULL,
        last_login_at            BIGINT,
        activated_at             BIGINT  NOT NULL,
        created_at               BIGINT  NOT NULL,
        created_by               TEXT    NOT NULL,
        updated_at               BIGINT  NOT NULL,
        updated_by               TEXT    NOT NULL,
        version                  INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_users_name_key ON security_users (name_key);
    CREATE UNIQUE INDEX ux_security_users_external ON security_users (source, external_id);
    CREATE INDEX ix_security_users_display ON security_users (display_key, id);

    CREATE TABLE security_password_history (
        user_id       TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        created_at    BIGINT NOT NULL,
        password_hash TEXT   NOT NULL
    );
    CREATE INDEX ix_security_password_history ON security_password_history (user_id, created_at);

    CREATE TABLE security_groups (
        id          TEXT    NOT NULL PRIMARY KEY,
        name        TEXT    NOT NULL,
        name_key    TEXT    NOT NULL,
        description TEXT,
        email       TEXT,
        source      TEXT    NOT NULL,
        external_id TEXT,
        status      TEXT    NOT NULL,
        created_at  BIGINT  NOT NULL,
        created_by  TEXT    NOT NULL,
        updated_at  BIGINT  NOT NULL,
        updated_by  TEXT    NOT NULL,
        version     INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_groups_name_key ON security_groups (name_key);
    CREATE UNIQUE INDEX ux_security_groups_external ON security_groups (source, external_id);

    CREATE TABLE security_group_members (
        group_id TEXT NOT NULL REFERENCES security_groups (id) ON DELETE CASCADE,
        user_id  TEXT NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        PRIMARY KEY (group_id, user_id)
    );
    CREATE INDEX ix_security_group_members_user ON security_group_members (user_id);

    CREATE TABLE security_roles (
        id                     TEXT    NOT NULL PRIMARY KEY,
        name                   TEXT    NOT NULL,
        name_key               TEXT    NOT NULL,
        description            TEXT,
        built_in               TEXT,
        name_customized        INTEGER NOT NULL,
        description_customized INTEGER NOT NULL,
        status                 TEXT    NOT NULL,
        created_at             BIGINT  NOT NULL,
        created_by             TEXT    NOT NULL,
        updated_at             BIGINT  NOT NULL,
        updated_by             TEXT    NOT NULL,
        version                INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_roles_name_key ON security_roles (name_key);
    CREATE UNIQUE INDEX ux_security_roles_built_in ON security_roles (built_in);

    CREATE TABLE security_role_permissions (
        role_id    TEXT NOT NULL REFERENCES security_roles (id) ON DELETE CASCADE,
        permission TEXT NOT NULL,
        PRIMARY KEY (role_id, permission)
    );

    CREATE TABLE security_role_members (
        role_id     TEXT NOT NULL REFERENCES security_roles (id) ON DELETE CASCADE,
        member_kind TEXT NOT NULL,
        member_id   TEXT NOT NULL,
        PRIMARY KEY (role_id, member_kind, member_id)
    );
    CREATE INDEX ix_security_role_members_member ON security_role_members (member_kind, member_id);

    CREATE TABLE security_sessions (
        id            TEXT   NOT NULL PRIMARY KEY,
        user_id       TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        side          TEXT   NOT NULL,
        key_hash      TEXT   NOT NULL,
        provider      TEXT,
        sign_out_hint TEXT,
        address       TEXT,
        client        TEXT,
        created_at    BIGINT NOT NULL,
        last_seen_at  BIGINT NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_sessions_key ON security_sessions (key_hash);
    CREATE INDEX ix_security_sessions_user ON security_sessions (user_id);
    CREATE INDEX ix_security_sessions_seen ON security_sessions (last_seen_at);

    CREATE TABLE security_api_clients (
        id                  TEXT    NOT NULL PRIMARY KEY,
        name                TEXT    NOT NULL,
        name_key            TEXT    NOT NULL,
        description         TEXT,
        contact             TEXT,
        side                TEXT    NOT NULL,
        status              TEXT    NOT NULL,
        expires_at          BIGINT,
        allowed_networks    TEXT    NOT NULL,
        requests_per_minute INTEGER NOT NULL,
        last_used_at        BIGINT,
        last_used_address   TEXT,
        created_at          BIGINT  NOT NULL,
        created_by          TEXT    NOT NULL,
        updated_at          BIGINT  NOT NULL,
        updated_by          TEXT    NOT NULL,
        version             INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_api_clients_name_key ON security_api_clients (name_key);

    CREATE TABLE security_api_keys (
        id           TEXT   NOT NULL PRIMARY KEY,
        client_id    TEXT   NOT NULL REFERENCES security_api_clients (id) ON DELETE CASCADE,
        key_hash     TEXT   NOT NULL,
        prefix       TEXT   NOT NULL,
        created_at   BIGINT NOT NULL,
        expires_at   BIGINT,
        last_used_at BIGINT
    );
    CREATE UNIQUE INDEX ux_security_api_keys_hash ON security_api_keys (key_hash);
    CREATE INDEX ix_security_api_keys_client ON security_api_keys (client_id);

    CREATE TABLE security_confirmations (
        id         TEXT   NOT NULL PRIMARY KEY,
        user_id    TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        side       TEXT   NOT NULL,
        expires_at BIGINT NOT NULL
    );
    CREATE INDEX ix_security_confirmations_user ON security_confirmations (user_id);

    CREATE TABLE security_login_failures (
        user_id      TEXT    NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        address      TEXT    NOT NULL,
        failures     INTEGER NOT NULL,
        last_at      BIGINT  NOT NULL,
        locked_until BIGINT,
        PRIMARY KEY (user_id, address)
    );
    CREATE INDEX ix_security_login_failures_last ON security_login_failures (last_at);

    CREATE TABLE security_providers (
        id              TEXT    NOT NULL PRIMARY KEY,
        name            TEXT    NOT NULL,
        name_key        TEXT    NOT NULL,
        kind            TEXT    NOT NULL,
        enabled         INTEGER NOT NULL,
        position        INTEGER NOT NULL,
        create_users    INTEGER NOT NULL,
        role_ids        TEXT    NOT NULL,
        sides           TEXT    NOT NULL,
        settings        TEXT    NOT NULL,
        secret          TEXT,
        last_sync_at    BIGINT,
        last_sync_ok    INTEGER,
        last_sync       TEXT,
        created_at      BIGINT  NOT NULL,
        created_by      TEXT    NOT NULL,
        updated_at      BIGINT  NOT NULL,
        updated_by      TEXT    NOT NULL,
        version         INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_security_providers_name_key ON security_providers (name_key);
    """);
