// SPDX-License-Identifier: MIT
// Regeln für die Dateien der Oberfläche (ARCHITEKTUR.md „Oberfläche“, „Sicherheit“): kein innerHTML, keine Inline-Skripte
// oder -Styles, SPDX-Kopf, keine fremden Adressen, kit.js lädt ohne DOM.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync, statSync, existsSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = join(dirname(fileURLToPath(import.meta.url)), '..', '..');
const www = join(root, 'src', 'Windfang', 'wwwroot');

function walk(dir, pred) {
  const out = [];
  if (!existsSync(dir)) return out;
  for (const n of readdirSync(dir)) {
    if (n === 'node_modules' || n === 'bin' || n === 'obj') continue;
    const p = join(dir, n);
    if (statSync(p).isDirectory()) out.push(...walk(p, pred));
    else if (pred(p)) out.push(p);
  }
  return out;
}

const jsFiles = [
  ...walk(www, p => p.endsWith('.js')),
  ...walk(join(root, 'tools'), p => p.endsWith('.js') || p.endsWith('.mjs')),
  ...walk(join(root, 'tests'), p => p.endsWith('.js') || p.endsWith('.mjs')),
];

test('SPDX-Kopf in jeder .js/.mjs-Datei', () => {
  const bad = jsFiles.filter(f => !readFileSync(f, 'utf8').startsWith('// SPDX-License-Identifier: MIT\n'));
  assert.deepEqual(bad, []);
});

test('kein innerHTML, outerHTML, insertAdjacentHTML, document.write, eval in der Oberfläche', () => {
  const bad = [];
  for (const f of walk(www, p => p.endsWith('.js'))) {
    const src = readFileSync(f, 'utf8');
    if (/\.innerHTML\s*[+]?=|\.outerHTML\s*=|insertAdjacentHTML\s*\(|document\.write\s*\(|\beval\s*\(|new Function\s*\(/.test(src)) bad.push(f);
  }
  assert.deepEqual(bad, []);
});

test('keine Inline-Skripte oder -Styles im HTML (CSP)', () => {
  const html = readFileSync(join(www, 'index.html'), 'utf8');
  assert.doesNotMatch(html, /<style/i);
  assert.doesNotMatch(html, /\sstyle\s*=/i);
  assert.doesNotMatch(html, /\son[a-z]+\s*=/i);
  for (const m of html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)) {
    assert.match(m[1], /\ssrc=/, 'Skript ohne src');
    assert.equal(m[2].trim(), '', 'Inline-Skript');
  }
});

test('kein setAttribute("style") und keine fremden Adressen für Skripte, Styles, Schriften', () => {
  const bad = [];
  for (const f of walk(www, p => /\.(js|css|html)$/.test(p))) {
    const src = readFileSync(f, 'utf8');
    if (/setAttribute\(\s*['"]style['"]/.test(src)) bad.push(f + ': style-Attribut');
    if (/@import\s+url\(\s*['"]?https?:|<link[^>]+href=["']https?:|<script[^>]+src=["']https?:|import\s*\(\s*['"]https?:|from\s+['"]https?:/.test(src)) bad.push(f + ': fremde Adresse');
  }
  assert.deepEqual(bad, []);
});

test('keine ungenutzten Importe in der Oberfläche', () => {
  const bad = [];
  for (const f of walk(www, p => p.endsWith('.js'))) {
    const src = readFileSync(f, 'utf8');
    for (const m of src.matchAll(/^import \{([^}]+)\} from '[^']+';/gm)) {
      const rest = (src.slice(0, m.index) + src.slice(m.index + m[0].length)).replace(/\.\.\./g, '   ');
      for (const raw of m[1].split(',').map(x => x.trim()).filter(Boolean)) {
        const name = raw.includes(' as ') ? raw.split(' as ')[1].trim() : raw;
        if (!new RegExp('(?<![\\w$.])' + name.replace('$', '\\$') + '(?![\\w$])').test(rest)) bad.push(f.slice(root.length + 1) + ': ' + name);
      }
    }
  }
  assert.deepEqual(bad, []);
});

test('was ein anderer Baustein ausgibt, ist vor dem Benutzen importiert', () => {
  const files = walk(www, p => p.endsWith('.js')).map(f => [f.slice(root.length + 1), readFileSync(f, 'utf8')]);
  const exported = new Set(files.flatMap(([, src]) => [...src.matchAll(/^export (?:async )?(?:function|const|let|class) ([\w$]+)/gm)].map(m => m[1])));
  const bad = [];
  for (const [f, src] of files) {
    const code = src.replace(/\/\*[\s\S]*?\*\//g, '').replace(/(^|\s)\/\/.*$/gm, '$1');
    // Aufruf oder Aufzählung von Bausteinen: name( – nicht x.name( und nicht die Methode name(…) { eines Objekts
    for (const name of new Set([...code.matchAll(/(?<![\w$.'"-])([A-Za-z_$][\w$]*)\((?![^()]*\)\s*\{)/g)].map(m => m[1]))) {
      if (!exported.has(name)) continue;
      const known = new RegExp('(?:function|const|let|class)\\s+' + name.replace('$', '\\$') + '(?![\\w$])|[{,(\\[]\\s*(?:\\w+(?: as |: ))?' + name.replace('$', '\\$') + '\\s*(?:[,}\\])=])');
      if (!known.test(code)) bad.push(f + ': ' + name);
    }
  }
  assert.deepEqual(bad, []);
});

test('JSDoc an jeder exportierten Funktion der Bausteine', () => {
  const bad = [];
  const files = [...walk(join(www, 'ui', 'kit'), p => p.endsWith('.js')), ...['i18n.js', 'api.js', 'util.js', 'store.js', 'live.js', 'registry.js', 'names.js', 'session.js'].map(n => join(www, 'ui', n))];
  for (const f of files) {
    const lines = readFileSync(f, 'utf8').split('\n');
    lines.forEach((l, i) => {
      if (/^export (async )?function /.test(l) && !/\*\/\s*$/.test(lines[i - 1] || '')) bad.push(f.slice(www.length + 1) + ':' + (i + 1) + ' ' + l.slice(0, 60));
    });
  }
  assert.deepEqual(bad, []);
});

test('Module, Seiten und Bausteine lassen sich ohne DOM laden', async () => {
  const kit = await import('../../src/Windfang/wwwroot/ui/kit.js');
  for (const name of ['h', 'table', 'tree', 'tabs', 'dialog', 'confirm', 'toast', 'notice', 'emptyState', 'form', 'dataList', 'statusDot', 'errorText',
    'fmt', 'csvCell', 'toCsv', 'lineChart', 'barChart', 'permissionMatrix', 'personPicker', 'periodPicker', 'wizard', 'saveBar']) {
    assert.ok(typeof kit[name] === 'function' || typeof kit[name] === 'object', name);
  }
  const { PAGES, SECTIONS } = await import('../../src/Windfang/wwwroot/ui/pages.js');
  const icons = readFileSync(join(www, 'ui', 'icons.js'), 'utf8');
  const sections = new Set(SECTIONS.map(s => s.id));
  const pages = PAGES.flat();
  const ids = new Set(pages.map(p => p.id));
  assert.equal(ids.size, pages.length, 'Seitenkennung doppelt');
  assert.equal(new Set(pages.map(p => p.route)).size, pages.length, 'Weg doppelt');
  for (const p of pages) {
    assert.match(p.route, /^\//, p.id);
    if (p.parent) assert.ok(ids.has(p.parent), 'unbekannte Oberseite: ' + p.parent);
    if (p.nav) {
      assert.ok(sections.has(p.nav.section), 'unbekannter Bereich: ' + p.nav.section);
      assert.match(icons, new RegExp('\\b' + p.nav.icon + '\\b'), 'Symbol fehlt: ' + p.nav.icon);
    }
  }
});

test('errorText: Text plus Fehlercode', async () => {
  const { setMessages } = await import('../../src/Windfang/wwwroot/ui/i18n.js');
  const { errorText, ApiError } = await import('../../src/Windfang/wwwroot/ui/kit.js');
  setMessages('en', { 'ui.err.withCode': '{message} ({code})', 'ui.err.unexpected': 'Unexpected', 's7.err.noAnswer': 'No answer from {host}' });
  assert.equal(errorText(new ApiError({ code: 'WFG-1003', key: 's7.err.noAnswer', args: { host: '10.0.0.1' }, message: 'Keine Antwort' })), 'No answer from 10.0.0.1 (WFG-1003)');
  assert.equal(errorText(new ApiError({ code: 'WFG-1003', key: 's7.unknown', message: 'Server text' })), 'Server text (WFG-1003)');
  assert.equal(errorText(new TypeError('x is undefined')), 'Unexpected (WFG-1900)');
  // ohne Code: Text eines Programms, das den Fehler gemeldet hat
  assert.equal(errorText({ code: '', key: 's7.err.noAnswer', args: { host: 'ERP' } }), 'No answer from ERP');
  assert.equal(errorText(null), '');
});
