// SPDX-License-Identifier: MIT
// Bilder für README und Webseite: Ansichten der Demo in doppelter Auflösung, hell und dunkel.
//
//   dotnet build Windfang.slnx -c Release
//   npm ci --prefix tests/e2e
//   node tools/screenshots/product-shots.mjs <ordner> --only overview,send,approval,pickup,shipment,routes,evidence
//   python3 tools/screenshots/shrink.py <ordner> docs/assets/screenshots overview   (1600 Pixel breit, 256 Farben, die Übersicht mit allen)
//   node tools/screenshots/product-shots.mjs <ordner>/de --language de --schemes light
//   python3 tools/screenshots/shrink.py <ordner>/de docs/assets/screenshots/de
//   node tools/screenshots/banner.mjs                                           (Titelbild, braucht die Demo nicht)
//
// Ergebnis: <ordner>/<ansicht>-<light|dark>.png. Eine neue Ansicht kommt in VIEWS.

import { mkdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { openStage } from './stage.mjs';

const { values, positionals } = parseArgs({ allowPositionals: true, options: { language: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light,dark' }, only: { type: 'string' } } });
if (positionals.length !== 1) { console.error('Aufruf: node tools/screenshots/product-shots.mjs <ordner> [--language en|de|es|fr|zh-Hans] [--schemes light,dark] [--only name,name]'); process.exit(2); }
const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });

const stage = await openStage(values.language);
/** Name aus den Beispieldaten, z. B. einer Strecke; die Reihenfolge der Auswahl hängt von der Sprache ab. */
const demo = JSON.parse(readFileSync(new URL(`../../src/Windfang/wwwroot/i18n/demo.${values.language}.json`, import.meta.url), 'utf8'));
const sample = (name, bytes) => ({ name, mimeType: 'application/octet-stream', buffer: Buffer.alloc(bytes, 'a') });

/** Zeitzone, in der es gerade diese Stunde ist. Helle Bilder zeigen Tag, dunkle Nacht; „Guten Abend“ unter der Sonne passt nicht. */
const zoneAt = hour => {
  const ahead = (hour - new Date().getUTCHours() + 36) % 24 - 12;
  return `Etc/GMT${ahead > 0 ? '-' : '+'}${Math.abs(ahead)}`;
};

/** Ansicht → wer sie zeigt und wie die Seite in Stellung kommt. */
const VIEWS = {
  overview: ['sender', async p => {
    await p.go('uebersicht');
    // Die jüngste Sendung wird beim Start der Demo noch geprüft; ein wartendes Paket steht still
    await p.locator('.wf-scene.is-awaitingApproval').waitFor();
  }],
  send: ['sender', async p => {
    await p.go('abgeben');
    // Der angefangene Entwurf der Demo lenkt hier ab; gelöscht wird er nicht
    await p.evaluate(() => document.querySelector('.send-drafts')?.remove());
    await p.locator('.send-where .choice').filter({ hasText: demo['demo.route.recipes'] }).click();
    await p.locator('.send-what input[type=file]').setInputFiles([sample(demo['demo.file.recipes'].replace('{week}', '3') + '.csv', 52_000), sample(demo['demo.file.parameters'].replace('{week}', '3') + '.json', 6200)]);
    await p.locator('.send-file').nth(1).waitFor();
    await p.locator('.send-why [name=subject]').fill(demo['demo.recipes'].replace('{week}', '3'));
    await p.locator('.send-why [name=purpose]').fill(demo['demo.recipes.purpose'].replace('{week}', '3'));
    await p.evaluate(() => scrollTo(0, 0));
    if (await p.locator('.send-hint').count()) throw new Error('Das Bild von „Abgeben“ zeigt eine Warnung.');
  }],
  shipment: ['sender', async p => p.go('sendungen/' + await p.shipment('rejected'))],
  shipments: ['viewer', p => p.go('sendungen')],
  approval: ['approver', async p => p.go('freigeben/' + await p.shipment('awaitingApproval'))],
  pickup: ['collector', async p => {
    await p.go('abholen');
    await p.locator('.pick-more summary').first().click();
  }],
  routes: ['admin', p => p.go('strecken')],
  scanners: ['admin', p => p.go('scanner')],
  evidence: ['viewer', p => p.go('nachweis')],
};

try {
  const wanted = Object.keys(VIEWS).filter(name => !values.only || values.only.split(',').includes(name));
  for (const scheme of values.schemes.split(',')) {
    const pages = {};
    for (const name of wanted) {
      const [who, show] = VIEWS[name];
      const page = pages[who] ??= await stage.page(who, { colorScheme: scheme, timezone: ['sender', 'approver'].includes(who) ? zoneAt(scheme === 'dark' ? 21 : 10) : undefined });
      await page.calm();
      await show(page);
      await page.calm();
      // der Zeiger steht sonst auf einer Zeile und hebt sie hervor
      await page.mouse.move(1355, 895);
      await page.evaluate(() => { const e = /** @type {HTMLElement} */ (document.activeElement); if (e !== document.body) e.blur(); });
      if (name === 'send') await page.evaluate(() => { for (const e of document.querySelectorAll('*')) if (e.scrollTop) e.scrollTop = 0; });
      await page.waitForTimeout(400);
      await page.screenshot({ path: join(folder, `${name}-${scheme}.png`), animations: 'disabled' });
      console.log(name, scheme);
    }
    for (const page of Object.values(pages)) await page.context().close();
  }
} finally {
  await stage.close();
}
