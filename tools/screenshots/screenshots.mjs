// SPDX-License-Identifier: MIT
// Fotografiert die Oberfläche für Doku und Sichtprüfung: startet die Demo auf 127.0.0.1 und öffnet die Seiten headless.
//
//   npm ci --prefix tests/e2e            (einmalig, bringt playwright-core; ein installierter Chrome oder Edge genügt)
//   dotnet build Windfang.slnx
//   node tools/screenshots/screenshots.mjs <ordner> [--languages en,de] [--schemes light,dark] [--width 1360] [--height 860] [--people sender,collector] [--pages uebersicht,abgeben] [--full]
//
// Mit --full reicht das Bild bis zum Ende der Seite. Ergebnis: <ordner>/<person>-<seite>.<sprache>.<light|dark>.png. Es erscheinen nur die erfundenen Daten der Demo. Die Seite
// verwaltung/system fehlt absichtlich in der Vorgabe: Sie nennt den Namen dieses Rechners.

import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { parseArgs } from 'node:util';
import { missing } from '../../tests/e2e/support.mjs';
import { LOCALES, openStage } from './stage.mjs';

/** Seiten je Person. „:zustand“ steht für die jüngste Sendung in diesem Zustand. */
const TOURS = {
  sender: ['uebersicht', 'abgeben', 'sendungen', ...['awaitingApproval', 'held', 'rejected', 'declined', 'recalled', 'expired', 'collected'].map(s => 'sendungen/:' + s)],
  approver: ['uebersicht', 'freigeben', 'freigeben/:awaitingApproval', 'freigeben/:held', 'sendungen'],
  collector: ['uebersicht', 'abholen', 'abholen/:available', 'sendungen/:collected', 'begleitzettel/:available'],
  admin: ['strecken', 'dateitypen', 'scanner', 'erste-schritte', 'benutzer', 'benutzer/gruppen', 'benutzer/rollen', 'benutzer/sitzungen', 'benutzer/api-zugaenge', 'benutzer/anmeldedienste', 'verwaltung/verlauf', 'verwaltung/einstellungen',
    'verwaltung/zugaenge', 'verwaltung/ereignisse', 'verwaltung/alarme', 'verwaltung/alarmverlauf', 'verwaltung/mail', 'verwaltung/mitteilungen', 'verwaltung/aufgaben', 'verwaltung/sicherung', 'konto', 'info'],
  viewer: ['sendungen', 'nachweis'],
};

const { values, positionals } = parseArgs({ allowPositionals: true, options: {
  languages: { type: 'string', default: 'en' }, schemes: { type: 'string', default: 'light' },
  width: { type: 'string', default: '1360' }, height: { type: 'string', default: '860' }, people: { type: 'string', default: Object.keys(TOURS).join(',') }, pages: { type: 'string' }, full: { type: 'boolean', default: false } } });
const languages = values.languages.split(',');
const unknown = languages.filter(l => !LOCALES[l]);
if (positionals.length !== 1 || unknown.length) {
  console.error(unknown.length ? 'Unbekannte Sprache: ' + unknown.join(', ') : 'Aufruf: node tools/screenshots/screenshots.mjs <ordner> [Optionen, siehe Kopf der Datei]');
  process.exit(2);
}
const reason = await missing();
if (reason) { console.error(reason); process.exit(1); }

const folder = resolve(positionals[0]);
mkdirSync(folder, { recursive: true });
let count = 0;
for (const language of languages) {
  // je Sprache eine eigene Demo, denn auch die Beispieldaten haben eine Sprache
  const stage = await openStage(language);
  try {
    for (const colorScheme of values.schemes.split(',')) for (const who of values.people.split(',')) {
      const page = await stage.page(who, { width: Number(values.width), height: Number(values.height), scale: 1, colorScheme });
      await page.calm();
      for (const name of TOURS[who].filter(n => !values.pages || values.pages.split(',').includes(n))) {
        const [path, state] = name.split('/:');
        await page.go(state ? `${path}/${await page.shipment(state)}` : path);
        // der Inhalt blättert in .main, nicht im Fenster: für das ganze Bild wächst das Fenster
        const height = values.full ? await page.evaluate(() => { const m = document.querySelector('.main'); return Math.min(4000, m.scrollHeight + m.getBoundingClientRect().top); }) : 0;
        if (height) await page.setViewportSize({ width: Number(values.width), height: Math.max(Number(values.height), Math.ceil(height)) });
        await page.screenshot({ path: join(folder, `${who}-${name.replace('/:', '-').replaceAll('/', '-')}.${language}.${colorScheme}.png`), animations: 'disabled' });
        count++;
        if (height) await page.setViewportSize({ width: Number(values.width), height: Number(values.height) });
      }
      page.assertClean([401]); // 401: Nachfrage nach der Sitzung vor der Anmeldung
      await page.context().close();
    }
  } finally {
    await stage.close();
  }
}
console.log(`${count} Bilder in ${folder}`);
