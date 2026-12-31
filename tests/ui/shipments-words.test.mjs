// SPDX-License-Identifier: MIT
// Sendungen in Worten: jeder Zustand hat in jeder Sprache und Richtung Bild, Satz und Namen; Schritte, Schilder und Befunde sagen nur, was der Server wirklich gemeldet hat.
import { test, beforeEach } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync, readdirSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { LANGUAGES, setMessages } from '../../src/Windfang/wwwroot/ui/i18n.js';
import { SCENE_STATES } from '../../src/Windfang/wwwroot/ui/pages/windfang-scene.js';
import { STATES, checkSteps, deadline, deciderOf, eventText, groupHash, noticesOf, releaseOf, sceneOf, sentenceOf, signOf, sinceText, stateLook, stateName, uncheckedNames, verdictOf } from '../../src/Windfang/wwwroot/ui/pages/shipments-words.js';
import { hintOf, readChecksum, rulesOf } from '../../src/Windfang/wwwroot/ui/pages/send-rules.js';
import { todoOf } from '../../src/Windfang/wwwroot/ui/pages/overview.js';

const dir = join(dirname(fileURLToPath(import.meta.url)), '../../src/Windfang/wwwroot/i18n');
const load = (lang) => Object.assign({}, ...readdirSync(dir).filter(n => n.endsWith('.' + lang + '.json')).map(n => JSON.parse(readFileSync(join(dir, n), 'utf8'))));
const en = load('en');
const speak = (lang) => setMessages(lang, load(lang), en);
beforeEach(() => speak('de'));

const NOW = Date.parse('2026-06-01T12:00:00Z');
const finding = (id, verdict, values = {}, path = '') => ({ id, verdict, values, path });
const clean = { scannerId: 's', scannerName: 'Demo-Scanner', outcome: 'clean' };
const run = (fileId, findings = [], o = {}) => ({ fileId, run: 1, state: 'done', cause: 'submitted', report: { complete: true, findings }, scans: [clean], ...o });
const shipment = (state, o = {}) => ({ state, from: 'office', to: 'plant', stateSince: '2026-06-01T11:40:00Z', expiresAt: '2026-06-15T12:00:00Z', files: [{ id: 'a', verdict: 'allowed' }], inspections: [run('a')], decisions: [], ...o });
const states = (s) => checkSteps(s).map(x => x.state);

test('dieselben Zustände wie die Szene, jeder mit Name und Aussehen', () => {
  assert.deepEqual([...STATES].sort(), [...SCENE_STATES].sort());
  for (const s of STATES) assert.ok(!stateName(s).includes('⟦') && stateLook(s).icon, s);
});

for (const lang of LANGUAGES) test(`${lang}: Bild, Satz, Schild und Schritte je Zustand und Richtung`, () => {
  speak(lang);
  const pictures = new Set();
  for (const state of STATES) for (const to of ['plant', 'office']) for (const uploading of [false, true]) {
    const s = shipment(state, { to, from: to === 'plant' ? 'office' : 'plant', stateReason: { key: 'x', hold: 'content' }, decisions: [{ kind: 'approved', at: '2026-06-01T11:00:00Z', person: { kind: 'user', name: 'Frank' } }] });
    const scene = sceneOf(s, { now: NOW, uploading, progress: 0.4 });
    pictures.add(scene.labels.picture);
    assert.doesNotMatch(JSON.stringify(scene), /⟦|\{[a-z]+\}/, state + to);
    assert.equal(scene.direction, to === 'plant' ? 'toPlant' : 'toOffice');
  }
  assert.equal(pictures.size, 2 * STATES.length, 'jede Lage hat ihre eigene Beschreibung');
});

test('nirgends „sicher“ oder „virenfrei“', () => {
  const words = { de: /\bsicher(e|er|es|en)? (datei|sendung)|virenfrei|ist sicher\b/i, en: /\bis safe\b|virus.free/i, es: /libre de virus|es seguro/i, fr: /sans virus|est sûr/i, 'zh-Hans': /无病毒|是安全的/ };
  for (const [lang, pattern] of Object.entries(words)) for (const [k, v] of Object.entries(load(lang))) if (/^(scene|overview|send|shipmentlist|pickup)\./.test(k)) assert.doesNotMatch(v, pattern, k);
});

test('Sätze: Zeit, Frist, Name; ohne Freigabe durch einen Menschen kein Name am Pult', () => {
  assert.equal(sentenceOf(shipment('awaitingApproval'), { now: NOW }), 'Geprüft. Wartet seit 20 Minuten auf die Freigabe.');
  assert.match(sentenceOf(shipment('available')), /Anlagenseite bereit, bis 15\.06\.2026/);
  assert.match(sentenceOf(shipment('available', { to: 'office' })), /Büroseite/);
  assert.match(sentenceOf(shipment('draft'), { uploading: true, progress: 0.45 }), /45\s%/);
  assert.match(sentenceOf(shipment('declined', { decisions: [{ kind: 'declined', at: '2026-06-01T10:00:00Z', person: { kind: 'user', name: 'Frank Seidel' } }] })), /Von Frank Seidel abgelehnt/);
  assert.equal(deciderOf(shipment('available', { decisions: [{ kind: 'approved', at: '2026-06-01T10:00:00Z', person: { kind: 'system', name: 'Windfang' } }] })), '');
  assert.equal(sinceText('2026-06-01T11:59:40Z', NOW), 'einem Augenblick');
  assert.equal(sinceText('2026-06-01T11:00:00Z', NOW), 'einer Stunde');
  assert.equal(sinceText('2026-05-29T12:00:00Z', NOW), '3 Tagen');
});

test('Wie etwas durchkam: „geprüft“ und „freigegeben“ steht nur dort, wo es stimmt', () => {
  const texts = {};
  for (const lang of LANGUAGES) {
    speak(lang);
    const seen = new Set();
    for (const release of ['approved', 'automatic', 'emergency', 'exception', 'emergencyException', 'outdated']) for (const state of ['available', 'collected']) {
      const s = shipment(state, { release });
      const all = [releaseOf(s).text, sentenceOf(s)];
      assert.doesNotMatch(all.join(), /⟦|\{[a-z]+\}/, `${lang} ${release}`);
      if (state === 'available') { seen.add(all.join()); texts[`${lang}.${release}`] = all.join(' '); }
    }
    assert.equal(seen.size, 6);
  }
  for (const release of ['automatic', 'emergency', 'exception', 'emergencyException', 'outdated']) {
    assert.doesNotMatch(texts['de.' + release], /freigegeben/i);
    assert.doesNotMatch(texts['en.' + release], /approved/i);
  }
  for (const release of ['exception', 'emergencyException']) assert.match(texts['de.' + release], /Nicht alles darin ließ sich prüfen/);
  speak('de');
  assert.equal(releaseOf(shipment('awaitingApproval')), null);
  assert.equal(sentenceOf(shipment('awaitingApproval', { verdict: 'unchecked' }), { now: NOW }), 'Nicht alles ließ sich prüfen. Wartet seit 20 Minuten auf die Freigabe.');
  const files = ['a', 'b', 'c', 'd', 'e'].map(name => ({ name, verdict: name === 'a' ? 'allowed' : 'unchecked' }));
  assert.equal(uncheckedNames({ files }), 'b, c, d und 1 weitere');
  assert.equal(uncheckedNames({ files: files.slice(0, 3) }), 'b, c');
  assert.equal(uncheckedNames({ files: files.slice(0, 1) }), '');
  for (const lang of LANGUAGES) assert.doesNotMatch(load(lang)['pickup.about'], /freigegeben|approved|aprobad|approuvé|批准/);
});

test('Schritte: während der Prüfung laufen die fünf der Engine, der Scanner erst danach', () => {
  const open = (o) => shipment('checking', { files: [{ id: 'a' }], inspections: [run('a', [], { state: 'running', report: null, scans: [], ...o })] });
  assert.deepEqual(states(open()), ['active', 'active', 'active', 'active', 'active', 'open']);
  assert.deepEqual(states(open({ report: { complete: true, findings: [] } })), ['done', 'done', 'done', 'done', 'done', 'active']);
  assert.deepEqual(states(shipment('checking', { inspections: [] })), ['active', 'active', 'active', 'active', 'active', 'open']);
  assert.deepEqual(new Set(states(shipment('draft'))), new Set(['open']));
});

test('Schritte: das Schlimmste je Schritt über alle Dateien; Übersprungenes bleibt offen; der neueste Lauf zählt', () => {
  const s = shipment('rejected', { files: [{ id: 'a' }, { id: 'b' }], inspections: [run('a', [finding('office.macros', 'blocked'), finding('csv.formula', 'notice')]), run('b', [finding('archive.encrypted', 'unchecked')])] });
  assert.deepEqual(states(s), ['done', 'done', 'notice', 'failed', 'done', 'done']);
  assert.deepEqual(states(shipment('rejected', { inspections: [run('a', [finding('type.mismatch', 'blocked')], { report: { complete: false, findings: [finding('type.mismatch', 'blocked')] }, scans: [] })] })), ['done', 'failed', 'open', 'open', 'open', 'open']);
  assert.deepEqual(states(shipment('available', { inspections: [run('a', [], { run: 2 }), run('a', [finding('name.bidi', 'blocked')])] })), ['done', 'done', 'done', 'done', 'done', 'done']);
  assert.equal(states(shipment('held', { inspections: [run('a', [], { scans: [{ ...clean, outcome: 'unchecked' }] })] })).at(-1), 'notice', 'ohne Ergebnis des Scanners nie ein Haken');
  assert.equal(states(shipment('rejected', { inspections: [run('a', [], { scans: [clean, { ...clean, outcome: 'infected' }] })] })).at(-1), 'failed');
});

test('Schild am Tisch: kurz, passend zum schwersten Befund', () => {
  const held = (hold, list) => shipment('held', { stateReason: { key: 'x', hold }, inspections: [run('a', list)] });
  assert.equal(signOf(held('content', [finding('archive.encrypted', 'unchecked')])), 'Verschlüsselt');
  assert.equal(signOf(held('technical', [finding('archive.encrypted', 'unchecked')])), 'Prüfung nicht fertig');
  assert.equal(signOf(shipment('held', { stateReason: null })), 'Prüfung nicht fertig', 'ohne Angabe gilt der Halt als technisch');
  assert.equal(signOf(shipment('rejected', { inspections: [run('a', [finding('type.mismatch', 'blocked')])] })), 'Falsche Endung');
  assert.equal(signOf(shipment('rejected', { inspections: [run('a', [], { scans: [{ ...clean, outcome: 'infected', threat: 'X' }] })] })), 'Fund im Virenscanner');
  assert.equal(signOf(shipment('available')), '');
  for (const lang of LANGUAGES) for (const [k, v] of Object.entries(load(lang))) if (k.startsWith('scene.sign.')) assert.ok(v.length <= 25, `${lang} ${k}: ${v.length} Zeichen passen nicht aufs Schild`);
});

test('Befunde: ganze Sätze mit eingesetzten Werten, das Schlimmste zuerst, Unbekanntes mit Kennung', () => {
  const list = noticesOf(run('a', [finding('csv.formula', 'notice', { count: '2', row: '14' }), finding('type.mismatch', 'blocked', { expected: 'findings.type.pdf', actual: 'findings.type.pe', extension: 'pdf' }), finding('neu.erfunden', 'unchecked')], { scans: [{ ...clean, outcome: 'infected', threat: 'Demo.Fund' }] }));
  assert.deepEqual(list.map(x => x.verdict), ['blocked', 'blocked', 'unchecked', 'notice']);
  assert.match(list.find(x => x.id === 'type.mismatch').text, /„PDF-Dokument“.*„Windows-Programm“/);
  assert.match(list.find(x => x.id === 'scan.infected').text, /Demo-Scanner.*„Demo\.Fund“/);
  assert.match(list.find(x => x.id === 'neu.erfunden').text, /neu\.erfunden/);
  assert.deepEqual(noticesOf(undefined), []);
});

test('Urteil: fehlt eines, gibt es keins, außer es ist schon etwas gesperrt', () => {
  assert.equal(verdictOf({ files: [{ verdict: 'allowed' }, { verdict: 'notice' }] }), 'notice');
  assert.equal(verdictOf({ files: [{ verdict: 'allowed' }, {}] }), null);
  assert.equal(verdictOf({ files: [{}, { verdict: 'blocked' }] }), 'blocked');
  assert.equal(verdictOf({ files: [] }), null);
});

test('Frist, Prüfsumme in Gruppen, Vorgänge', () => {
  assert.deepEqual(deadline('2026-06-15T13:00:00Z', NOW), { text: 'noch 14 Tage', tone: undefined });
  assert.deepEqual(deadline('2026-06-01T17:30:00Z', NOW), { text: 'noch 5 Stunden', tone: 'warning' });
  assert.equal(deadline('2026-06-01T11:00:00Z', NOW).tone, 'critical');
  assert.equal(groupHash('0123456789abcdef01234567'), '01234567 89abcdef 01234567');
  assert.ok(eventText({ kind: 'collected' }));
  assert.equal(eventText({ kind: 'ganzNeu' }), 'ganzNeu');
});

const route = { id: 'r', to: 'plant', allowedTypes: [{ id: 'csv', name: null, extensions: ['csv'] }, { id: 'custom.x', name: 'Projekt X', extensions: ['pjx'] }], allowExecutables: false, allowActiveContent: false, maxBytes: 5 * 1024 * 1024, approval: 'always', ownAllowed: false, allowUnchecked: false, availableDays: 14 };

test('Regeln einer Strecke stehen vor dem Abgeben da', () => {
  const text = rulesOf(route).map(r => r.text).join('\n');
  for (const part of ['CSV-Tabelle und Projekt X', '5 MB', 'Keine Programme', 'ohne Kennwort', 'jemand anders', '14 Tage']) assert.ok(text.includes(part), part);
  assert.match(rulesOf({ ...route, allowedTypes: [], maxBytes: null, approval: 'whenNotice' }).map(r => r.text).join(), /Alle Dateitypen.*Fällt bei der Prüfung nichts auf/);
});

test('erster Blick auf eine Datei: nur Hinweise, und nur begründete', () => {
  assert.equal(hintOf({ name: 'a.CSV', size: 1 }, route), '');
  assert.equal(hintOf({ name: 'a.pjx', size: 1 }, route), '');
  assert.match(hintOf({ name: 'setup.exe', size: 1 }, route), /Programme/);
  assert.match(hintOf({ name: 'a.pdf', size: 1 }, route), /\.pdf/);
  assert.match(hintOf({ name: 'leer.csv', size: 0 }, route), /leer/);
  assert.match(hintOf({ name: 'x.xlsm', size: 1 }, { ...route, allowedTypes: [] }), /Makros/);
  assert.equal(hintOf({ name: 'setup.exe', size: 1 }, { ...route, allowedTypes: [], allowExecutables: true }), '');
  assert.equal(hintOf({ name: 'x', size: 1 }, null), '');
});

test('Prüfsumme des Herstellers in allen üblichen Schreibweisen', () => {
  const sum = 'ab'.repeat(32);
  for (const x of [sum, sum.toUpperCase(), 'SHA256: ' + sum, 'sha-256=' + sum, sum.replace(/(..)/g, '$1:').slice(0, -1), '  ' + sum + '\n']) assert.equal(readChecksum(x), sum, x);
  for (const x of ['', 'ab', sum + 'ab', 'zz'.repeat(32)]) assert.equal(readChecksum(x), null, x);
});

test('Das wartet auf Sie: nur, was die Person wirklich tun kann', () => {
  const s = (id, state, o = {}) => ({ id, state, routeId: 'r', own: false, stateSince: new Date(NOW - 1000).toISOString(), ...o });
  const all = [s('w', 'awaitingApproval'), s('eigen', 'awaitingApproval', { own: true }), s('bereit', 'available'), s('halt', 'held', { stateReason: { hold: 'content' } }), s('technisch', 'held', { stateReason: { hold: 'technical' } }), s('entwurf', 'draft', { own: true }), s('nein', 'declined', { own: true }), s('alt', 'declined', { own: true, stateSince: '2026-01-01T00:00:00Z' })];
  const ids = (...rights) => todoOf(all, [{ id: 'r', rights }], NOW).map(x => x.s.id);
  assert.deepEqual(ids('approve'), ['w', 'entwurf', 'nein'], 'Eigenes gibt niemand frei');
  assert.deepEqual(ids('collect'), ['bereit', 'entwurf', 'nein']);
  assert.deepEqual(ids('inspect'), ['halt', 'entwurf', 'nein'], 'technisch Angehaltenes entscheidet niemand');
});
