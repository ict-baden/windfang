// SPDX-License-Identifier: MIT
// Wege in der Demo: Anmeldung, Rolle und Benutzer anlegen, Rechte wirken sofort, Sprache wechseln, alle Seiten fehlerfrei.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
});
after(async () => { await browser?.close(); await server?.stop(); });

test('Anmeldung: falsches Kennwort, dann richtig, Ziel bleibt erhalten', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ path: '#/benutzer/rollen' });
  await browser.signIn(page, 'admin', 'falsch-falsch-1');
  await page.getByText('Anmeldung nicht möglich').waitFor();
  await browser.signIn(page, 'admin', password);
  await page.getByRole('heading', { name: 'Rollen', exact: true }).waitFor();
  page.assertClean([401]);
});

test('Weiterklicken, während die erste Seite noch lädt, führt dorthin', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ path: '#/strecken' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
  let release;
  const held = new Promise(done => { release = done; });
  await page.route('**/api/v1/users?*', async (route) => { await held; await route.continue(); });
  await page.goto(page.url().replace(/#.*/, '') + '?' + '#/benutzer');
  await page.locator('.app').waitFor();
  await page.getByRole('navigation', { name: 'Hauptnavigation' }).getByRole('link', { name: 'Verwaltung', exact: true }).click();
  await page.getByRole('heading', { name: 'Systemverlauf', exact: true }).waitFor();
  release();
  page.assertClean([401]);
});

test('Rolle und Benutzer anlegen, Rechte wirken sofort', { skip, timeout: 120_000 }, async () => {
  const admin = await browser.page({ path: '#/benutzer/rollen' });
  await browser.signIn(admin, 'admin', password);

  // Rolle mit genau einem Recht
  await admin.getByRole('button', { name: 'Neue Rolle' }).click();
  await admin.getByRole('dialog').locator('[name=name]').fill('Revisor');
  await admin.getByRole('dialog').getByRole('button', { name: 'Anlegen' }).click();
  await admin.getByRole('heading', { name: 'Revisor' }).waitFor();
  await admin.getByRole('tab', { name: 'Rechte' }).click();
  await admin.getByRole('checkbox', { name: /^Systemverlauf sehen/ }).check();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByText('Gespeichert', { exact: true }).first().waitFor();

  // Benutzer mit dieser Rolle
  await admin.evaluate(() => { location.hash = '#/benutzer'; });
  await admin.getByRole('button', { name: 'Neuer Benutzer' }).click();
  const dialog = admin.getByRole('dialog');
  await dialog.locator('[name=userName]').fill('paula');
  await dialog.locator('[name=displayName]').fill('Paula Sommer');
  await dialog.locator('[name=password]').fill('blauer-traktor-42');
  await dialog.getByRole('checkbox', { name: 'Verwaltung' }).check();
  await dialog.getByRole('checkbox', { name: 'Revisor' }).check();
  await dialog.getByRole('button', { name: 'Anlegen' }).click();
  await admin.getByRole('heading', { name: 'Paula Sommer' }).waitFor();

  // Paula muss ihr Kennwort ändern und sieht dann nur den Systemverlauf
  const paula = await browser.page({ path: '#/strecken' });
  await browser.signIn(paula, 'paula', 'blauer-traktor-42');
  await paula.locator('[name=currentPassword]').waitFor();
  await paula.fill('[name=currentPassword]', 'blauer-traktor-42');
  await paula.fill('[name=newPassword]', 'gruener-traktor-43');
  await paula.fill('[name=repeat]', 'gruener-traktor-43');
  await paula.getByRole('button', { name: 'Kennwort ändern' }).click();
  const nav = paula.getByRole('navigation', { name: 'Hauptnavigation' });
  await nav.getByText('Verwaltung').waitFor();
  assert.equal(await nav.getByText('Benutzer', { exact: true }).count(), 0, 'Benutzer sind nicht sichtbar');
  await paula.evaluate(() => { location.hash = '#/benutzer'; });
  await paula.getByText('Kein Zugriff auf diese Seite').waitFor();
  assert.equal(await paula.evaluate(async () => (await fetch('/api/v1/users')).status), 403, 'auch der Server lehnt ab');
  await paula.evaluate(() => { location.hash = '#/verwaltung/verlauf'; });
  await paula.getByRole('heading', { name: 'Systemverlauf' }).waitFor();

  // zusätzliches Recht wirkt ohne neue Anmeldung
  await admin.evaluate(() => { location.hash = '#/benutzer/rollen'; });
  await admin.getByRole('row', { name: /Revisor/ }).getByText('Revisor').click();
  await admin.getByRole('tab', { name: 'Rechte' }).click();
  await admin.getByRole('checkbox', { name: /^Benutzer sehen/ }).check();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await nav.getByText('Benutzer', { exact: true }).first().waitFor({ timeout: 20_000 });

  // gesperrt: sofort abgemeldet
  await admin.evaluate(() => { location.hash = '#/benutzer'; });
  await admin.getByRole('row', { name: /Paula Sommer/ }).getByText('Paula Sommer').click();
  await admin.getByRole('button', { name: 'Sperren' }).click();
  await admin.getByRole('dialog').getByRole('button', { name: 'Sperren' }).click();
  await admin.getByText('Gesperrt', { exact: true }).first().waitFor();
  await paula.getByText('Bitte erneut anmelden').waitFor({ timeout: 20_000 });
  admin.assertClean();
  paula.assertClean([401, 403]);
});

test('Sprache wechseln: Anmeldeseite und Konto', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ locale: 'fr-FR' });
  await page.getByRole('heading', { name: 'Connexion' }).waitFor();
  await page.getByRole('combobox', { name: 'Langue' }).selectOption('es');
  await page.getByRole('heading', { name: 'Iniciar sesión' }).waitFor();
  await browser.signIn(page, 'viktor', password);
  await page.getByRole('heading', { name: 'Rutas', exact: true }).waitFor();
  await page.evaluate(() => { location.hash = '#/konto'; });
  await page.locator('[name=language]').selectOption({ label: '简体中文' });
  await page.getByRole('button', { name: 'Guardar' }).click();
  await page.getByRole('heading', { name: '我的账户' }).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.lang), 'zh-Hans');
  await page.reload();
  await page.getByRole('heading', { name: '我的账户' }).waitFor();
  page.assertClean();
});

for (const [locale, width] of [['de-DE', 1360], ['en-US', 380], ['es-ES', 1360], ['fr-FR', 380], ['zh-CN', 1360]]) {
  test(`alle Seiten ohne Fehler, fehlende Texte oder Überlauf (${locale}, ${width} px)`, { skip, timeout: 240_000 }, async () => {
    const page = await browser.page({ locale, width });
    await browser.signIn(page, 'admin', password);
    await page.locator('.app').waitFor();
    const routes = await page.evaluate(async () => {
      const first = async (path) => (await (await fetch('/api/v1' + path)).json()).items[0].id;
      const [user, group, role, client, event] = await Promise.all(['/users', '/groups', '/roles', '/api-clients', '/operations/events'].map(first));
      const post = (path, body) => fetch('/api/v1' + path, { method: 'POST', headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(r => r.json());
      const me = (await (await fetch('/api/v1/me')).json()).id;
      const rule = (await post('/alert-rules', { name: 'Speicher ' + Date.now(), definition: { storageBelowGigabytes: 5, recipients: [{ userId: me }] } })).id;
      const alert = (await post(`/alert-rules/${rule}/test`)).id;
      const track = (await post('/routes', { name: 'Rezepte ' + Date.now(), description: 'Für die Abfüllung' })).id;
      return ['strecken', 'strecken/neu', `strecken/${track}`, `strecken/${track}?tab=regeln`, `strecken/${track}?tab=rechte`, 'dateitypen', 'scanner', 'sendungen', 'nachweis', 'erste-schritte',
        'konto', 'info', 'benutzer', `benutzer/${user}`, `benutzer/${user}?tab=rights`, `benutzer/${user}?tab=sessions`, 'benutzer/gruppen', `benutzer/gruppen/${group}`, `benutzer/gruppen/${group}?tab=members`,
        'benutzer/rollen', `benutzer/rollen/${role}`, `benutzer/rollen/${role}?tab=rights`, `benutzer/rollen/${role}?tab=members`, 'benutzer/sitzungen',
        'benutzer/anmeldedienste', 'benutzer/anmeldedienste/firma', 'benutzer/anmeldedienste/firma?tab=groups', 'benutzer/anmeldedienste/firma?tab=test', 'benutzer/anmeldedienste/firma?tab=info', 'benutzer/anmeldedienste/entra',
        'benutzer/anmeldedienst-neu/activeDirectory', 'benutzer/anmeldedienst-neu/entraId', 'benutzer/anmeldedienst-neu/oidc', 'benutzer/api-zugaenge', `benutzer/api-zugaenge/${client}`,
        'verwaltung/verlauf', 'verwaltung/verlauf/3', 'verwaltung/einstellungen', ...['operations.mail', 'operations.backup', 'operations.retention', 'security.login', 'security.passwords', 'security.sessions'].map(x => 'verwaltung/einstellungen/' + x),
        'verwaltung/ereignisse', `verwaltung/ereignisse/${event}`, 'verwaltung/alarme', `verwaltung/alarme/${rule}`, 'verwaltung/alarme/neu', 'verwaltung/alarmverlauf', `verwaltung/alarmverlauf/${alert}`, 'verwaltung/webhooks', 'verwaltung/mail',
        'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'verwaltung/sicherung', 'verwaltung/zugaenge', 'verwaltung/system', 'gibt-es-nicht'];
    });
    for (const route of routes) {
      await page.evaluate(r => { location.hash = '#/' + r; }, route);
      await page.settled();
      const seen = await page.evaluate(() => ({ missing: document.body.innerText.match(/⟦[^⟧]*⟧/g), overflow: document.documentElement.scrollWidth - innerWidth }));
      assert.deepEqual(seen, { missing: null, overflow: 0 }, route);
    }
    page.assertClean();
  });
}
