// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Approval;

/// <summary>
/// Entscheidungen (nur anfügen) und Vertretungen. Wer Vertretungen ändert, ruft in derselben Transaktion <see cref="Security.IRouteRights.ChangedAsync"/>: Rechte von Angemeldeten
/// folgen daraus. Zeiten einer Vertretung: ab <c>starts_at</c> bis vor <c>ends_at</c>.
/// </summary>
public sealed class M001Approval() : Migration("approval", 1, "approval", """
    CREATE TABLE approval_decisions (
        id              TEXT    NOT NULL PRIMARY KEY,
        shipment_id     TEXT    NOT NULL,
        decided_at      BIGINT  NOT NULL,
        person_id       TEXT    NOT NULL,
        person          TEXT    NOT NULL,
        on_behalf_of    TEXT,
        kind            TEXT    NOT NULL,
        reason          TEXT,
        manifest_sha256 TEXT    NOT NULL,
        side            TEXT    NOT NULL,
        own             INTEGER NOT NULL
    );
    CREATE INDEX ix_approval_decisions_shipment ON approval_decisions (shipment_id, decided_at);
    CREATE INDEX ix_approval_decisions_kind ON approval_decisions (kind, decided_at);

    CREATE TABLE approval_deputies (
        id         TEXT   NOT NULL PRIMARY KEY,
        person_id  TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        deputy_id  TEXT   NOT NULL REFERENCES security_users (id) ON DELETE CASCADE,
        starts_at  BIGINT NOT NULL,
        ends_at    BIGINT NOT NULL,
        created_at BIGINT NOT NULL,
        created_by TEXT   NOT NULL,
        CHECK (person_id <> deputy_id AND starts_at < ends_at)
    );
    CREATE INDEX ix_approval_deputies_deputy ON approval_deputies (deputy_id, ends_at);
    CREATE INDEX ix_approval_deputies_person ON approval_deputies (person_id);
    """);

/// <summary>Eine Ausnahme nennt die Dateien und Läufe, über die entschieden wurde (JSON). Fehlt die Angabe, deckt sie nichts.</summary>
public sealed class M002ExceptionCovers() : Migration("approval", 2, "exception covers", "ALTER TABLE approval_decisions ADD COLUMN covers TEXT;");
