// SPDX-License-Identifier: MIT
// Tests für reine Hilfsfunktionen (ui/util.js, über kit.js weitergegeben).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  csvCell, toCsv, parseNumber, safeUrl, matchQuery, scoreMatch, bestMatch, compareValues, num, niceTicks, timeStep, isSecretField,
  qs, parseHash, matchRoute, routeRank, hashFor, PERIODS, periodRange, resolvePeriod, parseDay, isoDay, checkPassword, sameValue, initials,
  mergeList,
} from '../../src/Windfang/wwwroot/ui/util.js';
import { toApiQuery } from '../../src/Windfang/wwwroot/ui/kit/list.js';
import { formatPicks, parsePicks } from '../../src/Windfang/wwwroot/ui/kit/picks.js';
import { suggestPassword } from '../../src/Windfang/wwwroot/ui/kit/password.js';
import { backoff } from '../../src/Windfang/wwwroot/ui/live.js';

test('CSV: Formelschutz außer bei Zahlen', () => {
  assert.equal(csvCell('=SUM(A1)'), '"\'=SUM(A1)"');
  assert.equal(csvCell('+49 721'), '"\'+49 721"');
  assert.equal(csvCell('-cmd'), '"\'-cmd"');
  assert.equal(csvCell('@foo'), '"\'@foo"');
  assert.equal(csvCell('\tx'), '"\'\tx"');
  assert.equal(csvCell('\rx'), '"\'\rx"');
  assert.equal(csvCell('-5'), '"-5"');
  assert.equal(csvCell('+3.25'), '"+3.25"');
  assert.equal(csvCell('-1,5'), '"-1,5"');
  assert.equal(csvCell('-1e3'), '"-1e3"');
  assert.equal(csvCell(-12.5), '"-12.5"');
  assert.equal(csvCell('a"b'), '"a""b"');
  assert.equal(csvCell(null), '""');
  assert.equal(csvCell(true), '"true"');
  assert.equal(csvCell(NaN), '"NaN"');
  assert.equal(csvCell(new Date(Date.UTC(2026, 9, 21, 8, 0, 0))), '"2026-10-21T08:00:00.000Z"');
  assert.equal(csvCell('a,b\nc'), '"a,b\nc"');
});

test('CSV: Datei mit BOM, Komma, CRLF', () => {
  const s = toCsv(['Name', 'Wert'], [['x', 1], ['=1+1', -2]]);
  assert.ok(s.startsWith('﻿'));
  assert.equal(s.slice(1), '"Name","Wert"\r\n"x","1"\r\n"\'=1+1","-2"\r\n');
});

test('Zahleneingabe: Punkt immer, Komma nur in de/es/fr, 15.000 mehrdeutig', () => {
  assert.deepEqual(parseNumber('15.5', 'en'), { ok: true, value: 15.5 });
  assert.deepEqual(parseNumber('15,5', 'de'), { ok: true, value: 15.5 });
  assert.deepEqual(parseNumber('15.5', 'de'), { ok: true, value: 15.5 });
  assert.equal(parseNumber('15,5', 'en').ok, false);
  assert.deepEqual(parseNumber('15.000', 'de'), { ok: false, error: 'ui.form.errAmbiguous' });
  assert.deepEqual(parseNumber('15.000', 'en'), { ok: true, value: 15 });
  assert.deepEqual(parseNumber('1.5000', 'de'), { ok: true, value: 1.5 });
  assert.deepEqual(parseNumber('-3', 'de'), { ok: true, value: -3 });
  assert.deepEqual(parseNumber('−3', 'de'), { ok: true, value: -3 });
  assert.deepEqual(parseNumber('1e3', 'en'), { ok: true, value: 1000 });
  assert.equal(parseNumber('1.234,5', 'de').ok, false);
  assert.equal(parseNumber('abc', 'de').ok, false);
  assert.deepEqual(parseNumber('', 'de'), { ok: false, error: 'ui.form.errRequired' });
  assert.deepEqual(parseNumber('0,25', 'fr'), { ok: true, value: 0.25 });
  assert.equal(parseNumber('0,25', 'zh-Hans').ok, false);
});

test('Links nur http/https', () => {
  assert.equal(safeUrl('https://ict-baden.de/'), 'https://ict-baden.de/');
  assert.equal(safeUrl('javascript:alert(1)'), null);
  assert.equal(safeUrl('file:///etc/passwd'), null);
  assert.equal(safeUrl('data:text/html,x'), null);
  assert.equal(safeUrl('nonsense'), null);
});

test('Suche', () => {
  assert.ok(matchQuery('Verpackung Linie 3 10.20.3.15 S7', 'linie s7'));
  assert.ok(matchQuery('Kältemaschine', 'kalte'));
  assert.ok(!matchQuery('USV RZ-A', 'linie'));
  assert.ok(matchQuery('x', '  '));
  assert.ok(scoreMatch('Linie 3', 'lin') > scoreMatch('Abfüllung Linie', 'lin'));
  assert.equal(bestMatch(['Versand Greta', 'Greta Lindner', 'Greta Muster'], 'greta'), 1);
  assert.equal(bestMatch(['a', 'b'], 'x'), 0);
  assert.equal(bestMatch([], 'x'), 0);
  assert.ok(scoreMatch('Abfüllung Linie', 'lin') > scoreMatch('Berlin', 'lin'));
  assert.equal(scoreMatch('USV', 'xyz'), 0);
});

test('Sortierung: leere Werte ans Ende, natürliche Reihenfolge', () => {
  const v = ['10.0.0.40', '', '10.0.0.5', null, '10.0.0.100'];
  assert.deepEqual(v.sort((a, b) => compareValues(a, b)), ['10.0.0.5', '10.0.0.40', '10.0.0.100', '', null]);
  assert.ok(compareValues(2, 10) < 0);
});

test('num(): NaN und Infinity kommen als Text', () => {
  assert.equal(num(3), 3);
  assert.equal(num('2.5'), 2.5);
  assert.equal(num('NaN'), null);
  assert.equal(num('Infinity'), null);
  assert.equal(num(null), null);
  assert.equal(num(''), null);
});

test('Achsenteilung', () => {
  assert.deepEqual(niceTicks(0, 100, 5).ticks, [0, 20, 40, 60, 80, 100]);
  assert.deepEqual(niceTicks(0.1, 0.9, 4).ticks, [0.2, 0.4, 0.6, 0.8]);
  assert.ok(niceTicks(5, 5, 4).ticks.includes(5));
  // Stückzahlen: jede Zahl höchstens einmal, auch bei ganz wenigen
  assert.deepEqual(niceTicks(0, 1, 4, true).ticks, [0, 1]);
  assert.deepEqual(niceTicks(0, 2, 4, true).ticks, [0, 1, 2]);
  assert.deepEqual(niceTicks(0, 3, 4, true).ticks, [0, 1, 2, 3]);
  assert.deepEqual(niceTicks(0, 10, 4, true).ticks, [0, 2, 4, 6, 8, 10]);
  assert.deepEqual(niceTicks(0, 100, 4, true).ticks, [0, 25, 50, 75, 100]);
  for (let max = 1; max <= 300; max++) assert.ok(niceTicks(0, max, 4, true).ticks.every(Number.isInteger), String(max));
  assert.equal(timeStep(60_000, 6), 10_000);
  assert.equal(timeStep(3_600_000, 6), 600_000);
});

test('Geheime Felder', () => {
  assert.equal(isSecretField({ type: 'password' }), true);
  assert.equal(isSecretField({ type: 'text', secret: true }), true);
  assert.equal(isSecretField({ type: 'text' }), false);
  assert.equal(isSecretField(null), false);
});

test('Abfrage einer Adresse: leere Werte fallen weg, Listen wiederholen den Namen', () => {
  assert.equal(qs({ a: 1, b: '', c: null, d: undefined, e: ['x', 'y&z'], f: false }), '?a=1&e=x&e=y%26z&f=false');
  assert.equal(qs({ at: new Date(Date.UTC(2026, 11, 23)) }), '?at=2026-12-23T00%3A00%3A00.000Z');
  assert.equal(qs({}), '');
  assert.equal(qs(null), '');
});

test('Router: Adresse zerlegen und bauen', () => {
  assert.deepEqual(parseHash('#/benutzer/a%2Fb?tab=rights&q=%C3%A4'), { path: '/benutzer/a%2Fb', parts: ['benutzer', 'a/b'], query: { tab: 'rights', q: 'ä' } });
  assert.deepEqual(parseHash(''), { path: '/', parts: [], query: {} });
  assert.deepEqual(parseHash('#/x/%E0%A4%A').parts, ['x', '%E0%A4%A'], 'kaputte Kodierung bleibt stehen');
  assert.equal(hashFor(['benutzer', 'a/b'], { tab: 'rights' }), '#/benutzer/a%2Fb?tab=rights');
  assert.equal(hashFor('/benutzer'), '#/benutzer');
});

test('Router: Wege vergleichen, feste Teile gehen vor', () => {
  assert.deepEqual(matchRoute('/benutzer/:id', ['benutzer', '7']), { id: '7' });
  assert.equal(matchRoute('/benutzer/:id', ['benutzer']), null);
  assert.deepEqual(matchRoute('/verlauf/:number?', ['verlauf']), {});
  assert.deepEqual(matchRoute('/ordner/*pfad', ['ordner', 'a', 'b']), { pfad: 'a/b' });
  assert.equal(matchRoute('/benutzer', ['benutzer', 'x']), null);
  assert.ok(routeRank('/benutzer/gruppen') > routeRank('/benutzer/:id'));
  assert.ok(routeRank('/a/:id') > routeRank('/a/*rest'));
});

test('Zeiträume in örtlicher Zeit, das Ende ist ausschließend', () => {
  const now = new Date(2026, 0, 15, 13, 30);
  for (const id of PERIODS) assert.ok(periodRange(id, now)?.from instanceof Date, id);
  assert.deepEqual(periodRange('yesterday', now), { from: new Date(2026, 0, 14), to: new Date(2026, 0, 15) });
  assert.deepEqual(periodRange('lastMonth', now), { from: new Date(2025, 11, 1), to: new Date(2026, 0, 1) });
  assert.deepEqual(resolvePeriod('2026-01-02..2026-01-03', now), { from: new Date(2026, 0, 2), to: new Date(2026, 0, 4) });
  assert.deepEqual(resolvePeriod('..2026-01-03', now), { from: null, to: new Date(2026, 0, 4) });
  assert.equal(resolvePeriod('unsinn', now), null);
  assert.equal(parseDay('2026-02-30'), null);
  assert.equal(isoDay(new Date(2026, 1, 3)), '2026-02-03');
});

test('Listenabfrage: Filter in der Form der API', () => {
  const filters = [{ name: 'status', type: 'multi' }, { name: 'name', type: 'text' }, { name: 'zeit', field: 'at', type: 'period' }, { name: 'wer', field: 'actor', type: 'person' }];
  const q = toApiQuery(filters, { q: 'x', sort: '-at', status: 'active,locked', name: 'a,b', zeit: '2026-01-02..', wer: '42~Anna' });
  assert.equal(q.q, 'x');
  assert.equal(q.sort, '-at');
  assert.equal(q['filter.status'], 'active,locked');
  assert.equal(q['filter.name'], '~a\\,b');
  assert.deepEqual(q['filter.at'], ['>=' + new Date(2026, 0, 2).toISOString()]);
  assert.equal(q['filter.actor'], '42');
});

test('Kennwortregeln und Vorschlag', () => {
  const rules = { minLength: 8, requireMixedCase: true, requireDigit: true, requireSymbol: true, forbidUserName: true };
  const failed = (p, user) => checkPassword(p, rules, user).filter(r => !r.ok).map(r => r.rule);
  assert.deepEqual(failed('Ärger-2026', 'anna'), []);
  assert.deepEqual(failed('kurz', 'anna'), ['minLength', 'mixedCase', 'digit', 'symbol']);
  assert.deepEqual(failed('XxAnna-2026', 'anna'), ['userName']);
  for (let i = 0; i < 50; i++) assert.deepEqual(failed(suggestPassword(rules), 'anna'), []);
  assert.notEqual(suggestPassword(rules), suggestPassword(rules));
  assert.ok(suggestPassword({ minLength: 40 }).length >= 40);
});

test('Vergleich für ungespeicherte Änderungen', () => {
  assert.ok(sameValue({ a: 1, b: [1, { c: null }] }, { b: [1, {}], a: 1 }));
  assert.ok(!sameValue([1, 2], [2, 1]));
  assert.ok(!sameValue({ a: '' }, { a: 0 }));
});

test('Anfangsbuchstaben', () => {
  assert.equal(initials('Anna Berger'), 'AB');
  assert.equal(initials('anna.berger'), 'AB');
  assert.equal(initials('ERP'), 'E');
  assert.equal(initials(''), '?');
});

test('Wartezeit bis zum nächsten Verbindungsversuch', () => {
  assert.equal(backoff(0, 0), 1000);
  assert.equal(backoff(3, 0), 8000);
  assert.equal(backoff(20, 0), 30_000);
  assert.equal(backoff(20, 1), 39_000);
});

test('Filter „pick“: Wert und Name überstehen den Weg durch die Adresse', () => {
  const picks = [{ value: 'p1', label: 'Versand, Tor 1' }, { value: 'a~b', label: 'x~y' }, { value: 'task.failed', label: null }];
  assert.deepEqual(parsePicks(formatPicks(picks)), picks);
  assert.equal(formatPicks([{ value: 'ERP-01', label: 'ERP-01' }]), 'ERP-01', 'gleicher Name steht nur einmal da');
  assert.deepEqual(parsePicks(''), []);
  assert.deepEqual(parsePicks(null), []);
  // an den Server gehen nur die Werte
  const filters = [{ name: 'subject', type: 'pick', label: 'x' }];
  assert.deepEqual(toApiQuery(filters, { subject: formatPicks(picks.slice(0, 2)) }), { 'filter.subject': 'p1,a~b' });
});
