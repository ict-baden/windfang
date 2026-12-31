// SPDX-License-Identifier: MIT
// Frische Einrichtung im Browser: falscher und richtiger Code, Installation, Verwalterkonto, danach die ersten Schritte. Büro- und Anlagenseite warten so lange.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const skip = await missing();
let server, browser;

before(async () => { if (!skip) { server = await startServer({ setupCode: CODE }); browser = await openBrowser(server.url); } });
after(async () => { await browser?.close(); await server?.stop(); });

test('Einrichtung, Abmelden, Anmelden', { skip, timeout: 90_000 }, async () => {
  const page = await browser.page({ locale: 'en-US' });
  const next = () => page.getByRole('button', { name: 'Next' }).click();
  const office = await browser.page({ locale: 'en-US', at: server.officeUrl });
  await office.getByRole('heading', { name: 'This server is not ready yet' }).waitFor();
  await office.getByText('Office side').waitFor();

  await page.getByRole('heading', { name: 'Set up Windfang' }).waitFor();
  await page.fill('[name=code]', 'AAAA-BBBB-CCCC');
  await next();
  await page.getByText('The setup code is wrong.').first().waitFor();
  await page.fill('[name=code]', CODE);
  await next();

  await page.fill('[name=instanceName]', 'Plant South');
  await next();

  await page.fill('[name=userName]', 'chief');
  await page.fill('[name=displayName]', 'Chris Chief');
  await page.fill('[name=password]', 'short');
  await page.fill('[name=repeat]', 'short');
  await page.getByRole('button', { name: 'Set up the server' }).click();
  await page.locator('[name=password][aria-invalid=true]').waitFor();
  await page.fill('[name=password]', 'orange-tractor-41');
  await page.fill('[name=repeat]', 'orange-tractor-41');

  // Sprachwechsel und „Zurück“ behalten Schritt und Eingaben, auch das Kennwort und eine unfertige Adresse
  const values = () => page.evaluate(() => Object.fromEntries([...document.querySelectorAll('.wiz input')].map(e => [e.name, e.value])));
  await page.fill('[name=email]', 'chief@');
  const typed = await values();
  await page.getByRole('combobox', { name: 'Language' }).selectOption('de');
  await page.getByRole('button', { name: 'Zurück' }).waitFor();
  assert.deepEqual(await values(), typed);
  await page.getByRole('combobox', { name: 'Sprache' }).selectOption('en');
  await page.getByRole('button', { name: 'Back' }).click();
  assert.equal(await page.locator('[name=instanceName]').inputValue(), 'Plant South');
  await next();
  await page.locator('[name=password]').waitFor();
  assert.deepEqual(await values(), typed);
  await page.fill('[name=email]', '');
  await page.getByRole('button', { name: 'Set up the server' }).click();

  // weiter mit den ersten Schritten: Adressen eintragen; ein Zertifikat brauchen die Seiten auf 127.0.0.1 nicht
  await page.getByRole('heading', { name: 'First steps' }).waitFor();
  assert.equal(await page.locator('.setup-steps li.is-done').count(), 0);
  await page.locator('.setup-steps li.is-next').getByRole('button', { name: 'Set up' }).click();
  await page.getByRole('heading', { name: 'Access', exact: true }).waitFor();
  await page.getByRole('button', { name: 'Set addresses and certificate' }).click();
  assert.equal(await page.locator('[name=officeUrl]').inputValue(), server.officeUrl, 'die Adresse ist vorgeschlagen');
  await page.fill('[name=plantUrl]', 'https://transfer.plant.example:9342');
  await page.getByRole('dialog').getByRole('button', { name: 'Save' }).click();
  await page.getByRole('link', { name: 'https://transfer.plant.example:9342' }).waitFor();
  await page.evaluate(() => { location.hash = '#/erste-schritte'; });
  await page.locator('.setup-steps li.is-done').first().waitFor();

  await browser.signOut(page);
  await browser.signIn(page, 'chief', 'orange-tractor-41');
  await page.locator('.app').waitFor();
  await page.getByText('Plant South').first().waitFor();
  page.assertClean([403, 401, 422]);

  // das wartende Büro geht von selbst weiter zur Anmeldung; der Administrator hat dort nichts zu suchen
  await office.locator('[name=userName]').waitFor({ timeout: 20_000 });
  await browser.signIn(office, 'chief', 'orange-tractor-41');
  await office.getByText('Sign-in not possible.').first().waitFor();
  office.assertClean([401, 503]);
});
