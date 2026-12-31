// SPDX-License-Identifier: MIT
// Freigeben: Sätze über Geprüftes und nicht Geprüftes, Vergleich von Prüfsummen, Zeitraum des Nachweises.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { setMessages } from '../../src/Windfang/wwwroot/ui/i18n.js';
import { compareChecksum, decisionKind, findingText, openEmergency, statements, vendorState, worstVerdict } from '../../src/Windfang/wwwroot/ui/pages/approval-statements.js';
import { limits } from '../../src/Windfang/wwwroot/ui/pages/reports.js';

const load = (name) => JSON.parse(readFileSync(new URL(`../../src/Windfang/wwwroot/i18n/${name}.en.json`, import.meta.url), 'utf8'));
setMessages('en', { ...load('approval'), ...load('findings'), ...load('scanners') });

const SHA = 'ab'.repeat(32);
const scan = (o = {}) => ({ scannerName: 'ClamAV', outcome: 'clean', threat: null, reason: null, signaturesAt: '2026-12-30T04:00:00.000Z', ...o });
const file = (name, o = {}) => ({ name, size: 5, sha256: SHA, vendorSha256: null, typeId: 'csv', verdict: 'allowed', check: { state: 'done', complete: true, findings: [], scans: [scan()] }, ...o });
const said = (files, o) => { const s = statements({ files, decisions: [] }, o); return { checked: s.checked.map(x => x.text).join('\n'), open: s.open.map(x => x.text).join('\n'), tones: s.open.map(x => x.tone) }; };

test('auch bei lauter unauffälligen Dateien steht da, was offen bleibt', () => {
  const s = said([file('a.csv'), file('b.csv', { vendorSha256: SHA })]);
  assert.match(s.checked, /“ClamAV” read both files completely and found nothing/);
  assert.match(s.checked, /both files match the rules/);
  assert.match(s.checked, /One file has exactly the vendor’s checksum/);
  assert.match(s.open, /no vendor’s checksum for one file/);
  assert.match(s.open, /right for your plant/);
  assert.deepEqual(s.tones, ['info', 'info']);
});

test('was nicht geprüft ist, zählt nie als geprüft', () => {
  const locked = file('p.zap', { verdict: 'unchecked', check: { state: 'done', complete: true, findings: [{ id: 'archive.encrypted', verdict: 'unchecked', path: 'x.zip', values: {} }], scans: [scan({ outcome: 'unchecked', reason: 'scanners.reason.encrypted' })] } });
  const s = said([locked]);
  assert.equal(s.checked, '');
  assert.match(s.open, /“p.zap”: x.zip: The content is encrypted/);
  assert.match(s.open, /“ClamAV” could not check “p.zap”. The content is encrypted/);
  assert.match(said([file('a', { check: { state: 'done', complete: true, findings: [], scans: [] } })]).open, /No virus scanner has answered for “a”/);
  for (const state of ['queued', 'running']) assert.match(said([file('a', { verdict: null, check: { state, complete: false, findings: [], scans: [] } })]).open, /still being checked/);
  assert.match(said([file('a', { check: null, verdict: null })]).open, /still being checked/);
  assert.equal(said([file('a', { check: { state: 'failed', complete: false, findings: [], scans: [scan({ outcome: 'unchecked', reason: 'scanners.reason.neu' })] } })]).checked, '');
  assert.match(said([file('a', { check: { state: 'done', complete: true, findings: [], scans: [scan({ outcome: 'infected', threat: 'Test' })] } })]).open, /reports a find in “a”: Test/);
  assert.match(said([file('a')], { current: false }).open, /newer virus signatures/);
  assert.match(said([file('a'), locked]).checked, /read 1 of 2 files/);
  assert.match(said([file('a', { vendorSha256: 'cd'.repeat(32) })]).open, /does not have the vendor’s checksum/);
});

test('Signaturen: genannt wird der älteste Stand, und nur wenn alle bekannt sind', () => {
  assert.match(said([file('a'), file('b', { check: { state: 'done', complete: true, findings: [], scans: [scan({ signaturesAt: '2026-11-01T12:00:00.000Z' })] } })]).checked, /from 11\/1\/26/);
  assert.doesNotMatch(said([file('a'), file('b', { check: { state: 'done', complete: true, findings: [], scans: [scan({ signaturesAt: null })] } })]).checked, /signatures/);
});

test('Befunde: Dateitypen und Zahlen werden eingesetzt, Unbekanntes bleibt als Kennung lesbar', () => {
  assert.match(findingText({ id: 'type.mismatch', path: '', values: { expected: 'findings.type.pdf', actual: 'findings.type.pe' } }), /PDF/);
  assert.match(findingText({ id: 'type.trailing', path: '', values: { bytes: '1200' } }), /1,200/);
  assert.equal(findingText({ id: 'neu.unbekannt', path: 'a.zip', values: {} }), 'a.zip: neu.unbekannt');
});

test('Prüfsumme des Herstellers: so eingefügt, wie sie auf Webseiten und in Dateien steht', () => {
  for (const text of [SHA, SHA.toUpperCase(), `  ${SHA}  waage.bin\n`, `SHA256 (waage.bin) = ${SHA}`, SHA.match(/../g).join(':'), SHA.match(/.{8}/g).join(' ')]) assert.equal(compareChecksum(text, SHA), 'match', text);
  assert.equal(compareChecksum('cd'.repeat(32), SHA), 'mismatch');
  assert.equal(compareChecksum(SHA.slice(1), SHA), 'invalid');
  assert.equal(compareChecksum(SHA + SHA, SHA), 'invalid'); // SHA-512
  assert.equal(compareChecksum('  ', SHA), 'empty');
  assert.equal(vendorState(file('a', { vendorSha256: SHA.toUpperCase() })), 'match');
});

test('Entscheidungen: Freigabe ohne Menschen heißt so, eine Notfreigabe bleibt offen bis zur Kenntnisnahme', () => {
  const d = (kind, person = 'user') => ({ kind, person: { name: 'x', kind: person } });
  assert.equal(decisionKind(d('approved', 'system')), 'automatic');
  assert.equal(decisionKind(d('approved')), 'approved');
  assert.ok(openEmergency({ decisions: [d('emergency'), d('acknowledged'), d('emergency')] }));
  assert.equal(openEmergency({ decisions: [d('emergency'), d('acknowledged')] }), null);
  assert.equal(openEmergency({ decisions: [] }), null);
  assert.equal(worstVerdict([file('a'), file('b', { verdict: 'unchecked' })]), 'unchecked');
  assert.equal(worstVerdict([file('a'), file('b', { verdict: null })]), null);
});

test('Nachweis: offene Grenzen eines Zeitraums werden geschlossen', () => {
  const now = new Date(2026, 11, 31, 13);
  assert.equal(limits('thisYear', now).until, now.toISOString());
  assert.equal(limits('2026-03-01..2026-03-31', now).until, new Date(2026, 3, 1).toISOString());
  assert.equal(limits('..2026-03-31', now).from, new Date(2025, 3, 1).toISOString());
});
