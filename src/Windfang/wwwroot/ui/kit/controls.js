// SPDX-License-Identifier: MIT
// Knöpfe, Chips, Hinweise, Leerzustände, Ansagen, Fokus, Karten, Seitenkopf, Reiter. Beschreibung: ui/KIT.md.

import { t, has, fmt } from '../i18n.js';
import { icon } from '../icons.js';
import { ApiError, UI_ERRORS } from '../api.js';
import { clamp } from '../util.js';
import { h, uniqueId } from './dom.js';
import { toast } from './dialog.js';

// ---------- Knöpfe ----------

/**
 * Knopf. label ist ein Sprachschlüssel, text ein fertiger Text; ohne beides ein Symbol-Knopf (dann title Pflicht).
 * @param {{label?: string, text?: string, icon?: string, kind?: 'primary'|'danger'|'ghost'|'quiet', size?: 'small'|'large',
 *   onClick?: (e: MouseEvent) => void, title?: string, disabled?: boolean, type?: string, className?: string,
 *   pressed?: boolean, focus?: string, attrs?: object}} o title ist ein Sprachschlüssel; focus: Schlüssel (data-focus),
 *   unter dem keepFocus() den Knopf nach dem Neuzeichnen wiederfindet
 * @returns {HTMLButtonElement}
 */
export function button(o) {
  const txt = o.label ? t(o.label) : o.text;
  const title = o.title ? t(o.title) : undefined;
  const b = h('button', {
    type: o.type || 'button',
    class: ['btn', o.kind && 'btn-' + o.kind, o.size && 'btn-' + o.size, !txt && 'btn-icon', o.className],
    disabled: !!o.disabled,
    title,
    'aria-label': !txt ? title : undefined,
    'aria-pressed': o.pressed == null ? undefined : String(!!o.pressed),
    'data-focus': o.focus,
    onclick: o.onClick,
    ...(o.attrs || {}),
  }, o.icon ? icon(o.icon) : null, txt ? h('span', { class: 'btn-label' }, txt) : null);
  return /** @type {HTMLButtonElement} */ (b);
}

/** Schluckt Klicks auf einen beschäftigten Knopf, auch den, den die Eingabetaste in einem Formular auslöst. */
function ignoreClick(e) {
  e.preventDefault();
  e.stopImmediatePropagation();
}

/**
 * Zeigt an einem Knopf, dass etwas läuft (Drehkreis), und nimmt so lange keine Klicks an. Er wird dafür nicht „disabled“: Dabei verlöre er
 * den Tastaturfokus an die Seite.
 * @param {HTMLButtonElement|null} b
 * @param {boolean} busy
 */
export function setBusy(b, busy) {
  if (!b) return;
  for (const name of ['aria-disabled', 'aria-busy']) if (busy) b.setAttribute(name, 'true'); else b.removeAttribute(name);
  if (busy) b.addEventListener('click', ignoreClick, true); else b.removeEventListener('click', ignoreClick, true);
  b.classList.toggle('is-busy', busy);
  const sp = b.querySelector(':scope > .spinner');
  if (busy && !sp) b.prepend(spinner({ small: true }));
  if (!busy && sp) sp.remove();
}

// ---------- Chips ----------

/**
 * Chip (kleines Kennzeichen). Farbplatz: 'accent', 'good', 'warning', 'critical' oder ohne (neutral). Farbe trägt nie allein die
 * Bedeutung, der Text sagt sie immer.
 * @param {string|Node} text fertiger Text
 * @param {{tone?: 'accent'|'good'|'warning'|'critical', title?: string, icon?: string, className?: string,
 *   onClick?: (e: MouseEvent) => void, onRemove?: () => void}} [opts] onRemove: Knopf „Entfernen“ im Chip
 */
export function chip(text, opts = {}) {
  const el = h(opts.onClick ? 'button' : 'span', {
    class: ['chip', opts.tone && 'chip-' + opts.tone, opts.className],
    type: opts.onClick ? 'button' : undefined,
    title: opts.title,
    onclick: opts.onClick,
  }, opts.icon ? icon(opts.icon, { size: 13 }) : null, h('span', { class: 'chip-text' }, text));
  if (opts.onRemove) {
    const name = typeof text === 'string' ? text : text.textContent || '';
    el.append(h('button', { type: 'button', class: 'chip-x', 'aria-label': t('ui.common.removeNamed', { name }), title: t('ui.common.removeNamed', { name }), onclick: (e) => { e.stopPropagation(); opts.onRemove(); } }, icon('close', { size: 11 })));
  }
  return el;
}

/**
 * Mehrere Chips in einer Zeile; was nicht mehr hineinpasst, wird zu „+n“ (Namen im title).
 * @param {Array<string|{text: string, tone?: string, icon?: string, title?: string}>} items
 * @param {{max?: number}} [opts] max: höchstens so viele zeigen (Standard 3)
 */
export function chipList(items, opts = {}) {
  const max = opts.max ?? 3;
  const list = (items || []).map(x => (typeof x === 'string' ? { text: x } : x));
  if (!list.length) return h('span', { class: 'muted' }, '–');
  const shown = list.length > max + 1 ? list.slice(0, max) : list;
  const rest = list.slice(shown.length);
  return h('span', { class: 'chips chips-tight' }, shown.map(x => chip(x.text, x)),
    rest.length ? h('span', { class: 'chip chip-more', title: rest.map(x => x.text).join(', ') }, '+' + rest.length) : null);
}

/**
 * Angaben ausgeblendeter Spalten unter dem Namen einer Tabellenzeile (Spalten mit under(row)).
 * @param {object[]} columns ausgeblendete Spalten
 * @param {any} row
 * @returns {HTMLElement|null}
 */
export function underName(columns, row) {
  const parts = columns.filter(c => c.under).map(c => c.under(row)).filter(Boolean);
  return parts.length ? h('span', { class: 'cell-under' }, parts.map(p => h('span', {}, p))) : null;
}

// ---------- Hinweise, Leerzustände, Laden ----------

/** Symbol je Art eines Hinweises. */
export const NOTICE_ICON = { info: 'info', warning: 'alert', error: 'error', success: 'success' };

/**
 * Hinweis im Inhalt (nicht flüchtig).
 * @param {'info'|'warning'|'error'|'success'} kind
 * @param {string|Node|Array<string|Node>} text fertiger Text oder Elemente
 * @param {object|object[]|Node} [action] Knopf-Beschreibung(en) wie button() oder Element(e)
 */
export function notice(kind, text, action) {
  const k = NOTICE_ICON[kind] ? kind : 'info';
  const list = Array.isArray(action) ? action : action ? [action] : [];
  const actions = list.filter(Boolean).map(a => (a instanceof Node ? a : button({ size: 'small', ...a })));
  return h('div', { class: 'notice notice-' + k, role: k === 'error' ? 'alert' : undefined },
    icon(NOTICE_ICON[k], { size: 18, className: 'notice-icon' }),
    h('div', { class: 'notice-body' }, text),
    actions.length ? h('div', { class: 'notice-actions' }, actions) : null);
}

/**
 * Leere Ansicht, die sagt, was als Nächstes zu tun ist.
 * @param {{icon?: string, title?: string, text?: string|Node, actions?: Array<object|Node>, compact?: boolean, heading?: boolean}} o
 *   heading: Titel ist die Überschrift der Seite; title/text fertige Texte, actions wie button()
 */
export function emptyState(o) {
  const actions = (o.actions || []).filter(Boolean).map(a => (a instanceof Node ? a : button(a)));
  return h('div', { class: ['empty', o.compact && 'empty-compact'] },
    h('div', { class: 'empty-icon' }, icon(o.icon || 'info', { size: o.compact ? 20 : 26 })),
    o.title ? h(o.heading ? 'h1' : 'p', { class: 'empty-title' }, o.title) : null,
    o.text ? h('p', { class: 'empty-text' }, o.text) : null,
    actions.length ? h('div', { class: 'empty-actions' }, actions) : null);
}

/**
 * Drehkreis (mit Screenreader-Text „Lädt …“).
 * @param {{small?: boolean}} [o]
 */
export function spinner(o = {}) {
  return h('span', { class: ['spinner', o.small && 'spinner-small'], role: 'status', 'aria-label': t('ui.common.loading') });
}

/** Ladeanzeige als Block, optional mit eigenem Text. */
export function loading(text) {
  return h('div', { class: 'loading' }, spinner(), h('span', {}, text || t('ui.common.loading')));
}

/**
 * Fortschrittsbalken. Mit .set(value, max, label) ändert man ihn, ohne ihn neu zu bauen (Fokus und Screenreader bleiben
 * ruhig; der Balken selbst meldet sich nicht laut – Ansagen über announce()).
 * @param {{value: number, max?: number, label?: string}} o label: fertiger Text für Screenreader
 * @returns {HTMLElement & {set: (value: number, max?: number, label?: string) => void}}
 */
export function progress(o) {
  const bar = h('i');
  const el = /** @type {any} */ (h('div', { class: 'progress', role: 'progressbar', 'aria-valuemin': '0' }, bar));
  let last = '';
  el.set = (value, max = 1, label) => {
    const m = max || 1;
    const v = clamp(Number(value) || 0, 0, m);
    const sig = v + '/' + m + '/' + (label ?? '');
    if (sig === last) return;
    last = sig;
    bar.style.width = (100 * v / m).toFixed(1) + '%';
    el.setAttribute('aria-valuemax', String(m));
    el.setAttribute('aria-valuenow', String(v));
    if (label != null) el.setAttribute('aria-label', label);
  };
  el.set(o.value, o.max, o.label);
  return el;
}

// ---------- Ansagen für Screenreader, Fokus ----------

let liveRegions = null;

/**
 * Legt die dauerhaften, unsichtbaren Live-Regionen an (einmal beim Start). Screenreader kündigen eine Region, die erst
 * zusammen mit ihrem Inhalt erscheint, oft nicht an; deshalb gibt es sie von Anfang an.
 */
export function initLiveRegions() {
  if (liveRegions?.polite.isConnected) return liveRegions;
  const polite = h('div', { class: 'sr-only live-region', 'aria-live': 'polite', 'aria-atomic': 'false' });
  const assertive = h('div', { class: 'sr-only live-region', 'aria-live': 'assertive', 'aria-atomic': 'false' });
  document.body.append(polite, assertive);
  liveRegions = { polite, assertive };
  return liveRegions;
}

/**
 * Sagt einen Text für Screenreader an (ohne sichtbare Änderung). Ist ein modaler Dialog offen, landet die Ansage in
 * dessen eigener Live-Region (der Rest der Seite ist dann inert).
 * @param {string} text fertiger Text
 * @param {{assertive?: boolean}} [opts] assertive: sofort (Fehler), sonst höflich
 */
export function announce(text, opts = {}) {
  if (!text) return;
  const dlgs = document.querySelectorAll('dialog[open]');
  const inDialog = dlgs.length ? dlgs[dlgs.length - 1].querySelector('.dlg-live') : null;
  const host = inDialog || initLiveRegions()[opts.assertive ? 'assertive' : 'polite'];
  const p = h('div', {}, text);
  host.append(p);
  while (host.childElementCount > 3) host.firstElementChild.remove();
  setTimeout(() => p.remove(), 8000);
}

/**
 * Schlüssel, unter dem ein Element nach dem Neuzeichnen wiedergefunden wird: data-focus, sonst bei Links das Ziel.
 * @param {Element|null} el
 * @returns {{focus?: string, href?: string}|null}
 */
export function focusKey(el) {
  if (!el || !(el instanceof HTMLElement) || el === document.body) return null;
  if (el.dataset.focus) return { focus: el.dataset.focus };
  if (el.matches('a[href]')) return { href: el.getAttribute('href') || '' };
  return null;
}

/**
 * Setzt den Fokus auf das Element mit dem Schlüssel aus focusKey() (in root). true, wenn es gefunden wurde.
 * @param {{focus?: string, href?: string}|null} key
 * @param {ParentNode} [root]
 */
export function restoreFocus(key, root = document) {
  if (!key) return false;
  const list = root.querySelectorAll(key.focus != null ? '[data-focus]' : 'a[href]');
  for (const el of list) {
    const match = key.focus != null ? /** @type {HTMLElement} */ (el).dataset.focus === key.focus : el.getAttribute('href') === key.href;
    if (match && /** @type {HTMLElement} */ (el).offsetParent !== null) {
      /** @type {HTMLElement} */ (el).focus({ preventScroll: true });
      return document.activeElement === el;
    }
  }
  return false;
}

/** Merkt sich ein Eingabefeld über name und Schreibmarke; die Funktion setzt den Fokus nach dem Neuzeichnen auf seinen Nachfolger. */
function fieldFocus(root, el) {
  if (!el.name) return null;
  const fields = () => [...root.querySelectorAll('[name]')].filter(x => x.name === el.name);
  const at = fields().indexOf(el);
  const caret = el.selectionStart == null ? null : [el.selectionStart, el.selectionEnd];
  return () => {
    const next = fields()[at];
    if (!next) return false;
    next.focus({ preventScroll: true });
    if (caret && next.selectionStart != null) next.setSelectionRange(caret[0], caret[1]);
    return document.activeElement === next;
  };
}

/**
 * Führt fn aus (z. B. Neuzeichnen eines Bereichs) und setzt den Fokus danach wieder auf das gleiche Element, wenn er
 * vorher in root lag und fn ihn nicht selbst woanders hingesetzt hat. Elemente werden über data-focus (bei Links über href, bei Feldern
 * über name, samt Schreibmarke) wiedergefunden; sonst kommt der Fokus auf fallback, ohne Angabe auf den Inhalt der Seite. fn darf ein Promise liefern.
 * @template T
 * @param {HTMLElement} root
 * @param {() => T} fn
 * @param {HTMLElement|null} [fallback]
 * @returns {T}
 */
export function keepFocus(root, fn, fallback = null) {
  const a = document.activeElement;
  const inside = !!a && a !== document.body && root.contains(a);
  const key = inside ? focusKey(a) : null;
  const field = inside && !key ? fieldFocus(root, /** @type {any} */ (a)) : null;
  const after = () => {
    if (!inside || (document.activeElement && document.activeElement !== document.body)) return;
    if (restoreFocus(key, root) || field?.()) return;
    const main = document.getElementById('main');
    const next = fallback?.isConnected ? fallback : main?.contains(root) ? main : null;
    next?.focus({ preventScroll: true });
  };
  const r = fn();
  if (r && typeof (/** @type {any} */ (r)).then === 'function') return /** @type {any} */ (r).then((x) => { after(); return x; });
  after();
  return r;
}

// ---------- Schlüssel/Wert, Kopieren, Fehler ----------

/**
 * Liste aus Beschriftung und Wert (dl). Zeilen als [label, value, opts?] oder { label, value, mono, copy }.
 * label/value: fertiger Text oder Element; leere Werte zeigen „–“ (mit skipEmpty: Zeile weglassen).
 * @param {Array<any>} rows
 * @param {{skipEmpty?: boolean, className?: string}} [opts]
 */
export function kv(rows, opts = {}) {
  const dl = h('dl', { class: ['kv', opts.className] });
  for (const r of rows) {
    if (!r) continue;
    const [label, value, o] = Array.isArray(r) ? [r[0], r[1], r[2] || {}] : [r.label, r.value, r];
    const empty = value == null || value === '';
    if (empty && opts.skipEmpty) continue;
    const dd = h('dd', { class: [o.mono && 'mono'] }, empty ? h('span', { class: 'muted' }, '–') : value);
    if (o.copy && !empty) dd.append(copyButton(typeof o.copy === 'string' ? o.copy : String(value)));
    dl.append(h('dt', {}, label), dd);
  }
  return dl;
}

/**
 * Kopiert Text in die Zwischenablage (mit Rückfall); wirft ApiError (UI_ERRORS.clipboard), wenn es nicht geht.
 * @param {string} text
 */
export async function copyText(text) {
  if (navigator.clipboard?.writeText) {
    try {
      await navigator.clipboard.writeText(text);
      return;
    } catch { /* Rückfall unten */ }
  }
  const ta = h('textarea', { class: 'sr-only', readonly: true });
  ta.value = text;
  document.body.append(ta);
  ta.select();
  let ok = false;
  try { ok = document.execCommand('copy'); } catch { ok = false; }
  ta.remove();
  if (!ok) throw ApiError.ui('clipboard');
}

/**
 * Knopf „Kopieren“ (Symbol). Meldet „Kopiert“ als Toast.
 * @param {string|(() => string)} value
 * @param {{title?: string}} [opts] title: Sprachschlüssel
 */
export function copyButton(value, opts = {}) {
  return button({
    icon: 'copy', title: opts.title || 'ui.common.copy', size: 'small', kind: 'ghost', className: 'copy-btn',
    onClick: async (e) => {
      e.stopPropagation();
      try {
        await copyText(typeof value === 'function' ? value() : String(value));
        toast(t('ui.common.copied'), 'success');
      } catch (err) {
        toast(err, 'error');
      }
    },
  });
}

/**
 * Fehlertext mit Fehlercode, z. B. „Die Datei ist gesperrt (WFG-2003)“. Übersetzt in der aktuellen Sprache, wenn der
 * Schlüssel bekannt ist, sonst der Text des Servers. Unbekannte Fehler: „Unerwarteter Fehler … (WFG-1900)“.
 * @param {ApiError|Error|{code?: string, key?: string, args?: object, message?: string}|string|null} err
 * @returns {string}
 */
export function errorText(err) {
  if (err == null) return '';
  if (typeof err === 'string') return err;
  // gemeldet von einem Programm: Sein Text hat keinen Code von Windfang
  if (err.code === '' && err.key && has(err.key)) return t(err.key, err.args || undefined);
  const code = err.code ? fmt.code(err.code) : UI_ERRORS.unexpected.code;
  let msg;
  if (err.key && has(err.key)) msg = t(err.key, err.args || undefined);
  else if (err.code && err.message && err.message !== err.key) msg = err.message;
  else msg = t('ui.err.unexpected');
  return t('ui.err.withCode', { message: msg, code });
}

/**
 * Fehler als Hinweis, optional mit „Erneut versuchen“ (nicht bei 404: Was es nicht gibt, kommt auch beim zweiten Mal nicht).
 * @param {any} err
 * @param {() => void} [retry]
 */
export function errorNotice(err, retry) {
  return notice('error', errorText(err), retry && err?.status !== 404 ? { label: 'ui.common.retry', icon: 'refresh', onClick: retry } : null);
}

// ---------- Seitenaufbau ----------

/**
 * Kopf einer Seite: Titel (h1), Untertitel, Aktionen rechts.
 * @param {{title: string, subtitle?: string|Node, actions?: Array<Node|object>, icon?: string}} o fertige Texte
 */
export function pageHeader(o) {
  return h('header', { class: 'page-head' },
    h('div', { class: 'page-title' },
      o.icon ? h('span', { class: 'page-icon' }, icon(o.icon, { size: 20 })) : null,
      h('div', {}, h('h1', {}, o.title), o.subtitle ? h('p', { class: 'page-sub' }, o.subtitle) : null)),
    o.actions?.length ? h('div', { class: 'page-actions' }, o.actions.filter(Boolean).map(a => (a instanceof Node ? a : button(a)))) : null);
}

/**
 * Karte mit optionalem Titel und Aktionen.
 * @param {{title?: string|Node, actions?: Array<Node|object>, body?: any, className?: string, id?: string}} o
 */
export function card(o) {
  const head = o.title || o.actions?.length
    ? h('div', { class: 'card-head' },
      o.title ? h('h2', { class: 'card-title' }, o.title) : h('span'),
      o.actions?.length ? h('div', { class: 'card-actions' }, o.actions.filter(Boolean).map(a => (a instanceof Node ? a : button({ size: 'small', ...a })))) : null)
    : null;
  return h('section', { class: ['card', o.className], id: o.id }, head, o.body);
}

/**
 * Feld mit Beschriftung (für eigene Eingaben außerhalb von form()).
 * @param {string} label fertiger Text
 * @param {HTMLElement} control
 * @param {{help?: string, id?: string}} [o]
 */
export function field(label, control, o = {}) {
  const id = control.id || o.id || uniqueId('fld');
  control.id = id;
  const help = o.help ? h('div', { class: 'field-help', id: id + '-help' }, o.help) : null;
  if (help) control.setAttribute('aria-describedby', id + '-help');
  return h('div', { class: 'field' }, h('label', { for: id, class: 'field-label' }, label), control, help);
}

// ---------- Tastenkürzel ----------

/** Läuft die Oberfläche auf einem Mac (⌘ statt Strg)? */
export function isMac() {
  return typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform || navigator.userAgent || '');
}

/**
 * Beschriftung eines Tastenkürzels mit Strg bzw. ⌘, z. B. „Strg K“ oder „⌘ K“.
 * @param {string} key
 */
export function modKey(key) {
  return isMac() ? '⌘ ' + key : t('ui.keys.ctrl', { key });
}

// ---------- Filter mit „/“ ----------

const filterInputs = [];

/** Meldet ein Filterfeld für die Taste „/“ an (macht table() selbst). */
export function registerFilter(input) {
  filterInputs.push(input);
}

/**
 * Setzt den Fokus auf einen sichtbaren Filter (Taste /): bevorzugt den zuletzt angemeldeten im Inhalt (#main, also die
 * Tabelle der Seite), sonst den zuletzt angemeldeten überhaupt. true, wenn es einen gab.
 */
export function focusFilter() {
  for (let i = filterInputs.length - 1; i >= 0; i--) if (!filterInputs[i].isConnected) filterInputs.splice(i, 1);
  const usable = filterInputs.filter(f => f.offsetParent !== null && !f.closest('dialog:not([open])'));
  const main = document.getElementById('main');
  const f = [...usable].reverse().find(x => main?.contains(x)) || usable[usable.length - 1];
  if (!f) return false;
  f.focus();
  f.select();
  return true;
}

// ---------- Reiter ----------

/**
 * Reiterleiste (role=tablist, Pfeiltasten wechseln). Inhalt zeichnet der Aufrufer in onChange.
 * @param {{items: Array<{id: string, label?: string, text?: string, icon?: string, badge?: string|number}>, active?: string,
 *   onChange?: (id: string) => void, label?: string, panelId?: string}} o label der Einträge: Schlüssel; o.label: fertig
 * @returns {HTMLElement & {select: (id: string) => void}}
 */
export function tabs(o) {
  const bar = /** @type {any} */ (h('div', { class: 'tabs', role: 'tablist', 'aria-label': o.label }));
  let current = o.active ?? o.items[0]?.id;
  const btns = new Map();
  for (const it of o.items) {
    const b = h('button', {
      type: 'button', role: 'tab', class: 'tab', id: uniqueId('tab'),
      'aria-selected': String(it.id === current), tabindex: it.id === current ? '0' : '-1', 'aria-controls': o.panelId,
      dataset: { tab: it.id, focus: 'tab:' + it.id },
    }, it.icon ? icon(it.icon, { size: 15 }) : null, h('span', {}, it.label ? t(it.label) : it.text), it.badge != null ? h('span', { class: 'tab-badge' }, String(it.badge)) : null);
    b.addEventListener('click', () => select(it.id, true));
    btns.set(it.id, b);
    bar.append(b);
  }
  bar.addEventListener('keydown', (e) => {
    const ids = [...btns.keys()];
    const i = ids.indexOf(current);
    const next = { ArrowRight: i + 1, ArrowLeft: i - 1, Home: 0, End: ids.length - 1 }[e.key];
    if (next == null) return;
    e.preventDefault();
    const id = ids[(next + ids.length) % ids.length];
    select(id, true);
    btns.get(id).focus();
  });
  function select(id, fire) {
    if (!btns.has(id)) return;
    const changed = id !== current;
    current = id;
    for (const [k, b] of btns) { b.setAttribute('aria-selected', String(k === id)); b.tabIndex = k === id ? 0 : -1; }
    reveal();
    if (fire && changed) o.onChange?.(id);
  }
  /** Auf schmalen Bildschirmen läuft die Leiste über: Der gewählte Reiter rückt in die Mitte. */
  function reveal() {
    const b = btns.get(current);
    if (b && bar.scrollWidth > bar.clientWidth) bar.scrollLeft = b.offsetLeft - bar.offsetLeft - (bar.clientWidth - b.offsetWidth) / 2;
  }
  new ResizeObserver(reveal).observe(bar);
  bar.select = (id) => select(id, false);
  return bar;
}
