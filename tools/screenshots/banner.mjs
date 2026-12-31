// SPDX-License-Identifier: MIT
// Rendert banner.html: docs/assets/banner.png (2560×840) und auf Wunsch das Vorschaubild für GitHub (1280×640).
//   node tools/screenshots/banner.mjs [<ordner für social-preview.png>]

import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { dirname, extname, join, normalize, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { findBrowser, loadPlaywright } from '../../tests/e2e/support.mjs';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '../..');
const KINDS = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };

// Module lädt ein Browser nicht aus Dateien; ein kleiner Server nur für diesen Rechner genügt
const server = createServer(async (request, response) => {
  const path = normalize(join(ROOT, decodeURIComponent(new URL(request.url, 'http://127.0.0.1').pathname)));
  try {
    if (!path.startsWith(ROOT + sep) || !KINDS[extname(path)]) throw new Error('fremd');
    response.writeHead(200, { 'Content-Type': KINDS[extname(path)] }).end(await readFile(path));
  } catch { response.writeHead(404).end(); }
});
await new Promise(done => server.listen(0, '127.0.0.1', done));

const chromium = await loadPlaywright();
const browser = await chromium.launch({ executablePath: findBrowser(), headless: true });
const social = process.argv[2];
try {
  for (const [tall, scale, path] of [[false, 2, join(ROOT, 'docs/assets/banner.png')], ...(social ? [[true, 1, join(resolve(social), 'social-preview.png')]] : [])]) {
    const page = await browser.newPage({ viewport: { width: 1280, height: 640 }, deviceScaleFactor: scale, reducedMotion: 'reduce', colorScheme: 'light' });
    await page.goto(`http://127.0.0.1:${server.address().port}/tools/screenshots/banner.html`);
    await page.locator('body[data-ready]').waitFor();
    if (tall) await page.evaluate(() => document.querySelector('.banner').classList.add('tall'));
    await page.locator('.banner').screenshot({ path });
    console.log(path);
  }
} finally {
  await browser.close();
  server.close();
}
