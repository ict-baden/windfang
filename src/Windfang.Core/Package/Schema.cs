// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Package;

/// <summary>Schlüsselpaar dieses Servers für signierte Pakete: genau eine Zeile mit <c>id = 'self'</c>. Der private Teil liegt nur verschlüsselt in <c>secret</c>.</summary>
public sealed class M001Package() : Migration("package", 1, "package", """
    CREATE TABLE package_identity (
        id          TEXT   NOT NULL PRIMARY KEY,
        public_key  TEXT   NOT NULL,
        fingerprint TEXT   NOT NULL,
        secret      TEXT   NOT NULL,
        created_at  BIGINT NOT NULL
    );
    """);
