// SPDX-License-Identifier: MIT
// Strecken, Scanner und Dateitypen in der Demo: Assistent, Karte, Regeln, Test eines Scanners, Dateityp aus einer Beispieldatei.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;
const go = (hash) => page.evaluate(h => { location.hash = h; }, hash);

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/strecken/neu' });
  await browser.signIn(page, 'admin', server.password());
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Assistent: fünf Schritte bis zur Strecke in Betrieb, danach steht sie auf der Karte', { skip, timeout: 90_000 }, async () => {
  const next = () => page.getByRole('button', { name: 'Weiter', exact: true }).click();
  await page.locator('[name=name]').fill('Programme für die Fräse');
  await next();
  await page.getByText('Nur diese Arten').click();
  await next();
  await page.getByText('Bitte mindestens eine Art auswählen.').waitFor(); // „nur diese“ ohne Auswahl wäre „alles“
  await page.getByText('Textdatei').click();
  await next();
  await page.getByText('Nur bei Auffälligkeiten').click();
  await next();
  assert.equal(await page.getByRole('checkbox', { name: 'Abgeben, Absender' }).isChecked(), true, 'Vorschlag der Rechte fehlt');
  await next();
  await page.getByText('Reisen darf nur: Textdatei.').waitFor();
  await page.getByRole('button', { name: 'Strecke anlegen', exact: true }).click();
  await page.getByRole('heading', { name: 'Programme für die Fräse' }).waitFor();
  await page.locator('.page .status-good', { hasText: 'In Betrieb' }).waitFor();

  await go('#/strecken');
  await page.locator('.rt-gate.is-active', { hasText: 'Programme für die Fräse' }).getByRole('link').click();
  await page.getByRole('button', { name: 'Anhalten' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Anhalten' }).click();
  await page.locator('.page .status-warning', { hasText: 'Angehalten' }).waitFor();
  page.assertClean([401]);
});

test('Scanner: Der Test meldet jede Probe, der letzte Pflicht-Scanner lässt sich nicht abschalten', { skip, timeout: 90_000 }, async () => {
  await page.evaluate(() => fetch('/api/v1/routes', { method: 'POST', headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' }, body: JSON.stringify({ name: 'Aktiv', state: 'active' }) }));
  await go('#/scanner');
  await page.getByText('Alles bereit. Sendungen werden geprüft.').waitFor();
  await page.getByRole('button', { name: 'Jetzt testen' }).click();
  await page.locator('.sc-probes .is-passed').nth(3).waitFor();
  await page.getByRole('button', { name: 'Weitere Aktionen' }).click();
  await page.getByRole('menuitem', { name: 'Abschalten' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Abschalten' }).click();
  await page.locator('.toast-text', { hasText: 'Das ist der letzte Pflicht-Scanner' }).waitFor();
  page.assertClean([401, 409]);
});

test('Dateityp aus zwei Beispieldateien: gemeinsamer Anfang, Name, gespeichert', { skip, timeout: 60_000 }, async () => {
  await go('#/dateitypen');
  await page.getByRole('heading', { name: 'Dateitypen', exact: true }).waitFor();
  const sample = (n) => ({ name: `anlage${n}.xyz`, mimeType: 'application/octet-stream', buffer: Buffer.from([...Buffer.from('PROJEKT9'), n, 200, 0, 1, 2]) });
  await page.locator('input[type=file]').setInputFiles([sample(1), sample(2)]);
  const dialog = page.getByRole('dialog');
  await dialog.getByText('Vorschlag aus 2 Dateien').waitFor();
  assert.equal(await dialog.locator('[name=magic]').inputValue(), '50 52 4F 4A 45 4B 54 39');
  await dialog.locator('[name=name]').fill('Projekt der Anlage');
  await dialog.getByRole('button', { name: 'Anlegen' }).click();
  await page.locator('.ft-tile', { hasText: 'Projekt der Anlage' }).getByText('beginnt mit „PROJEKT9“').waitFor();
  page.assertClean([401, 409]);
});
