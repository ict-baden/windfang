// SPDX-License-Identifier: MIT
// Büroseite, Anlagenseite und Verwaltung im Browser: Kennzeichen, Seitenleiste, getrennte Anmeldungen in einem Browser, Seiten der anderen Zugänge.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { get } from 'node:https';
import { X509Certificate } from 'node:crypto';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, password;

before(async () => { if (!skip) { server = await startServer({ demo: true }); password = server.password(); browser = await openBrowser(server.url); } });
after(async () => { await browser?.close(); await server?.stop(); });

const nav = (page) => page.locator('.nav .nav-item:not(.nav-sub) .nav-label').allInnerTexts();
const badge = (page) => page.locator('.side-badge').innerText();

test('ein Browser, drei Anmeldungen: jede Seite kennt nur ihre eigene', { skip, timeout: 60_000 }, async () => {
  const office = await browser.page({ at: server.officeUrl });
  assert.equal(await badge(office), 'Büroseite');
  await browser.signIn(office, 'lena', password);
  await office.locator('.app').waitFor();
  assert.equal(await badge(office), 'Büroseite');

  // im selben Browser die Anlagenseite: Die Cookies des Büros gehen mit, angemeldet ist man dort trotzdem nicht
  const plant = await office.context().newPage();
  await plant.goto(server.plantUrl + '/');
  await plant.locator('[name=userName]').waitFor();
  assert.equal(await badge(plant), 'Anlagenseite');
  await browser.signIn(plant, 'frank', password);
  await plant.locator('.app').waitFor();
  await office.reload();
  await office.locator('.app').waitFor();
  assert.match(await office.locator('.user-name').innerText(), /Lena/);
  assert.match(await plant.locator('.user-name').innerText(), /Frank/);
  await office.goto(server.officeUrl + '/#/konto');
  await office.getByText('Meine Rechte auf dieser Seite').waitFor();
  office.assertClean([401]);
});

test('Seiten der Verwaltung gibt es im Büro nicht, auch nicht für den Administrator', { skip, timeout: 60_000 }, async () => {
  const admin = await browser.page();
  await browser.signIn(admin, 'admin', password);
  await admin.locator('.app').waitFor();
  assert.equal(await badge(admin), 'Verwaltung');
  assert.deepEqual(await nav(admin), ['Strecken', 'Scanner', 'Nachweis', 'Benutzer', 'Verwaltung']);

  const refused = await browser.page({ at: server.officeUrl });
  await browser.signIn(refused, 'admin', password);
  await refused.getByText('Anmeldung nicht möglich').first().waitFor();

  const office = await browser.page({ at: server.officeUrl });
  await browser.signIn(office, 'lena', password);
  await office.locator('.app').waitFor();
  assert.equal((await nav(office))[0], 'Übersicht');
  for (const route of ['benutzer', 'verwaltung/einstellungen', 'strecken']) {
    await office.evaluate(r => { location.hash = '#/' + r; }, route);
    await office.getByRole('heading', { name: 'Diese Seite gibt es nicht' }).waitFor();
  }
  office.assertClean();
  admin.assertClean();
});

for (const [side, name] of [['officeUrl', 'lena'], ['plantUrl', 'frank']]) for (const [locale, width] of [['de-DE', 360], ['zh-CN', 1360]]) {
  test(`${side}: alle Seiten ohne Fehler, fehlende Texte oder Überlauf (${locale}, ${width} px)`, { skip, timeout: 120_000 }, async () => {
    const page = await browser.page({ at: server[side], locale, width });
    await browser.signIn(page, name, password);
    await page.locator('.app').waitFor();
    for (const route of ['uebersicht', 'abgeben', 'sendungen', 'freigeben', 'abholen', 'konto', 'info', 'gibt-es-nicht']) {
      await page.evaluate(r => { location.hash = '#/' + r; }, route);
      await page.settled();
      const seen = await page.evaluate(() => ({ missing: document.body.innerText.match(/⟦[^⟧]*⟧/g), overflow: document.documentElement.scrollWidth - innerWidth }));
      assert.deepEqual(seen, { missing: null, overflow: 0 }, route);
    }
    page.assertClean();
  });
}

test('Zertifikat ausstellen: Büro und Anlage öffnen sofort, ohne Neustart', { skip, timeout: 90_000 }, async () => {
  const secure = await startServer({ demo: true, https: true });
  try {
    /** Antwort der Büroseite, geprüft gegen die Zertifizierungsstelle des Servers, oder null. */
    const ask = (ca) => new Promise(done => {
      const { port } = new URL(secure.officeUrl);
      get({ host: '127.0.0.1', port, servername: 'schleuse.werk-sued.example', path: '/health/live', ca, headers: { Host: 'schleuse.werk-sued.example:' + port } }, r => { r.resume(); done(r.statusCode); }).on('error', () => done(null));
    });
    assert.equal(await ask(), null, 'ohne Zertifikat kommt keine Verbindung zustande');

    const page = await browser.page({ at: secure.url, path: '#/verwaltung/zugaenge' });
    const dialog = page.getByRole('dialog');
    await browser.signIn(page, 'admin', secure.password());
    await page.getByText('Das Zertifikat fehlt', { exact: false }).first().waitFor();
    await page.getByRole('button', { name: 'Adressen und Zertifikat einrichten' }).click();
    await dialog.locator('[name=officeUrl]').fill('https://schleuse.werk-sued.example:9341');
    await dialog.locator('[name=plantUrl]').fill('https://schleuse-anlage.werk-sued.example:9342');
    await dialog.locator('.chip', { hasText: 'schleuse-anlage.werk-sued.example' }).waitFor(); // aus den Adressen vorgeschlagen
    await dialog.getByRole('button', { name: 'Speichern' }).click();
    await page.getByRole('link', { name: 'https://schleuse.werk-sued.example:9341' }).waitFor();
    const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('button', { name: 'Herunterladen' }).click()]);
    assert.equal(download.suggestedFilename(), 'windfang-ca.crt');
    assert.equal(await ask(new X509Certificate(readFileSync(await download.path())).toString()), 200);
    page.assertClean();
  } finally { await secure.stop(); }
});
