// SPDX-License-Identifier: MIT
// Hochladen einer Datei in Stücken, das Unterbrechungen übersteht: Fehlt die Verbindung oder startet der Server neu, wartet es und fragt dann, wo es weitergeht. Den Stand kennt immer nur
// der Server. Netz, Prüfsumme und Warten kommen von außen, damit sich das ohne Browser testen lässt (tests/ui/send-upload.test.mjs).

import { ApiError, api, upload } from '../api.js';

/** Größe eines Stücks. */
export const CHUNK = 16 * 1024 * 1024;
const SMALLEST = 1024 * 1024;
/** So oft darf dasselbe Stück beschädigt ankommen oder die Stelle nicht passen, bevor es ein Fehler ist. */
const TRIES = 4;
/** Vorübergehendes: keine Verbindung, Server startet neu oder ist überlastet. */
const TRANSIENT = new Set([0, 408, 425, 429, 502, 503, 504]);

/** SHA-256 als Hexadezimaltext. */
export async function sha256(buffer) {
  return [...new Uint8Array(await crypto.subtle.digest('SHA-256', buffer))].map(b => b.toString(16).padStart(2, '0')).join('');
}

/** Wartezeit vor dem nächsten Versuch: 1 s, 2 s, 4 s … höchstens 20 s. */
export const waitFor = (attempt) => Math.min(20_000, 1000 * 2 ** attempt);

/** Wartet; endet früher, wenn die Verbindung zurückkommt, und wirft beim Abbruch. */
export function pause(ms, signal) {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) { reject(new DOMException('aborted', 'AbortError')); return; }
    const end = (fn) => () => { clearTimeout(timer); signal?.removeEventListener('abort', stop); globalThis.removeEventListener?.('online', go); fn(); };
    const go = end(resolve);
    const stop = end(() => reject(new DOMException('aborted', 'AbortError')));
    const timer = setTimeout(go, ms);
    signal?.addEventListener('abort', stop, { once: true });
    globalThis.addEventListener?.('online', go, { once: true });
  });
}

/** Der Weg über die API. */
export const apiTransport = (path) => ({
  status: (signal) => api.get(path, { signal, background: true }),
  send: (offset, body, hash, onProgress, signal) => upload(path, new Blob([body], { type: 'application/octet-stream' }), { method: 'PATCH', query: { offset }, headers: { 'X-Content-SHA256': hash }, onProgress, signal }),
});

/**
 * Lädt eine Datei hoch, ab der Stelle, die der Server kennt.
 * @param {{file: Blob & {name?: string}, transport: {status: (signal?: AbortSignal) => Promise<{received: number}>, send: (offset: number, body: ArrayBuffer, hash: string, onProgress: (sent: number) => void, signal?: AbortSignal) => Promise<{received: number}>},
 *   from?: number, onProgress?: (received: number) => void, onWaiting?: (waiting: boolean) => void, signal?: AbortSignal, chunk?: number, hash?: typeof sha256, wait?: typeof pause}} o
 *   from: was nach Auskunft des Servers schon da ist; ohne Angabe fragt es ihn. Der angezeigte Fortschritt taugt dafür nicht: Er zählt auch, was nur unterwegs war. onWaiting: die Verbindung fehlt bzw. ist zurück
 */
export async function uploadFile(o) {
  const { file, transport, signal } = o;
  const hash = o.hash || sha256;
  const wait = o.wait || pause;
  let chunk = o.chunk || CHUNK;
  let offset = 0;
  let failures = 0; // hintereinander, ohne dass etwas weiterging
  let outages = 0;
  const report = (n) => o.onProgress?.(Math.min(file.size, n));

  /** Wartet auf den Server und übernimmt seinen Stand. */
  async function recover() {
    o.onWaiting?.(true);
    for (;;) {
      await wait(waitFor(outages++), signal);
      try {
        offset = (await transport.status(signal)).received;
        o.onWaiting?.(false);
        report(offset);
        return;
      } catch (e) {
        if (!isTransient(e)) { o.onWaiting?.(false); throw e; }
      }
    }
  }

  if (o.from != null) offset = o.from;
  else {
    try { offset = (await transport.status(signal)).received; } catch (e) { if (!isTransient(e)) throw e; await recover(); }
  }
  report(offset);
  while (offset < file.size) {
    signal?.throwIfAborted();
    const start = offset;
    let body;
    try { body = await file.slice(start, start + chunk).arrayBuffer(); } catch (e) { throw changedFile(file, e); }
    if (body.byteLength !== Math.min(chunk, file.size - start)) throw changedFile(file);
    const sum = await hash(body);
    try {
      const answer = await transport.send(start, body, sum, (n) => report(start + n), signal);
      offset = answer.received;
      if (offset > start) { failures = 0; outages = 0; } else if (++failures >= TRIES) throw ApiError.ui('unexpected');
      report(offset);
    } catch (e) {
      if (e?.key === 'vault.offsetMismatch' && Number.isFinite(Number(e.args?.expected)) && ++failures < TRIES) { offset = Number(e.args.expected); report(offset); continue; }
      if (e?.key === 'vault.chunkCorrupt' && ++failures < TRIES) { report(start); continue; }
      if (e?.status === 413 && e.key !== 'vault.tooMuch' && chunk > SMALLEST) { chunk = Math.max(SMALLEST, chunk >> 1); continue; }
      if (!isTransient(e)) throw e;
      await recover();
    }
  }
}

const isTransient = (e) => e instanceof ApiError && TRANSIENT.has(e.status) && e.code !== 'WFG-1900';

/** Die Datei auf dem Rechner ist weg oder eine andere geworden. */
const changedFile = (file, cause) => Object.assign(ApiError.ui('fileChanged', { name: file.name || '' }), { cause });

// ---------- Angefangenes wiederfinden ----------

const MEMORY = 'windfang.uploads';

/** Merkt sich zu einem Entwurf, welche Dateien es waren: Größe und Zeitstempel sagen später, ob dieselbe Datei gewählt wurde. Ohne Speicher des Browsers bleibt der Vergleich von Name und Größe. */
export function rememberFiles(id, files) {
  try {
    const all = JSON.parse(localStorage.getItem(MEMORY) || '{}');
    all[id] = files.map(f => ({ name: f.name, size: f.size, modified: f.lastModified }));
    const keep = Object.entries(all).slice(-20);
    localStorage.setItem(MEMORY, JSON.stringify(Object.fromEntries(keep)));
  } catch { /* gesperrter Speicher: Fortsetzen geht trotzdem */ }
}

/** Vergisst einen Entwurf. */
export function forgetFiles(id) {
  try {
    const all = JSON.parse(localStorage.getItem(MEMORY) || '{}');
    delete all[id];
    localStorage.setItem(MEMORY, JSON.stringify(all));
  } catch { /* nichts gemerkt */ }
}

/** Gemerkte Angaben zu einem Entwurf. */
export function rememberedFiles(id) {
  try { return JSON.parse(localStorage.getItem(MEMORY) || '{}')[id] || []; } catch { return []; }
}

/**
 * Ordnet neu gewählte Dateien den angefangenen zu.
 * @param {Array<{position: number, name: string, size: number, received?: number, sha256?: string|null}>} expected Dateien des Entwurfs
 * @param {File[]} chosen
 * @param {Array<{name: string, size: number, modified: number}>} [memory]
 * @returns {{matches: Map<number, File>, missing: object[], different: File[]}} different: gleicher Name, aber andere Größe oder seither geändert
 */
export function matchFiles(expected, chosen, memory = []) {
  const matches = new Map();
  const different = [];
  const open = expected.filter(f => !f.sha256);
  for (const file of chosen) {
    const want = open.find(f => f.name === file.name && !matches.has(f.position));
    if (!want) continue;
    const known = memory.find(m => m.name === want.name && m.size === want.size);
    if (want.size !== file.size || ((want.received ?? 0) > 0 && known && known.modified !== file.lastModified)) different.push(file);
    else matches.set(want.position, file);
  }
  return { matches, missing: open.filter(f => !matches.has(f.position)), different };
}
