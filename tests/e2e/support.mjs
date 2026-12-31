// SPDX-License-Identifier: MIT
// Startet den echten Server auf einem freien Port von 127.0.0.1 mit eigenem Datenordner in Temp und sucht einen installierten Browser.

import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync, statSync } from 'node:fs';
import { createServer } from 'node:net';
import { availableParallelism, tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..');

/** Pfad eines installierten Browsers (WINDFANG_BROWSER, sonst Chrome, Edge oder Chromium) oder null. */
export function findBrowser() {
  const env = process.env;
  if (env.WINDFANG_BROWSER) return existsSync(env.WINDFANG_BROWSER) ? env.WINDFANG_BROWSER : null;
  const windows = [env.ProgramFiles, env['ProgramFiles(x86)'], env.LOCALAPPDATA].filter(Boolean).flatMap(d => [join(d, 'Google/Chrome/Application/chrome.exe'), join(d, 'Microsoft/Edge/Application/msedge.exe')]);
  const others = ['/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/usr/bin/microsoft-edge', '/usr/bin/chromium', '/usr/bin/chromium-browser', '/snap/bin/chromium', '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'];
  return [...windows, ...others].find(p => existsSync(p)) || null;
}

/** playwright-core oder null, wenn „npm ci“ in tests/e2e noch nicht lief. */
export async function loadPlaywright() {
  try { return (await import('playwright-core')).chromium; } catch (e) { if (e.code === 'ERR_MODULE_NOT_FOUND') return null; throw e; }
}

/**
 * Freier Port für einen Server. Bis er ihn belegt, vergeht mit Beispieldaten eine halbe Minute; so lange darf ihn niemand bekommen. Darum liegt
 * er unter den Bereichen, aus denen Linux (ab 32768) und Windows (ab 49152) von selbst Ports vergeben, und jeder Platz hat seinen eigenen Block.
 */
async function freePort(place) {
  for (let i = 0; i < 200; i++) {
    const port = 20_000 + place % 10 * 1000 + Math.floor(Math.random() * 1000);
    const free = await new Promise(resolve => {
      const s = createServer();
      s.on('error', () => resolve(false));
      s.listen({ port, host: '127.0.0.1', exclusive: true }, () => s.close(() => resolve(true)));
    });
    if (free) return port;
  }
  throw new Error('Kein freier Port auf 127.0.0.1');
}

/** Gebauter Server: WINDFANG_DLL oder der jüngste Bau aus bin. */
function serverDll() {
  if (process.env.WINDFANG_DLL) return process.env.WINDFANG_DLL;
  const found = ['Release', 'Debug'].map(c => join(ROOT, 'src/Windfang/bin', c, 'net10.0', 'windfang.dll')).filter(p => existsSync(p)).sort((a, b) => statSync(b).mtimeMs - statSync(a).mtimeMs)[0];
  if (!found) throw new Error('windfang.dll fehlt: zuerst „dotnet build Windfang.slnx“ ausführen.');
  return found;
}

/**
 * node --test startet jede Datei gleichzeitig, jede mit eigenem Server und eigenem Browser. Allein die Beispieldaten kosten eine halbe Minute
 * Rechenzeit; alle auf einmal nehmen sich gegenseitig die Zeit weg, bis Wartezeiten ablaufen. Deshalb läuft nur eine Datei je vier Kerne zugleich
 * (WINDFANG_E2E_PARALLEL ändert das), die übrigen warten hier. Der Platz ist ein Port auf 127.0.0.1: Den gibt das Betriebssystem auch nach einem
 * Absturz frei.
 */
let place = null;
function takePlace() {
  return place ??= (async () => {
    const places = Number(process.env.WINDFANG_E2E_PARALLEL) || Math.max(2, Math.floor(availableParallelism() / 4));
    for (;;) {
      for (let i = 0; i < places; i++) {
        const taken = await new Promise(resolve => {
          const s = createServer();
          s.on('error', () => resolve(false));
          s.listen({ port: 19_610 + i, host: '127.0.0.1', exclusive: true }, () => { s.unref(); resolve(true); });
        });
        if (taken) return i;
      }
      await new Promise(r => setTimeout(r, 250));
    }
  })();
}

/**
 * Startet den Server und wartet, bis er antwortet. restart() beendet ihn hart, wie bei einem Stromausfall, und startet ihn mit denselben Daten
 * unter derselben Adresse neu.
 * @param {{demo?: boolean, language?: string, setupCode?: string, https?: boolean}} [o] language: Sprache der Beispieldaten, sonst Deutsch; https: Büro und Anlage verschlüsselt, anfangs also ohne Zertifikat
 * @returns {Promise<{url: string, officeUrl: string, plantUrl: string, data: string, output: () => string, password: () => string|null, restart: () => Promise<void>, stop: () => Promise<void>}>}
 */
export async function startServer(o = {}) {
  const own = await takePlace();
  const dll = serverDll();
  const port = await freePort(own);
  const url = 'http://127.0.0.1:' + port;
  // Seiten sind nur durch ihre Ports getrennt; zwei gleiche wären keine
  const others = new Set([port]);
  while (others.size < 3) others.add(await freePort(own));
  const [, officeUrl, plantUrl] = [...others].map(p => (o.https ? 'https' : 'http') + '://127.0.0.1:' + p);
  const data = mkdtempSync(join(tmpdir(), 'windfang-e2e-'));
  let text = '';
  let child, ended;
  const kill = async () => {
    if (child.exitCode === null) child.kill('SIGKILL');
    await ended;
  };
  const stop = async () => {
    await kill();
    rmSync(data, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  };
  const start = async () => {
    child = spawn('dotnet', [dll, '--urls', url, '--office-urls', officeUrl, '--plant-urls', plantUrl, '--data', join(data, 'data'), ...(o.demo ? ['--demo', '--language', o.language ?? 'de'] : [])], {
      cwd: dirname(dll), env: { ...process.env, DOTNET_gcServer: '0', ...(o.setupCode ? { WINDFANG_SETUP_CODE: o.setupCode } : {}) }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
    });
    child.stdout.on('data', (d) => { text += d; });
    child.stderr.on('data', (d) => { text += d; });
    ended = new Promise(resolve => child.on('exit', resolve));
    for (let i = 0; ; i++) {
      if (child.exitCode !== null || i > 300) { await stop(); throw new Error('Der Server startet nicht:\n' + text); }
      try { if ((await fetch(url + '/api/v1/info')).ok) break; } catch { /* noch nicht bereit */ }
      await new Promise(r => setTimeout(r, 200));
    }
  };
  await start();
  return { url, officeUrl, plantUrl, data: join(data, 'data'), stop, restart: async () => { await kill(); await start(); }, output: () => text, password: () => /^[^\n]*[:：]\s*(windfang-demo-\S+)$/m.exec(text)?.[1] ?? null };
}

/**
 * Führt einen Befehl des Programms aus, so wie auf einem anderen Rechner.
 * @param {string[]} args
 * @param {Record<string, string>} [env] zusätzliche Umgebung
 * @returns {Promise<{code: number, output: string}>} Ausgabe und Fehlerausgabe zusammen
 */
export function runCommand(args, env = {}) {
  return new Promise((resolve, reject) => {
    let output = '';
    const child = spawn('dotnet', [serverDll(), ...args], { env: { ...process.env, ...env }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true });
    child.stdout.on('data', (d) => { output += d; });
    child.stderr.on('data', (d) => { output += d; });
    child.on('error', reject);
    child.on('close', (code) => resolve({ code, output }));
  });
}

/**
 * Angemeldeter Aufrufer der API an einer Seite.
 * @param {string} base Adresse der Seite
 * @returns {Promise<(path: string, method?: string, body?: object) => Promise<any>>}
 */
export async function callAs(base, userName, password) {
  const send = (path, method, body, cookie) => fetch(base + '/api/v1' + path, { method, headers: { 'X-Windfang': '1', 'Content-Type': 'application/json', ...(cookie ? { Cookie: cookie } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const answer = await send('/session', 'POST', { userName, password });
  if (!answer.ok) throw new Error(`Anmeldung ${userName}: ${answer.status} ${await answer.text()}`);
  const cookie = answer.headers.getSetCookie().map(c => c.split(';')[0]).join('; ');
  return async (path, method = 'GET', body = undefined) => {
    const r = await send(path, method, body, cookie);
    const text = await r.text();
    if (!r.ok) throw new Error(`${method} ${path}: ${r.status} ${text}`);
    return text ? JSON.parse(text) : null;
  };
}

/** Wartet, bis fn etwas liefert; feste Zeiten hingen vom Tempo des Rechners ab. */
export async function until(what, fn, seconds = 60) {
  for (const end = Date.now() + seconds * 1000; ;) {
    const found = await fn();
    if (found) return found;
    if (Date.now() > end) throw new Error('Vergeblich gewartet: ' + what);
    await new Promise(r => setTimeout(r, 250));
  }
}

/**
 * Legt eine Strecke vom Büro in die Anlage an, mit Rechten für die mitgelieferten Rollen, und wartet, bis ein Scanner bereit ist.
 * @param {(path: string, method?: string, body?: object) => Promise<any>} admin Verwalter in der Verwaltung
 * @param {{name: string, scanner?: object}} o scanner: Angaben für POST /scanners; ohne sie der nachgestellte der Demo
 * @returns {Promise<Record<string, string>>} Kennungen der mitgelieferten Rollen
 */
export async function prepareRoute(admin, { name, scanner }) {
  const roles = Object.fromEntries((await admin('/roles?limit=200')).items.filter(r => r.builtIn).map(r => [r.builtIn, r.id]));
  const required = async () => (await admin('/scanners')).items.filter(s => s.enabled && s.required);
  // Ohne bereiten Pflicht-Scanner nimmt der Server keine Strecke in Betrieb
  if (scanner || !(await required()).length) await admin('/scanners', 'POST', scanner ?? { name: 'Demo-Scanner', kind: 'demo', required: true, enabled: true });
  await until('Scanner bereit', async () => (await required()).every(s => s.ready), 300);
  await admin('/routes', 'POST', {
    name, from: 'office', approval: 'always', state: 'active',
    roles: [{ roleId: roles.sender, rights: ['send'] }, { roleId: roles.collector, rights: ['collect'] }, { roleId: roles.approver, rights: ['approve'] }],
  });
  return roles;
}

/** Fehlen dem Server die fachlichen Module noch, gibt es nichts zu prüfen; mit WINDFANG_E2E=required ist das ein Fehler. */
export async function hasModules(server) {
  const there = (await fetch(server.officeUrl + '/api/v1/routes/mine')).status !== 404;
  if (!there && process.env.WINDFANG_E2E === 'required') throw new Error('Diesem Server fehlen die Strecken.');
  return there;
}

/** Grund, warum die Browsertests hier nicht laufen können, oder false. Mit WINDFANG_E2E=required ist das ein Fehler. */
export async function missing() {
  const reason = !await loadPlaywright() ? 'playwright-core fehlt: „npm ci“ in tests/e2e' : !findBrowser() ? 'kein Chrome, Edge oder Chromium installiert' : false;
  if (reason && process.env.WINDFANG_E2E === 'required') throw new Error(reason);
  return reason;
}

/**
 * Öffnet den installierten Browser ohne Fenster. Jede Seite hat eigene Cookies und sammelt Fehler.
 * @param {string} url Adresse, die page() ohne eigene Angabe öffnet
 */
export async function openBrowser(url, args = []) {
  const chromium = await loadPlaywright();
  // Ohne Grafikkarte: Teilen sich viele Browser eine, bleiben sekundenlang die Bilder aus, und Playwright wartet vergeblich, dass ein Knopf stillsteht.
  const browser = await chromium.launch({ executablePath: findBrowser(), headless: true, args: ['--disable-gpu', ...args] });
  const pages = [];
  return {
    /** Schließt den Browser. Mit WINDFANG_E2E_SHOTS=<Ordner> vorher ein Bild vom letzten Stand jeder Seite. */
    async close() {
      const shots = process.env.WINDFANG_E2E_SHOTS;
      if (shots) for (const [i, p] of pages.entries()) await p.screenshot({ path: join(shots, `${new URL(url).port}-${i}.png`) }).catch(() => {});
      await browser.close();
    },
    /** Neue Seite in eigener Sitzung. page.assertClean(erlaubt) prüft auf Skriptfehler und unerwartete HTTP-Fehler. */
    async page({ locale = 'de-DE', width = 1360, height = 860, path = '', colorScheme = 'light', touch = false, scale = 1, at = url, timezone } = {}) {
      const context = await browser.newContext({ locale, timezoneId: timezone, colorScheme, reducedMotion: 'reduce', viewport: { width, height }, deviceScaleFactor: scale, hasTouch: touch, isMobile: touch });
      const page = await context.newPage();
      pages.push(page);
      page.setDefaultTimeout(15_000);
      const problems = [];
      const statuses = [];
      const pending = new Map(); // offene oder gescheiterte Anfragen
      page.on('request', r => pending.set(r, 'offen ' + r.url()));
      page.on('requestfinished', r => pending.delete(r));
      page.on('requestfailed', r => pending.set(r, `gescheitert ${r.failure()?.errorText} ${r.url()}`));
      page.on('pageerror', e => problems.push(e.stack || String(e)));
      // „Failed to load resource“ steht schon unter den HTTP-Fehlern
      page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) problems.push(m.text()); });
      page.on('response', r => { if (r.status() >= 400) statuses.push([r.status(), r.url()]); });
      // waitForFunction braucht eval und scheitert an der strengen CSP; „networkidle“ kommt wegen des Ereignisstroms nie
      page.settled = async () => {
        for (let calm = 0, i = 0; calm < 3; i++) {
          if (i > 150) throw new Error('Die Seite wird nicht fertig: ' + page.url());
          await page.waitForTimeout(100);
          calm = await page.evaluate(() => !!document.querySelector('.page h1') && !document.querySelector('.page [aria-busy=true], .page .spinner')) ? calm + 1 : 0;
        }
      };
      page.report = () => [...problems, ...pending.values(), ...statuses.map(x => x.join(' '))].join('\n');
      page.assertClean = (allowed = []) => {
        const bad = [...problems, ...statuses.filter(([s]) => !allowed.includes(s)).map(x => x.join(' '))];
        if (bad.length) throw new Error('Fehler im Browser:\n' + bad.join('\n'));
      };
      await page.goto(at + '/' + path);
      return page;
    },
    /** Anmeldeformular ausfüllen und absenden. */
    async signIn(page, userName, password) {
      try { await page.fill('[name=userName]', userName, { timeout: 30_000 }); } catch (e) {
        throw new Error(`Keine Anmeldeseite unter ${page.url()}\n${page.report()}\nInhalt: ${(await page.locator('body').innerHTML()).slice(0, 600)}`, { cause: e });
      }
      await page.fill('[name=password]', password);
      await page.locator('form button[type=submit]').click();
    },
    /** Über das Benutzermenü abmelden. */
    async signOut(page) {
      await page.locator('.user-button').click();
      await page.getByRole('menuitem').last().click();
      await page.locator('[name=userName]').waitFor();
    },
  };
}
