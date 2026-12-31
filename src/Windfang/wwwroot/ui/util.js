// SPDX-License-Identifier: MIT
// Reine Hilfsfunktionen ohne DOM (mit node --test geprüft). kit.js gibt sie weiter.

// ---------- CSV (UTF-8 mit BOM, Komma, jedes Feld in Anführungszeichen, Formelschutz) ----------

const NUMBER_TEXT = /^[+-]?(\d+([.,]\d*)?|[.,]\d+)([eE][+-]?\d+)?$/;

/**
 * Ein CSV-Feld. Texte, die mit = + - @ Tab oder CR beginnen, bekommen ein ' davor (Formelschutz), außer es sind Zahlen.
 * Zahlen invariant mit Punkt, Datum als ISO 8601 (UTC).
 * @param {unknown} value
 * @returns {string} immer in Anführungszeichen
 */
export function csvCell(value) {
  let s;
  if (value == null) s = '';
  else if (typeof value === 'number') s = Number.isFinite(value) ? String(value) : Number.isNaN(value) ? 'NaN' : value > 0 ? 'Infinity' : '-Infinity';
  else if (typeof value === 'boolean') s = value ? 'true' : 'false';
  else if (value instanceof Date) s = Number.isNaN(value.getTime()) ? '' : value.toISOString();
  else s = String(value);
  if (/^[=+\-@\t\r]/.test(s) && !NUMBER_TEXT.test(s)) s = "'" + s;
  return '"' + s.replace(/"/g, '""') + '"';
}

/**
 * Ganze CSV-Datei mit BOM und CRLF.
 * @param {unknown[]} header
 * @param {unknown[][]} rows
 */
export function toCsv(header, rows) {
  const lines = [header.map(csvCell).join(',')];
  for (const r of rows) lines.push(r.map(csvCell).join(','));
  return '\ufeff' + lines.join('\r\n') + '\r\n';
}

// ---------- Zahleneingabe ----------

/** Sprachen, in denen das Komma Dezimaltrennzeichen ist (Eingabe mit Komma erlaubt). */
export const COMMA_DECIMAL = new Set(['de', 'es', 'fr']);

/**
 * Liest eine Zahl aus einer Eingabe. Punkt geht immer; in Sprachen mit Dezimalkomma auch Komma.
 * Tausendertrennung wird nicht akzeptiert: „15.000“ ist in deutscher Oberfläche mehrdeutig und wird abgelehnt.
 * @param {string} text
 * @param {string} lang
 * @returns {{ok: true, value: number} | {ok: false, error: string}} error ist ein Sprachschlüssel
 */
export function parseNumber(text, lang = 'en') {
  const s = String(text ?? '').trim().replace(/−/g, '-');
  if (!s) return { ok: false, error: 'ui.form.errRequired' };
  const comma = COMMA_DECIMAL.has(String(lang).split('-')[0]);
  if (!/^[+-]?(\d+([.,]\d+)?|[.,]\d+)([eE][+-]?\d+)?$/.test(s)) return { ok: false, error: 'ui.form.errNumber' };
  if (s.includes(',')) {
    if (!comma) return { ok: false, error: 'ui.form.errNumber' };
  } else if (comma && /^[+-]?\d{1,3}\.\d{3}$/.test(s)) {
    return { ok: false, error: 'ui.form.errAmbiguous' };
  }
  const v = Number(s.replace(',', '.'));
  return Number.isFinite(v) ? { ok: true, value: v } : { ok: false, error: 'ui.form.errNumber' };
}

// ---------- Adressen ----------

/** Nur http- und https-Links. Gibt die Adresse zurück oder null. */
export function safeUrl(href) {
  try {
    const u = new URL(String(href));
    return u.protocol === 'http:' || u.protocol === 'https:' ? u.href : null;
  } catch {
    return null;
  }
}

/**
 * Baut die Abfrage einer Adresse. Leere Werte (null, undefined, '') fallen weg, Listen wiederholen den
 * Namen (a=1&a=2), Datumswerte werden zu ISO 8601.
 * @param {Record<string, unknown>} params
 * @returns {string} „?a=1&b=2“ oder „“
 */
export function qs(params) {
  const p = new URLSearchParams();
  for (const [k, v] of Object.entries(params || {})) {
    for (const x of Array.isArray(v) ? v : [v]) {
      if (x == null || x === '') continue;
      p.append(k, x instanceof Date ? x.toISOString() : String(x));
    }
  }
  const s = p.toString();
  return s ? '?' + s : '';
}

/** Teil eines Pfads kodieren: seg('a/b') → „a%2Fb“. */
export function seg(s) {
  return encodeURIComponent(String(s));
}

// ---------- Router ----------

/**
 * Zerlegt „#/bereich/teil?filter=x“ in Pfadteile und Abfrage.
 * @param {string} hash
 * @returns {{path: string, parts: string[], query: Record<string, string>}}
 */
export function parseHash(hash) {
  const raw = String(hash || '').replace(/^#/, '');
  const q = raw.indexOf('?');
  const path = q >= 0 ? raw.slice(0, q) : raw;
  const parts = path.split('/').filter(Boolean).map((p) => { try { return decodeURIComponent(p); } catch { return p; } });
  return { path: '/' + parts.map(seg).join('/'), parts, query: q >= 0 ? Object.fromEntries(new URLSearchParams(raw.slice(q + 1))) : {} };
}

/**
 * Passt ein Weg wie „/benutzer/:id“ zu den Pfadteilen? „:name“ nimmt einen Teil, „*name“ am Ende den ganzen Rest,
 * „:name?“ darf fehlen.
 * @param {string} route
 * @param {string[]} parts
 * @returns {Record<string, string>|null} die Werte oder null
 */
export function matchRoute(route, parts) {
  const want = route.split('/').filter(Boolean);
  const out = {};
  for (let i = 0; i < want.length; i++) {
    const w = want[i];
    if (w.startsWith('*')) { out[w.slice(1)] = parts.slice(i).join('/'); return out; }
    if (w.startsWith(':')) {
      const optional = w.endsWith('?');
      const name = w.slice(1, optional ? -1 : undefined);
      if (parts[i] === undefined) { if (optional) continue; return null; }
      out[name] = parts[i];
    } else if (parts[i] !== w) return null;
  }
  return parts.length > want.length ? null : out;
}

/** Wie genau ist ein Weg? Feste Teile zählen mehr als Platzhalter (für die Reihenfolge der Seiten). */
export function routeRank(route) {
  return route.split('/').filter(Boolean).reduce((a, p) => a * 4 + (p.startsWith('*') ? 1 : p.startsWith(':') ? 2 : 3), 0);
}

/**
 * Baut eine Adresse der Oberfläche: hashFor(['benutzer', id], { reiter: 'rollen' }).
 * @param {string|string[]} path fertiger Pfad oder Teile (werden kodiert)
 * @param {Record<string, unknown>} [query]
 */
export function hashFor(path, query) {
  const p = Array.isArray(path) ? '/' + path.map(seg).join('/') : path.startsWith('/') ? path : '/' + path;
  return '#' + p + qs(query || {});
}

// ---------- Zeitraum ----------

/** Feste Zeiträume des Zeitraumwählers in der Reihenfolge der Anzeige. */
export const PERIODS = ['today', 'yesterday', 'last24h', 'last7d', 'last30d', 'thisMonth', 'lastMonth', 'thisYear'];

/**
 * Grenzen eines festen Zeitraums in örtlicher Zeit. to ist der erste Augenblick danach (ausschließend) oder null (offen).
 * @param {string} id einer aus PERIODS
 * @param {Date} [now]
 * @returns {{from: Date, to: Date|null}|null}
 */
export function periodRange(id, now = new Date()) {
  const day = (d, offset = 0) => new Date(d.getFullYear(), d.getMonth(), d.getDate() + offset);
  switch (id) {
    case 'today': return { from: day(now), to: null };
    case 'yesterday': return { from: day(now, -1), to: day(now) };
    case 'last24h': return { from: new Date(now.getTime() - 86_400_000), to: null };
    case 'last7d': return { from: day(now, -6), to: null };
    case 'last30d': return { from: day(now, -29), to: null };
    case 'thisMonth': return { from: new Date(now.getFullYear(), now.getMonth(), 1), to: null };
    case 'lastMonth': return { from: new Date(now.getFullYear(), now.getMonth() - 1, 1), to: new Date(now.getFullYear(), now.getMonth(), 1) };
    case 'thisYear': return { from: new Date(now.getFullYear(), 0, 1), to: null };
    default: return null;
  }
}

/** Datum als „2026-12-23“ in örtlicher Zeit (Wert eines Datumsfelds). */
export function isoDay(d) {
  const p = (n) => String(n).padStart(2, '0');
  return d.getFullYear() + '-' + p(d.getMonth() + 1) + '-' + p(d.getDate());
}

/** „2026-12-23“ als örtlicher Tagesanfang, sonst null (auch bei unmöglichen Tagen wie dem 30. Februar). */
export function parseDay(s) {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(s || ''));
  if (!m) return null;
  const d = new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
  return d.getMonth() === Number(m[2]) - 1 && d.getDate() === Number(m[3]) ? d : null;
}

/**
 * Zeitraum aus der Adresse („last7d“ oder „2026-12-01..2026-12-23“, Tage einschließlich) in Grenzen für die API.
 * @param {string|null|undefined} value
 * @param {Date} [now]
 * @returns {{from: Date|null, to: Date|null}|null}
 */
export function resolvePeriod(value, now = new Date()) {
  if (!value) return null;
  const fixed = periodRange(value, now);
  if (fixed) return fixed;
  const [a, b] = String(value).split('..');
  const from = parseDay(a);
  const last = parseDay(b);
  if (!from && !last) return null;
  return { from, to: last ? new Date(last.getFullYear(), last.getMonth(), last.getDate() + 1) : null };
}

// ---------- Kennwort ----------

/**
 * Prüft ein Kennwort gegen die Regeln des Servers, damit man die Lücken schon beim Tippen sieht. Der Server prüft selbst.
 * @param {string} password
 * @param {{minLength?: number, requireMixedCase?: boolean, requireDigit?: boolean, requireSymbol?: boolean, forbidUserName?: boolean}} rules
 * @param {string} [userName]
 * @returns {Array<{rule: string, ok: boolean, args?: object}>}
 */
export function checkPassword(password, rules, userName = '') {
  const p = String(password || '');
  const r = rules || {};
  const out = [];
  if (r.minLength) out.push({ rule: 'minLength', ok: [...p].length >= r.minLength, args: { count: r.minLength } });
  if (r.requireMixedCase) out.push({ rule: 'mixedCase', ok: /\p{Lu}/u.test(p) && /\p{Ll}/u.test(p) });
  if (r.requireDigit) out.push({ rule: 'digit', ok: /\p{Nd}/u.test(p) });
  if (r.requireSymbol) out.push({ rule: 'symbol', ok: /[^\p{L}\p{Nd}\s]/u.test(p) });
  if (r.forbidUserName) out.push({ rule: 'userName', ok: p.length > 0 && (userName.trim().length < 3 || !fold(p).includes(fold(userName.trim()))) });
  return out;
}

// ---------- Suche und Sortierung ----------

/** Für den Textfilter vereinheitlichen (klein, ohne Akzente). */
export function fold(s) {
  return String(s ?? '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();
}

/**
 * Passt ein Text zu einer Suche? Alle Wörter der Suche müssen vorkommen (beliebige Reihenfolge).
 * @param {string} haystack
 * @param {string} query
 */
export function matchQuery(haystack, query) {
  const words = fold(query).split(/\s+/).filter(Boolean);
  if (!words.length) return true;
  const h = fold(haystack);
  return words.every(w => h.includes(w));
}

/**
 * Bewertung für die Befehlspalette: 0 = passt nicht, höher = besser (Wortanfang vor Teilwort).
 * @param {string} text
 * @param {string} query
 */
export function scoreMatch(text, query) {
  const q = fold(query).trim();
  if (!q) return 1;
  const h = fold(text);
  if (h === q) return 100;
  if (h.startsWith(q)) return 80;
  const idx = h.indexOf(q);
  if (idx > 0 && /[\s.\-_/:·(]/.test(h[idx - 1])) return 60;
  if (idx >= 0) return 40;
  return matchQuery(text, query) ? 20 : 0;
}

/**
 * Stelle des Titels, der am besten zur Eingabe passt; bei Gleichstand der erste, ohne Treffer 0.
 * @param {string[]} titles
 * @param {string} query
 */
export function bestMatch(titles, query) {
  const scores = titles.map(x => scoreMatch(x, query));
  return Math.max(0, scores.indexOf(Math.max(...scores)));
}

/**
 * Vergleich zweier Zellwerte: Zahlen numerisch, leere Werte ans Ende, Text mit natürlicher Sortierung.
 * @param {unknown} a
 * @param {unknown} b
 * @param {Intl.Collator} [collator]
 */
export function compareValues(a, b, collator) {
  const ea = a == null || a === '';
  const eb = b == null || b === '';
  if (ea || eb) return ea === eb ? 0 : ea ? 1 : -1;
  if (typeof a === 'number' && typeof b === 'number') return a - b;
  if (a instanceof Date && b instanceof Date) return a.getTime() - b.getTime();
  const c = collator || new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' });
  return c.compare(String(a), String(b));
}

/** Zahl aus API-Werten, sonst null. */
export function num(v) {
  if (typeof v === 'number') return Number.isFinite(v) ? v : null;
  if (typeof v === 'string' && v.trim() !== '') {
    const n = Number(v);
    return Number.isFinite(n) ? n : null;
  }
  return null;
}

/** Wert begrenzen. */
export function clamp(v, min, max) {
  return Math.min(max, Math.max(min, v));
}

/** true für Feldbeschreibungen geheimer Werte (secret: true oder Typ „password“). */
export function isSecretField(f) {
  return !!f && (f.secret === true || f.type === 'password');
}

/**
 * Ruft fn höchstens einmal je wait ms auf (letzter Aufruf gewinnt).
 * @template {(...a: any[]) => void} F
 * @param {F} fn
 * @param {number} wait
 * @returns {F & {cancel: () => void}}
 */
export function debounce(fn, wait) {
  let h = null;
  const d = (...a) => { clearTimeout(h); h = setTimeout(() => fn(...a), wait); };
  d.cancel = () => clearTimeout(h);
  return /** @type {any} */ (d);
}

/** Zwei Werte (JSON) gleich? Reihenfolge der Felder ist egal. Für „ungespeicherte Änderungen“. */
export function sameValue(a, b) {
  if (Object.is(a, b)) return true;
  if (a == null || b == null || typeof a !== 'object' || typeof b !== 'object') return (a ?? null) === (b ?? null);
  if (Array.isArray(a) !== Array.isArray(b)) return false;
  if (Array.isArray(a)) return a.length === b.length && a.every((x, i) => sameValue(x, b[i]));
  const keys = new Set([...Object.keys(a), ...Object.keys(b)]);
  return [...keys].every(k => sameValue(a[k], b[k]));
}

/**
 * Eigene Änderungen an einer Auswahl auf einen neueren Stand übertragen: Was man hinzugefügt hat, kommt dazu, was man entfernt hat, fällt weg,
 * alles andere bleibt, wie es der neue Stand sagt.
 * @template T
 * @param {T[]} base Stand, auf dem die eigene Änderung beruht
 * @param {T[]} mine eigene Auswahl
 * @param {T[]} next neuer Stand
 * @param {(x: T) => any} [keyOf] Kennung eines Eintrags
 * @returns {T[]}
 */
export function mergeList(base, mine, next, keyOf = (x) => x) {
  const [was, own, now] = [base, mine, next].map(list => new Set((list || []).map(keyOf)));
  return [...(next || []).filter(x => own.has(keyOf(x)) || !was.has(keyOf(x))), ...(mine || []).filter(x => !was.has(keyOf(x)) && !now.has(keyOf(x)))];
}

/** Anfangsbuchstaben eines Namens für das runde Zeichen: „Mia Muster“ → „MM“. */
export function initials(name) {
  const words = String(name || '').trim().split(/[\s._-]+/).filter(Boolean);
  if (!words.length) return '?';
  const first = [...words[0]][0];
  const last = words.length > 1 ? [...words[words.length - 1]][0] : '';
  return (first + last).toLocaleUpperCase();
}

/**
 * „Schöne“ Achsenteilung für Diagramme.
 * @param {number} min
 * @param {number} max
 * @param {number} count gewünschte Zahl der Striche
 * @param {boolean} [integer] Stückzahlen: nur ganze Zahlen als Striche, höchstens einer je Stück
 * @returns {{step: number, ticks: number[]}}
 */
export function niceTicks(min, max, count = 5, integer = false) {
  if (!Number.isFinite(min) || !Number.isFinite(max)) return { step: 1, ticks: [] };
  if (min === max) { const d = Math.abs(min) * 0.1 || 1; min -= d; max += d; }
  const raw = (max - min) / Math.max(1, count);
  const mag = 10 ** Math.floor(Math.log10(raw));
  const norm = raw / mag;
  const nice = (norm <= 1 ? 1 : norm <= 2 ? 2 : norm <= 2.5 ? 2.5 : norm <= 5 ? 5 : 10) * mag;
  const step = integer ? Math.max(1, Math.floor(nice)) : nice;
  const ticks = [];
  for (let v = Math.ceil(min / step) * step; v <= max + step * 1e-9; v += step) ticks.push(Math.abs(v) < step * 1e-9 ? 0 : Number(v.toPrecision(12)));
  return { step, ticks };
}

/** Zeitachse: sinnvoller Abstand der Striche in ms für eine Spanne. */
export function timeStep(spanMs, count = 6) {
  const steps = [1000, 2000, 5000, 10_000, 15_000, 30_000, 60_000, 120_000, 300_000, 600_000, 900_000, 1_800_000,
    3_600_000, 7_200_000, 10_800_000, 21_600_000, 43_200_000, 86_400_000, 172_800_000, 604_800_000, 1_209_600_000, 2_592_000_000];
  const want = spanMs / Math.max(1, count);
  return steps.find(s => s >= want) || steps[steps.length - 1];
}
