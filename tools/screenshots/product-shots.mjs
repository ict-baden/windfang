// SPDX-License-Identifier: MIT
// Bilder für README und Webseite: Ansichten der Demo in doppelter Auflösung, hell und dunkel.
//
//   dotnet build Windfang.slnx -c Release
//   npm ci --prefix tests/e2e
//   node tools/screenshots/product-shots.mjs <ordner> --language en --schemes light,dark
//   python3 tools/screenshots/shrink.py <ordner> docs/assets/screenshots        (1600 Pixel breit, 256 Farben)
//   node tools/screenshots/product-shots.mjs <ordner>/de --language de --schemes light
//   python3 tools/screenshots/shrink.py <ordner>/de docs/assets/screenshots/de
//   node tools/screenshots/banner.mjs                                           (Titelbild, braucht die Demo nicht)
//
// Ergebnis: <ordner>/<ansicht>-<light|dark>.png. Eine neue Ansicht kommt in VIEWS.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { openStage } from './stage.mjs';

const { values, positionals } = parseArgs({ allowPositionals: true, options: { language: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light,dark' }, only: { type: 'string' } } });
if (positionals.length !== 1) { console.error('Aufruf: node tools/screenshots/product-shots.mjs <ordner> [--language en|de|es|fr|zh-Hans] [--schemes light,dark] [--only name,name]'); process.exit(2); }
const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });

const stage = await openStage(values.language);
const sample = (name, bytes) => ({ name, mimeType: 'application/octet-stream', buffer: Buffer.alloc(bytes, 'a') });

/** Ansicht → wer sie zeigt und wie die Seite in Stellung kommt. */
const VIEWS = {
  overview: ['sender', async p => {
    await p.go('uebersicht');
    // Was gerade geprüft wird, ändert sich beim Zusehen; ein wartendes Paket steht still
    const waiting = p.locator('.ov-pick').nth(1);
    await waiting.click();
    await p.locator('.wf-scene.is-awaitingApproval').waitFor();
  }],
  send: ['sender', async p => {
    await p.go('abgeben');
    await p.locator('.send-where .choice').nth(2).click();
    await p.locator('.send-what input[type=file]').setInputFiles([sample('recipes-w3.csv', 52_000), sample('parameters-w3.json', 6200), sample('cip-4.xml', 21_400)]);
    await p.locator('.send-file').nth(2).waitFor();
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
      const page = pages[who] ??= await stage.page(who, { colorScheme: scheme });
      await page.calm();
      await show(page);
      await page.calm();
      // der Zeiger steht sonst auf einer Zeile und hebt sie hervor
      await page.mouse.move(1355, 895);
      await page.evaluate(() => { const e = /** @type {HTMLElement} */ (document.activeElement); if (e !== document.body) e.blur(); });
      await page.waitForTimeout(400);
      await page.screenshot({ path: join(folder, `${name}-${scheme}.png`), animations: 'disabled' });
      console.log(name, scheme);
    }
    for (const page of Object.values(pages)) await page.context().close();
  }
} finally {
  await stage.close();
}
