// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Inspection;

/// <summary>
/// Läufe der Prüfung mit den Antworten der Scanner, Scanner und ihre Selbsttests. <c>report</c> ist der <c>InspectionReport</c> als JSON. <c>settings</c> enthält keine Geheimnisse, die
/// stehen verschlüsselt in <c>secret</c>. <c>scanner</c> an einem Lauf ist die Kennung, <c>scanner_name</c> der Name von damals: Der Nachweis bleibt lesbar, wenn der Scanner geht.
/// <c>next_at</c>: bei wartenden frühester Beginn, bei laufenden das Ende des Anspruchs des Knotens, bei beendeten der nächste Versuch (0 = keiner). In <c>scanner_checks</c> haben Proben
/// <c>self_test</c>, <c>limit_test</c> und <c>steps</c> (JSON je Probe); ohne sie ist es eine bloße Zustandsabfrage.
/// </summary>
public sealed class M001Inspection() : Migration("inspection", 1, "inspection", """
    CREATE TABLE inspections (
        id               TEXT    NOT NULL PRIMARY KEY,
        shipment_id      TEXT    NOT NULL,
        shipment_file_id TEXT    NOT NULL,
        run              INTEGER NOT NULL,
        cause            TEXT    NOT NULL,
        state            TEXT    NOT NULL,
        verdict          TEXT,
        report           TEXT,
        rules_version    TEXT,
        created_at       BIGINT  NOT NULL,
        started_at       BIGINT,
        finished_at      BIGINT,
        attempts         INTEGER NOT NULL,
        next_at          BIGINT  NOT NULL
    );
    CREATE UNIQUE INDEX ux_inspections_run ON inspections (shipment_file_id, run);
    CREATE INDEX ix_inspections_shipment ON inspections (shipment_id);
    CREATE INDEX ix_inspections_queue ON inspections (state, next_at);

    CREATE TABLE inspection_scans (
        inspection_id   TEXT   NOT NULL REFERENCES inspections (id) ON DELETE CASCADE,
        scanner         TEXT   NOT NULL,
        scanner_name    TEXT   NOT NULL,
        outcome         TEXT   NOT NULL,
        threat          TEXT,
        reason          TEXT,
        engine          TEXT,
        signatures_at   BIGINT,
        signature_stamp TEXT,
        duration_ms     BIGINT NOT NULL,
        PRIMARY KEY (inspection_id, scanner)
    );

    CREATE TABLE scanners (
        id         TEXT    NOT NULL PRIMARY KEY,
        name       TEXT    NOT NULL,
        name_key   TEXT    NOT NULL,
        kind       TEXT    NOT NULL,
        settings   TEXT    NOT NULL,
        secret     TEXT,
        required   INTEGER NOT NULL,
        enabled    INTEGER NOT NULL,
        created_at BIGINT  NOT NULL,
        created_by TEXT    NOT NULL,
        updated_at BIGINT  NOT NULL,
        updated_by TEXT    NOT NULL,
        version    INTEGER NOT NULL
    );
    CREATE UNIQUE INDEX ux_scanners_name_key ON scanners (name_key);

    CREATE TABLE scanner_checks (
        id              TEXT    NOT NULL PRIMARY KEY,
        scanner_id      TEXT    NOT NULL REFERENCES scanners (id) ON DELETE CASCADE,
        at              BIGINT  NOT NULL,
        ready           INTEGER NOT NULL,
        reason          TEXT,
        engine          TEXT,
        signatures_at   BIGINT,
        signature_stamp TEXT,
        self_test       INTEGER,
        limit_test      INTEGER,
        steps           TEXT
    );
    CREATE INDEX ix_scanner_checks_scanner ON scanner_checks (scanner_id, at);
    """);
