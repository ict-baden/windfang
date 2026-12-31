// SPDX-License-Identifier: MIT
// Liste vom Server: Suche, Filter, Zeitraum, Sortierung, Nachladen über Cursor, gespeicherte Ansichten, Spaltenwahl,
// Mehrfachauswahl mit Sammelaktionen, Export, Live-Aktualisierung. Beschreibung mit Beispiel: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { api, download, isAbort } from '../api.js';
import { live } from '../live.js';
import { prefs } from '../store.js';
import { clamp, debounce, resolvePeriod, sameValue } from '../util.js';
import { h, add, replace } from './dom.js';
import { announce, button, emptyState, errorNotice, errorText, loading, registerFilter, setBusy, spinner, underName } from './controls.js';
import { confirm, dialog, menu, popover, toast } from './dialog.js';
import { optionList } from './form.js';
import { periodLabel, periodPanel } from './period.js';
import { personPicker } from './pickers.js';
import { parsePicks, picksText, pickPanel } from './picks.js';
import { formatValue } from './table.js';
import { askView, personalViews } from './views.js';

const PAGE = 100;
const MAX_LIMIT = 500;

const escapeValue = (v) => String(v).replace(/\\/g, '\\\\').replace(/,/g, '\\,');

/**
 * Übersetzt Suche, Filter und Sortierung in die Abfrage der API (ARCHITEKTUR.md Abschnitt 4, „Listen“).
 * @param {object[]} filters Filterbeschreibungen
 * @param {Record<string, string>} state Werte aus der Adresse
 * @param {Date} [now]
 */
export function toApiQuery(filters, state, now = new Date()) {
  const out = {};
  if (state.q) out.q = state.q;
  if (state.sort) out.sort = state.sort;
  for (const f of filters || []) {
    const v = state[f.name];
    if (v == null || v === '') continue;
    const key = 'filter.' + (f.field || f.name);
    if (f.toApi) Object.assign(out, f.toApi(v));
    else if (f.type === 'period') {
      const r = resolvePeriod(v, now);
      if (r) out[key] = [r.from && '>=' + r.from.toISOString(), r.to && '<' + r.to.toISOString()].filter(Boolean);
    } else if (f.type === 'text') out[key] = '~' + escapeValue(v);
    else if (f.type === 'pick') out[key] = parsePicks(v).map(p => escapeValue(p.value)).join(',');
    else if (f.type === 'person') out[key] = escapeValue(v.split('~')[0]);
    else out[key] = f.type === 'multi' ? v.split(',').map(x => escapeValue(decodeURIComponent(x))).join(',') : escapeValue(v);
  }
  return out;
}

/**
 * Ergebnis einer Sammelaktion melden: alles gut → kurze Meldung, sonst Liste mit Grund je Eintrag.
 * @param {{results: Array<{id: string, ok: boolean, error?: object}>}} r
 * @param {(id: string) => string} nameOf
 * @param {string} [doneKey] Meldung bei Erfolg (Sprachschlüssel mit count)
 */
export function showBulkResult(r, nameOf, doneKey = 'ui.list.bulkDone') {
  const bad = (r?.results || []).filter(x => !x.ok);
  const good = (r?.results || []).length - bad.length;
  if (!bad.length) { toast(t(doneKey, { count: good }), 'success'); return; }
  dialog({
    title: t('ui.list.bulkPartTitle'), icon: 'alert',
    body: h('div', { class: 'stack' },
      h('p', { class: 'dlg-text' }, t('ui.list.bulkPart', { done: good, failed: bad.length })),
      h('ul', { class: 'result-list' }, bad.map(x => h('li', {}, h('strong', {}, nameOf(x.id)), h('span', {}, errorText(x.error)))))),
  });
}

/**
 * Liste vom Server.
 * Spalte: { key, label (Schlüssel), render(row), value(row), format, sort (true oder Feldname), align: 'end', mono, width, minWidth,
 *   hideBelow, primary (Name, trägt den Link), hidden (erst über die Spaltenwahl sichtbar), wrap, under(row) (steht unter dem Namen,
 *   solange die Spalte aus Platzmangel ausgeblendet ist) }
 * Filter: { name, label, type: 'select'|'multi'|'period'|'text'|'person'|'pick', options, field, pinned, kind, toApi, group, pattern, help }
 *   group: Sprachschlüssel einer Überschrift im Menü „Filter“, wenn es viele sind; gleiche Gruppen stehen hintereinander
 *   pattern, help: nur bei text: erlaubte Schreibweise (RegExp) und die Erklärung dazu (Sprachschlüssel), etwa für Maße
 *   pick: Auswahl aus vielen Werten; load(q, query, signal) liefert [{value, label, count}] zur Suche q unter den übrigen Filtern (query),
 *   text(value, label) die Beschriftung
 * Sammelaktion: { id, label, icon, danger, permission, done (Meldung bei Erfolg, Schlüssel mit count), confirm: (rows) => ({title, text, confirmLabel})|null, auch als Promise,
 *   run: (ids, rows) => Promise<any> }
 * @param {{id: string, ctx: object, path?: string, load?: (query: object, signal: AbortSignal) => Promise<{items: object[], next: string|null, total: number|null}>,
 *   columns: object[], key?: (row: any) => string, name?: (row: any) => string, search?: boolean|string, filters?: object[],
 *   views?: Array<{id: string, label: string, query: object}>, sort?: string, href?: (row: any) => string, onOpen?: (row: any) => void,
 *   rowActions?: (row: any) => object[], rowClass?: (row: any) => string, bulk?: object[], exportPath?: string, exportFormats?: string[],
 *   toolbar?: Node[], empty?: object, live?: string|string[], label?: string, fixedQuery?: object,
 *   tile?: (row: any) => any, tileClass?: (row: any) => string, layout?: 'table'|'tiles', drag?: {type: string, data: (rows: object[]) => object}, contextMenu?: boolean, onKey?: (e: KeyboardEvent, rows: object[]) => boolean, viewStore?: object}} o
 *   id: Kennung für gespeicherte Ansichten und Spalten; ctx: der Seitenkontext (Adresse, Aufräumen); tile: Inhalt einer Kachel, damit
 *   lässt sich zwischen Liste und Kacheln umschalten; layout: womit sie beginnt, bis jemand umschaltet; tileClass: Klasse der Kachel; drag: Zeilen lassen sich ziehen, mit ihnen die ganze Auswahl; contextMenu:
 *   rechte Maustaste und Menütaste öffnen rowActions; onKey: weitere Tasten für die Auswahl oder die Zeile mit dem Fokus, true = erledigt
 * @returns {HTMLElement & {reload: () => Promise<void>, rows: () => object[], selection: () => object[], select: (keys: string[]) => void, restart: () => void, setActive: (key: string|null) => void, getQuery: () => object, focusRow: (key: string) => void}}
 */
export function dataList(o) {
  const { ctx } = o;
  const keyOf = o.key || ((r) => String(r.id));
  const nameOf = o.name || ((r) => String(r.name ?? r.displayName ?? keyOf(r)));
  const filters = o.filters || [];
  const names = new Set(['q', 'sort', 'view', ...filters.map(f => f.name)]);
  const loadPage = o.load || ((query, signal) => api.get(o.path, { query, signal }));
  const bulk = (o.bulk || []).filter(b => !b.permission || ctx.can(b.permission));

  let state = Object.fromEntries(Object.entries(ctx.query).filter(([k]) => names.has(k)));
  /** Was die Seite selbst in der Adresse stehen hat, etwa den offenen Reiter. */
  const others = () => Object.fromEntries(Object.entries(ctx.query).filter(([k]) => !names.has(k)));
  let rows = [];
  let next = null;
  let total = null;
  let ctrl = null;
  let loadingMore = false;
  let failed = null;
  let first = true;
  let active = 0;
  let activeKey = null;
  let anchorKey = null;
  let hidden = new Set();
  const store = o.viewStore || personalViews(o.id);
  /** Eingeblendete, noch leere Filter außerhalb der angehefteten. */
  const shownFilters = new Set();
  const selection = new Map();
  let tiled = !!o.tile && (prefs.get('mode.' + o.id) || o.layout) === 'tiles';

  // ----- Spalten -----
  const defaultCols = o.columns.filter(c => !c.hidden).map(c => c.key);
  let chosen = null;
  function columnKeys() {
    const saved = chosen || prefs.get('columns.' + o.id);
    const known = Array.isArray(saved) ? saved.filter(k => o.columns.some(c => c.key === k)) : [];
    const must = o.columns.filter(c => c.primary && !known.includes(c.key)).map(c => c.key);
    return known.length ? [...must, ...known] : defaultCols;
  }
  const wantedCols = () => columnKeys().map(k => o.columns.find(c => c.key === k));
  const visibleCols = () => wantedCols().filter(c => !hidden.has(c.key));

  // ----- Aufbau -----
  const root = /** @type {any} */ (h('div', { class: 'tbl list', 'data-list': o.id }));
  const searchInput = o.search === false ? null : /** @type {HTMLInputElement} */ (h('input', {
    type: 'search', class: 'input tbl-filter', value: state.q || '', autocomplete: 'off', spellcheck: 'false',
    placeholder: t(typeof o.search === 'string' ? o.search : 'ui.list.search'), 'aria-label': t(typeof o.search === 'string' ? o.search : 'ui.list.search') }));
  const filterBar = h('div', { class: 'list-filters' });
  const count = h('span', { class: 'tbl-count', role: 'status' });
  const viewBtn = h('button', { type: 'button', class: 'btn btn-pick btn-quiet list-view', 'aria-haspopup': 'menu' });
  const colBtn = button({ icon: 'columns', title: 'ui.list.columns', kind: 'ghost', attrs: { 'aria-haspopup': 'dialog' } });
  const reloadBtn = button({ icon: 'refresh', title: 'ui.common.refresh', kind: 'ghost', onClick: () => root.reload() });
  const exportBtn = o.exportPath ? button({ icon: 'download', title: 'ui.list.export', kind: 'ghost', attrs: { 'aria-haspopup': 'menu' } }) : null;
  const modeBtn = o.tile ? button({ icon: 'tiles', title: 'ui.list.tiles', kind: 'ghost', pressed: tiled, onClick: () => {
    tiled = !tiled;
    modeBtn.setAttribute('aria-pressed', String(tiled));
    prefs.set('mode.' + o.id, tiled === (o.layout === 'tiles') ? null : tiled ? 'tiles' : 'table').catch(e => toast(e));
    draw();
  } }) : null;
  const bar = h('div', { class: 'tbl-bar' }, viewBtn,
    searchInput ? h('div', { class: 'search-box' }, icon('search', { size: 15 }), searchInput, h('kbd', { class: 'kbd' }, '/')) : null,
    filterBar, h('span', { class: 'grow' }), count, h('span', { class: 'list-tools' }, o.toolbar || [], modeBtn, reloadBtn, exportBtn, colBtn));
  const bulkBar = h('div', { class: 'list-bulk', hidden: true, role: 'toolbar', 'aria-label': t('ui.list.bulkLabel') });
  const thead = h('thead');
  const tbody = h('tbody');
  const colgroup = h('colgroup');
  const tableEl = h('table', { class: 'tbl-table', 'aria-label': o.label, 'aria-busy': 'true' }, colgroup, thead, tbody);
  const tiles = o.tile ? h('div', { class: 'list-tiles', role: 'grid', 'aria-label': o.label, 'aria-multiselectable': bulk.length ? 'true' : undefined, hidden: true }) : null;
  /** Wo die Einträge stehen: Zeilen der Tabelle oder Kacheln. */
  const host = () => (tiled ? tiles : tbody);
  const items = () => /** @type {HTMLElement[]} */ ([...host().children]);
  const foot = h('div', { class: 'list-foot' });
  const newPill = h('button', { type: 'button', class: 'list-new', hidden: true, onclick: () => { scroller.scrollTop = 0; root.reload(); } }, icon('chevronUp', { size: 13 }), t('ui.list.newEntries'));
  const scroller = h('div', { class: 'tbl-scroll' }, tableEl, tiles, foot);
  const body = h('div', { class: 'list-body' }, newPill, scroller);
  add(root, bar, bulkBar, body);
  if (searchInput) registerFilter(searchInput);

  // ----- Zustand und Adresse -----
  function setState(patch, opts = {}) {
    const nextState = { ...state, ...patch };
    for (const k of Object.keys(nextState)) if (nextState[k] == null || nextState[k] === '') delete nextState[k];
    if (!opts.keepView) delete nextState.view;
    if (sameValue(nextState, state)) return;
    state = nextState;
    ctx.setQuery({ ...others(), ...state });
    if (searchInput && document.activeElement !== searchInput) searchInput.value = state.q || '';
    drawFilters();
    drawView();
    first = true;
    load();
  }
  const activeFilters = () => filters.filter(f => state[f.name]);
  const apiQuery = () => ({ ...(o.fixedQuery || {}), ...toApiQuery(filters, { sort: o.sort, ...state }) });

  // ----- Laden -----
  /** Zuletzt gezeichneter Stand. Bringt ein Live-Ereignis dasselbe noch einmal, bleiben die Zeilen stehen: Fokus, Ziehen und Klicks laufen weiter. */
  let drawn = '';
  /** Suche, zu der die Zeilen gehören, und die, deren ersten Treffer die Eingabetaste öffnen soll. */
  let loadedFor = null;
  let openFor = null;
  function openHit() {
    if (openFor && openFor === loadedFor && rows.length) open(rows[0]);
    openFor = null;
  }

  async function load(quiet = false, live = false) {
    ctrl?.abort();
    ctrl = new AbortController();
    const { signal } = ctrl;
    loadingMore = false;
    root.classList.toggle('is-loading', !quiet);
    tableEl.setAttribute('aria-busy', 'true');
    if (!quiet && first && !rows.length) replace(foot, loading());
    try {
      const limit = quiet ? clamp(rows.length, PAGE, MAX_LIMIT) : PAGE;
      const r = await loadPage({ ...apiQuery(), limit }, signal);
      if (signal.aborted) return;
      const seen = JSON.stringify([r.items, r.next, r.total]);
      if (live && !failed && seen === drawn) { newPill.hidden = true; tableEl.setAttribute('aria-busy', 'false'); return; }
      drawn = seen;
      failed = null;
      rows = r.items || [];
      next = r.next || null;
      total = r.total ?? null;
      loadedFor = state.q || null;
      const keys = new Map(rows.map(x => [keyOf(x), x]));
      if (first) scroller.scrollTop = 0;
      // Auswahl: nur noch vorhandene Einträge, mit den neuen Daten
      for (const k of [...selection.keys()]) if (keys.has(k)) selection.set(k, keys.get(k)); else selection.delete(k);
    } catch (e) {
      if (isAbort(e) || signal.aborted) return;
      failed = e;
      if (!quiet) { rows = []; next = null; total = null; }
    }
    first = false;
    newPill.hidden = true;
    root.classList.remove('is-loading');
    tableEl.setAttribute('aria-busy', 'false');
    draw();
    if (openFor === loadedFor) openHit();
  }

  async function loadMore() {
    if (loadingMore || !next || failed) return;
    loadingMore = true;
    const { signal } = ctrl;
    drawFoot();
    try {
      const r = await loadPage({ ...apiQuery(), limit: PAGE, cursor: next }, signal);
      if (signal.aborted) return;
      const known = new Set(rows.map(keyOf));
      const fresh = (r.items || []).filter(x => !known.has(keyOf(x)));
      const from = rows.length;
      rows = rows.concat(fresh);
      drawn = '';
      next = r.next || null;
      add(host(), fresh.map((x, i) => renderItem(x, from + i)));
    } catch (e) {
      if (isAbort(e) || signal.aborted) return;
      failed = e;
    }
    loadingMore = false;
    drawFoot();
    drawCount();
  }

  // ----- Zeichnen -----
  const CHECK_W = 36;
  const ACTIONS_W = 44;
  const minOf = (c) => (typeof c.width === 'number' ? c.width : c.minWidth || 120);

  function fit() {
    const avail = scroller.clientWidth;
    if (!avail) return false;
    const cols = wantedCols();
    let sum = (bulk.length ? CHECK_W : 0) + (o.rowActions ? ACTIONS_W : 0) + cols.reduce((a, c) => a + minOf(c), 0);
    const off = new Set();
    for (const c of cols.filter(x => x.hideBelow && !x.primary).sort((a, b) => b.hideBelow - a.hideBelow)) {
      if (sum <= avail) break;
      off.add(c.key);
      sum -= minOf(c);
    }
    if (off.size === hidden.size && [...off].every(k => hidden.has(k))) return false;
    hidden = off;
    return true;
  }

  function drawHead() {
    const [sortKey, desc] = (state.sort || o.sort || '').startsWith('-') ? [(state.sort || o.sort).slice(1), true] : [state.sort || o.sort || '', false];
    const cols = visibleCols();
    tableEl.style.minWidth = (cols.reduce((a, c) => a + minOf(c), 0) + (bulk.length ? CHECK_W : 0) + (o.rowActions ? ACTIONS_W : 0)) + 'px';
    replace(colgroup, bulk.length ? h('col', { class: 'col-check' }) : null,
      cols.map(c => h('col', { style: c.width ? { width: typeof c.width === 'number' ? c.width + 'px' : c.width } : undefined })),
      o.rowActions ? h('col', { class: 'col-menu' }) : null);
    const tr = h('tr');
    if (bulk.length) {
      const all = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', 'aria-label': t('ui.table.selectAll'), 'data-focus': 'all' }));
      all.checked = rows.length > 0 && rows.every(r => selection.has(keyOf(r)));
      all.indeterminate = !all.checked && selection.size > 0;
      all.addEventListener('change', () => { for (const r of rows) if (all.checked) selection.set(keyOf(r), r); else selection.delete(keyOf(r)); selectionChanged(); });
      tr.append(h('th', { class: 'tbl-check', scope: 'col' }, all));
    }
    for (const c of cols) {
      const field = c.sort === true ? c.key : c.sort;
      const on = field && field === sortKey;
      const label = c.label ? t(c.label) : c.text || '';
      tr.append(h('th', { scope: 'col', class: [c.align === 'end' && 'num'], 'aria-sort': on ? (desc ? 'descending' : 'ascending') : undefined },
        field ? h('button', { type: 'button', class: 'th-sort', 'data-focus': 'sort:' + c.key, onclick: () => { setState({ sort: on && !desc ? '-' + field : on ? field : c.sortDesc ? '-' + field : field }); } },
          h('span', {}, label), icon(on && desc ? 'chevronDown' : 'chevronUp', { size: 12, className: on ? 'sort-on' : 'sort-off' })) : label));
    }
    if (o.rowActions) tr.append(h('th', { scope: 'col', class: 'tbl-actions' }, h('span', { class: 'sr-only' }, t('ui.table.actions'))));
    const focus = thead.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
    thead.replaceChildren(tr);
    if (focus) /** @type {HTMLElement} */ (thead.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus({ preventScroll: true });
  }

  function cell(c, r) {
    let content;
    try {
      content = c.render ? c.render(r) : formatValue(c.value ? c.value(r) : r[c.key], c.format);
      if (content == null || content === '') content = h('span', { class: 'muted' }, '–');
    } catch (e) {
      console.error(e);
      content = '⚠';
    }
    if (c.primary && o.href) content = h('a', { class: 'row-link', href: o.href(r), tabindex: '-1' }, content);
    return h('td', { class: [c.align === 'end' && 'num', c.mono && 'mono', c.wrap && 'wrap'] }, content, c.primary ? underName(wantedCols().filter(x => hidden.has(x.key)), r) : null);
  }

  /** Knopf mit dem Menü eines Eintrags oder null. */
  function moreButton(r) {
    const acts = o.rowActions?.(r).filter(Boolean);
    if (!acts?.length) return null;
    const more = button({ icon: 'more', title: 'ui.table.moreActions', size: 'small', kind: 'ghost', attrs: { 'aria-haspopup': 'menu', tabindex: tiled ? '-1' : undefined } });
    more.addEventListener('click', (e) => { e.stopPropagation(); menu(more, o.rowActions(r).filter(Boolean)); });
    return more;
  }

  function checkbox(r, k) {
    const cb = h('input', { type: 'checkbox', class: 'check', checked: selection.has(k), tabindex: '-1', 'aria-label': t('ui.list.selectNamed', { name: nameOf(r) }) });
    cb.addEventListener('click', (e) => { e.stopPropagation(); toggleSelect(k, e.shiftKey); });
    return cb;
  }

  function renderItem(r, i) {
    const el = tiled ? renderTile(r, i) : renderRow(r, i);
    if (o.drag) {
      el.draggable = true;
      el.addEventListener('dragstart', (e) => {
        const all = selection.has(keyOf(r)) ? [...selection.values()] : [r];
        e.dataTransfer.setData(o.drag.type, JSON.stringify(o.drag.data(all)));
        e.dataTransfer.effectAllowed = 'move';
        if (all.length > 1) {
          const ghost = h('div', { class: 'drag-ghost' }, t('ui.list.selected', { count: all.length }));
          document.body.append(ghost);
          e.dataTransfer.setDragImage(ghost, -8, -8);
          setTimeout(() => ghost.remove());
        }
      });
    }
    return el;
  }

  function renderTile(r, i) {
    const k = keyOf(r);
    return h('div', { role: 'row', dataset: { key: k, i: String(i) }, tabindex: i === active ? '0' : '-1', 'aria-label': nameOf(r), 'aria-selected': bulk.length ? String(selection.has(k)) : undefined,
      class: ['list-tile', selection.has(k) && 'is-selected', k === activeKey && 'is-active', o.rowClass?.(r), o.tileClass?.(r)] },
    h('div', { role: 'gridcell' }, bulk.length ? checkbox(r, k) : null, o.tile(r), moreButton(r)));
  }

  function renderRow(r, i) {
    const k = keyOf(r);
    const tr = h('tr', { dataset: { key: k, i: String(i) }, tabindex: i === active ? '0' : '-1', class: [(o.href || o.onOpen) && 'click', selection.has(k) && 'is-selected', k === activeKey && 'is-active', o.rowClass?.(r)], 'aria-selected': bulk.length ? String(selection.has(k)) : undefined });
    if (bulk.length) tr.append(h('td', { class: 'tbl-check' }, checkbox(r, k)));
    for (const c of visibleCols()) tr.append(cell(c, r));
    if (o.rowActions) tr.append(add(h('td', { class: 'tbl-actions' }), moreButton(r)));
    return tr;
  }

  function draw() {
    const focused = scroller.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement.closest('[data-key]'))?.dataset.key : null;
    const top = scroller.scrollTop;
    fit();
    // ist die Zeile mit dem Fokus weg (gelöscht), geht es an ihrer Stelle mit der nächsten weiter
    const at = focused ? rows.findIndex(r => keyOf(r) === focused) : -1;
    active = clamp(at >= 0 ? at : active, 0, Math.max(0, rows.length - 1));
    drawHead();
    (tiled ? tbody : tiles)?.replaceChildren();
    host().replaceChildren(...rows.map(renderItem));
    tableEl.hidden = tiled || !rows.length;
    if (tiles) tiles.hidden = !tiled || !rows.length;
    root.classList.toggle('is-tiled', tiled);
    colBtn.hidden = tiled;
    scroller.scrollTop = top;
    drawFoot();
    drawCount();
    drawBulk();
    if (focused) focusRowOrSearch();
    // nach dem ersten Zeichnen mit echten Inhalten nachmessen
    if (root.isConnected && scroller.scrollWidth > scroller.clientWidth + 1) scroller.classList.add('is-overflowing'); else scroller.classList.remove('is-overflowing');
  }

  /** Fokus auf die aktive Zeile, ohne Zeilen auf die Suche. */
  function focusRowOrSearch() {
    (items()[active] || searchInput || document.getElementById('main'))?.focus({ preventScroll: true });
  }

  function drawCount() {
    const shown = rows.length;
    const text = failed && !shown ? '' : total != null ? (shown < total ? t('ui.list.countOf', { shown, total }) : t('ui.table.rows', { count: total })) : next ? t('ui.list.countMore', { shown }) : t('ui.table.rows', { count: shown });
    if (count.textContent !== text) count.textContent = text;
  }

  function drawFoot() {
    if (failed) { replace(foot, errorNotice(failed, () => { const e = failed; failed = null; if (rows.length && next && e) loadMore(); else { first = true; load(); } })); return; }
    if (!rows.length) {
      const filtered = !!state.q || activeFilters().length > 0;
      replace(foot, filtered
        ? emptyState({ icon: 'filter', title: t('ui.table.noMatch'), text: t('ui.list.noMatchText'), actions: [{ label: 'ui.table.clearFilter', onClick: clearFilters }] })
        : emptyList());
      return;
    }
    replace(foot, loadingMore ? h('div', { class: 'list-more' }, spinner({ small: true }), t('ui.common.loading'))
      : next ? h('div', { class: 'list-more' }, button({ label: 'ui.list.loadMore', kind: 'quiet', size: 'small', onClick: loadMore })) : null);
  }

  /** Leere Liste: großer Hinweis oder mit { line } nur eine Zeile, wenn die Seite selbst schon mehr zeigt. */
  function emptyList() {
    const empty = typeof o.empty === 'function' ? o.empty() : o.empty;
    return empty?.line ? h('p', { class: 'list-none muted' }, empty.line) : emptyState({ icon: 'table', title: t('ui.table.empty'), ...(empty || {}) });
  }

  // ----- Auswahl und Sammelaktionen -----
  function toggleSelect(k, range) {
    const i = rows.findIndex(r => keyOf(r) === k);
    const on = !selection.has(k);
    const a = range && anchorKey ? rows.findIndex(r => keyOf(r) === anchorKey) : i;
    for (let j = Math.min(a < 0 ? i : a, i); j <= Math.max(a < 0 ? i : a, i); j++) {
      const r = rows[j];
      if (on) selection.set(keyOf(r), r); else selection.delete(keyOf(r));
    }
    anchorKey = k;
    selectionChanged();
  }
  function selectionChanged() {
    drawHead();
    for (const tr of items()) {
      const on = selection.has(tr.dataset.key);
      tr.classList.toggle('is-selected', on);
      tr.setAttribute('aria-selected', String(on));
      const cb = /** @type {HTMLInputElement} */ (tr.querySelector('input.check'));
      if (cb) cb.checked = on;
    }
    drawBulk();
  }
  function drawBulk() {
    if (!bulk.length) return;
    const n = selection.size;
    const was = bulkBar.hidden;
    bulkBar.hidden = !n;
    bar.classList.toggle('is-bulk', !!n);
    if (!n) return;
    const focus = bulkBar.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
    replace(bulkBar, button({ icon: 'close', title: 'ui.list.clearSelection', size: 'small', kind: 'ghost', focus: 'bulk-clear', onClick: () => { selection.clear(); selectionChanged(); focusRowOrSearch(); } }),
      h('span', { class: 'list-bulk-n' }, t('ui.list.selected', { count: n })),
      bulk.map(b => button({ label: b.label, icon: b.icon, size: 'small', kind: b.danger ? 'danger' : undefined, focus: 'bulk:' + b.id, onClick: (e) => runBulk(b, /** @type {HTMLButtonElement} */ (e.currentTarget)) })));
    if (focus) /** @type {HTMLElement} */ (bulkBar.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus({ preventScroll: true });
    if (was) announce(t('ui.list.selected', { count: n }));
  }
  async function runBulk(b, btn) {
    const ids = [...selection.keys()];
    const picked = [...selection.values()];
    const ask = await b.confirm?.(picked);
    if (ask && !await confirm({ danger: b.danger, ...ask })) return;
    const first = rows.findIndex(r => selection.has(keyOf(r)));
    setBusy(btn, true);
    try {
      const r = await b.run(ids, picked);
      for (const x of r?.results || []) if (x.ok) selection.delete(x.id);
      selectionChanged();
      if (first >= 0) active = first;
      await load(true);
      // die Leiste ist weg oder neu gezeichnet: weiter an der Stelle der Auswahl
      const now = document.activeElement;
      if (!now || now === document.body || bulkBar.contains(now)) focusRowOrSearch();
      if (r?.results) {
        const byId = new Map(picked.map(x => [keyOf(x), nameOf(x)]));
        showBulkResult(r, id => byId.get(id) || id, b.done);
      }
    } catch (e) {
      if (!isAbort(e)) toast(e);
    } finally {
      setBusy(btn, false);
    }
  }

  // ----- Filterleiste -----
  function clearFilters() {
    if (searchInput) searchInput.value = '';
    shownFilters.clear();
    setState({ q: null, ...Object.fromEntries(filters.map(f => [f.name, null])) });
  }
  const multiValues = (v) => (v ? v.split(',').map(decodeURIComponent) : []);

  function filterText(f) {
    const v = state[f.name];
    if (!v) return null;
    if (f.type === 'period') return periodLabel(v);
    if (f.type === 'text') return v;
    if (f.type === 'pick') return picksText(v, f.text);
    if (f.type === 'person') return v.includes('~') ? v.slice(v.indexOf('~') + 1) : v;
    const opts = optionList(typeof f.options === 'function' ? f.options() : f.options);
    const picked = f.type === 'multi' ? multiValues(v) : [v];
    const texts = picked.map(x => opts.find(op => String(op.value) === x)?.text ?? x);
    return texts.length > 2 ? t('ui.list.filterCount', { first: texts[0], more: texts.length - 1 }) : texts.join(', ');
  }

  function filterPanel(f, close) {
    const set = (v) => setState({ [f.name]: v });
    if (f.type === 'period') return periodPanel(state[f.name] || null, (v) => { close(); set(v); });
    if (f.type === 'text') {
      const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input', value: state[f.name] || '', autocomplete: 'off', 'aria-label': t(f.label) }));
      const help = f.help ? h('div', { class: 'field-help', id: 'filter-help' }, t(f.help)) : null;
      if (help) input.setAttribute('aria-describedby', help.id);
      const go = () => {
        const value = input.value.trim();
        if (value && f.pattern && !f.pattern.test(value)) { input.setAttribute('aria-invalid', 'true'); help?.classList.replace('field-help', 'field-error'); input.focus(); return; }
        close();
        set(value || null);
      };
      input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); go(); } });
      return h('div', { class: 'pop-form' }, h('div', { class: 'field-label' }, f.pattern ? t(f.label) : t('ui.list.contains', { field: t(f.label) })), input, help, button({ label: 'ui.common.apply', kind: 'primary', size: 'small', onClick: go }));
    }
    if (f.type === 'pick') return pickPanel({
      label: t(f.label), value: state[f.name], text: f.text, onChange: set,
      load: (q, signal) => f.load(q, toApiQuery(filters.filter(x => x !== f), { ...state, q: null }), signal),
    });
    if (f.type === 'person') {
      const p = personPicker({ single: true, kind: f.kind, onChange: (v) => { close(); set(v[0] ? v[0].id + '~' + v[0].name : null); } });
      return h('div', { class: 'pop-form pop-wide' }, h('div', { class: 'field-label' }, t(f.label)), p);
    }
    const opts = optionList(typeof f.options === 'function' ? f.options() : f.options);
    if (f.type === 'multi') {
      const cur = new Set(multiValues(state[f.name]));
      const later = debounce(() => set([...cur].map(encodeURIComponent).join(',') || null), 250);
      return h('div', { class: 'pop-list' }, opts.length ? opts.map(op => {
        const cb = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: cur.has(String(op.value)) }));
        cb.addEventListener('change', () => { if (cb.checked) cur.add(String(op.value)); else cur.delete(String(op.value)); later(); });
        return h('label', { class: 'pop-check' }, cb, h('span', {}, op.text));
      }) : h('p', { class: 'muted small' }, t('ui.form.nothingToChoose')));
    }
    return h('div', { class: 'pop-list' }, h('button', { type: 'button', class: 'pop-item', 'aria-pressed': String(!state[f.name]), onclick: () => { close(); set(null); } }, t('ui.list.all')),
      opts.map(op => h('button', { type: 'button', class: 'pop-item', 'aria-pressed': String(state[f.name] === String(op.value)), onclick: () => { close(); set(String(op.value)); } }, op.text)));
  }

  function drawFilters() {
    const shown = filters.filter(f => f.pinned || state[f.name] || shownFilters.has(f.name));
    const more = filters.filter(f => !shown.includes(f));
    const focus = filterBar.contains(document.activeElement) ? /** @type {HTMLElement} */ (document.activeElement).dataset.focus : null;
    replace(filterBar, shown.map(f => {
      const text = filterText(f);
      const b = h('button', { type: 'button', class: ['btn btn-pick btn-filter', text && 'is-on'], 'aria-haspopup': 'dialog', 'aria-expanded': 'false', 'data-focus': 'filter:' + f.name },
        h('span', { class: 'btn-label' }, h('span', { class: 'filter-name' }, t(f.label) + (text ? ':' : '')), text ? h('span', { class: 'filter-value' }, text) : null), icon('chevronDown', { size: 13 }));
      b.addEventListener('click', () => popover(b, (close) => filterPanel(f, close), { label: t(f.label) }));
      return b;
    }), more.length ? (() => {
      const b = button({ icon: 'plus', label: 'ui.list.addFilter', kind: 'ghost', focus: 'filter+', attrs: { 'aria-haspopup': 'menu' } });
      const entry = (f) => ({ label: f.label, onClick: () => { shownFilters.add(f.name); drawFilters(); /** @type {HTMLElement} */ (filterBar.querySelector('[data-focus="filter:' + CSS.escape(f.name) + '"]'))?.click(); } });
      b.addEventListener('click', () => menu(b, more.flatMap((f, i) => [f.group && f.group !== more[i - 1]?.group ? { heading: t(f.group) } : null, entry(f)]).filter(Boolean)));
      return b;
    })() : null,
    activeFilters().length || state.q ? button({ label: 'ui.list.reset', kind: 'ghost', focus: 'filter-reset', className: 'list-reset', onClick: clearFilters }) : null);
    if (focus) /** @type {HTMLElement} */ (filterBar.querySelector('[data-focus="' + CSS.escape(focus) + '"]') || searchInput)?.focus({ preventScroll: true });
  }

  // ----- Ansichten -----
  const viewQuery = () => { const { view: _v, ...rest } = state; return rest; };
  function currentView() {
    const all = [...(o.views || []), ...store.items()];
    return all.find(v => v.id === state.view) || all.find(v => sameValue(v.query, viewQuery())) || null;
  }
  function drawView() {
    const v = currentView();
    replace(viewBtn, icon('list', { size: 15 }), h('span', { class: 'btn-label' }, v ? (v.label ? t(v.label) : v.name) : Object.keys(viewQuery()).length ? t('ui.view.custom') : t('ui.view.all')), icon('chevronDown', { size: 13 }));
  }
  function applyView(v) {
    if (v?.columns) { chosen = v.columns; }
    const clean = Object.fromEntries([...names].map(k => [k, null]));
    if (searchInput) searchInput.value = v?.query.q || '';
    setState({ ...clean, ...(v?.query || {}), view: v?.name ? v.id : null }, { keepView: true });
    draw();
  }
  viewBtn.addEventListener('click', () => {
    const cur = currentView();
    const entry = (v) => ({ text: v.name, checked: cur?.id === v.id, onClick: () => applyView(v) });
    const own = store.items();
    menu(viewBtn, [
      { text: t('ui.view.all'), checked: !cur && !Object.keys(viewQuery()).length, onClick: () => applyView(null) },
      ...(o.views || []).map(v => ({ label: v.label, checked: cur?.id === v.id, onClick: () => applyView(v) })),
      ...(own.length ? [null, { heading: t('ui.view.own') }, ...own.map(entry)] : []),
      null,
      { label: 'ui.view.save', icon: 'save', onClick: saveView },
      cur?.name && cur.editable !== false ? { label: 'ui.view.delete', icon: 'trash', danger: true, onClick: () => deleteView(cur) } : null,
    ].filter((x, i, a) => x || i < a.length - 1));
  });
  async function saveView() {
    const cur = currentView();
    const v = await askView(store, cur?.name && cur.editable !== false ? cur : null, () => ({ query: viewQuery(), columns: columnKeys() }));
    if (!v) return;
    state = { ...state, view: v.id };
    ctx.setQuery({ ...others(), ...state });
    drawView();
  }
  async function deleteView(v) {
    if (!await confirm({ title: t('ui.view.delete'), text: t('ui.view.deleteText', { name: v.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
    try {
      await store.remove(v);
      applyView(null);
    } catch (e) { toast(e); }
  }
  // Ansichten vom Server kommen später; ein Verweis nur mit „view“ öffnet die Ansicht dann
  store.load?.(ctx.signal).then(() => {
    const v = state.view && store.items().find(x => x.id === state.view);
    if (v && !Object.keys(viewQuery()).length) applyView(v); else { if (v?.columns) { chosen = v.columns; if (rows.length) draw(); } drawView(); }
  }).catch(e => { if (!isAbort(e)) console.warn(e); });

  // ----- Spaltenwahl -----
  colBtn.addEventListener('click', () => popover(colBtn, () => {
    const box = h('div', { class: 'pop-cols' });
    const order = [...columnKeys(), ...o.columns.map(c => c.key).filter(k => !columnKeys().includes(k))];
    const on = new Set(columnKeys());
    const save = () => {
      chosen = order.filter(k => on.has(k));
      prefs.set('columns.' + o.id, sameValue(chosen, defaultCols) ? null : chosen).catch(e => toast(e));
      hidden = new Set();
      draw();
    };
    const move = (k, d) => { const i = order.indexOf(k); const j = i + d; if (j < 0 || j >= order.length) return; order.splice(i, 1); order.splice(j, 0, k); save(); paint(k + ':' + d); };
    const paint = (focus) => {
      replace(box, h('div', { class: 'section-label' }, t('ui.list.columns')), order.map((k, i) => {
        const c = o.columns.find(x => x.key === k);
        const cb = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: on.has(k), disabled: !!c.primary }));
        cb.addEventListener('change', () => { if (cb.checked) on.add(k); else on.delete(k); save(); });
        const name = c.label ? t(c.label) : c.text;
        return h('div', { class: 'pop-col' }, h('label', { class: 'pop-check' }, cb, h('span', {}, name)),
          h('button', { type: 'button', class: 'btn btn-ghost btn-small btn-icon', disabled: i === 0, 'data-focus': k + ':-1', 'aria-label': t('ui.list.moveUp', { name }), title: t('ui.list.moveUp', { name }), onclick: () => move(k, -1) }, icon('chevronUp', { size: 13 })),
          h('button', { type: 'button', class: 'btn btn-ghost btn-small btn-icon', disabled: i === order.length - 1, 'data-focus': k + ':1', 'aria-label': t('ui.list.moveDown', { name }), title: t('ui.list.moveDown', { name }), onclick: () => move(k, 1) }, icon('chevronDown', { size: 13 })));
      }), button({ label: 'ui.list.columnsReset', kind: 'quiet', size: 'small', onClick: () => { order.splice(0, order.length, ...defaultCols, ...o.columns.map(c => c.key).filter(k => !defaultCols.includes(k))); on.clear(); for (const k of defaultCols) on.add(k); save(); paint(); } }));
      if (focus) /** @type {HTMLElement} */ (box.querySelector('[data-focus="' + CSS.escape(focus) + '"]'))?.focus();
    };
    paint();
    return box;
  }, { label: t('ui.list.columns'), align: 'end' }));

  // ----- Export -----
  exportBtn?.addEventListener('click', () => menu(exportBtn, (o.exportFormats || ['csv']).map(format => ({
    text: t('ui.list.exportAs', { format: format.toUpperCase() }), icon: 'download',
    onClick: async () => {
      const stop = toast(t('ui.list.exporting'), 'info', { duration: 60_000 });
      try { await download(o.exportPath, { query: { ...apiQuery(), format, language: ctx.lang() } }); } catch (e) { if (!isAbort(e)) toast(e); } finally { stop(); }
    },
  }))));

  // ----- Bedienung -----
  scroller.addEventListener('focusin', (e) => {
    const tr = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('[data-key]'));
    if (!tr?.dataset.i || Number(tr.dataset.i) === active) return;
    host().querySelector(':scope > [tabindex="0"]')?.setAttribute('tabindex', '-1');
    active = Number(tr.dataset.i);
    tr.tabIndex = 0;
  });
  const open = (r) => { if (o.onOpen) o.onOpen(r); else if (o.href) location.hash = o.href(r); };
  function moveTo(i) {
    active = clamp(i, 0, rows.length - 1);
    for (const tr of host().querySelectorAll(':scope > [tabindex="0"]')) /** @type {HTMLElement} */ (tr).tabIndex = -1;
    const tr = items()[active];
    if (tr) { tr.tabIndex = 0; tr.focus(); tr.scrollIntoView({ block: 'nearest' }); }
    if (active > rows.length - 5) loadMore();
  }
  /** Auswahl oder, ohne eine, der Eintrag mit dem Fokus. */
  const chosenRows = () => (selection.size ? [...selection.values()] : rows[active] ? [rows[active]] : []);
  scroller.addEventListener('click', (e) => {
    const target = /** @type {HTMLElement} */ (e.target);
    const tr = /** @type {HTMLElement} */ (target.closest('[data-key]'));
    if (!tr || target.closest('button, input, select, a:not(.row-link)')) return;
    if (e.ctrlKey || e.metaKey) { if (bulk.length && !target.closest('a')) toggleSelect(tr.dataset.key, false); return; }
    if (e.shiftKey && bulk.length) { e.preventDefault(); toggleSelect(tr.dataset.key, true); return; }
    if (getSelection()?.toString()) return;
    e.preventDefault();
    active = Number(tr.dataset.i);
    open(rows[active]);
  });
  if (o.contextMenu) scroller.addEventListener('contextmenu', (e) => {
    const tr = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('[data-key]'));
    const row = tr && rows[Number(tr.dataset.i)];
    const acts = row && o.rowActions?.(row).filter(Boolean);
    if (!acts?.length) return;
    e.preventDefault();
    active = Number(tr.dataset.i);
    tr.focus({ preventScroll: true });
    menu(/** @type {HTMLElement} */ (tr.querySelector('[aria-haspopup=menu]')) || tr, acts, e.button === 2 ? { x: e.clientX, y: e.clientY } : undefined);
  });
  scroller.addEventListener('keydown', (e) => {
    const target = /** @type {HTMLElement} */ (e.target);
    if (!target.dataset.key || target.parentElement !== host()) return;
    active = Number(target.dataset.i);
    const across = tiled ? Math.max(1, items().findIndex(x => x.offsetTop > items()[0].offsetTop)) : 1;
    const page = Math.max(1, Math.floor(scroller.clientHeight / (tiled ? target.offsetHeight : 34)) - (tiled ? 0 : 2)) * across;
    const to = { ArrowDown: active + across, ArrowUp: active - across, PageDown: active + page, PageUp: active - page, Home: 0, End: rows.length - 1, ...(tiled ? { ArrowRight: active + 1, ArrowLeft: active - 1 } : {}) }[e.key];
    if (to !== undefined) { e.preventDefault(); moveTo(to); return; }
    if (e.key === 'Enter') { e.preventDefault(); open(rows[active]); }
    else if (e.key === ' ' && bulk.length) { e.preventDefault(); toggleSelect(target.dataset.key, e.shiftKey); }
    else if (e.key.toLowerCase() === 'a' && (e.ctrlKey || e.metaKey) && bulk.length) { e.preventDefault(); for (const r of rows) selection.set(keyOf(r), r); selectionChanged(); }
    else if (e.key === 'Escape' && selection.size) { e.preventDefault(); selection.clear(); selectionChanged(); }
    else if (o.onKey?.(e, chosenRows())) e.preventDefault();
  });
  scroller.addEventListener('scroll', () => { if (next && !failed && scroller.scrollTop + scroller.clientHeight > scroller.scrollHeight - 400) loadMore(); }, { passive: true });
  if (searchInput) {
    const go = debounce(() => setState({ q: searchInput.value.trim() || null }), 250);
    searchInput.addEventListener('input', () => { openFor = null; go(); });
    searchInput.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && searchInput.value) { e.preventDefault(); e.stopPropagation(); searchInput.value = ''; go(); }
      else if (e.key === 'ArrowDown' && rows.length) { e.preventDefault(); moveTo(0); }
      else if (e.key === 'Enter') {
        e.preventDefault();
        go.cancel();
        const q = searchInput.value.trim() || null;
        openFor = o.openFirst ? q : null;
        if (loadedFor === q) openHit(); else setState({ q });
      }
    });
    ctx.onDispose(() => go.cancel());
  }
  const ro = new ResizeObserver(() => { if (rows.length && fit()) draw(); });
  ro.observe(scroller);
  ctx.onDispose(() => { ro.disconnect(); ctrl?.abort(); });

  // ----- Live -----
  const refresh = debounce(() => { if (scroller.scrollTop > 200 || rows.length > MAX_LIMIT) newPill.hidden = false; else load(true, true); }, 400);
  for (const topic of [o.live || []].flat()) ctx.onDispose(live.on(topic, refresh));
  if (o.live) ctx.onDispose(live.onResync(refresh));
  ctx.onDispose(() => refresh.cancel());

  root.reload = () => load(true);
  // ein anderer Ort derselben Liste: von vorn, ohne Auswahl
  root.restart = () => { selection.clear(); rows = []; drawn = ''; active = 0; first = true; draw(); load(); };
  root.rows = () => rows.slice();
  root.selection = () => [...selection.values()];
  root.select = (keys) => { selection.clear(); for (const r of rows) if (keys.includes(keyOf(r))) selection.set(keyOf(r), r); selectionChanged(); };
  root.getQuery = apiQuery;
  root.setActive = (key) => {
    activeKey = key;
    for (const tr of items()) tr.classList.toggle('is-active', tr.dataset.key === key);
  };
  root.focusRow = (key) => { const i = rows.findIndex(r => keyOf(r) === key); if (i >= 0) moveTo(i); };
  root.applyQuery = (query) => {
    // Zurück/Vorwärts im Browser: Adresse ist führend
    const next_ = Object.fromEntries(Object.entries(query).filter(([k]) => names.has(k)));
    if (sameValue(next_, state)) return;
    state = next_;
    if (searchInput) searchInput.value = state.q || '';
    drawFilters(); drawView();
    first = true;
    load();
  };
  drawFilters();
  drawView();
  load();
  return root;
}
