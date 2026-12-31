// SPDX-License-Identifier: MIT
// Anmeldedienst einrichten und prüfen, Anmeldung über ihn, Abmelden dort.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { startOidc } from './oidc-server.mjs';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, oidc, admin;

before(async () => {
  if (skip) return;
  oidc = await startOidc({ clientId: 'windfang', clientSecret: 'geheim-1234', person: { sub: 'p-4711', preferred_username: 'jana.keller', name: 'Jana Keller', email: 'jana.keller@example.com', groups: ['betreuung', 'alle'] } });
  server = await startServer({ demo: true });
  browser = await openBrowser(server.url);
  admin = await browser.page({ path: '#/benutzer/anmeldedienste' });
  await browser.signIn(admin, 'admin', server.password());
  await admin.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); await oidc?.stop(); });

const dialog = () => admin.locator('dialog[open]').last();
const field = (name) => admin.locator(`.page [name=${name}]`).first();

test('OpenID Connect: anlegen, prüfen, ausprobieren, Gruppe zuordnen', { skip, timeout: 120_000 }, async () => {
  await admin.getByRole('button', { name: 'Neuer Anmeldedienst' }).first().click();
  await dialog().getByRole('radio', { name: /OpenID Connect/ }).check();
  await dialog().getByRole('button', { name: 'Weiter' }).click();
  await field('name').fill('Werkskonto');
  await field('id').fill('werk');
  // Die Rücksprungadresse hängt an der Seite, auf der die Konten gelten sollen.
  await admin.getByRole('checkbox', { name: 'Büroseite' }).uncheck();
  await admin.getByRole('checkbox', { name: 'Verwaltung' }).check();
  await admin.getByText('/api/v1/session/external/werk/callback').waitFor();
  await field('issuer').fill(oidc.url);
  await field('clientId').fill('windfang');
  await field('secret').fill('geheim-1234');
  await admin.getByText('Auch beim Anbieter abmelden').click();
  await admin.getByRole('button', { name: 'Speichern' }).click();
  await admin.getByRole('heading', { name: 'Werkskonto', level: 1 }).waitFor();

  await admin.getByRole('button', { name: 'Probe', exact: true }).click();
  await admin.locator('.check-steps .is-ok').nth(1).waitFor();
  assert.equal(await admin.locator('.check-steps .is-bad').count(), 0);

  // über den Anbieter und zurück; die eigene Sitzung bleibt
  await admin.getByRole('button', { name: 'Anmeldung ausprobieren' }).click();
  await admin.getByText('Käme hinein').waitFor();
  await admin.getByText('Jana Keller').first().waitFor();
  assert.ok(!admin.url().includes('probe='), 'Das Ergebnis steht nicht mehr in der Adresse');
  await admin.locator('.user-button').getByText('Anna Berger').waitFor();

  await admin.getByRole('tab', { name: 'Gruppen' }).click();
  await admin.getByRole('button', { name: 'Gruppe zuordnen' }).click();
  await dialog().locator('[name=externalId]').fill('betreuung');
  await dialog().locator('[name=name]').fill('Prüferteam');
  await dialog().getByRole('checkbox', { name: 'Prüfer' }).check();
  await dialog().getByRole('button', { name: 'Gruppe zuordnen' }).click();
  await admin.getByRole('row', { name: /Prüferteam/ }).waitFor();

  // Neue Dienste sind aus, bis jemand sie nach der Probe einschaltet.
  await admin.getByText('Dieser Dienst ist abgeschaltet').waitFor();
  await admin.getByRole('button', { name: 'Einschalten' }).click();
  await admin.getByRole('button', { name: 'Abschalten' }).waitFor();
  admin.assertClean([401]);
});

test('Anmeldung über den Dienst führt zum Ziel, Abmelden auch dort', { skip, timeout: 120_000 }, async () => {
  const jana = await browser.page({ path: '#/konto' });
  await jana.getByRole('link', { name: /Werkskonto/ }).click();
  await jana.getByRole('heading', { name: 'Mein Konto' }).waitFor();
  await jana.getByText('Prüfer', { exact: true }).first().waitFor(); // Rolle aus der Gruppe des Anbieters
  await browser.signOut(jana);
  assert.equal(oidc.seen.signOuts, 1);
  jana.assertClean([401]);
});

test('Abgeschalteter Dienst: niemand kommt mehr darüber hinein, örtliche Konten schon', { skip, timeout: 60_000 }, async () => {
  await admin.goto(server.url + '/#/benutzer/anmeldedienste/werk');
  await admin.settled();
  await admin.getByRole('button', { name: 'Abschalten' }).click();
  await dialog().getByRole('button', { name: 'Abschalten' }).click();
  await admin.getByText('Dieser Dienst ist abgeschaltet').waitFor();
  const page = await browser.page({ path: '#/strecken' });
  await page.locator('[name=userName]').waitFor();
  assert.equal(await page.getByRole('link', { name: /Werkskonto/ }).count(), 0);
  await browser.signIn(page, 'viktor', server.password());
  await page.locator('.app').waitFor();
});
