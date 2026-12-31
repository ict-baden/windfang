// SPDX-License-Identifier: MIT
// Tests für ui/i18n.js: ICU-Teilmenge, Mehrzahl in fünf Sprachen, Rückfall, fehlende Schlüssel, Sprachwahl, Formate.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  t, tx, has, setMessages, formatMessage, parseMessage, resolveLanguage, getLanguage, onLangChange, fmt, LANGUAGES,
} from '../../src/Windfang/wwwroot/ui/i18n.js';

const devices = '{count, plural, =0 {no devices} one {# device} other {# devices}}';

test('einfache Platzhalter', () => {
  assert.equal(formatMessage('Hello {name}!', { name: 'Linie 3' }, 'en'), 'Hello Linie 3!');
  assert.equal(formatMessage('{a} and {b}', { a: 1, b: 'x' }, 'en'), '1 and x');
  // fehlender Wert bleibt sichtbar statt „undefined“
  assert.equal(formatMessage('Hi {name}', {}, 'en'), 'Hi {name}');
  // Ports nicht mit Tausendertrennung
  assert.equal(formatMessage('Port {port}', { port: 44818 }, 'de'), 'Port 44818');
});

test('Mehrzahl Englisch mit =0 und #', () => {
  assert.equal(formatMessage(devices, { count: 0 }, 'en'), 'no devices');
  assert.equal(formatMessage(devices, { count: 1 }, 'en'), '1 device');
  assert.equal(formatMessage(devices, { count: 2 }, 'en'), '2 devices');
  assert.equal(formatMessage(devices, { count: 5000 }, 'en'), '5,000 devices');
});

test('Mehrzahl Deutsch', () => {
  const m = '{count, plural, one {# Gerät} other {# Geräte}}';
  assert.equal(formatMessage(m, { count: 1 }, 'de'), '1 Gerät');
  assert.equal(formatMessage(m, { count: 0 }, 'de'), '0 Geräte');
  assert.equal(formatMessage(m, { count: 1234 }, 'de'), '1.234 Geräte');
  assert.equal(formatMessage(m, { count: 1.5 }, 'de'), '1,5 Geräte');
});

test('Mehrzahl Französisch: 0 und 1 sind „one“, „many“ fällt auf „other“ zurück', () => {
  const m = '{count, plural, one {# appareil} other {# appareils}}';
  assert.equal(formatMessage(m, { count: 0 }, 'fr'), '0 appareil');
  assert.equal(formatMessage(m, { count: 1 }, 'fr'), '1 appareil');
  assert.equal(formatMessage(m, { count: 2 }, 'fr'), '2 appareils');
  // CLDR kennt für fr bei 1 000 000 die Kategorie „many“; ohne eigene Auswahl gilt „other“
  assert.match(formatMessage(m, { count: 1000000 }, 'fr'), /appareils$/);
  const withMany = '{count, plural, one {un} many {beaucoup} other {autres}}';
  assert.equal(formatMessage(withMany, { count: 1000000 }, 'fr'), new Intl.PluralRules('fr').select(1000000) === 'many' ? 'beaucoup' : 'autres');
});

test('Mehrzahl Spanisch', () => {
  const m = '{count, plural, one {# dispositivo} other {# dispositivos}}';
  assert.equal(formatMessage(m, { count: 1 }, 'es'), '1 dispositivo');
  assert.equal(formatMessage(m, { count: 0 }, 'es'), '0 dispositivos');
  assert.equal(formatMessage(m, { count: 3 }, 'es'), '3 dispositivos');
});

test('Mehrzahl Chinesisch: nur „other“', () => {
  const m = '{count, plural, other {# 台设备}}';
  assert.equal(formatMessage(m, { count: 1 }, 'zh-Hans'), '1 台设备');
  assert.equal(formatMessage(m, { count: 12 }, 'zh-Hans'), '12 台设备');
  // „one“ wird im Chinesischen nie gewählt
  assert.equal(formatMessage('{count, plural, one {eins} other {viele}}', { count: 1 }, 'zh-Hans'), 'viele');
});

test('select und verschachtelte Mehrzahl', () => {
  const m = '{kind, select, list {{count, plural, one {# list} other {# lists}}} other {{count} things}}';
  assert.equal(formatMessage(m, { kind: 'list', count: 1 }, 'en'), '1 list');
  assert.equal(formatMessage(m, { kind: 'list', count: 4 }, 'en'), '4 lists');
  assert.equal(formatMessage(m, { kind: 'x', count: 4 }, 'en'), '4 things');
});

test('offset in plural', () => {
  const m = '{n, plural, offset:1 =0 {nobody} =1 {{name}} one {{name} and # other} other {{name} and # others}}';
  assert.equal(formatMessage(m, { n: 0, name: 'A' }, 'en'), 'nobody');
  assert.equal(formatMessage(m, { n: 1, name: 'A' }, 'en'), 'A');
  assert.equal(formatMessage(m, { n: 2, name: 'A' }, 'en'), 'A and 1 other');
  assert.equal(formatMessage(m, { n: 5, name: 'A' }, 'en'), 'A and 4 others');
});

test('Apostroph: normal im Text, geschützt vor Klammern', () => {
  assert.equal(formatMessage("l'appareil {name}", { name: 'X' }, 'fr'), "l'appareil X");
  assert.equal(formatMessage("Use '{'braces'}' and '' quotes", {}, 'en'), 'Use {braces} and \' quotes');
  assert.equal(formatMessage("{n, plural, other {'#' is # }}", { n: 3 }, 'en'), '# is 3 ');
});

test('number-Format', () => {
  assert.equal(formatMessage('{v, number}', { v: 1234.5 }, 'de'), '1.234,5');
  assert.equal(formatMessage('{v, number, percent}', { v: 0.25 }, 'en'), '25%');
});

test('ungültige Nachrichten werden erkannt', () => {
  assert.throws(() => parseMessage('{count, plural, one {x}}'), /other/);
  assert.throws(() => parseMessage('open {name'), /./);
  assert.throws(() => parseMessage('close }'), /./);
  assert.throws(() => parseMessage('{x, foo, other {y}}'), /unbekannte/);
});

test('t(): Sprache, Rückfall Englisch, fehlender Schlüssel', () => {
  const warn = console.warn;
  const warnings = [];
  console.warn = (m) => warnings.push(m);
  try {
    setMessages('de', { 'ui.a': 'A-de', 'ui.n': '{count, plural, one {# Gerät} other {# Geräte}}' }, { 'ui.a': 'A-en', 'ui.b': 'B-en' });
    assert.equal(getLanguage(), 'de');
    assert.equal(t('ui.a'), 'A-de');
    assert.equal(t('ui.b'), 'B-en');
    assert.equal(t('ui.n', { count: 2 }), '2 Geräte');
    assert.equal(t('ui.missing'), '⟦ui.missing⟧');
    assert.equal(t('ui.missing'), '⟦ui.missing⟧');
    assert.equal(warnings.length, 1, 'nur eine Warnung je Schlüssel');
    assert.ok(has('ui.b'));
    assert.ok(!has('ui.missing'));
  } finally {
    console.warn = warn;
  }
});

test('tx(): Texte vom Server ({ key, args }) und Rückfall auf message', () => {
  setMessages('en', { 'x.err': 'Device {host} does not answer' });
  assert.equal(tx({ key: 'x.err', args: { host: '10.0.0.1' } }), 'Device 10.0.0.1 does not answer');
  assert.equal(tx({ key: 'x.unknown' }, 'server text'), 'server text');
  assert.equal(tx('plain'), 'plain');
  assert.equal(tx(null, 'fb'), 'fb');
  // verschachtelter LocalizedText als Wert
  setMessages('en', { 'a': 'Outer: {inner}', 'b': 'inner {n}' });
  assert.equal(t('a', { inner: { key: 'b', args: { n: 2 } } }), 'Outer: inner 2');
  assert.equal(t('a', { inner: [{ key: 'b', args: { n: 1 } }, { key: 'b', args: { n: 2 } }] }), 'Outer: inner 1, inner 2');
});

test('Sprachwechsel meldet sich', () => {
  const seen = [];
  const off = onLangChange(l => seen.push(l));
  setMessages('fr', {}, {});
  setMessages('en', {}, {});
  off();
  setMessages('de', {}, {});
  assert.deepEqual(seen, ['fr', 'en']);
});

test('resolveLanguage', () => {
  assert.equal(resolveLanguage('de-AT'), 'de');
  assert.equal(resolveLanguage(['fr-CH', 'de']), 'fr');
  assert.equal(resolveLanguage('zh-CN'), 'zh-Hans');
  assert.equal(resolveLanguage('zh-TW'), 'zh-Hans');
  assert.equal(resolveLanguage('zh-hans'), 'zh-Hans');
  assert.equal(resolveLanguage(['pt-BR', 'es-MX']), 'es');
  assert.equal(resolveLanguage('it'), 'en');
  assert.equal(resolveLanguage(''), 'en');
  assert.equal(resolveLanguage('de-DE,de;q=0.9,en;q=0.8'), 'de');
  assert.deepEqual(LANGUAGES, ['en', 'de', 'es', 'fr', 'zh-Hans']);
});

test('fmt in der gewählten Sprache', () => {
  setMessages('de', {}, {});
  assert.equal(fmt.number(1234.5678), '1.234,568');
  assert.equal(fmt.number('NaN'), 'NaN');
  assert.equal(fmt.number('Infinity'), '∞');
  assert.equal(fmt.number(null), '–');
  assert.equal(fmt.number('abc'), '–');
  assert.equal(fmt.code(1003), 'WFG-1003');
  assert.equal(fmt.code(4), 'WFG-0004');
  assert.equal(fmt.code('WFG-0120'), 'WFG-0120');
  assert.equal(fmt.duration(250), '250 ms');
  assert.match(fmt.duration(1500), /^1,5\s?(s|Sek\.)$/);
  assert.match(fmt.duration(5_400_000), /^1 Std\.? 30 Min\.?$/);
  assert.match(fmt.bytes(1.5 * 1024 * 1024), /^1,5 MB$/);
  assert.match(fmt.bytes(50 * 1024 * 1024), /^50 MB$/);
  assert.match(fmt.bytes(1020), /^1 kB$/);
  assert.match(fmt.bytes(999), /^999 (Byte|B)$/);
  assert.equal(fmt.languageName('de'), 'Deutsch');
  const at = (day, hour) => new Date(2026, 5, day, hour).getTime();
  assert.equal(fmt.relative(at(28, 17), at(28, 23)), 'vor 6 Stunden');
  assert.equal(fmt.relative(at(28, 0), at(28, 23)), 'vor 23 Stunden'); // derselbe Tag ist nicht „gestern“
  assert.equal(fmt.relative(at(28, 1), at(29, 23)), 'gestern');
  assert.equal(fmt.relative(at(26, 17), at(29, 2)), 'vor 3 Tagen');
  assert.equal(fmt.relative(at(30, 23), at(29, 0)), 'morgen');
  assert.equal(fmt.languageName('fr'), 'Français');
  setMessages('en', {}, {});
  assert.equal(fmt.number(1234.5), '1,234.5');
  assert.equal(fmt.duration(5_400_000), '1 hr 30 min');
  assert.equal(fmt.duration(65_000), '1 min 5 sec');
});
