// SPDX-License-Identifier: MIT
// Zugriff auf die Web-API (ARCHITEKTUR.md Abschnitt 4, Formen in docs/api-foundation.md).
//
//   const page = await api.get('/users', { query: { q, limit: 100 }, signal });
//   await api.put('/users/' + seg(id), body, { version: user.version });   → If-Match
//
// Jede Anfrage trägt X-Windfang: 1 (Schutz gegen untergeschobene Anfragen) und die Sprache. Läuft die Sitzung ab (401),
// fragt session.js die Anmeldung in einem Dialog über der Seite ab; danach läuft die Anfrage noch einmal. So geht in
// offenen Formularen nichts verloren.

import { getLanguage } from './i18n.js';
import { qs } from './util.js';

/** Wurzel der API. */
export const API = '/api/v1';

/** Fehler der Oberfläche (WFG-1900 bis WFG-1919) mit Sprachschlüssel. */
export const UI_ERRORS = {
  unexpected: { code: 'WFG-1900', key: 'ui.err.unexpected' },
  pageScript: { code: 'WFG-1901', key: 'ui.err.pageScript' },
  offline: { code: 'WFG-1902', key: 'ui.err.offline' },
  badResponse: { code: 'WFG-1903', key: 'ui.err.badResponse' },
  timeout: { code: 'WFG-1904', key: 'ui.err.timeout' },
  notFound: { code: 'WFG-1905', key: 'ui.err.notFound' },
  language: { code: 'WFG-1906', key: 'ui.err.language' },
  clipboard: { code: 'WFG-1907', key: 'ui.err.clipboard' },
  input: { code: 'WFG-1908', key: 'ui.form.errRequired' },
  fileType: { code: 'WFG-1909', key: 'ui.err.fileType' },
  fileSize: { code: 'WFG-1910', key: 'ui.err.fileSize' },
  signedOut: { code: 'WFG-1911', key: 'ui.err.signedOut' },
  fileChanged: { code: 'WFG-1912', key: 'send.error.changed' },
};

/** Fehler einer Anfrage oder der Oberfläche. Anzeige immer über errorText(err) aus dem Kit (Text plus Code). */
export class ApiError extends Error {
  /**
   * @param {{code?: string, key?: string, args?: object, fields?: object, message?: string, status?: number, retryAfter?: number}} data
   */
  constructor(data = {}) {
    super(data.message || data.key || 'error');
    this.name = 'ApiError';
    /** Fehlercode, z. B. „WFG-2003“. */
    this.code = data.code || UI_ERRORS.unexpected.code;
    /** Sprachschlüssel, z. B. „common.notFound“. */
    this.key = data.key || null;
    /** Werte für den Schlüssel. */
    this.args = data.args || null;
    /** Fehler je Feld: { „admin.password“: [{ key, args }] } – form.setErrors() zeigt sie an. */
    this.fields = data.fields || null;
    /** HTTP-Status (0 bei Netzfehlern). */
    this.status = data.status ?? 0;
    /** Sekunden bis zum nächsten Versuch (429, 503), falls genannt. */
    this.retryAfter = data.retryAfter ?? null;
  }

  /** Fehler der Oberfläche aus UI_ERRORS. */
  static ui(name, args) {
    const e = UI_ERRORS[name] || UI_ERRORS.unexpected;
    return new ApiError({ code: e.code, key: e.key, args });
  }

  /** Jemand anderes hat den Datensatz inzwischen geändert (veraltete Fassung). */
  get isConflict() { return this.key === 'common.changed'; }
}

/** Ist das ein Abbruch (AbortController), der still bleiben soll? */
export function isAbort(e) {
  return e?.name === 'AbortError' || (typeof DOMException !== 'undefined' && e instanceof DOMException && e.code === 20);
}

let onSignedOut = null;
let onBlocked = null;
let reLogin = null;

/**
 * Meldet an, was bei abgelaufener Sitzung geschieht. Die Funktion liefert true, wenn wieder angemeldet ist (die Anfrage
 * wird dann wiederholt). Gleichzeitige Anfragen warten auf dieselbe Anmeldung.
 * @param {(() => Promise<boolean>)|null} fn
 */
export function setSignedOutHandler(fn) {
  onSignedOut = fn;
}

/**
 * Meldet an, was geschieht, wenn der Server erst etwas anderes verlangt: 'password' (Kennwort ändern) oder 'setup'
 * (Einrichtung). Die Anfrage selbst scheitert trotzdem mit ihrem Fehler.
 * @param {((what: 'password'|'setup') => void)|null} fn
 */
export function setBlockedHandler(fn) {
  onBlocked = fn;
}

function noteBlocked(err) {
  if (err.key === 'security.passwordChangeRequired') onBlocked?.('password');
  else if (err.key === 'common.setupRequired') onBlocked?.('setup');
}

function signInAgain() {
  reLogin ??= Promise.resolve(onSignedOut()).finally(() => { reLogin = null; });
  return reLogin;
}

function headersFor(opts, accept) {
  const headers = { 'X-Windfang': '1', 'Accept-Language': getLanguage(), Accept: accept, ...(opts.headers || {}) };
  if (opts.version != null) headers['If-Match'] = '"' + opts.version + '"';
  if (opts.idempotencyKey) headers['Idempotency-Key'] = opts.idempotencyKey;
  if (opts.background) headers['X-Windfang-Background'] = '1';
  return headers;
}

/** Adresse zu einem Pfad der API: „/users“ → „/api/v1/users“; mit query angehängt. */
export function apiUrl(path, query) {
  const base = path.startsWith('/api/') || path.startsWith('/health') ? path : API + path;
  return base + (query ? qs(query) : '');
}

async function send(method, path, body, opts, accept) {
  const init = { method, headers: headersFor(opts, accept), credentials: 'same-origin', cache: 'no-store', signal: opts.signal, keepalive: opts.keepalive === true };
  if (body instanceof Blob || body instanceof FormData || body instanceof ArrayBuffer) init.body = body;
  else if (body !== undefined) {
    init.headers['Content-Type'] = 'application/json';
    init.body = JSON.stringify(body);
  }
  const timeout = opts.timeoutMs ? AbortSignal.timeout(opts.timeoutMs) : null;
  if (timeout) init.signal = opts.signal ? AbortSignal.any([opts.signal, timeout]) : timeout;
  let r;
  try {
    r = await fetch(apiUrl(path, opts.query), init);
  } catch (e) {
    if (timeout?.aborted && !opts.signal?.aborted) throw ApiError.ui('timeout');
    if (opts.signal?.aborted || isAbort(e)) throw e;
    throw ApiError.ui('offline');
  }
  if (r.ok) return r;
  const err = errorFrom(r.status, await r.text().catch(() => ''), r.headers.get('Retry-After'));
  if (r.status === 401 && opts.reLogin !== false && onSignedOut && await signInAgain()) {
    opts.signal?.throwIfAborted();
    return send(method, path, body, { ...opts, reLogin: false }, accept);
  }
  noteBlocked(err);
  throw err;
}

function errorFrom(status, text, retryAfter) {
  let data = null;
  try { data = JSON.parse(text); } catch { /* keine JSON-Antwort */ }
  const e = data?.error;
  const wait = Number(retryAfter) > 0 ? Number(retryAfter) : null;
  if (e && typeof e.code === 'string') return new ApiError({ ...e, status, retryAfter: wait });
  if (status === 401) return new ApiError({ ...UI_ERRORS.signedOut, status });
  if (status === 404) return new ApiError({ ...UI_ERRORS.notFound, status });
  return new ApiError({ ...UI_ERRORS.badResponse, status, args: { status }, retryAfter: wait });
}

async function json(method, path, body, opts = {}) {
  const r = await send(method, path, body, opts, 'application/json');
  if (r.status === 204) return null;
  const text = await r.text();
  if (!text) return null;
  try {
    return JSON.parse(text);
  } catch {
    throw new ApiError({ ...UI_ERRORS.badResponse, status: r.status, args: { status: r.status } });
  }
}

const deletes = new Set();

function tracked(request) {
  const done = request.then(() => {}, () => {}).finally(() => deletes.delete(done));
  deletes.add(done);
  return request;
}

/**
 * Laufende eigene Löschungen: null oder ein Versprechen, das nach ihnen erfüllt ist. Das Live-Ereignis dazu kommt oft vor der
 * Antwort; live.js hält es so lange zurück, damit die offene Seite nicht nachlädt, was es nicht mehr gibt.
 * @returns {Promise<unknown>|null}
 */
export function pendingDeletes() {
  return deletes.size ? Promise.all(deletes) : null;
}

/**
 * Die API. opts: { query, signal, version (→ If-Match), idempotencyKey, headers, timeoutMs, reLogin: false,
 * background: true (zählt nicht als Tätigkeit: die Leerlaufzeit der Sitzung läuft weiter),
 * keepalive: true (läuft weiter, wenn die Seite neu lädt oder schließt; nur für kleine Inhalte) }.
 * Antwort: JSON oder null (204). Fehler: ApiError; Abbruch: AbortError (isAbort).
 */
export const api = {
  /** Lesen. */
  get: (path, opts) => json('GET', path, undefined, opts),
  /** Anlegen, Aktion auslösen. */
  post: (path, body, opts) => json('POST', path, body, opts),
  /** Ersetzen; Fassung in opts.version. */
  put: (path, body, opts) => json('PUT', path, body, opts),
  /** Teile ändern; Fassung in opts.version. */
  patch: (path, body, opts) => json('PATCH', path, body, opts),
  /** Löschen; Fassung in opts.version. */
  del: (path, opts) => tracked(json('DELETE', path, undefined, opts)),
  /** Alle Einträge einer Liste, Seite für Seite; für Auswahlfelder, in denen keiner fehlen darf. */
  async all(path, opts = {}) {
    const items = [];
    let cursor;
    do {
      const page = await json('GET', path, undefined, { ...opts, query: { ...opts.query, limit: 500, cursor } });
      items.push(...page.items);
      cursor = page.next;
    } while (cursor);
    return items;
  },
  /** Binärdaten lesen (Vorschaubilder); mit opts.body als POST. */
  blob: async (path, opts = {}) => (await send(opts.body === undefined ? 'GET' : 'POST', path, opts.body, opts, '*/*')).blob(),
};

/**
 * Lädt eine oder mehrere Dateien hoch (mit Fortschritt, abbrechbar).
 * @param {string} path
 * @param {Blob|FormData} data
 * @param {{method?: string, onProgress?: (sent: number, total: number) => void, signal?: AbortSignal, version?: string|number,
 *   headers?: Record<string, string>, query?: object, idempotencyKey?: string, reLogin?: boolean}} [opts]
 * @returns {Promise<any>} JSON der Antwort
 */
export function upload(path, data, opts = {}) {
  return new Promise((resolve, reject) => {
    if (opts.signal?.aborted) { reject(new DOMException('aborted', 'AbortError')); return; }
    const x = new XMLHttpRequest();
    x.open(opts.method || 'POST', apiUrl(path, opts.query));
    for (const [k, v] of Object.entries(headersFor(opts, 'application/json'))) x.setRequestHeader(k, v);
    if (opts.onProgress) x.upload.addEventListener('progress', (e) => { if (e.lengthComputable) opts.onProgress(e.loaded, e.total); });
    const abort = () => x.abort();
    opts.signal?.addEventListener('abort', abort, { once: true });
    const done = () => opts.signal?.removeEventListener('abort', abort);
    x.onabort = () => { done(); reject(new DOMException('aborted', 'AbortError')); };
    x.onerror = () => { done(); reject(ApiError.ui('offline')); };
    x.onload = async () => {
      done();
      if (x.status >= 200 && x.status < 300) {
        try { resolve(x.responseText ? JSON.parse(x.responseText) : null); } catch { reject(new ApiError({ ...UI_ERRORS.badResponse, status: x.status, args: { status: x.status } })); }
        return;
      }
      if (x.status === 401 && opts.reLogin !== false && onSignedOut && await signInAgain()) {
        upload(path, data, { ...opts, reLogin: false }).then(resolve, reject);
        return;
      }
      reject(errorFrom(x.status, x.responseText, x.getResponseHeader('Retry-After')));
    };
    x.send(data);
  });
}

/**
 * Lädt eine Datei herunter und bietet sie zum Speichern an.
 * @param {string} path
 * @param {{method?: string, body?: unknown, query?: object, filename?: string, signal?: AbortSignal}} [opts] filename: sonst der Name aus der Antwort
 * @returns {Promise<string>} Dateiname
 */
export async function download(path, opts = {}) {
  const r = await send(opts.method || 'GET', path, opts.body, opts, '*/*');
  const m = /filename\*=UTF-8''([^;]+)|filename="?([^";]+)"?/i.exec(r.headers.get('Content-Disposition') || '');
  const name = opts.filename || (m ? (m[1] ? decodeURIComponent(m[1]) : m[2]) : 'download');
  saveBlob(await r.blob(), name);
  return name;
}

/**
 * Bietet einen Blob zum Speichern an (über einen kurzlebigen Link).
 * @param {Blob} blob
 * @param {string} name
 */
export function saveBlob(blob, name) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.rel = 'noopener';
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 10_000);
}
