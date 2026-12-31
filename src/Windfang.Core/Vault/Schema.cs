// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Vault;

/// <summary>
/// Inhalte und laufende Uploads. <c>wrapped_key</c> ist der Schlüssel der Datei, verpackt mit dem Hauptschlüssel; <c>NULL</c> nach dem Löschen. <c>size</c> ist die Länge des Klartexts.
/// <c>received</c> steht immer an einer fest gespeicherten Blockgrenze. Verweise anderer Module haben absichtlich keinen Fremdschlüssel: Der Inhalt vergeht, der Nachweis bleibt.
/// </summary>
public sealed class M001Vault() : Migration("vault", 1, "vault", """
    CREATE TABLE vault_blobs (
        id          TEXT   NOT NULL PRIMARY KEY,
        wrapped_key TEXT,
        size        BIGINT NOT NULL,
        sha256      TEXT,
        state       TEXT   NOT NULL,
        created_at  BIGINT NOT NULL,
        sealed_at   BIGINT,
        erased_at   BIGINT
    );
    CREATE INDEX ix_vault_blobs_state ON vault_blobs (state);

    CREATE TABLE vault_uploads (
        blob_id    TEXT   NOT NULL PRIMARY KEY REFERENCES vault_blobs (id) ON DELETE CASCADE,
        owner      TEXT   NOT NULL,
        announced  BIGINT NOT NULL,
        received   BIGINT NOT NULL,
        touched_at BIGINT NOT NULL
    );
    CREATE INDEX ix_vault_uploads_touched ON vault_uploads (touched_at);
    """);
