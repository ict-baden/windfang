// SPDX-License-Identifier: MIT
// Was jemand tippt, während das Speichern noch läuft, bleibt als offene Änderung stehen: auf jeder Seite mit Speicherleiste.
import { test, before, after, afterEach } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;
let release = () => {};

const call = (method, path, body) => page.evaluate(async ([m, p, b]) => {
  const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' }, body: b ? JSON.stringify(b) : undefined });
  if (!r.ok) throw new Error(r.status + ' ' + await r.text());
  return r.json();
}, [method, path, body]);
const idOf = async (path, name) => (await call('GET', path)).items.find(x => (x.name || x.userName) === name).id;
const field = (name) => page.locator(`.page [name="${name}"]`);
const tab = (name) => page.getByRole('tab', { name, exact: true }).click();

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/konto' });
  page.on('dialog', d => d.accept()); // Rückfrage des Browsers, wenn nach einem Fehlschlag etwas offen ist
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
});
afterEach(async () => { release(); await page?.unroute('**/api/v1/**'); await page?.reload(); });
after(async () => { await browser?.close(); await server?.stop(); });

/** Eine Änderung: tun und später nachsehen. */
const text = (name, value) => ({ act: () => field(name).fill(value), check: async () => assert.equal(await field(name).inputValue(), value, name), at: name });

const PAGES = [
  { name: 'Konto', route: () => 'konto', first: text('email', 'admin@werk.example'), late: text('displayName', 'Leitung Technik') },
  { name: 'Benutzer', route: async () => 'benutzer/' + await idOf('/users', 'viktor'), first: text('description', 'Halle 1'), late: text('displayName', 'Viktor Vogel') },
  { name: 'Benutzergruppe', route: async () => 'benutzer/gruppen/' + await idOf('/groups', 'Instandhaltung'), first: text('email', 'instandhaltung@werk.example'), late: text('description', 'Alle am Tor') },
  {
    name: 'Rolle', route: async () => 'benutzer/rollen/' + (await call('POST', '/roles', { name: 'Schichtleitung' })).id, first: text('description', 'Früh und spät'),
    late: { act: async () => { await tab('Rechte'); await page.locator('.page .rights-list input:enabled, .page input[type=checkbox]:enabled').first().check(); }, check: async () => { await tab('Rechte'); assert.ok(await page.locator('.page .rights-list input:enabled, .page input[type=checkbox]:enabled').first().isChecked()); } },
  },
  { name: 'API-Zugang', route: async () => 'benutzer/api-zugaenge/' + await idOf('/api-clients', 'Leitstand'), first: text('contact', 'IT'), late: text('description', 'Anzeige im Leitstand') },
  { name: 'Anmeldedienst', route: () => 'benutzer/anmeldedienste/entra', open: () => page.locator('.page details summary').first().click(), first: text('name', 'Microsoft Entra'), late: text('position', '7') },
  { name: 'Strecke', route: async () => 'strecken/' + (await call('POST', '/routes', { name: 'Rezepte' })).id + '?tab=regeln', first: text('name', 'Rezepte Linie 2'), late: text('description', 'Für die Abfüllung') },
  { name: 'Einstellungen', route: () => 'verwaltung/einstellungen/operations.general', first: text('instanceName', 'Werk 1'), late: text('environmentName', 'Probe') },
];

for (const p of PAGES) {
  test(p.name + ': Eingaben während des Speicherns bleiben offen', { skip, timeout: 60_000 }, async () => {
    const route = await p.route();
    await page.evaluate(r => { location.hash = '#/' + r; }, route);
    await page.settled();
    await p.open?.();
    await p.first.act();
    const held = new Promise(done => { release = done; });
    let sent = 0;
    const isSave = (r) => ['PATCH', 'PUT'].includes(r.method());
    // Der Server hat gespeichert und meldet es allen; nur die Antwort lässt auf sich warten.
    await page.route('**/api/v1/**', async (r) => {
      if (!isSave(r.request())) { await r.fallback(); return; }
      sent++;
      const response = await r.fetch();
      await held;
      await r.fulfill({ response });
    });
    const bar = page.locator('.savebar:visible');
    await bar.getByRole('button', { name: 'Speichern' }).click();
    await bar.locator('.is-busy').waitFor();
    await p.late.act();
    const focused = await page.evaluate(() => { const a = /** @type {any} */ (document.activeElement); return a?.matches('input[type=text], textarea') ? a.value : null; });
    release();
    await bar.locator('.is-busy').waitFor({ state: 'detached' });
    await page.unroute('**/api/v1/**');
    assert.equal(sent, 1);
    assert.deepEqual(await bar.locator('.notice').allInnerTexts(), [], 'kein Hinweis auf eine fremde Änderung');
    assert.ok(await bar.isVisible(), 'die späte Eingabe ist noch offen');
    if (focused !== null) assert.equal(await page.evaluate(() => /** @type {any} */ (document.activeElement)?.value), focused, 'der Fokus bleibt im Feld');
    await p.late.check();
    await bar.getByRole('button', { name: 'Speichern' }).click();
    await page.locator('.savebar').first().waitFor({ state: 'hidden' });
    await page.reload();
    await page.settled();
    await p.open?.();
    await p.first.check();
    await p.late.check();
  });
}

test('keine Fehler im Browser', { skip }, async () => { page.assertClean([401]); });
