// SPDX-License-Identifier: MIT
// Sprachdateien: jede Datei in allen fünf Sprachen, gleiche Schlüssel, gültiges ICU, gleiche Platzhalter; jeder im Programm
// benutzte Schlüssel existiert, auch die vom Server (Fehlercodes, Rechte, Einstellungen, Aufgaben).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseMessage, setMessages, LANGUAGES } from '../../src/Windfang/wwwroot/ui/i18n.js';
import { UI_ERRORS } from '../../src/Windfang/wwwroot/ui/api.js';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const www = join(root, 'src', 'Windfang', 'wwwroot');
const i18nDir = join(www, 'i18n');
const modules = readdirSync(i18nDir).filter(n => n.endsWith('.en.json')).map(n => n.slice(0, -8));
const load = (module, lang) => JSON.parse(readFileSync(join(i18nDir, `${module}.${lang}.json`), 'utf8'));
const all = (lang) => Object.assign({}, ...modules.map(m => load(m, lang)));
const en = all('en');

function walk(dir, ext) {
  const out = [];
  for (const n of readdirSync(dir)) {
    if (n === 'bin' || n === 'obj') continue;
    const p = join(dir, n);
    if (statSync(p).isDirectory()) out.push(...walk(p, ext));
    else if (p.endsWith(ext)) out.push(p);
  }
  return out;
}

/** Namen aller Platzhalter einer Nachricht (auch in plural/select). */
function argNames(ast, set = new Set()) {
  for (const p of ast) {
    if (typeof p === 'string') continue;
    if (p.name) set.add(p.name);
    if (p.options) for (const o of Object.values(p.options)) argNames(o, set);
  }
  return set;
}

test('keine Datei ohne englisches Gegenstück, kein Schlüssel in zwei Dateien', () => {
  for (const n of readdirSync(i18nDir)) {
    const m = /^([\w-]+)\.([\w-]+)\.json$/.exec(n);
    assert.ok(m && modules.includes(m[1]) && LANGUAGES.includes(m[2]), n);
  }
  assert.equal(Object.keys(en).length, modules.reduce((sum, m) => sum + Object.keys(load(m, 'en')).length, 0));
});

for (const module of modules) for (const lang of LANGUAGES) {
  test(`${module}.${lang}.json: Schlüssel, ICU und Platzhalter wie Englisch`, () => {
    const source = load(module, 'en');
    const m = load(module, lang);
    const keys = Object.keys(m).filter(k => k !== '_todo');
    assert.deepEqual(keys.filter(k => !(k in source)), [], 'zusätzliche Schlüssel');
    assert.deepEqual(Object.keys(source).filter(k => !(k in m)), [], 'fehlende Schlüssel');
    for (const k of keys) {
      assert.ok(typeof m[k] === 'string' && m[k].trim() === m[k] && m[k] !== '', k);
      assert.ok(k.startsWith(module + '.'), 'fremder Schlüssel ' + k);
      let ast;
      assert.doesNotThrow(() => { ast = parseMessage(m[k]); }, `${lang} ${k}`);
      assert.deepEqual([...argNames(ast)].sort(), [...argNames(parseMessage(source[k]))].sort(), `Platzhalter ${lang} ${k}`);
    }
    for (const k of m._todo || []) assert.ok(k in source, `_todo nennt unbekannten Schlüssel ${k}`);
  });
}

test('jeder in der Oberfläche benutzte Schlüssel existiert', () => {
  const missing = [];
  const pattern = new RegExp(`['"\`]((?:${modules.join('|')})\\.[A-Za-z0-9_.]+)['"\`$]`, 'g');
  for (const f of walk(www, '.js')) {
    // Kennungen von Seiten, Kacheln, Einstellungen und gespeicherten Ansichten sind keine Texte
    for (const m of readFileSync(f, 'utf8').replace(/\b(id|parent): '[^']+'|\bby\('[^']+'\)/g, '').matchAll(pattern)) {
      const k = m[1];
      const prefix = Object.keys(en).some(x => x.startsWith(k.endsWith('.') ? k : k + '.'));
      if (!prefix && !(k in en) && !isPermission(k) && !isSection(k)) missing.push(k + ' in ' + f.slice(root.length + 1));
    }
  }
  assert.deepEqual(missing, []);
});

/** Rechte wie „audit.view“ sehen aus wie Schlüssel, ihr Text steht unter security.permission. */
function isPermission(k) { return ('security.permission.' + k) in en; }
/** Ebenso die Bereiche der Einstellungen wie „operations.mail“. */
function isSection(k) { return ('settings.' + k) in en; }

test('Fehlercodes: jeder Schlüssel aus docs/error-codes.md hat einen Text, Codes der Oberfläche liegen im reservierten Bereich', () => {
  const rows = [...readFileSync(join(root, 'docs', 'error-codes.md'), 'utf8').matchAll(/^\| (WFG-\d{4}) \| [^|]+ \| `([^`]+)`/gm)];
  assert.ok(rows.length > 40);
  assert.deepEqual(rows.filter(r => !(r[2] in en)).map(r => r[0] + ' ' + r[2]), []);
  const codes = new Set();
  for (const [name, e] of Object.entries(UI_ERRORS)) {
    assert.match(e.code, /^WFG-19[01]\d$/, name);
    assert.ok(!codes.has(e.code), 'doppelt: ' + e.code);
    codes.add(e.code);
    assert.ok(e.key in en, e.key);
  }
});

test('Rechte des Servers haben Namen und Beschreibung', () => {
  const src = walk(join(root, 'src', 'Windfang.Core'), 'Permissions.cs').map(f => readFileSync(f, 'utf8')).join('\n');
  const keys = [...src.matchAll(/const string \w+ = "([\w.]+)"/g)].map(m => m[1]);
  assert.ok(keys.length >= 20, 'gefunden: ' + keys.length);
  assert.deepEqual(keys.flatMap(k => ['security.permission.' + k, 'security.permission.' + k + '.description']).filter(k => !(k in en)), []);
});

test('Systemverlauf: jedes Feld und jeder Grund hat eine Bezeichnung', () => {
  const src = walk(join(root, 'src', 'Windfang.Core'), '.cs').filter(f => !f.endsWith('Validation.cs')).map(f => readFileSync(f, 'utf8')).join('\n');
  const camel = (s) => s[0].toLowerCase() + s.slice(1);
  const fields = new Set();
  // Änderungen: new AuditChanges().Add("name", …) samt den angehängten Aufrufen und changes.Add("roles", …)
  for (const m of src.matchAll(/(?:new AuditChanges\(\)|\bchanges|\baudited)((?:\s*\.(?:Add|Secret)\([^;]*?)+);/g)) for (const f of m[1].matchAll(/\.(?:Add|Secret)\("(\w+)"/g)) fields.add(f[1]);
  // Einzelheiten: Details = new { file = …, bytes }
  for (const m of src.matchAll(/Details = (?:\w+ is null \? (?:new \{([^}]*)\} : |null : ))?new \{([^}]*)\}/g)) {
    for (const part of `${m[1] || ''},${m[2]}`.replace(/\([^()]*\)/g, '').split(',')) {
      const name = /^\s*(\w+) =/.exec(part)?.[1] || /(\w+)\s*$/.exec(part)?.[1];
      if (name) fields.add(camel(name));
    }
  }
  assert.ok(fields.size >= 40, [...fields].join(' '));
  assert.deepEqual([...fields].filter(f => !('audit.field.' + f in en)), []);
});

test('Mailprotokoll: der Filter „Art“ bietet jede Mail an, die der Server verschickt', async () => {
  const { MAIL_KINDS } = await import('../../src/Windfang/wwwroot/ui/pages/operations-mail.js');
  assert.deepEqual([...MAIL_KINDS].sort(), Object.keys(en).filter(k => k.startsWith('mail.kind.')).map(k => k.slice(10)).sort());
  const sent = walk(join(root, 'src', 'Windfang.Core'), '.cs').map(f => readFileSync(f, 'utf8')).flatMap(s => [...s.matchAll(/new MailMessage\s*\{\s*Kind = \$?"([^"]+)"/g)].map(m => m[1]));
  assert.ok(sent.length >= 1, sent.join());
  for (const kind of sent) assert.ok(MAIL_KINDS.some(k => (kind.includes('{') ? k.startsWith(kind.slice(0, kind.indexOf('{'))) : k === kind)), kind);
});

test('Anführungszeichen passen zur Sprache', () => {
  const bad = [];
  const rules = { en: /[„«»]|“[^“”]*“/, de: /[”«»]/, es: /[„“”]/, fr: /[„“”']/, 'zh-Hans': /[„«»]/ };
  for (const lang of LANGUAGES) for (const [k, v] of Object.entries(all(lang))) {
    if (typeof v === 'string' && rules[lang].test(v)) bad.push(`${lang} ${k}: ${v}`);
  }
  assert.deepEqual(bad, []);
});

test('Einstellungen: jeder Bereich hat seinen Platz in der Reihenfolge', async () => {
  const { ORDER } = await import('../../src/Windfang/wwwroot/ui/pages/operations-settings.js');
  assert.deepEqual([...ORDER].sort(), Object.keys(en).filter(k => /^settings\.\w+\.\w+$/.test(k)).sort());
});

test('Einstellungen: die Suche findet Bereiche und Felder in jeder Sprache', async () => {
  const { ORDER, findSettings } = await import('../../src/Windfang/wwwroot/ui/pages/operations-settings.js');
  const sections = ORDER.map(x => ({ key: x.slice('settings.'.length), labelKey: x, descriptionKey: x + '.description', fields: Object.keys(en).filter(k => k.startsWith(x + '.') && k.split('.').length === 4 && !k.endsWith('.description')).map(k => k.split('.')[3]) }));
  setMessages('de', all('de'), en);
  try {
    const first = (q) => findSettings(sections, q)[0]?.href;
    assert.equal(first('Mailserver'), '#/verwaltung/einstellungen/operations.mail?feld=host');
    assert.equal(first('Kennwörter'), '#/verwaltung/einstellungen/security.passwords');
    assert.equal(first('Aufbewahrung'), '#/verwaltung/einstellungen/operations.retention');
    assert.equal(first('Zeitzone'), '#/verwaltung/einstellungen/operations.general?feld=timeZone');
    assert.deepEqual(findSettings(sections.filter(s => s.key !== 'operations.mail'), 'Mailserver'), []);
    assert.ok(findSettings(sections, 'e').length <= 8);
  } finally { setMessages('en', en); }
});

test('Anleitungen nennen Rechte und Bereiche der Einstellungen so, wie sie in der Oberfläche heißen', () => {
  const sections = new Set(Object.keys(en).filter(k => /^settings\.\w+\.\w+$/.test(k)).map(k => en[k]));
  const wrong = [];
  let seen = 0;
  for (const f of ['README.md', ...readdirSync(join(root, 'docs')).filter(x => x.endsWith('.md')).map(x => 'docs/' + x)]) {
    const text = readFileSync(join(root, f), 'utf8');
    for (const [, name, key] of text.matchAll(/[*“]+([^*“”`()|]+)[*”]+ \(`([a-z][A-Za-z]+\.[A-Za-z]+)`\)/g)) {
      if (!isPermission(key)) continue;
      seen++;
      if (en['security.permission.' + key] !== name) wrong.push(`${f}: „${name}“ heißt „${en['security.permission.' + key]}“`);
    }
    for (const [, name] of text.matchAll(/Settings → ([^*.,;”)|→]+)/g)) {
      seen++;
      if (!sections.has(name.trim())) wrong.push(`${f}: Bereich „${name.trim()}“ gibt es nicht`);
    }
  }
  assert.ok(seen >= 10, 'gefunden: ' + seen);
  assert.deepEqual(wrong, []);
});
