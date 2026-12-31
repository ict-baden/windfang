// SPDX-License-Identifier: MIT
// Eine Sendung im Browser: Lena gibt im Büro ab, Frank gibt in der Anlage frei, Ahmet holt ab. Drei Menschen, zwei Seiten, ein nachgestellter Scanner.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { callAs, hasModules, missing, openBrowser, prepareRoute, startServer, until } from './support.mjs';

const ROUTE = 'Rezepte → Probelinie';
const skip = await missing();
let server, browser, password, ready;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  ready = await hasModules(server);
  if (!ready) return;
  await prepareRoute(await callAs(server.url, 'admin', password), { name: ROUTE });
  browser = await openBrowser(server.url);
});
after(async () => { await browser?.close(); await server?.stop(); });

/** Seite einer angemeldeten Person. */
async function as(name, at, route, options = {}) {
  const page = await browser.page({ at, ...options });
  await browser.signIn(page, name, password);
  await page.locator('.app').waitFor();
  await page.evaluate(r => { location.hash = '#/' + r; }, route);
  await page.settled();
  return page;
}

test('abgeben, freigeben, abholen', { skip, timeout: 180_000 }, async (t) => {
  if (!ready) { t.skip('die Module dieses Servers fehlen noch'); return; }
  const recipe = 'Schritt;Menge\n1;250\n2;75\n';

  const lena = await as('lena', server.officeUrl, 'abgeben');
  await lena.getByText(ROUTE, { exact: true }).first().click();
  await lena.locator('.send-drop input[type=file]').setInputFiles({ name: 'charge-7.csv', mimeType: 'text/csv', buffer: Buffer.from(recipe) });
  await lena.locator('[name=subject]').fill('Rezept Charge 7');
  await lena.locator('[name=purpose]').fill('Umstellung zur Frühschicht');
  await lena.getByRole('button', { name: 'Abgeben', exact: true }).click();
  const heading = lena.getByRole('heading', { name: /^Abgegeben als W-\d+/ });
  await heading.waitFor();
  const number = /W-\d+/.exec(await heading.innerText())[0];

  // Vorher gibt es in der Anlage nichts abzuholen
  const ahmet = await as('ahmet', server.plantUrl, 'abholen', { width: 800 });
  assert.equal(await ahmet.getByText('Rezept Charge 7').count(), 0);

  const frank = await as('frank', server.plantUrl, 'freigeben');
  await frank.getByText('Rezept Charge 7').first().click();
  await frank.getByText('Umstellung zur Frühschicht').first().waitFor();
  await frank.getByRole('button', { name: 'Freigeben', exact: true }).first().click();
  await frank.getByRole('dialog').getByRole('button', { name: 'Freigeben', exact: true }).click();
  await frank.getByText(`${number} ist freigegeben.`).first().waitFor();

  // Die Karte erscheint von selbst
  await ahmet.getByText('Rezept Charge 7').first().waitFor();
  const [download] = await Promise.all([ahmet.waitForEvent('download'), ahmet.getByRole('button', { name: 'Abholen', exact: true }).first().click()]);
  assert.equal(download.suggestedFilename(), 'charge-7.csv');
  assert.equal(readFileSync(await download.path(), 'utf8'), recipe);

  // und Lena sieht es, ohne neu zu laden
  await lena.getByText(/abgeholt/i).first().waitFor();
  for (const page of [lena, frank, ahmet]) page.assertClean();
});

test('was sich nicht prüfen ließ, steht beim Empfänger auch so da', { skip, timeout: 180_000 }, async (t) => {
  if (!ready) { t.skip('die Module dieses Servers fehlen noch'); return; }
  const lena = await as('lena', server.officeUrl, 'abgeben');
  await lena.getByText('Firmware → Anlagennetz', { exact: true }).first().click();
  await lena.locator('.send-drop input[type=file]').setInputFiles({ name: 'antrieb.x9z', mimeType: 'application/octet-stream', buffer: Buffer.from(Array.from({ length: 900 }, (_, i) => (i * 197 + 131) % 256)) });
  await lena.locator('[name=subject]').fill('Antrieb M4');
  await lena.locator('[name=purpose]').fill('Tausch am Montag');
  await lena.getByRole('button', { name: 'Abgeben', exact: true }).click();
  await lena.getByRole('heading', { name: /^Abgegeben als W-\d+/ }).waitFor();

  const petra = await callAs(server.plantUrl, 'petra', password);
  const held = await until('Sendung angehalten', async () => (await petra('/shipments?filter.state=held')).items.find(s => s.subject === 'Antrieb M4'));
  await petra(`/shipments/${held.id}/exception`, 'POST', { version: held.version, reason: 'Vom Hersteller bestätigt' });
  const frank = await callAs(server.plantUrl, 'frank', password);
  await frank(`/shipments/${held.id}/approve`, 'POST', { version: (await frank('/shipments/' + held.id)).version });

  const ahmet = await as('ahmet', server.plantUrl, 'abholen/' + held.id, { width: 390, touch: true });
  const card = ahmet.locator('.pick-card').first();
  await card.getByText('Antrieb M4').waitFor();
  const text = await card.innerText();
  assert.match(text, /Nicht alles darin ließ sich prüfen/);
  assert.match(text, /antrieb\.x9z/);
  assert.doesNotMatch(text, /geprüft und freigegeben/i);
  for (const page of [lena, ahmet]) page.assertClean();
});
