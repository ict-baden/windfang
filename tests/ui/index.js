// SPDX-License-Identifier: MIT
// Einstieg für „node --test tests/ui“: Node 22+ nimmt ein Verzeichnis als Modul und lädt diese Datei.
// Sie lädt alle *.test.mjs daneben; einzeln laufen sie mit „node --test tests/ui/*.test.mjs“.
'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { pathToFileURL } = require('node:url');

for (const f of fs.readdirSync(__dirname).filter(n => n.endsWith('.test.mjs')).sort()) {
  import(pathToFileURL(path.join(__dirname, f)).href);
}
