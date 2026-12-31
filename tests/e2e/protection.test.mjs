// SPDX-License-Identifier: MIT
// Eingaben und Zuordnungen gehen nicht still verloren: Dialoge und Esc, Seitenwechsel, Sprachwechsel, gleichzeitige Änderungen,
// lange Auswahllisten. Dazu Fokus nach Aktionen, fehlende Einträge und Listen auf schmalen Fenstern.
import { test, before, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, other, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  [page, other] = [await browser.page({ path: '#/strecken' }), await browser.page({ path: '#/info' })];
  page.on('dialog', d => d.accept());
  for (const p of [page, other]) { await browser.signIn(p, 'admin', password); await p.locator('.app').waitFor(); }
});
// jeder Test beginnt mit einer frischen Seite, auch wenn der vorige mitten in einem Dialog gescheitert ist
beforeEach(async () => {
  if (skip) return;
  await page.goto('about:blank');
  await page.goto(server.url + '/#/strecken');
  await page.settled();
});
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route, p = page) => { await p.evaluate(r => { location.hash = '#/' + r; }, route); await p.settled(); };
/** Der oberste Dialog. */
const dialog = (p = page) => p.locator('dialog[open]').last();
const button = (name, p = page) => p.getByRole('button', { name, exact: true });
const field = (name, p = page) => p.locator(`[name=${name}]`).first();
/** Gespeichert ist, wenn die Leiste verschwindet. */
const saved = () => page.locator('.savebar').first().waitFor({ state: 'hidden' });
const discard = () => dialog().getByRole('button', { name: 'Verwerfen', exact: true });
/** Aufruf aus einer zweiten Sitzung. */
const call = (method, path, body, version) => other.evaluate(async ([m, p, b, v]) => {
  const r = await fetch('/api/v1' + p, { method: m, headers: { 'X-Windfang': '1', 'Content-Type': 'application/json', ...(v == null ? {} : { 'If-Match': `"${v}"` }) }, body: b ? JSON.stringify(b) : undefined });
  if (!r.ok) throw new Error(`${m} ${p}: ${r.status} ${await r.text()}`);
  return r.status === 204 ? null : r.json();
}, [method, path, body, version]);
const idOf = async (path, q) => (await call('GET', `${path}?q=${encodeURIComponent(q)}`)).items[0].id;
/** Wo der Fokus steht. */
const focused = () => page.evaluate(() => { const e = document.activeElement; return e === document.body ? 'BODY' : e.dataset.focus || e.getAttribute('name') || e.id || e.tagName; });

test('Pflichtdialoge überstehen mehrmaliges Esc: Schlüssel und Neuanmeldung', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/api-zugaenge');
  await button('Neuer API-Zugang').click();
  await dialog().locator('[name=name]').fill('Waage 7');
  await dialog().getByRole('radio', { name: 'Anlagenseite' }).check();
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  const key = page.locator('[data-secret=key]');
  await key.waitFor();
  const text = await key.textContent();
  for (let i = 0; i < 8; i++) { await page.keyboard.press('Escape'); await page.waitForTimeout(30); }
  assert.equal(await key.textContent(), text, 'der nur einmal gezeigte Schlüssel steht noch da');
  await page.evaluate(() => history.back());
  await page.waitForTimeout(200);
  assert.ok(await key.isVisible(), 'auch „Zurück“ schließt ihn nicht');
  await dialog().getByRole('button', { name: 'Ich habe den Schlüssel gesichert' }).click();
  await page.getByRole('heading', { name: 'Waage 7' }).waitFor();

  await field('description').fill('am Tor');
  await page.context().clearCookies();
  await button('Speichern').click();
  await dialog().getByText('Bitte erneut anmelden').waitFor();
  for (let i = 0; i < 8; i++) { await page.keyboard.press('Escape'); await page.waitForTimeout(30); }
  assert.ok(await dialog().getByText('Bitte erneut anmelden').isVisible());
  await dialog().locator('[name=password]').fill(password);
  await dialog().getByRole('button', { name: 'Anmelden' }).click();
  await saved();
  assert.equal(await field('description').inputValue(), 'am Tor');
});

test('Der Browser schließt einen Dialog von sich aus: Er geht wieder auf und fragt nach', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/gruppen');
  await button('Neue Gruppe').click();
  await dialog().locator('[name=name]').fill('Frühschicht');
  await page.evaluate(() => /** @type {HTMLDialogElement} */ (document.querySelector('dialog[open]')).close());
  await dialog().getByText('Eingaben verwerfen?').waitFor();
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  assert.equal(await dialog().locator('[name=name]').inputValue(), 'Frühschicht');
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  await page.locator('dialog[open]').waitFor({ state: 'detached' });
});

test('Eingaben in Dialogen: Esc, X und Seitenwechsel fragen nach, ohne Eingabe nicht', { skip, timeout: 60_000 }, async () => {
  await go('strecken');
  await go('benutzer/gruppen');
  const open = async () => { await button('Neue Gruppe').click(); await dialog().locator('[name=name]').waitFor(); };
  await open();
  await page.keyboard.press('Escape');
  await page.locator('dialog[open]').waitFor({ state: 'detached' });

  await open();
  await dialog().locator('[name=name]').fill('Spätschicht');
  await page.keyboard.press('Escape');
  await dialog().getByText('Eingaben verwerfen?').waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await dialog().locator('[name=name]').inputValue(), 'Spätschicht');
  await page.evaluate(() => history.back());
  await dialog().getByText('Ungespeicherte Änderungen').waitFor();
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  assert.equal(await dialog().locator('[name=name]').inputValue(), 'Spätschicht');
  assert.match(page.url(), /benutzer\/gruppen$/);
  assert.equal(await page.evaluate(() => { const e = new Event('beforeunload', { cancelable: true }); window.dispatchEvent(e); return e.defaultPrevented; }), true, 'Neuladen warnt');
  await page.evaluate(() => { location.hash = '#/strecken'; });
  await discard().click();
  await page.getByRole('heading', { name: 'Strecken', exact: true }).waitFor();
  assert.equal(await page.locator('dialog[open]').count(), 0);

  await go('benutzer/gruppen');
  await open();
  await page.evaluate(() => { location.hash = '#/strecken'; });
  await page.getByRole('heading', { name: 'Strecken', exact: true }).waitFor();
  assert.equal(await page.locator('dialog[open]').count(), 0, 'ein unberührter Dialog schließt mit der Seite');
});

test('Zuordnungen jenseits von 500 Gruppen und Rollen bleiben beim Speichern erhalten', { skip, timeout: 180_000 }, async () => {
  const lena = await idOf('/users', 'lena');
  await other.evaluate(async () => {
    const add = (path, body) => fetch('/api/v1' + path, { method: 'POST', headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' }, body: JSON.stringify(body) }).then(r => { if (!r.ok) throw new Error(path + r.status); });
    for (let i = 0; i < 510; i++) await add('/groups', { name: 'AA ' + String(i).padStart(3, '0') });
  });
  const last = await call('POST', '/groups', { name: 'ZZ Letzte', memberIds: [lena] });
  await go('benutzer/' + lena);
  assert.ok(await page.getByRole('checkbox', { name: 'ZZ Letzte' }).isChecked());
  await page.getByRole('checkbox', { name: 'AA 000' }).check();
  await button('Speichern').click();
  await saved();
  const groups = (await call('GET', '/users/' + lena)).groups.map(g => g.name).sort();
  assert.deepEqual(groups, ['AA 000', 'Instandhaltung', 'ZZ Letzte']);
  // die Gruppen wieder weg, damit die übrigen Tests kurze Listen haben
  await other.evaluate(async () => {
    for (;;) {
      const { items } = await (await fetch('/api/v1/groups?limit=100&q=AA')).json();
      if (!items.length) return;
      await fetch('/api/v1/groups/bulk', { method: 'POST', headers: { 'X-Windfang': '1', 'Content-Type': 'application/json' }, body: JSON.stringify({ action: 'delete', ids: items.map(x => x.id) }) });
    }
  });
  await call('DELETE', '/groups/' + last.id, null, last.version);
});

test('Gleichzeitige Änderung: neuen Stand laden, eigene Änderungen bleiben', { skip, timeout: 90_000 }, async () => {
  const frank = await idOf('/users', 'frank');
  await go('benutzer/' + frank);
  await field('description').fill('Schicht 2');
  let u = await call('GET', '/users/' + frank);
  await call('PATCH', '/users/' + frank, { displayName: 'Frank Seidel-Roth' }, u.version);
  // das Live-Ereignis meldet den neuen Stand, ohne die Eingabe anzufassen
  await page.getByText('Jemand anderes hat das inzwischen geändert').first().waitFor();
  assert.equal(await field('description').inputValue(), 'Schicht 2');
  await button('Neuen Stand laden').click();
  await page.getByText('Der neue Stand ist geladen').first().waitFor();
  assert.equal(await field('displayName').inputValue(), 'Frank Seidel-Roth');
  assert.equal(await field('description').inputValue(), 'Schicht 2');
  await button('Speichern').click();
  await saved();
  u = await call('GET', '/users/' + frank);
  assert.deepEqual([u.displayName, u.description], ['Frank Seidel-Roth', 'Schicht 2']);

  // „Verwerfen“ zeigt den neuen Stand, nicht den überholten
  await field('description').fill('doch anders');
  await call('PATCH', '/users/' + frank, { description: 'Arbeitsvorbereitung' }, u.version);
  await button('Neuen Stand laden').waitFor();
  await button('Verwerfen').click();
  await page.locator('.savebar').waitFor({ state: 'hidden' });
  assert.equal(await field('description').inputValue(), 'Arbeitsvorbereitung');

  // Rolle: Rechte von beiden Seiten kommen zusammen
  const role = await call('POST', '/roles', { name: 'Leitstand', permissions: ['audit.view'] });
  await go('benutzer/rollen/' + role.id + '?tab=rights');
  const right = (key) => page.locator(`[data-permission="${key}"]`);
  await right('users.view').check();
  await call('PATCH', '/roles/' + role.id, { permissions: ['audit.view', 'operations.tasks'] }, role.version);
  await button('Neuen Stand laden').click();
  await page.getByText('Der neue Stand ist geladen').first().waitFor();
  assert.ok(await right('operations.tasks').isChecked());
  await button('Speichern').click();
  await saved();
  const now = await call('GET', '/roles/' + role.id);
  assert.deepEqual(now.permissions.toSorted(), ['audit.view', 'operations.tasks', 'users.view']);

  // Einstellungen: ohne Ereignis dazwischen meldet es der Server beim Speichern
  await go('verwaltung/einstellungen/security.sessions');
  let once = true;
  await page.route('**/api/v1/settings/security.sessions', async (route) => {
    if (once && route.request().method() === 'PUT') { once = false; await route.fulfill({ status: 409, contentType: 'application/json', body: JSON.stringify({ error: { code: 'WFG-1005', key: 'common.changed' } }) }); } else await route.continue();
  });
  const first = page.locator('.settings-body input.input').first();
  const before = await first.inputValue();
  await first.fill(String(Number(before) + 1));
  await button('Speichern').click();
  await button('Neuen Stand laden').click();
  await page.getByText('Der neue Stand ist geladen').first().waitFor();
  assert.equal(await first.inputValue(), String(Number(before) + 1));
  await button('Speichern').click();
  await saved();
  await page.unroute('**/api/v1/settings/security.sessions');
});

test('Sprachwechsel fragt vor dem Verwerfen', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/' + await idOf('/users', 'lena'));
  await field('description').fill('Prüfung');
  const choose = async (name) => { await page.locator('.user-button').click(); await page.getByRole('menuitemradio', { name }).or(page.getByRole('menuitem', { name })).or(page.getByRole('menuitemcheckbox', { name })).first().click(); };
  await choose('English');
  await dialog().getByText('Ungespeicherte Änderungen').waitFor();
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  assert.equal(await field('description').inputValue(), 'Prüfung');
  assert.equal(await page.evaluate(() => document.documentElement.lang), 'de');
  await choose('English');
  await discard().click();
  await page.locator('html[lang=en]').waitFor();
  await page.settled();
  await choose('Deutsch');
  await page.locator('html[lang=de]').waitFor();
  await page.settled();

  // Mein Konto: ein angefangenes Kennwort geht mit der Sprache nicht still verloren
  await go('konto');
  await field('newPassword').fill('halb-getippt');
  await field('language').selectOption({ label: 'English' });
  await button('Speichern').click();
  await dialog().getByRole('button', { name: 'Abbrechen' }).click();
  assert.equal(await field('newPassword').inputValue(), 'halb-getippt');
  await page.evaluate(() => { location.hash = '#/strecken'; });
  await discard().click();
  await page.getByRole('heading', { name: 'Strecken', exact: true }).waitFor();
});

test('Strg+S speichert aus jedem Reiter und zeigt ein falsches Feld', { skip, timeout: 60_000 }, async () => {
  await go('benutzer/' + await idOf('/users', 'viktor'));
  await field('displayName').fill('');
  await page.getByRole('tab', { name: 'Sitzungen' }).click();
  assert.ok(await button('Speichern').isVisible(), 'die Leiste bleibt in jedem Reiter');
  await page.keyboard.press('Control+s');
  await page.locator('[name=displayName][aria-invalid=true]').waitFor();
  assert.equal(await focused(), 'displayName');
  await field('displayName').fill('Viktor Kaiser-Lang');
  await page.getByRole('tab', { name: 'Sitzungen' }).click();
  await page.keyboard.press('Control+s');
  await saved();
  await page.getByRole('heading', { name: 'Viktor Kaiser-Lang' }).waitFor();
});

test('Der Fokus geht nach Aktionen nicht verloren', { skip, timeout: 90_000 }, async () => {
  await go('benutzer/' + await idOf('/users', 'viktor'));
  await button('Sperren').click();
  await dialog().getByRole('button', { name: 'Sperren' }).click();
  await button('Entsperren').first().waitFor();
  assert.equal(await focused(), 'status');
  await button('Entsperren').first().click();
  await button('Sperren').waitFor();
  assert.equal(await focused(), 'status');

  await go('verwaltung/verlauf');
  await button('Aktion').first().click();
  await page.locator('[popover] input[type=checkbox]').first().check();
  await page.settled();
  await page.keyboard.press('Escape');
  await page.settled();
  assert.equal(await focused(), 'filter:action', 'nach dem Schließen eines Filters');

  for (const name of ['Weg 1', 'Weg 2', 'Weg 3']) await call('POST', '/groups', { name });
  await go('benutzer/gruppen');
  for (const name of ['Weg 1', 'Weg 2']) await page.getByRole('row', { name: new RegExp(name) }).getByRole('checkbox').check();
  await page.locator('.list-bulk').getByRole('button', { name: 'Löschen' }).click();
  await dialog().getByRole('button', { name: 'Löschen' }).click();
  await page.getByText('2 Einträge gelöscht').first().waitFor();
  assert.match(await page.evaluate(() => document.activeElement.closest('tr')?.textContent || ''), /Weg 3/, 'weiter an der Stelle der gelöschten Zeilen');
});

test('Fehlender Eintrag: Überschrift und Weg zur Liste statt „Erneut versuchen“', { skip, timeout: 60_000 }, async () => {
  for (const [route, list] of [['benutzer/gibtsnicht', 'Benutzer'], ['benutzer/gruppen/gibtsnicht', 'Gruppen'], ['benutzer/rollen/gibtsnicht', 'Rollen'], ['benutzer/api-zugaenge/gibtsnicht', 'API-Zugänge']]) {
    await go(route);
    await page.getByRole('heading', { name: 'Diesen Eintrag gibt es nicht' }).waitFor();
    assert.equal(await button('Erneut versuchen').count(), 0);
    await button('Zur Liste: ' + list).click();
    await page.getByRole('heading', { name: list, exact: true }).waitFor();
  }
  // wird der offene Eintrag anderswo gelöscht, sagt die Seite das ebenso
  const group = await call('POST', '/groups', { name: 'Kurzlebig' });
  await go('benutzer/gruppen/' + group.id);
  await call('DELETE', '/groups/' + group.id, null, group.version);
  await page.getByRole('heading', { name: 'Diesen Eintrag gibt es nicht' }).waitFor();
});

test('Systemverlauf zeigt Werte in der Sprache der Oberfläche', { skip, timeout: 60_000 }, async () => {
  const role = await call('POST', '/roles', { name: 'Verlaufsprobe', permissions: ['users.view'] });
  await call('PATCH', '/roles/' + role.id, { permissions: ['users.view', 'audit.view'] }, role.version);
  const viewer = (await call('GET', '/roles')).items.find(r => r.nameKey === 'security.role.viewer');
  const group = await call('POST', '/groups', { name: 'Verlaufsgruppe', roleIds: [viewer.id] });
  const entries = (await call('GET', '/audit?limit=20&sort=-number')).items;
  const text = async (id) => { await go('verwaltung/verlauf/' + entries.find(e => e.target?.id === id).number); await page.locator('.changes').waitFor(); return page.locator('.changes').innerText(); };
  const rights = await text(role.id);
  assert.match(rights, /Rechte/);
  assert.match(rights, /Systemverlauf sehen/);
  assert.doesNotMatch(rights, /audit\.view/);
  assert.doesNotMatch(await text(group.id), /Viewer/);
  // jeder Eintrag der Demo: kein technischer Feldname, kein rohes JSON
  for (const e of entries) {
    await go('verwaltung/verlauf/' + e.number);
    assert.equal(await page.locator('.split code').count(), 0, e.action);
  }
});

test('Listen bei 360 px: nichts liegt unter der Spalte mit den Aktionen', { skip, timeout: 60_000 }, async () => {
  await page.setViewportSize({ width: 360, height: 760 });
  for (const route of ['verwaltung/aufgaben', 'benutzer/rollen', 'benutzer', 'benutzer/gruppen', 'benutzer/api-zugaenge', 'verwaltung/mitteilungen',
    'verwaltung/ereignisse', 'verwaltung/alarmverlauf', 'verwaltung/alarme', 'verwaltung/webhooks', 'verwaltung/mail', 'verwaltung/sicherung']) {
    await go(route);
    const wide = await page.evaluate(() => [...document.querySelectorAll('.tbl-scroll')].filter(x => x.clientWidth && x.scrollWidth > x.clientWidth + 1).map(x => `${x.scrollWidth} > ${x.clientWidth}`));
    assert.deepEqual(wide, [], route);
  }
  await go('verwaltung/aufgaben');
  await page.locator('.cell-under').first().waitFor();
  await page.setViewportSize({ width: 1360, height: 860 });
});

test('Kennwort ändern bei beendeter Sitzung: zurück zur Anmeldung mit Grund', { skip, timeout: 60_000 }, async () => {
  await call('POST', '/users', { userName: 'emil', displayName: 'Emil Ende', password: 'blauer-traktor-42', sides: ['management'], passwordChangeRequired: true });
  const emil = await browser.page({ path: '#/konto' });
  await browser.signIn(emil, 'emil', 'blauer-traktor-42');
  await field('currentPassword', emil).fill('blauer-traktor-42');
  await field('newPassword', emil).fill('gruener-traktor-43');
  await field('repeat', emil).fill('gruener-traktor-43');
  // die Sprache zu wechseln behält die Eingaben
  await emil.getByRole('combobox', { name: 'Sprache' }).selectOption('en');
  await emil.getByRole('button', { name: 'Change password' }).waitFor();
  assert.equal(await field('newPassword', emil).inputValue(), 'gruener-traktor-43');
  await emil.context().clearCookies();
  await emil.getByRole('button', { name: 'Change password' }).click();
  await emil.getByText('Your session has ended').waitFor();
  await browser.signIn(emil, 'emil', 'blauer-traktor-42');
  await field('currentPassword', emil).fill('blauer-traktor-42');
  await field('newPassword', emil).fill('gruener-traktor-43');
  await field('repeat', emil).fill('gruener-traktor-43');
  await emil.locator('form button[type=submit]').click();
  await emil.locator('.app').waitFor();
  assert.match(emil.url(), /#\/konto$/, 'das Ziel bleibt');
  emil.assertClean([401, 403]);
});

test('nichts davon hinterließ Fehler im Browser', { skip }, () => {
  page.assertClean([401, 404, 409, 422]);
});
