// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Routes;

/// <summary>
/// Strecken, Rechte der Rollen daran und eigene Dateitypen. <c>policy</c> ist die <c>InspectionPolicy</c> als JSON ohne eigene Typen. <c>route_rights</c> pflegt nur
/// <see cref="Security.IRouteRights"/>, weil daraus Rechte von Angemeldeten folgen. <c>magic</c> sind Bytes am Anfang als Hex, <c>container</c> ein eingebauter Typ wie <c>zip</c>.
/// </summary>
public sealed class M001Routes() : Migration("routes", 1, "routes", """
    CREATE TABLE routes (
        id                TEXT    NOT NULL PRIMARY KEY,
        name              TEXT    NOT NULL,
        name_key          TEXT    NOT NULL,
        description       TEXT,
        from_side         TEXT    NOT NULL,
        to_side           TEXT    NOT NULL,
        approval          TEXT    NOT NULL,
        own_allowed       INTEGER NOT NULL,
        allow_unchecked   INTEGER NOT NULL,
        emergency_allowed INTEGER NOT NULL,
        office_decides    INTEGER NOT NULL,
        policy            TEXT    NOT NULL,
        max_bytes         BIGINT,
        available_days    INTEGER NOT NULL,
        state             TEXT    NOT NULL,
        created_at        BIGINT  NOT NULL,
        created_by        TEXT    NOT NULL,
        updated_at        BIGINT  NOT NULL,
        updated_by        TEXT    NOT NULL,
        version           INTEGER NOT NULL,
        CHECK (from_side <> to_side AND from_side IN ('office', 'plant') AND to_side IN ('office', 'plant'))
    );
    CREATE UNIQUE INDEX ux_routes_name_key ON routes (name_key);

    CREATE TABLE route_rights (
        route_id TEXT NOT NULL REFERENCES routes (id) ON DELETE CASCADE,
        role_id  TEXT NOT NULL REFERENCES security_roles (id) ON DELETE CASCADE,
        granted  TEXT NOT NULL,
        PRIMARY KEY (route_id, role_id, granted)
    );
    CREATE INDEX ix_route_rights_role ON route_rights (role_id);

    CREATE TABLE file_types (
        id         TEXT    NOT NULL PRIMARY KEY,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        extensions TEXT    NOT NULL,
        magic      TEXT    NOT NULL,
        container  TEXT,
        min_bytes  BIGINT,
        max_bytes  BIGINT,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_file_types_name_key ON file_types (name_key);
    """);
