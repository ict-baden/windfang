// SPDX-License-Identifier: MIT
// Texte und Formate der Oberfläche (ARCHITEKTUR.md Abschnitt 10). Je Modul eine Datei wwwroot/i18n/<modul>.<sprache>.json.
//
//   t('ui.table.rows', { count: 3 })       → „3 Einträge“
//   fmt.number(1234.5)                     → „1.234,5“ (in der gewählten Sprache)
//
// Nachrichten nutzen eine ICU-Teilmenge: {name}, {n, plural, =0 {…} one {# …} other {# …}}, {x, select, a {…} other {…}},
// {n, number}. Ein Apostroph leitet nur vor { } # | einen geschützten Abschnitt ein ('{' → „{“), '' ist ein Apostroph.
// Die Datei greift beim Laden nicht auf DOM oder Netz zu, damit sie sich mit node --test prüfen lässt.

/** Unterstützte Sprachen in der Reihenfolge der Auswahl. Englisch ist Rückfall. */
export const LANGUAGES = ['en', 'de', 'es', 'fr', 'zh-Hans'];

let current = 'en';
let messages = {};
let fallback = {};
const parsed = new Map();
const warned = new Set();
const listeners = new Set();
const pluralRules = new Map();

/**
 * Beste unterstützte Sprache zu einer Angabe wie „de-AT“, „zh-CN“ oder einer Liste wie navigator.languages.
 * @param {string|string[]|null|undefined} requested
 * @param {string[]} [supported]
 * @returns {string} z. B. „de“; ohne Treffer „en“
 */
export function resolveLanguage(requested, supported = LANGUAGES) {
  const list = Array.isArray(requested) ? requested : String(requested ?? '').split(',');
  const lower = supported.map(s => s.toLowerCase());
  for (const raw of list) {
    const tag = String(raw).split(';')[0].trim().replace(/_/g, '-').toLowerCase();
    if (!tag || tag === '*') continue;
    const exact = lower.indexOf(tag);
    if (exact >= 0) return supported[exact];
    const primary = tag.split('-')[0];
    // Chinesisch: alle Varianten auf vereinfachtes Chinesisch (einzige chinesische Sprache der Oberfläche)
    if (primary === 'zh') {
      const zh = supported.find(s => s.toLowerCase().startsWith('zh'));
      if (zh) return zh;
    }
    const p = lower.indexOf(primary);
    if (p >= 0) return supported[p];
  }
  return supported.includes('en') ? 'en' : supported[0];
}

/** Aktuelle Sprache der Oberfläche, z. B. „de“. */
export function getLanguage() {
  return current;
}

/**
 * Setzt die Texte direkt (Tests, Start). Löst „langchange“ aus.
 * @param {string} language
 * @param {Record<string,string>} msgs Texte der Sprache
 * @param {Record<string,string>} [english] Rückfall (Englisch)
 */
export function setMessages(language, msgs, english) {
  current = language;
  messages = msgs || {};
  fallback = english || (language === 'en' ? messages : {});
  parsed.clear();
  emit();
}

/** Liste der Module mit eigenen Sprachdateien (wwwroot/i18n/index.json), einmal geladen. */
let moduleList = null;

/**
 * Lädt eine Sprache: alle Dateien /i18n/<modul>.<sprache>.json (Liste in /i18n/index.json) und schaltet um. Für ein
 * Modul, dessen Datei fehlt, gilt Englisch. Scheitert alles, bleibt die bisherige Sprache und es kommt ein Fehler.
 * @param {string} language
 * @param {(url: string) => Promise<Response>} [fetchImpl]
 */
export async function loadLanguage(language, fetchImpl = (u) => fetch(u, { credentials: 'same-origin' })) {
  const fail = (what) => Object.assign(new Error('i18n ' + what), { code: 'WFG-1906', key: 'ui.err.language', args: { lang: language } });
  const get = async (url) => {
    const r = await fetchImpl(url);
    if (!r.ok) throw fail(url + ' ' + r.status);
    return r.json();
  };
  moduleList ??= get('/i18n/index.json').then(x => x.modules);
  let modules;
  try { modules = await moduleList; } catch (e) { moduleList = null; throw e?.code ? e : fail('index'); }
  const file = (m, l) => '/i18n/' + encodeURIComponent(m) + '.' + encodeURIComponent(l) + '.json';
  const results = await Promise.allSettled(modules.map(m => get(file(m, language))));
  if (results.every(r => r.status === 'rejected')) throw fail(language);
  const msgs = {};
  const english = {};
  await Promise.all(results.map(async (r, i) => {
    if (r.status === 'fulfilled') { Object.assign(msgs, r.value); return; }
    console.warn('Windfang: Sprachdatei fehlt: ' + file(modules[i], language));
    if (language !== 'en') Object.assign(english, await get(file(modules[i], 'en')).catch(() => ({})));
  }));
  setMessages(language, msgs, language === 'en' ? msgs : english);
}

/**
 * Meldet Sprachwechsel. Zusätzlich geht ein Ereignis „langchange“ an document (falls vorhanden).
 * @param {(lang: string) => void} fn
 * @returns {() => void} Abmelden
 */
export function onLangChange(fn) {
  listeners.add(fn);
  return () => listeners.delete(fn);
}

function emit() {
  for (const fn of [...listeners]) {
    try { fn(current); } catch (e) { console.error(e); }
  }
  if (typeof document !== 'undefined' && typeof CustomEvent === 'function') {
    document.dispatchEvent(new CustomEvent('langchange', { detail: { lang: current } }));
  }
}

/**
 * Gibt es den Schlüssel (in der Sprache oder im Englischen)?
 * @param {string} key
 */
export function has(key) {
  return typeof key === 'string' && (Object.hasOwn(messages, key) || Object.hasOwn(fallback, key));
}

/**
 * Übersetzt einen Schlüssel. Fehlt er, kommt ⟦schlüssel⟧ (und einmal console.warn).
 * Werte dürfen selbst übersetzbare Texte sein: { key, args } wird mit t() aufgelöst, auch in einer Liste.
 * @param {string} key z. B. „ui.common.save“
 * @param {Record<string, unknown>} [args]
 * @returns {string}
 */
export function t(key, args) {
  let msg = Object.hasOwn(messages, key) ? messages[key] : Object.hasOwn(fallback, key) ? fallback[key] : undefined;
  if (typeof msg !== 'string') {
    if (!warned.has(key)) {
      warned.add(key);
      console.warn('Windfang: Text fehlt: ' + key);
    }
    return '⟦' + key + '⟧';
  }
  let ast = parsed.get(key);
  if (!ast) {
    try {
      ast = parseMessage(msg);
    } catch (e) {
      if (!warned.has(key)) { warned.add(key); console.warn('Windfang: ungültige Nachricht ' + key + ': ' + e.message); }
      ast = [msg];
    }
    parsed.set(key, ast);
  }
  return render(ast, args || {}, current, null);
}

/**
 * Übersetzt einen Text vom Server: { key, args } (LocalizedText) oder schon fertiger Text.
 * @param {{key: string, args?: object}|string|null|undefined} text
 * @param {string} [fallbackText] wenn der Schlüssel unbekannt ist (z. B. „message“ einer Fehlerantwort)
 */
export function tx(text, fallbackText) {
  if (text == null) return fallbackText ?? '';
  if (typeof text === 'string') return text;
  if (typeof text.key === 'string') {
    if (!has(text.key) && fallbackText) return fallbackText;
    return t(text.key, text.args);
  }
  return fallbackText ?? '';
}

/**
 * Formatiert eine ICU-Nachricht ohne Sprachdatei (für Tests und Werkzeuge).
 * @param {string} message
 * @param {Record<string, unknown>} [args]
 * @param {string} [language]
 */
export function formatMessage(message, args, language = current) {
  return render(parseMessage(message), args || {}, language, null);
}

// ---------- ICU-Teilmenge ----------

/**
 * Zerlegt eine Nachricht. Wirft Error bei ungültiger Schreibweise.
 * @param {string} src
 * @returns {Array<string|object>}
 */
export function parseMessage(src) {
  let i = 0;

  function parseText(inPlural, depth) {
    const parts = [];
    let buf = '';
    const flush = () => { if (buf) { parts.push(buf); buf = ''; } };
    while (i < src.length) {
      const c = src[i];
      if (c === "'") {
        const n = src[i + 1];
        if (n === "'") { buf += "'"; i += 2; continue; }
        if (n === '{' || n === '}' || n === '|' || (inPlural && n === '#')) {
          // geschützter Abschnitt bis zum nächsten einzelnen Apostroph
          i++;
          while (i < src.length) {
            if (src[i] === "'") {
              if (src[i + 1] === "'") { buf += "'"; i += 2; continue; }
              i++;
              break;
            }
            buf += src[i++];
          }
          continue;
        }
        buf += c; i++; continue;
      }
      if (c === '{') { flush(); parts.push(parseArg(depth)); continue; }
      if (c === '}') {
        if (depth === 0) throw new Error('unerwartetes } an Stelle ' + i);
        break;
      }
      if (c === '#' && inPlural) { flush(); parts.push({ type: 'pound' }); i++; continue; }
      buf += c; i++;
    }
    flush();
    return parts;
  }

  function skipWs() { while (i < src.length && /\s/.test(src[i])) i++; }

  function readWord() {
    skipWs();
    const start = i;
    while (i < src.length && /[^\s,{}]/.test(src[i])) i++;
    return src.slice(start, i);
  }

  function parseArg(depth) {
    i++; // {
    const name = readWord();
    if (!name) throw new Error('Platzhalter ohne Namen an Stelle ' + i);
    skipWs();
    if (src[i] === '}') { i++; return { type: 'arg', name }; }
    if (src[i] !== ',') throw new Error('erwartet , oder } nach ' + name);
    i++;
    const kind = readWord();
    skipWs();
    if (kind === 'number' || kind === 'date' || kind === 'time') {
      let style = '';
      if (src[i] === ',') { i++; style = readWord(); skipWs(); }
      if (src[i] !== '}') throw new Error('erwartet } nach ' + kind);
      i++;
      return { type: kind, name, style };
    }
    if (kind !== 'plural' && kind !== 'select' && kind !== 'selectordinal') throw new Error('unbekannte Art ' + kind);
    if (src[i] !== ',') throw new Error('erwartet , nach ' + kind);
    i++;
    let offset = 0;
    const options = {};
    for (;;) {
      skipWs();
      if (src[i] === '}') { i++; break; }
      if (i >= src.length) throw new Error('offenes { in ' + name);
      const sel = readWord();
      if (!sel) throw new Error('Auswahl ohne Namen in ' + name);
      if (sel.startsWith('offset:')) { offset = Number(sel.slice(7)) || 0; continue; }
      skipWs();
      if (src[i] !== '{') throw new Error('erwartet { nach ' + sel);
      i++;
      options[sel] = parseText(kind !== 'select', depth + 1);
      if (src[i] !== '}') throw new Error('offenes { in ' + sel);
      i++;
    }
    if (!options.other) throw new Error('„other“ fehlt in ' + name);
    return { type: kind === 'select' ? 'select' : 'plural', ordinal: kind === 'selectordinal', name, offset, options };
  }

  const out = parseText(false, 0);
  if (i < src.length) throw new Error('unerwartetes Ende an Stelle ' + i);
  return out;
}

function pluralCategory(language, n, ordinal) {
  const k = language + (ordinal ? ':o' : '');
  let pr = pluralRules.get(k);
  if (!pr) {
    pr = new Intl.PluralRules(intlLocale(language), { type: ordinal ? 'ordinal' : 'cardinal' });
    pluralRules.set(k, pr);
  }
  return pr.select(n);
}

function render(ast, args, language, poundValue) {
  let out = '';
  for (const p of ast) {
    if (typeof p === 'string') { out += p; continue; }
    switch (p.type) {
      case 'arg': out += argText(args[p.name], p.name); break;
      case 'pound': out += poundValue == null ? '#' : numberFormat(language).format(poundValue); break;
      case 'number': {
        const v = Number(args[p.name]);
        out += Number.isFinite(v) ? numberFormat(language, p.style === 'percent' ? { style: 'percent' } : undefined).format(v) : argText(args[p.name], p.name);
        break;
      }
      case 'date': case 'time': {
        const d = toDate(args[p.name]);
        out += d ? new Intl.DateTimeFormat(intlLocale(language), p.type === 'date' ? { dateStyle: 'medium' } : { timeStyle: 'medium' }).format(d) : argText(args[p.name], p.name);
        break;
      }
      case 'select': {
        const v = String(args[p.name] ?? 'other');
        out += render(Object.hasOwn(p.options, v) ? p.options[v] : p.options.other, args, language, poundValue);
        break;
      }
      case 'plural': {
        const raw = Number(args[p.name]);
        const n = Number.isFinite(raw) ? raw : 0;
        const exact = '=' + n;
        let branch = p.options[exact];
        if (!branch) {
          const cat = pluralCategory(language, n - p.offset, p.ordinal);
          branch = p.options[cat] || p.options.other;
        }
        out += render(branch, args, language, n - p.offset);
        break;
      }
      default: break;
    }
  }
  return out;
}

function argText(v, name) {
  if (v === undefined) return '{' + name + '}';
  if (v === null) return '';
  if (Array.isArray(v)) return v.map(x => argText(x, name)).join(', ');
  if (typeof v === 'object' && typeof v.key === 'string') return t(v.key, v.args);
  if (v instanceof Date) return fmt.dateTime(v);
  return String(v);
}

// ---------- Formate ----------

/** Sprache für Intl („zh-Hans“ ist gültig, alles andere unverändert). */
export function intlLocale(language = current) {
  return language || 'en';
}

const numberFormats = new Map();
function numberFormat(language, opts) {
  const k = language + JSON.stringify(opts || {});
  let f = numberFormats.get(k);
  if (!f) {
    f = new Intl.NumberFormat(intlLocale(language), opts || { maximumFractionDigits: 3 });
    numberFormats.set(k, f);
  }
  return f;
}

function toDate(v) {
  if (v == null || v === '') return null;
  const d = v instanceof Date ? v : new Date(typeof v === 'number' ? v : String(v));
  return Number.isNaN(d.getTime()) ? null : d;
}

/**
 * Zahlen, Daten und Größen in der gewählten Sprache (Intl). Ungültige Werte ergeben „–“.
 */
export const fmt = {
  /** Zahl, höchstens 3 Nachkommastellen (oder opts für Intl.NumberFormat). NaN/∞ als Text „NaN“, „∞“. */
  number(n, opts) {
    if (n === null || n === undefined || n === '') return '–';
    const v = typeof n === 'number' ? n : Number(n);
    if (Number.isNaN(v)) return typeof n === 'number' || n === 'NaN' ? 'NaN' : '–';
    if (v === Infinity) return '∞';
    if (v === -Infinity) return '−∞';
    return numberFormat(current, opts).format(v);
  },
  /** Ganze Zahl mit Tausendertrennung. */
  integer(n) { return fmt.number(n, { maximumFractionDigits: 0 }); },
  /** Anteil 0…1 als Prozent. */
  percent(n, digits = 0) { return fmt.number(n, { style: 'percent', maximumFractionDigits: digits }); },
  /** Datum (mittlere Länge). Akzeptiert ms, ISO-Text oder Date. */
  date(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { dateStyle: 'medium' }).format(d) : '–'; },
  /** Tag ohne Jahr, z. B. „23.12.“ (Achsen von Diagrammen). */
  day(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { day: 'numeric', month: 'numeric' }).format(d) : '–'; },
  /** Monat, z. B. „Dez. 2026“. */
  month(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { month: 'short', year: 'numeric' }).format(d) : '–'; },
  /** Uhrzeit mit Sekunden. */
  time(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { timeStyle: 'medium' }).format(d) : '–'; },
  /** Uhrzeit mit Millisekunden (für schnelle Messreihen). */
  timeMs(v) {
    const d = toDate(v);
    return d ? new Intl.DateTimeFormat(intlLocale(current), { hour: '2-digit', minute: '2-digit', second: '2-digit', fractionalSecondDigits: 3 }).format(d) : '–';
  },
  /** Datum und Uhrzeit ohne Sekunden (Listen). */
  dateTimeShort(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { dateStyle: 'short', timeStyle: 'short' }).format(d) : '–'; },
  /** Zahl kurz: 12900 → „12.900“, ab einer Million „1,3 Mio.“ */
  compact(n) {
    const v = typeof n === 'number' ? n : Number(n);
    if (n == null || !Number.isFinite(v)) return '–';
    return Math.abs(v) < 1_000_000 ? fmt.integer(v) : numberFormat(current, { notation: 'compact', maximumFractionDigits: 1 }).format(v);
  },
  /** Datum und Uhrzeit mit Sekunden. */
  dateTime(v) { const d = toDate(v); return d ? new Intl.DateTimeFormat(intlLocale(current), { dateStyle: 'short', timeStyle: 'medium' }).format(d) : '–'; },
  /** Dauer in ms → „250 ms“, „1,5 s“, „2 min 5 s“, „1 h 30 min“. */
  duration(ms) {
    if (typeof ms !== 'number' || !Number.isFinite(ms)) return '–';
    const unit = (u, v, digits = 0) => new Intl.NumberFormat(intlLocale(current), { style: 'unit', unit: u, unitDisplay: 'short', maximumFractionDigits: digits }).format(v);
    const sign = ms < 0 ? '−' : '';
    const a = Math.abs(ms);
    if (a < 1000) return sign + unit('millisecond', a);
    if (a < 60_000) return sign + unit('second', a / 1000, a % 1000 === 0 ? 0 : 1);
    const total = Math.round(a / 1000);
    const d = Math.floor(total / 86400), h = Math.floor(total / 3600) % 24, m = Math.floor(total / 60) % 60, s = total % 60;
    const parts = d ? [unit('day', d), h && unit('hour', h)]
      : h ? [unit('hour', h), m && unit('minute', m)]
        : [unit('minute', m), s && unit('second', s)];
    return sign + parts.filter(Boolean).join(' ');
  },
  /** Bytes → „1,2 MB“ mit 1024 als Basis, wie die Grenzen in den Einstellungen und der Explorer: Eine Grenze von 50 MB heißt überall 50 MB. */
  bytes(n) {
    if (typeof n !== 'number' || !Number.isFinite(n)) return '–';
    const units = ['byte', 'kilobyte', 'megabyte', 'gigabyte', 'terabyte'];
    let v = n; let k = 0;
    while (Math.abs(v) >= 1000 && k < units.length - 1) { v /= 1024; k++; }
    return new Intl.NumberFormat(intlLocale(current), { style: 'unit', unit: units[k], unitDisplay: k ? 'short' : 'long', maximumFractionDigits: k ? 1 : 0 }).format(v);
  },
  /** Relativ zu jetzt: „vor 5 Minuten“. Tage zählen wie im Kalender: „gestern“ ist gestern, auch wenn es 30 Stunden her ist. */
  relative(v, now = Date.now()) {
    const d = toDate(v);
    if (!d) return '–';
    const diff = d.getTime() - now;
    const a = Math.abs(diff);
    const rtf = new Intl.RelativeTimeFormat(intlLocale(current), { numeric: 'auto' });
    if (a < 45_000) return rtf.format(Math.round(diff / 1000), 'second');
    if (a < 2_700_000) return rtf.format(Math.round(diff / 60_000), 'minute');
    if (a < 79_200_000) return rtf.format(Math.round(diff / 3_600_000), 'hour');
    const today = new Date(now);
    const days = Math.round((Date.UTC(d.getFullYear(), d.getMonth(), d.getDate()) - Date.UTC(today.getFullYear(), today.getMonth(), today.getDate())) / 86_400_000);
    return days ? rtf.format(days, 'day') : rtf.format(Math.round(diff / 3_600_000), 'hour');
  },
  /** Fehlercode: 1003 → „WFG-1003“; „WFG-1003“ bleibt. */
  code(c) {
    if (c == null || c === '') return '';
    if (typeof c === 'string' && /^[A-Z]{2,4}-\d{4}$/.test(c)) return c;
    const n = Number(c);
    return Number.isInteger(n) && n > 0 ? 'WFG-' + String(n).padStart(4, '0') : String(c);
  },
  /** Liste: [„a“, „b“, „c“] → „a, b und c“. */
  list(items, type = 'conjunction') {
    return new Intl.ListFormat(intlLocale(current), { style: 'long', type }).format(items.map(String));
  },
  /** Name einer Sprache in ihr selbst (Endonym): „de“ → „Deutsch“. */
  languageName(code, inLanguage = code) {
    try {
      const n = new Intl.DisplayNames([intlLocale(inLanguage)], { type: 'language' }).of(code);
      return n ? n.charAt(0).toLocaleUpperCase(intlLocale(inLanguage)) + n.slice(1) : code;
    } catch {
      return code;
    }
  },
};
