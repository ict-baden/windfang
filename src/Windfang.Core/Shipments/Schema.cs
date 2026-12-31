// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Shipments;

/// <summary>
/// Sendungen, ihre Dateien, Zeitleiste und Abholungen. <c>number</c> zählt hoch und wird als <c>W-2041</c> gezeigt. <c>sender_id</c> steht neben <c>sender</c>, um nach eigenen
/// zu suchen. <c>state_reason</c> und <c>args</c> sind JSON. <c>complete</c> heißt vollständig gesendet, <c>confirmed</c> vom Empfänger bestätigt. Sendungen werden nie gelöscht, nur
/// Entwürfe; Verweise auf andere Module haben deshalb keinen Fremdschlüssel.
/// </summary>
public sealed class M001Shipments() : Migration("shipments", 1, "shipments", """
    CREATE TABLE shipments (
        id              TEXT    NOT NULL PRIMARY KEY,
        number          BIGINT  NOT NULL,
        route_id        TEXT    NOT NULL,
        sender_id       TEXT    NOT NULL,
        sender          TEXT    NOT NULL,
        subject         TEXT    NOT NULL,
        purpose         TEXT    NOT NULL,
        state           TEXT    NOT NULL,
        state_reason    TEXT,
        state_since     BIGINT  NOT NULL,
        manifest_sha256 TEXT,
        created_at      BIGINT  NOT NULL,
        submitted_at    BIGINT,
        expires_at      BIGINT,
        erase_at        BIGINT,
        version         INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_shipments_number ON shipments (number);
    CREATE INDEX ix_shipments_route ON shipments (route_id, state);
    CREATE INDEX ix_shipments_sender ON shipments (sender_id);
    CREATE INDEX ix_shipments_state ON shipments (state, state_since);
    CREATE INDEX ix_shipments_erase ON shipments (erase_at);

    CREATE TABLE shipment_files (
        id            TEXT    NOT NULL PRIMARY KEY,
        shipment_id   TEXT    NOT NULL REFERENCES shipments (id) ON DELETE CASCADE,
        position      INTEGER NOT NULL,
        blob_id       TEXT    NOT NULL,
        name          TEXT    NOT NULL,
        size          BIGINT  NOT NULL,
        sha256        TEXT,
        vendor_sha256 TEXT,
        type_id       TEXT,
        verdict       TEXT
    );
    CREATE UNIQUE INDEX ux_shipment_files_position ON shipment_files (shipment_id, position);
    CREATE UNIQUE INDEX ux_shipment_files_blob ON shipment_files (blob_id);
    CREATE INDEX ix_shipment_files_sha256 ON shipment_files (sha256);

    CREATE TABLE shipment_events (
        id          TEXT   NOT NULL PRIMARY KEY,
        shipment_id TEXT   NOT NULL REFERENCES shipments (id) ON DELETE CASCADE,
        at          BIGINT NOT NULL,
        actor       TEXT   NOT NULL,
        kind        TEXT   NOT NULL,
        args        TEXT   NOT NULL
    );
    CREATE INDEX ix_shipment_events_shipment ON shipment_events (shipment_id, at, id);

    CREATE TABLE pickups (
        id          TEXT   NOT NULL PRIMARY KEY,
        shipment_id TEXT   NOT NULL REFERENCES shipments (id),
        actor_id    TEXT   NOT NULL,
        actor       TEXT   NOT NULL,
        address     TEXT,
        started_at  BIGINT NOT NULL,
        form        TEXT   NOT NULL
    );
    CREATE INDEX ix_pickups_shipment ON pickups (shipment_id, started_at);

    CREATE TABLE pickup_files (
        pickup_id TEXT    NOT NULL REFERENCES pickups (id) ON DELETE CASCADE,
        file_id   TEXT    NOT NULL REFERENCES shipment_files (id),
        bytes     BIGINT  NOT NULL,
        complete  INTEGER NOT NULL,
        confirmed INTEGER NOT NULL,
        PRIMARY KEY (pickup_id, file_id)
    );
    """);
