// SPDX-License-Identifier: MIT
// Bühne für Bilder: startet eine eigene Demo, räumt Hinweise weg und liefert angemeldete Seiten auf Büro, Anlage und Verwaltung. Oberfläche und Beispieldaten sprechen dieselbe Sprache.

import { missing, openBrowser, startServer } from '../../tests/e2e/support.mjs';

/** Sprachen der Oberfläche und die Einstellung des Browsers dazu. */
export const LOCALES = { en: 'en-US', de: 'de-DE', es: 'es-ES', fr: 'fr-FR', 'zh-Hans': 'zh-CN' };

/** Wer auf welcher Seite die Bilder macht (Konten aus DemoAccounts). */
export const PEOPLE = { sender: ['lena', 'office'], collector: ['ahmet', 'plant'], approver: ['frank', 'plant'], inspector: ['petra', 'plant'], admin: ['admin', 'management'], viewer: ['viktor', 'management'] };

/**
 * Startet Demo und Browser.
 * @param {string} language eine aus LOCALES
 */
export async function openStage(language) {
  const reason = await missing();
  if (reason) throw new Error(reason);
  const server = await startServer({ demo: true, language });
  const browser = await openBrowser(server.url);
  const address = { office: server.officeUrl, plant: server.plantUrl, management: server.url };

  /** Angaben zum Server ohne das Kennzeichen „Demo“. */
  async function dress(route) {
    const answer = await route.fetch();
    await route.fulfill({ response: answer, json: { ...await answer.json(), demo: false, environment: null } });
  }

  /**
   * Angemeldete Seite ohne Hinweise; page.go(Route), page.api(Weg).
   * @param {keyof typeof PEOPLE} who
   */
  async function page(who, o = {}) {
    const [user, side] = PEOPLE[who];
    const at = address[side];
    const p = await browser.page({ locale: LOCALES[language], width: 1360, height: 900, scale: 2, at, ...o });
    p.on('dialog', d => d.accept());
    await p.route('**/api/v1/info', dress);
    await p.goto(at);
    // Über eine leere Seite: Sonst fragt die Oberfläche nach nicht gespeicherten Eingaben
    p.go = async route => { await p.goto('about:blank'); await p.goto(`${at}/#/${route}`); await p.settled(); await p.waitForTimeout(500); };
    p.api = path => p.evaluate(async x => (await fetch('/api/v1' + x)).json(), path);
    p.calm = async () => {
      for (let i = 0; i < 12; i++) {
        const close = p.locator('.notices .notice button.btn-icon');
        if (!await close.count()) break;
        await close.last().click().catch(() => {});
        await p.waitForTimeout(250);
      }
    };
    /** Kennung der jüngsten Sendung in diesem Zustand. */
    p.shipment = async (state, query = '') => {
      const found = (await p.api(`/shipments?filter.state=${state}&sort=-stateSince&limit=5${query}`)).items[0];
      if (!found) throw new Error(`Die Demo hat keine Sendung im Zustand „${state}“, die ${user} sieht.`);
      return found.id;
    };
    await browser.signIn(p, user, server.password());
    await p.locator('.user-button').waitFor();
    return p;
  }

  return { server, page, close: async () => { await browser.close(); await server.stop(); } };
}
