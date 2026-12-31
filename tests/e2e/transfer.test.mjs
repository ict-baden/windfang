// SPDX-License-Identifier: MIT
// Dateien gehen wirklich durch die Schleuse: send auf der Büroseite, Prüfung, Freigabe auf der Anlagenseite, fetch, signiertes Paket und verify. Ohne Browser.
// Mit WINDFANG_E2E_CLAMD=tcp://127.0.0.1:3310 prüft ein echtes ClamAV an einem frisch eingerichteten Server, sonst der nachgestellte Scanner der Demo.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { createHash, randomBytes } from 'node:crypto';
import { mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { callAs, hasModules, prepareRoute, runCommand, startServer, until } from './support.mjs';

const CLAMD = process.env.WINDFANG_E2E_CLAMD;
const CODE = 'ABCD-EFGH-JKLM';
const ROUTE = 'Rezepte → Probelinie';
const PASSWORD = 'orange-tractor-41';

let server, box, admin, roles, approver, ready;
/** Schlüssel der beiden Seiten. */
const keys = {};

const command = (args, side) => runCommand([...args, '--server', side === 'office' ? server.officeUrl : server.plantUrl, '--route', ROUTE], { WINDFANG_API_KEY: keys[side] });
const sha = (bytes) => createHash('sha256').update(bytes).digest('hex');
const folder = (name) => { const path = join(box, name); mkdirSync(path, { recursive: true }); return path; };

before(async () => {
  box = mkdtempSync(join(tmpdir(), 'windfang-weg-'));
  server = await startServer(CLAMD ? { setupCode: CODE } : { demo: true });
  ready = await hasModules(server);
  if (!ready) return;

  if (CLAMD) {
    const setup = await fetch(server.url + '/api/v1/setup', {
      method: 'POST', headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' },
      body: JSON.stringify({ code: CODE, instanceName: 'Werk Süd', language: 'de', timeZone: 'Europe/Berlin', admin: { userName: 'admin', displayName: 'Anna Berger', password: PASSWORD } }),
    });
    assert.ok(setup.ok, await setup.text());
  }
  admin = await callAs(server.url, 'admin', CLAMD ? PASSWORD : server.password());
  roles = await prepareRoute(admin, { name: ROUTE, scanner: CLAMD && { name: 'ClamAV', kind: 'clamAv', required: true, enabled: true, settings: { address: CLAMD, maxMegabytes: 200 } } });
  for (const [side, role] of [['office', 'sender'], ['plant', 'collector']]) keys[side] = (await admin('/api-clients', 'POST', { name: 'Zeitplan ' + side, side, roleIds: [roles[role]] })).key;
  await admin('/users', 'POST', { userName: 'schicht', displayName: 'Frieda Schicht', password: PASSWORD, passwordChangeRequired: false, sides: ['plant'], roleIds: [roles.approver] });
  approver = await callAs(server.plantUrl, 'schicht', PASSWORD);
});
after(async () => {
  await server?.stop();
  if (box) rmSync(box, { recursive: true, force: true });
});

const needsModules = (t) => { if (!ready) t.skip('die Module dieses Servers fehlen noch'); return !ready; };

test('abgeben, prüfen, freigeben, abholen, als Paket prüfen', { timeout: 600_000 }, async (t) => {
  if (needsModules(t)) return;
  const [out, into, media] = [folder('ausgang'), folder('eingang'), folder('datentraeger')];
  // mehr als ein Stück, damit Fortsetzen und Prüfsummen etwas zu tun haben
  const recipe = Buffer.from('Schritt;Menge\n' + Array.from(randomBytes(3_000_000), (b, i) => `${i};${b}\n`).join(''));
  writeFileSync(join(out, 'rezept.csv'), recipe);
  writeFileSync(join(out, 'hinweis.txt'), 'Bitte vor der Frühschicht einspielen.\n');
  writeFileSync(join(out, 'halb.csv.part'), 'x');
  writeFileSync(join(out, 'leer.txt'), '');

  const sending = command(['send', out, '--reason', 'Umstellung auf Charge 7', '--then', 'move', '--settle', '1', '--wait', '--timeout', '10'], 'office');
  const waiting = await until('Sendung wartet auf Freigabe', async () => {
    const found = (await approver('/shipments')).items.find(s => s.routeName === ROUTE);
    if (found && ['held', 'rejected'].includes(found.state)) throw new Error(JSON.stringify(await approver('/shipments/' + found.id)));
    return found?.state === 'awaitingApproval' && found;
  }, 300);

  // Vor der Freigabe gibt es nichts, auch nicht für den, der abholen darf
  const early = await command(['fetch', '--to', into], 'plant');
  assert.equal(early.code, 0, early.output);
  assert.deepEqual(readdirSync(into).filter(n => !n.startsWith('.')), []);

  await approver(`/shipments/${waiting.id}/approve`, 'POST', { version: waiting.version });
  const sent = await sending;
  assert.equal(sent.code, 0, sent.output);
  assert.deepEqual(readdirSync(join(out, 'sent', waiting.number)).sort(), ['hinweis.txt', 'leer.txt', 'rezept.csv']);
  assert.ok(readdirSync(out).includes('halb.csv.part'));

  const fetched = await command(['fetch', '--to', into], 'plant');
  assert.equal(fetched.code, 0, fetched.output);
  assert.equal(sha(readFileSync(join(into, waiting.number, 'rezept.csv'))), sha(recipe));
  const detail = await approver('/shipments/' + waiting.id);
  assert.equal(detail.state, 'collected');
  assert.deepEqual(detail.pickups.map(p => [p.files, p.complete, p.confirmed]), [[3, 3, 3]]);

  // Noch einmal in denselben Ordner: Es ist schon alles da, also ist nichts gescheitert
  const again = await command(['fetch', '--to', into, '--shipment', waiting.number], 'plant');
  assert.equal(again.code, 0, again.output);
  assert.match(again.output, /Schon da/);

  const packed = await command(['fetch', '--to', media, '--package', '--shipment', waiting.number], 'plant');
  assert.equal(packed.code, 0, packed.output);
  const path = join(media, readdirSync(media).find(n => !n.startsWith('.')));
  const good = await runCommand(['verify', path]);
  assert.equal(good.code, 0, good.output);
  assert.match(good.output, new RegExp(waiting.number));
  assert.match(good.output, new RegExp(sha(recipe)));
  const fingerprint = (await approver('/package/identity')).fingerprint;
  assert.equal((await runCommand(['verify', path, '--fingerprint', fingerprint])).code, 0);
  assert.equal((await runCommand(['verify', path, '--fingerprint', fingerprint.replace(/\d/, d => (Number(d) + 1) % 10)])).code, 1);
  const bytes = readFileSync(path);
  bytes[bytes.length >> 1] ^= 1; // ein einziges Bit
  writeFileSync(path, bytes);
  const bad = await runCommand(['verify', path]);
  assert.equal(bad.code, 1, bad.output);
  assert.match(bad.output, /NICHT in Ordnung/);
});

test('ein Ordner über der Höchstgröße der Strecke wird aufgeteilt', { timeout: 600_000 }, async (t) => {
  if (needsModules(t)) return;
  const [name, out] = ['Enge Strecke', folder('eng')];
  await admin('/routes', 'POST', { name, from: 'office', approval: 'always', state: 'active', maxMegabytes: 1, roles: [{ roleId: roles.sender, rights: ['send'] }, { roleId: roles.approver, rights: ['approve'] }] });
  for (const [file, size] of [['a.txt', 600_000], ['b.txt', 400_000], ['c.txt', 600_000], ['zu-gross.txt', 1_100_000]]) writeFileSync(join(out, file), 'x'.repeat(size));
  const sent = await runCommand(['send', out, '--reason', 'Messwerte', '--then', 'move', '--settle', '0', '--server', server.officeUrl, '--route', name], { WINDFANG_API_KEY: keys.office });
  assert.equal(sent.code, 1, sent.output);
  assert.match(sent.output, /zu-gross\.txt/);
  assert.deepEqual(readdirSync(out).filter(n => !n.startsWith('.')).sort(), ['sent', 'zu-gross.txt']);
  assert.deepEqual(readdirSync(join(out, 'sent')).map(n => readdirSync(join(out, 'sent', n)).join()).sort(), ['a.txt,b.txt', 'c.txt']);
});

test('ein Fund kommt nicht durch und bleibt gesperrt', { timeout: 600_000 }, async (t) => {
  if (needsModules(t)) return;
  const path = join(folder('fund'), 'notiz.txt');
  // Die EICAR-Testdatei entsteht erst hier; im Quelltext steht sie so unkenntlich wie in ProbeFiles.cs
  const eicar = Buffer.from('fff1aedf4b1d1533dff7fdba537a656f43bce190c23f6601764be49296b94e6b1549d2cafa96b1537d0844c7ed9494ac5e66043da6fc80b1ab317f1f3fd58ceeaf2f6914', 'hex').map((b, i) => b ^ (0xa7 + i * 29));
  writeFileSync(path, CLAMD ? eicar : 'WINDFANG-DEMO-FUND\n');
  const sent = await command(['send', path, '--reason', 'Probe', '--settle', '0', '--wait', '--timeout', '10'], 'office');
  assert.equal(sent.code, 6, sent.output);
  const into = folder('eingang-fund');
  assert.equal((await command(['fetch', '--to', into], 'plant')).code, 0);
  assert.deepEqual(readdirSync(into).filter(n => !n.startsWith('.')), []);
});

test('status und scanner test an der Konsole des Servers', { timeout: 600_000 }, async (t) => {
  if (needsModules(t)) return;
  const own = ['--data', server.data, '--urls', server.url, '--office-urls', server.officeUrl, '--plant-urls', server.plantUrl];
  const status = JSON.parse((await runCommand(['status', '--json', ...own])).output);
  assert.equal(status.server.running, true);
  assert.ok(status.scanners.some(s => s.required && s.ready), JSON.stringify(status));
  if (!CLAMD) return; // der nachgestellte Scanner gehört der Demo und lässt sich nur in ihr proben
  const probed = await runCommand(['scanner', 'test', 'ClamAV', '--data', server.data]);
  assert.equal(probed.code, 0, probed.output);
});
