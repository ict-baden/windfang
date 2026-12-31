// SPDX-License-Identifier: MIT
// Hochladen in Stücken: Den Stand kennt nur der Server. Ausfälle, Neustarts, beschädigte Stücke und Pausen dürfen nie dazu führen, dass etwas fehlt oder doppelt ankommt.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { ApiError } from '../../src/Windfang/wwwroot/ui/api.js';
import { matchFiles, pause, sha256, uploadFile, waitFor } from '../../src/Windfang/wwwroot/ui/pages/send-upload.js';

const bytes = (n) => Uint8Array.from({ length: n }, (_, i) => (i * 7 + 3) % 251);
const file = (data) => Object.assign(new Blob([data]), { name: 'a.bin' });
const down = () => new ApiError({ code: 'WFG-1902', status: 0 });

/** Server im Speicher; script(n) greift beim n-ten Stück ein: Fehler vor oder nach dem Speichern. */
function server(script = () => null) {
  const s = { data: [], sends: 0, asked: 0, down: 0 };
  s.transport = {
    async status() { s.asked++; if (s.down-- > 0) throw down(); return { received: s.data.length }; },
    async send(offset, body, hash, onProgress) {
      const n = ++s.sends;
      onProgress(body.byteLength);
      const act = script(n, s) || {};
      if (act.before) throw act.before;
      if (offset !== s.data.length) throw new ApiError({ code: 'WFG-3002', key: 'vault.offsetMismatch', args: { expected: s.data.length }, status: 409 });
      assert.equal(hash, await sha256(body));
      s.data.push(...new Uint8Array(body));
      if (act.after) throw act.after;
      return { received: s.data.length };
    },
  };
  return s;
}
const go = (s, data, o = {}) => uploadFile({ file: file(data), transport: s.transport, from: 0, chunk: 100, wait: async () => {}, ...o });
const same = (s, data) => assert.deepEqual(Uint8Array.from(s.data), data);

test('alle Stücke der Reihe nach, Fortschritt bis zum Ende', async () => {
  const data = bytes(1050), s = server(), seen = [];
  await go(s, data, { onProgress: n => seen.push(n) });
  same(s, data);
  assert.equal(s.sends, 11);
  assert.equal(seen.at(-1), 1050);
});

test('Verbindung weg, vor und nach dem Speichern: wartet, fragt nach dem Stand, nichts doppelt', async () => {
  const data = bytes(730), waits = [];
  const s = server((n, me) => (n === 3 ? (me.down = 2, { before: down() }) : n === 5 ? { after: new ApiError({ code: 'WFG-1903', status: 503 }) } : null));
  await go(s, data, { onWaiting: w => waits.push(w) });
  same(s, data);
  assert.deepEqual(waits, [true, false, true, false]);
});

test('beim Fortsetzen zählt der Stand des Servers, nicht der angezeigte Fortschritt', async () => {
  const data = bytes(500), s = server((n) => (n === 3 ? { before: new DOMException('aborted', 'AbortError') } : null));
  let shown = 0;
  await assert.rejects(go(s, data, { onProgress: n => { shown = n; } }), { name: 'AbortError' });
  assert.equal(shown, 300, 'das dritte Stück war unterwegs');
  assert.equal(s.data.length, 200, 'angekommen ist es nicht');
  await go(s, data, { from: undefined });
  same(s, data);
});

test('beschädigtes Stück kommt noch einmal; bleibt es dabei, ist Schluss', async () => {
  const corrupt = () => new ApiError({ code: 'WFG-3003', key: 'vault.chunkCorrupt', status: 422 });
  const data = bytes(350), s = server((n) => (n === 2 ? { before: corrupt() } : null));
  await go(s, data);
  same(s, data);
  const never = server(() => ({ before: corrupt() }));
  await assert.rejects(go(never, data), { key: 'vault.chunkCorrupt' });
  assert.ok(never.sends < 10);
});

test('falsche Stelle: geht dort weiter, wo der Server steht', async () => {
  const data = bytes(400), s = server();
  s.data.push(...data.slice(0, 200));
  await go(s, data, { from: 100 });
  same(s, data);
});

test('Stück zu groß für den Server: kleinere Stücke', async () => {
  const mb = 1024 * 1024, data = new Uint8Array(5 * mb);
  let have = 0;
  const transport = { status: async () => ({ received: have }), send: async (offset, body) => { if (body.byteLength > 2 * mb) throw new ApiError({ code: 'WFG-1003', status: 413 }); assert.equal(offset, have); have += body.byteLength; return { received: have }; } };
  await uploadFile({ file: file(data), transport, from: 0, chunk: 4 * mb, hash: async () => 'x', wait: async () => {} });
  assert.equal(have, 5 * mb);
});

test('andere Fehler des Servers beenden sofort', async () => {
  const s = server(() => ({ before: new ApiError({ code: 'WFG-3001', key: 'vault.diskFull', status: 507 }) }));
  await assert.rejects(go(s, bytes(300)), { key: 'vault.diskFull' });
  assert.equal(s.sends, 1);
});

test('Datei auf dem Rechner verändert oder weg: verständlicher Fehler statt falscher Inhalt', async () => {
  const f = { name: 'weg.bin', size: 100, slice: () => ({ arrayBuffer: async () => { throw new DOMException('weg', 'NotReadableError'); } }) };
  await assert.rejects(uploadFile({ file: f, transport: server().transport, from: 0 }), { key: 'send.error.changed' });
  await assert.rejects(uploadFile({ file: { ...f, slice: () => ({ arrayBuffer: async () => new ArrayBuffer(40) }) }, transport: server().transport, from: 0 }), { key: 'send.error.changed' });
});

test('Anhalten bricht auch das Warten ab; die Wartezeit wächst bis 20 Sekunden', async () => {
  const c = new AbortController();
  const waiting = pause(60_000, c.signal);
  c.abort();
  await assert.rejects(waiting, { name: 'AbortError' });
  assert.deepEqual([0, 1, 2, 10].map(waitFor), [1000, 2000, 4000, 20_000]);
});

test('Fortsetzen nach Neuladen: dieselben Dateien, geänderte fallen auf', () => {
  const expected = [{ position: 1, name: 'a', size: 5, sha256: 'x' }, { position: 2, name: 'b', size: 9, received: 4 }, { position: 3, name: 'c', size: 1, received: 0 }];
  const memory = [{ name: 'b', size: 9, modified: 100 }];
  const f = (name, size, lastModified = 100) => ({ name, size, lastModified });
  const ok = matchFiles(expected, [f('c', 1, 5), f('b', 9)], memory);
  assert.deepEqual([[...ok.matches.keys()].sort(), ok.missing.length, ok.different.length], [[2, 3], 0, 0]);
  assert.deepEqual(matchFiles(expected, [f('c', 1)], memory).missing.map(x => x.name), ['b']);
  assert.equal(matchFiles(expected, [f('b', 9, 200)], memory).different.length, 1, 'seither gespeichert');
  assert.equal(matchFiles(expected, [f('b', 8)], memory).different.length, 1, 'andere Größe');
  assert.equal(matchFiles(expected, [f('b', 9, 200)], []).matches.size, 1, 'ohne Gedächtnis zählen Name und Größe');
});
