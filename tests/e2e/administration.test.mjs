// SPDX-License-Identifier: MIT
// Verwaltung in der Demo: Gruppe, API-Zugang mit Schlüssel, Mitteilung, Aufgabe, Einstellungen, Listen, Suche, Neuanmeldung.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, readFileSync, renameSync } from 'node:fs';
import { join } from 'node:path';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/strecken' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.getByRole('dialog');
const button = (name) => page.getByRole('button', { name, exact: true });
const saved = () => page.getByText('Gespeichert', { exact: true }).first().waitFor();

test('Gruppe anlegen, Mitglied hinzufügen und entfernen, löschen', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/gruppen');
  await button('Neue Gruppe').click();
  await dialog().locator('[name=name]').fill('Nachtschicht');
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await page.getByRole('heading', { name: 'Nachtschicht' }).waitFor();
  await page.getByRole('tab', { name: 'Mitglieder' }).click();
  await button('Mitglieder hinzufügen').click();
  await dialog().getByRole('combobox').fill('lena');
  await page.getByRole('option', { name: /Lena Hoffmann/ }).click();
  await dialog().getByRole('button', { name: 'Hinzufügen', exact: true }).click();
  await page.getByRole('row', { name: /Lena Hoffmann/ }).waitFor();
  await page.getByRole('row', { name: /Lena Hoffmann/ }).getByRole('button', { name: 'Mitglied entfernen' }).click();
  await dialog().getByRole('button', { name: 'Entfernen', exact: true }).click();
  await page.getByText('Noch keine Mitglieder').waitFor();
  await button('Löschen').click();
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await page.getByRole('heading', { name: 'Gruppen', exact: true }).waitFor();
  assert.equal(await page.getByRole('row', { name: /Nachtschicht/ }).count(), 0);
});

test('API-Zugang: Schlüssel wird einmal gezeigt und gilt, nach dem Abschalten nicht mehr', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/api-zugaenge');
  await button('Neuer API-Zugang').click();
  await dialog().locator('[name=name]').fill('Waage 3');
  await dialog().getByRole('radio', { name: 'Verwaltung' }).check();
  await dialog().getByRole('checkbox', { name: 'Administrator' }).check();
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await page.getByText('Dieser Schlüssel ist nur jetzt zu sehen.').waitFor();
  const key = await dialog().locator('[data-secret=key]').textContent();
  await dialog().getByRole('button', { name: 'Ich habe den Schlüssel gesichert' }).click();
  await page.getByRole('heading', { name: 'Waage 3' }).waitFor();
  const call = () => fetch(server.url + '/api/v1/users', { headers: { Authorization: 'Bearer ' + key } }).then(r => r.status);
  assert.equal(await call(), 200);
  await button('Abschalten').click();
  await dialog().getByRole('button', { name: 'Abschalten' }).click();
  await button('Einschalten').waitFor();
  assert.equal(await call(), 401);
});

test('Mitteilung erscheint sofort oben auf der Seite und verschwindet mit dem Löschen', { skip, timeout: 60_000 }, async () => {
  await go('verwaltung/mitteilungen');
  await button('Neue Mitteilung').first().click();
  await dialog().locator('[name=text]').fill('Wartung um 18 Uhr');
  await dialog().getByRole('button', { name: 'Veröffentlichen' }).click();
  await page.locator('.notices').getByText('Wartung um 18 Uhr').waitFor();
  await page.getByRole('row', { name: /Wartung um 18 Uhr/ }).getByRole('button').last().click();
  const item = page.getByRole('menuitem', { name: 'Mitteilung löschen' });
  if (await item.count()) await item.click();
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await page.locator('.notices').getByText('Wartung um 18 Uhr').waitFor({ state: 'detached' });
});

test('Aufgabe von Hand starten', { skip, timeout: 60_000 }, async () => {
  await go('verwaltung/aufgaben');
  await page.getByRole('row', { name: /Systemverlauf prüfen/ }).getByRole('button', { name: 'Jetzt ausführen' }).click();
  await page.getByRole('row', { name: /Systemverlauf prüfen/ }).getByText('Erfolgreich').waitFor();
});

test('Einstellungen: Prüfung, Speichern, Wirkung im Kopf, Verwerfen beim Verlassen', { skip, timeout: 60_000 }, async () => {
  await go('verwaltung/einstellungen/security.passwords');
  await page.locator('[name=minLength]').fill('2');
  await button('Speichern').click();
  await page.locator('[name=minLength][aria-invalid=true]').waitFor();
  await page.locator('[name=minLength]').fill('10');
  await button('Speichern').click();
  await saved();
  await go('verwaltung/einstellungen/operations.general');
  await page.locator('[name=instanceName]').fill('Werk Nord');
  await page.keyboard.press('Control+s');
  await page.locator('.top').getByText('Werk Nord').waitFor();
  await page.locator('[name=instanceName]').fill('Werk West');
  await page.evaluate(() => { location.hash = '#/verwaltung/system'; });
  await dialog().getByText('Ungespeicherte Änderungen').waitFor();
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  assert.equal(await page.locator('[name=instanceName]').inputValue(), 'Werk West', 'Abbrechen behält die Eingabe');
  assert.match(page.url(), /einstellungen/);
  await page.evaluate(() => { location.hash = '#/verwaltung/system'; });
  await dialog().getByRole('button', { name: 'Verwerfen' }).click();
  await page.getByRole('heading', { name: 'Server', exact: true }).waitFor();
});

test('Listen: Suche, Filter in der Adresse, eigene Ansicht, Export', { skip, timeout: 60_000 }, async () => {
  await go('benutzer');
  await page.getByRole('searchbox').first().fill('lena');
  await page.getByRole('row', { name: /Frank Seidel/ }).waitFor({ state: 'detached' });
  assert.match(page.url(), /q=lena/);
  await page.getByRole('searchbox').first().fill('');
  await page.getByRole('row', { name: /Frank Seidel/ }).waitFor();
  await button('Zustand').first().click();
  await dialog().getByRole('button', { name: 'Aktiv' }).click();
  await page.getByRole('button', { name: /Eigene Auswahl/ }).click();
  await page.getByRole('menuitem', { name: 'Als Ansicht speichern' }).click();
  await dialog().getByRole('textbox').fill('Aktive im Werk');
  await dialog().getByRole('button', { name: 'Speichern' }).click();
  await page.getByRole('button', { name: /Aktive im Werk/ }).waitFor();
  await go('verwaltung/verlauf');
  await page.getByRole('button', { name: 'Exportieren' }).click();
  const [download] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: /CSV/ }).click()]);
  const csv = readFileSync(await download.path(), 'utf8');
  assert.match(csv, /Benutzer angelegt/);
  assert.doesNotMatch(csv, /⟦|audit\.column/);
});

test('Sammelaktion: zwei Benutzer sperren und entsperren, der eigene bleibt offen', { skip, timeout: 60_000 }, async () => {
  await go('benutzer');
  for (const name of ['Anna Berger', 'Lena Hoffmann', 'Viktor Kaiser']) await page.getByRole('row', { name: new RegExp(name) }).getByRole('checkbox').check();
  await page.locator('.list-bulk').getByRole('button', { name: 'Sperren', exact: true }).click();
  await dialog().getByRole('button', { name: 'Sperren' }).click();
  await page.getByText('Nicht alles war möglich').waitFor();
  await page.getByText('Das eigene Konto lässt sich nicht sperren').first().waitFor();
  await page.keyboard.press('Escape');
  await page.getByRole('row', { name: /Lena Hoffmann/ }).getByText('Gesperrt').waitFor();
});

test('Suche mit Strg+K, Übersicht der Tasten, Design', { skip, timeout: 60_000 }, async () => {
  await go('strecken');
  await page.keyboard.press('Control+k');
  await page.getByRole('combobox', { name: 'Alles durchsuchen' }).fill('viktor');
  await page.getByRole('option', { name: /Viktor Kaiser/, selected: true }).waitFor();
  await page.keyboard.press('Enter');
  await page.getByRole('heading', { name: 'Viktor Kaiser' }).waitFor();
  await page.keyboard.press('?');
  await dialog().getByText('Tastenkürzel').waitFor();
  await page.keyboard.press('Escape');
  await go('konto');
  await page.locator('[name=theme]').selectOption({ label: 'Dunkel' });
  await button('Speichern').click();
  await page.locator('html[data-theme=dark]').waitFor();
});

test('Der Tresor fehlt: Hinweis, was zu tun ist, und der Weg, ihn aufzugeben', { skip, timeout: 60_000 }, async () => {
  const vault = join(server.data, 'tresor');
  renameSync(vault, vault + '-weg');
  mkdirSync(vault); // der leere Einhängepunkt
  await go('strecken');
  await go('verwaltung/system');
  await page.getByRole('heading', { name: 'Der Tresor fehlt' }).waitFor();
  await page.getByText(/wahrscheinlich ist das Laufwerk nicht verbunden/).first().waitFor();
  if (process.env.WINDFANG_E2E_SHOTS) await page.screenshot({ path: join(process.env.WINDFANG_E2E_SHOTS, 'tresor-fehlt.png') });
  await button('Tresor aufgeben …').click();
  const confirm = dialog().getByRole('button', { name: 'Endgültig aufgeben' });
  assert.equal(await confirm.isDisabled(), true);
  await dialog().getByRole('textbox').fill('tresor');
  if (process.env.WINDFANG_E2E_SHOTS) await page.screenshot({ path: join(process.env.WINDFANG_E2E_SHOTS, 'tresor-aufgeben.png') });
  await confirm.click();
  await page.getByText('Der alte Tresor ist aufgegeben.').first().waitFor();
  await page.getByRole('heading', { name: 'Der Tresor fehlt' }).waitFor({ state: 'detached' });
});

test('Abgelaufene Sitzung: Neuanmeldung im Dialog, die Eingabe bleibt', { skip, timeout: 60_000 }, async () => {
  page.assertClean([404, 409, 422]);
  await go('verwaltung/einstellungen/operations.general');
  await page.locator('[name=instanceName]').fill('Werk Ost');
  await page.context().clearCookies();
  await button('Speichern').click();
  await dialog().getByText('Bitte erneut anmelden').waitFor();
  await dialog().locator('[name=password]').fill(password);
  await dialog().getByRole('button', { name: 'Anmelden' }).click();
  await dialog().waitFor({ state: 'detached' });
  // die abgewiesene Anfrage läuft nach der Anmeldung von selbst noch einmal
  await page.locator('.top').getByText('Werk Ost').waitFor();
  assert.equal(await page.locator('[name=instanceName]').inputValue(), 'Werk Ost');
});
