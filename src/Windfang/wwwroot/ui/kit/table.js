// SPDX-License-Identifier: MIT
// Tabelle für Daten, die schon ganz im Browser sind (Filter, Sortierung, CSV, virtuelles Scrollen). Für lange Listen vom
// Server gibt es dataList() (list.js). Beschreibung: ui/KIT.md.

import { t, tx, fmt, getLanguage } from '../i18n.js';
import { icon } from '../icons.js';
import { saveBlob } from '../api.js';
import { clamp, compareValues, debounce, matchQuery, num, toCsv } from '../util.js';
import { h, replace } from './dom.js';
import { button, emptyState, keepFocus, registerFilter, underName } from './controls.js';
import { menu } from './dialog.js';

// ---------- Tabelle ----------

function columnValue(c) {
  if (typeof c.value === 'function') return c.value;
  return (r) => r?.[c.key];
}

function displayText(c, r) {
  const v = columnValue(c)(r);
  return formatValue(v, c.format);
}

/** Wert einer Zelle als Text (format: number, integer, dateTime, date, time, bytes, duration, relative, Funktion). */
export function formatValue(v, format) {
  if (v == null || v === '') return '';
  if (typeof format === 'function') return format(v);
  switch (format) {
    case 'number': return fmt.number(v);
    case 'integer': return fmt.integer(v);
    case 'dateTime': return fmt.dateTimeShort(v);
    case 'dateTimeSeconds': return fmt.dateTime(v);
    case 'date': return fmt.date(v);
    case 'time': return fmt.time(v);
    case 'bytes': return fmt.bytes(num(v));
    case 'duration': return fmt.duration(num(v));
    case 'relative': return fmt.relative(v);
    case 'code': return fmt.code(v);
    default: break;
  }
  if (typeof v === 'number') return fmt.number(v);
  if (v instanceof Date) return fmt.dateTime(v);
  if (typeof v === 'object' && typeof v.key === 'string') return tx(v);
  return String(v);
}

function csvValue(c, r) {
  if (typeof c.csv === 'function') return c.csv(r);
  const v = columnValue(c)(r);
  if (v != null && typeof v === 'object' && !(v instanceof Date) && typeof v.key === 'string') return tx(v);
  return v;
}

/**
 * Tabelle mit Filter (Taste /), Sortierung, virtuellem Scrollen, Zeilenaktionen, CSV-Export (Formelschutz) und
 * Ausblenden von Spalten bei schmalem Fenster. Pfeiltasten bewegen die aktive Zeile, Enter öffnet sie.
 * Spalte: { key, label (Schlüssel) | text (fertig), value(row), render(row) → Node|string, format, align: 'end', mono, wrap
 *   (Zeilenumbruch erlauben, sonst einzeilig), width (px oder CSS), minWidth (px, Schätzung für Spalten ohne px-Breite,
 *   Standard 120), hideBelow (entbehrlich: Rang beim Ausblenden, größere Zahl = früher; Richtwert ist die Tabellenbreite
 *   in px, unter der sie meist nicht mehr passt), under(row) (steht unter dem Inhalt der ersten Spalte, solange die Spalte
 *   ausgeblendet ist), sortable (Standard true), filterable (Standard true), csv (false oder Funktion), className }
 * Schmale Fenster: Entbehrliche Spalten werden nach Rang ausgeblendet, bis die Spalten in die Breite passen (erst über die
 *   Summe der Breiten geschätzt, dann gemessen). Die Spalte der Zeilenaktionen bleibt immer und klebt rechts, wenn die
 *   Tabelle trotzdem waagerecht scrollt.
 * Zeilenaktion: { id, label (Schlüssel), icon, onClick(row), danger, hidden(row), disabled(row) }
 * Beim Neuzeichnen bleibt der Tastaturfokus auf demselben Element (gleiche Zeile, gleiche Spalte bzw. Zeilenaktion).
 * Virtuelle Tabellen messen die Zeilenhöhe selbst (rowHeight ist nur der Startwert und wird als CSS-Variable --row-h
 * gesetzt, damit Rechnung und Darstellung nicht auseinanderlaufen).
 * @param {{columns: object[], rows?: object[], key?: string|((r: any) => string), filter?: boolean, sort?: {key: string, dir?: 'asc'|'desc'},
 *   virtual?: boolean|'auto', rowHeight?: number, maxHeight?: string, onRowClick?: (row: any, e: Event) => void,
 *   rowActions?: object[]|((row: any) => object[]), empty?: object|Node, csvName?: string, toolbar?: Node[],
 *   selectable?: boolean, onSelectionChange?: (keys: string[]) => void, rowClass?: (row: any) => string, label?: string,
 *   className?: string, query?: string, onQueryChange?: (q: string) => void}} o
 * @returns {HTMLElement & {update: (rows: object[]) => void, refresh: () => void, refreshCells: (keys: string[]) => void,
 *   setQuery: (q: string) => void, focusFilter: () => void, getView: () => object[], getSelection: () => string[],
 *   clearSelection: () => void, select: (keys: string[]) => void, exportCsv: () => void}}
 */
export function table(o) {
  const cols = o.columns;
  const keyOf = typeof o.key === 'function' ? o.key : (r) => String(r?.[o.key || 'id']);
  let rowH = o.rowHeight || 34;
  let measured = false;
  const collator = new Intl.Collator(getLanguage(), { numeric: true, sensitivity: 'base' });
  let rows = o.rows || [];
  let view = [];
  let query = o.query || '';
  let sort = o.sort ? { key: o.sort.key, dir: o.sort.dir || 'asc' } : null;
  let hidden = new Set();
  let active = 0;
  let searchIndex = new Map();
  const selection = new Set();
  const virtual = () => o.virtual === true || ((o.virtual ?? 'auto') === 'auto' && rows.length > 300);

  const root = /** @type {any} */ (h('div', { class: ['tbl', o.className] }));
  const filterInput = o.filter !== false
    ? h('input', { type: 'search', class: 'input tbl-filter', placeholder: t('ui.table.filter'), 'aria-label': t('ui.table.filterLabel'), autocomplete: 'off', spellcheck: 'false', value: query })
    : null;
  const count = h('span', { class: 'tbl-count' });
  const toolbar = h('div', { class: 'tbl-bar' },
    filterInput ? h('div', { class: 'search-box' }, icon('search', { size: 15 }), filterInput, h('kbd', { class: 'kbd' }, '/')) : null,
    count,
    h('span', { class: 'grow' }),
    o.toolbar || [],
    o.csvName ? button({ icon: 'download', label: 'ui.table.csv', size: 'small', onClick: () => root.exportCsv() }) : null);
  const colgroup = h('colgroup');
  const thead = h('thead');
  const tbody = h('tbody');
  const tableEl = h('table', { class: 'tbl-table', 'aria-label': o.label });
  tableEl.style.setProperty('--row-h', rowH + 'px');
  tableEl.append(colgroup, thead, tbody);
  const scroller = h('div', { class: 'tbl-scroll' }, tableEl);
  if (o.maxHeight) scroller.style.maxHeight = o.maxHeight;
  const emptyHost = h('div', { class: 'tbl-empty', hidden: true });
  root.append(toolbar, scroller, emptyHost);
  if (filterInput) registerFilter(filterInput);

  const visibleCols = () => cols.filter(c => !hidden.has(c.key));
  // entbehrliche Spalten in der Reihenfolge, in der sie ausgeblendet werden
  const optionalCols = cols.filter(c => c.hideBelow).sort((a, b) => b.hideBelow - a.hideBelow);
  const actionsOf = (r) => (typeof o.rowActions === 'function' ? o.rowActions(r) : o.rowActions || []).filter(a => !a.hidden || !a.hidden(r));

  function rebuildIndex() {
    searchIndex = new Map();
    for (const r of rows) searchIndex.set(r, cols.filter(c => c.filterable !== false).map(c => displayText(c, r)).join(' \u0001 '));
  }

  /** Filtert und sortiert neu. Die aktive Zeile bleibt dieselbe (nach Schlüssel), außer resetActive. */
  function compute(resetActive = false) {
    const activeKey = !resetActive && view[active] ? keyOf(view[active]) : null;
    let v = rows;
    if (query.trim()) v = v.filter(r => matchQuery(searchIndex.get(r) ?? '', query));
    if (sort) {
      const c = cols.find(x => x.key === sort.key);
      if (c) {
        const get = columnValue(c);
        const dir = sort.dir === 'desc' ? -1 : 1;
        const isEmpty = (x) => x == null || x === '';
        v = v.map((r, i) => ({ r, i, k: get(r) })).sort((a, b) => {
          const ea = isEmpty(a.k); const eb = isEmpty(b.k);
          if (ea || eb) return ea === eb ? a.i - b.i : ea ? 1 : -1;
          const x = compareValues(a.k, b.k, collator);
          return x === 0 ? a.i - b.i : dir * x;
        }).map(x => x.r);
      }
    }
    view = v;
    if (resetActive) active = 0;
    else if (activeKey != null) {
      const i = view.findIndex(r => keyOf(r) === activeKey);
      if (i >= 0) active = i;
    }
    active = clamp(active, 0, Math.max(0, view.length - 1));
    const text = query.trim() ? t('ui.table.count', { shown: view.length, total: rows.length }) : t('ui.table.rows', { count: rows.length });
    if (count.textContent !== text) count.textContent = text;
  }

  function renderHead() {
    const vis = visibleCols();
    // Mindestbreite: die Spalten werden nie schmaler als geschätzt (sonst schneidet die feste Aufteilung sie ab)
    tableEl.style.minWidth = minWidthOf(vis) + 'px';
    replace(colgroup,
      o.selectable ? h('col', { class: 'col-check' }) : null,
      ...vis.map(c => { const col = h('col'); if (c.width) col.style.width = typeof c.width === 'number' ? c.width + 'px' : c.width; return col; }),
      o.rowActions ? h('col', { style: { width: ACTIONS_W + 'px' } }) : null);
    const tr = h('tr');
    if (o.selectable) {
      const all = h('input', { type: 'checkbox', class: 'check', 'aria-label': t('ui.table.selectAll'), 'data-focus': 'tbl-all' });
      all.checked = view.length > 0 && view.every(r => selection.has(keyOf(r)));
      all.indeterminate = !all.checked && view.some(r => selection.has(keyOf(r)));
      all.addEventListener('change', () => {
        for (const r of view) { if (all.checked) selection.add(keyOf(r)); else selection.delete(keyOf(r)); }
        selectionChanged();
      });
      tr.append(h('th', { class: 'tbl-check', scope: 'col' }, all));
    }
    for (const c of vis) {
      const sortable = c.sortable !== false;
      const dir = sort?.key === c.key ? sort.dir : null;
      const th = h('th', { scope: 'col', class: [c.align === 'end' && 'num', c.className], 'aria-sort': dir ? (dir === 'asc' ? 'ascending' : 'descending') : undefined });
      const label = c.label ? t(c.label) : c.text || '';
      if (sortable) {
        th.append(h('button', { type: 'button', class: 'th-sort', 'data-focus': 'sort:' + c.key, onclick: () => toggleSort(c.key) },
          h('span', {}, label), icon(dir === 'desc' ? 'chevronDown' : 'chevronUp', { size: 12, className: dir ? 'sort-on' : 'sort-off' })));
      } else th.append(label);
      tr.append(th);
    }
    if (o.rowActions) tr.append(h('th', { scope: 'col', class: 'tbl-actions' }, h('span', { class: 'sr-only' }, t('ui.table.actions'))));
    keepFocus(thead, () => thead.replaceChildren(tr));
  }

  function toggleSort(key) {
    sort = sort?.key === key ? { key, dir: sort.dir === 'asc' ? 'desc' : 'asc' } : { key, dir: 'asc' };
    compute();
    renderHead();
    renderBody();
  }

  function selectionChanged() {
    o.onSelectionChange?.([...selection]);
    renderHead();
    renderBody();
  }

  function cell(c, r) {
    let content;
    try {
      content = c.render ? c.render(r) : displayText(c, r);
    } catch (e) {
      console.error(e);
      content = '⚠';
    }
    const td = h('td', { class: [c.align === 'end' && 'num', c.mono && 'mono', c.wrap && 'wrap', c.className], dataset: { col: c.key } }, content,
      c === cols[0] ? underName(cols.filter(x => hidden.has(x.key)), r) : null);
    if (virtual() && typeof content === 'string' && content.length > 20) td.title = content;
    return td;
  }

  function actionCell(r) {
    const acts = actionsOf(r);
    const td = h('td', { class: 'tbl-actions', dataset: { col: '__actions' } });
    if (!acts.length) return td;
    const inline = acts.length <= 2 ? acts : [];
    for (const a of inline) {
      td.append(button({ icon: a.icon || 'arrowRight', title: a.label, size: 'small', kind: a.danger ? 'ghost-danger' : 'ghost', disabled: a.disabled?.(r), attrs: { 'data-action': a.id || a.label }, onClick: (e) => { e.stopPropagation(); a.onClick(r); } }));
    }
    if (acts.length > 2) {
      const more = button({ icon: 'more', title: 'ui.table.moreActions', size: 'small', kind: 'ghost', attrs: { 'aria-haspopup': 'menu', 'data-action': '__more' } });
      more.addEventListener('click', (e) => {
        e.stopPropagation();
        menu(more, acts.map(a => ({ label: a.label, icon: a.icon, danger: a.danger, disabled: a.disabled?.(r), onClick: () => a.onClick(r) })));
      });
      td.append(more);
    }
    return td;
  }

  function renderRow(r, i) {
    const k = keyOf(r);
    const sel = selection.has(k);
    const tr = h('tr', {
      'data-i': String(i),
      dataset: { key: k },
      tabindex: i === active ? '0' : '-1',
      class: [o.onRowClick && 'click', sel && 'is-selected', o.rowClass?.(r)],
      'aria-selected': o.selectable ? String(sel) : undefined,
    });
    if (o.selectable) {
      const cb = h('input', { type: 'checkbox', class: 'check', checked: sel, 'aria-label': t('ui.table.selectRow'), tabindex: '-1' });
      cb.addEventListener('click', (e) => e.stopPropagation());
      cb.addEventListener('change', () => { if (cb.checked) selection.add(k); else selection.delete(k); selectionChanged(); });
      tr.append(h('td', { class: 'tbl-check', dataset: { col: '__check' } }, cb));
    }
    for (const c of visibleCols()) tr.append(cell(c, r));
    if (o.rowActions) tr.append(actionCell(r));
    return tr;
  }

  function spacer(px, n) {
    const td = h('td', { colspan: String(n) });
    td.style.height = px + 'px';
    return h('tr', { class: 'tbl-spacer', 'aria-hidden': 'true' }, td);
  }

  let renderedFocus = false;

  // ----- Spalten einpassen -----
  const CHECK_W = 36;
  // nur so breit wie ihre Knöpfe, damit auf schmalen Fenstern Platz für den Inhalt bleibt
  const ACTIONS_W = Array.isArray(o.rowActions) && o.rowActions.length !== 2 ? 44 : 76;
  const MIN_COL_W = 120;

  /** Geschätzte Mindestbreite der Tabelle mit diesen Spalten (px-Breiten, sonst minWidth). */
  function minWidthOf(visible) {
    let sum = (o.selectable ? CHECK_W : 0) + (o.rowActions ? ACTIONS_W : 0);
    for (const c of visible) sum += typeof c.width === 'number' ? c.width : (c.minWidth || MIN_COL_W);
    return sum;
  }

  function setHidden(next) {
    if (next.size === hidden.size && [...next].every(k => hidden.has(k))) return false;
    hidden = next;
    renderHead();
    renderBody();
    return true;
  }

  const overflowing = () => !scroller.hidden && scroller.clientWidth > 0 && scroller.scrollWidth > scroller.clientWidth + 1;

  /**
   * Passt die Spalten an die verfügbare Breite an: entbehrliche Spalten nach Rang ausblenden, bis die geschätzte
   * Mindestbreite passt, danach messen und weiter ausblenden, solange der Inhalt überläuft. true, wenn neu gezeichnet.
   */
  function fitColumns(avail) {
    const next = new Set();
    for (const c of optionalCols) {
      if (minWidthOf(cols.filter(x => !next.has(x.key))) <= avail) break;
      next.add(c.key);
    }
    const changed = setHidden(next);
    return hideWhileOverflowing() || changed;
  }

  /** Läuft der Inhalt trotzdem über (lange Texte), weitere entbehrliche Spalten ausblenden. Nie die Zeilenaktionen. */
  function hideWhileOverflowing() {
    let changed = false;
    for (const c of optionalCols) {
      if (!overflowing()) break;
      if (hidden.has(c.key)) continue;
      changed = setHidden(new Set([...hidden, c.key])) || changed;
    }
    scroller.classList.toggle('is-overflowing', overflowing());
    return changed;
  }

  // ----- Fokus über das Neuzeichnen retten: gleiche Zeile (Schlüssel), gleiche Spalte bzw. Aktion -----
  const FOCUSABLE_IN_CELL = 'a[href], button, input, select, textarea, [tabindex]';

  function focusMemo() {
    const a = /** @type {HTMLElement} */ (document.activeElement);
    if (!a || !tbody.contains(a)) return null;
    const tr = /** @type {HTMLElement} */ (a.closest('tr[data-i]'));
    if (!tr) return null;
    if (a === tr) return { key: tr.dataset.key };
    const td = /** @type {HTMLElement} */ (a.closest('td'));
    const action = /** @type {HTMLElement} */ (a.closest('[data-action]'))?.dataset.action;
    return { key: tr.dataset.key, col: td?.dataset.col, action, idx: td ? [...td.querySelectorAll(FOCUSABLE_IN_CELL)].indexOf(a) : -1 };
  }

  function focusInCell(td, m) {
    if (!td) return false;
    let target = null;
    if (m.action) target = [...td.querySelectorAll('[data-action]')].find(x => /** @type {HTMLElement} */ (x).dataset.action === m.action);
    if (!target) {
      const list = [...td.querySelectorAll(FOCUSABLE_IN_CELL)];
      target = list[m.idx] || list[0] || null;
    }
    if (!target || /** @type {any} */ (target).disabled) return false;
    /** @type {HTMLElement} */ (target).focus({ preventScroll: true });
    return true;
  }

  function restoreRowFocus(m) {
    const tr = [...tbody.rows].find(x => x.dataset.key === m.key && x.dataset.i != null);
    if (!tr) return false;
    if (m.col && focusInCell([...tr.cells].find(c => c.dataset.col === m.col), m)) return true;
    tr.focus({ preventScroll: true });
    return true;
  }

  function renderBody() {
    const memo = renderedFocus ? null : focusMemo();
    const empty = !view.length;
    scroller.hidden = empty && rows.length === 0 && !!o.empty;
    emptyHost.hidden = !empty;
    if (empty) {
      tbody.replaceChildren();
      if (rows.length === 0) {
        emptyHost.replaceChildren(o.empty instanceof Node ? o.empty : emptyState({ icon: 'table', title: t('ui.table.empty'), compact: true, ...(o.empty || {}) }));
      } else {
        emptyHost.replaceChildren(emptyState({ icon: 'filter', title: t('ui.table.noMatch'), compact: true, actions: [{ label: 'ui.table.clearFilter', size: 'small', onClick: () => root.setQuery('') }] }));
      }
      renderedFocus = false;
      if (memo) (filterInput || document.getElementById('main'))?.focus({ preventScroll: true });
      return;
    }
    const n = visibleCols().length + (o.selectable ? 1 : 0) + (o.rowActions ? 1 : 0);
    if (virtual()) {
      tableEl.classList.add('is-virtual');
      if (!o.maxHeight && !scroller.style.maxHeight) scroller.style.maxHeight = 'min(70vh, 720px)';
      const top = scroller.scrollTop;
      const viewH = scroller.clientHeight || 600;
      const start = Math.max(0, Math.floor(top / rowH) - 10);
      const end = Math.min(view.length, Math.ceil((top + viewH) / rowH) + 10);
      const parts = [];
      if (start > 0) parts.push(spacer(start * rowH, n));
      for (let i = start; i < end; i++) parts.push(renderRow(view[i], i));
      if (end < view.length) parts.push(spacer((view.length - end) * rowH, n));
      tbody.replaceChildren(...parts);
      // Höhe der Zeilen messen (einmal, sobald die Tabelle sichtbar ist) und Rechnung nachziehen
      if (!measured) {
        const first = tbody.querySelector('tr[data-i]');
        const hgt = first ? first.getBoundingClientRect().height : 0;
        if (hgt > 0) {
          measured = true;
          if (Math.abs(hgt - rowH) > 0.5) {
            rowH = hgt;
            tableEl.style.setProperty('--row-h', rowH + 'px');
            renderBody();
            if (memo) restoreRowFocus(memo);
            return;
          }
        }
      }
    } else {
      tableEl.classList.remove('is-virtual');
      tbody.replaceChildren(...view.map((r, i) => renderRow(r, i)));
    }
    if (renderedFocus) {
      renderedFocus = false;
      tbody.querySelector('tr[data-i="' + active + '"]')?.focus({ preventScroll: true });
    } else if (memo && !restoreRowFocus(memo)) {
      tbody.querySelector('tr[data-i="' + active + '"]')?.focus({ preventScroll: true });
    }
  }

  function moveTo(i) {
    if (!view.length) return;
    active = clamp(i, 0, view.length - 1);
    if (virtual()) {
      // Zeile i liegt bei headH + i·rowH; sichtbar ist [scrollTop + headH, scrollTop + clientHeight] (Kopf klebt oben)
      const y = active * rowH;
      const headH = thead.offsetHeight || 0;
      if (y < scroller.scrollTop) scroller.scrollTop = y;
      else if (y + rowH > scroller.scrollTop + scroller.clientHeight - headH) scroller.scrollTop = y + rowH - scroller.clientHeight + headH;
      renderedFocus = true;
      renderBody();
    } else {
      for (const tr of tbody.querySelectorAll('tr[tabindex="0"]')) tr.tabIndex = -1;
      const tr = /** @type {HTMLElement} */ (tbody.querySelector('tr[data-i="' + active + '"]'));
      if (tr) { tr.tabIndex = 0; tr.focus(); tr.scrollIntoView({ block: 'nearest' }); }
    }
  }

  tbody.addEventListener('click', (e) => {
    const tr = /** @type {HTMLElement} */ (e.target).closest('tr[data-i]');
    if (!tr || /** @type {HTMLElement} */ (e.target).closest('button, a, input, select, textarea, label')) return;
    const i = Number(tr.dataset.i);
    active = i;
    if (o.onRowClick) o.onRowClick(view[i], e);
    else if (o.selectable) { const k = keyOf(view[i]); if (selection.has(k)) selection.delete(k); else selection.add(k); selectionChanged(); }
  });
  tbody.addEventListener('focusin', (e) => {
    const tr = /** @type {HTMLElement} */ (e.target).closest('tr[data-i]');
    if (tr && Number(tr.dataset.i) !== active) {
      tbody.querySelector('tr[tabindex="0"]')?.setAttribute('tabindex', '-1');
      active = Number(tr.dataset.i);
      tr.tabIndex = 0;
    }
  });
  tbody.addEventListener('keydown', (e) => {
    if (/** @type {HTMLElement} */ (e.target).closest('input, select, textarea, button')) return;
    const page = Math.max(1, Math.floor((scroller.clientHeight || 400) / rowH) - 1);
    const map = { ArrowDown: active + 1, ArrowUp: active - 1, PageDown: active + page, PageUp: active - page, Home: 0, End: view.length - 1 };
    if (e.key in map) { e.preventDefault(); moveTo(map[e.key]); return; }
    if (e.key === 'Enter' && o.onRowClick && view[active]) { e.preventDefault(); o.onRowClick(view[active], e); return; }
    if (e.key === ' ' && o.selectable && view[active]) {
      e.preventDefault();
      const k = keyOf(view[active]);
      if (selection.has(k)) selection.delete(k); else selection.add(k);
      renderedFocus = true;
      selectionChanged();
    }
  });
  let raf = 0;
  scroller.addEventListener('scroll', () => {
    if (!virtual() || raf) return;
    raf = requestAnimationFrame(() => { raf = 0; renderBody(); });
  });
  if (filterInput) {
    const apply = debounce(() => { query = filterInput.value; compute(true); renderBody(); o.onQueryChange?.(query); }, 90);
    filterInput.addEventListener('input', apply);
    filterInput.addEventListener('keydown', (e) => {
      if (e.key === 'Escape' && filterInput.value) { e.preventDefault(); e.stopPropagation(); root.setQuery(''); }
      else if (e.key === 'ArrowDown' && view.length) { e.preventDefault(); active = 0; moveTo(0); }
    });
  }
  if (typeof ResizeObserver === 'function') {
    let seen = false;
    let lastW = 0;
    const ro = new ResizeObserver((entries) => {
      // aus dem Dokument entfernt: Beobachtung beenden (sonst hält der Observer die Tabelle fest)
      if (!root.isConnected) { if (seen) ro.disconnect(); return; }
      seen = true;
      const w = entries[0]?.contentRect.width || 0;
      if (!w) return;
      // nur bei geänderter Breite einpassen (Höhenänderungen durch das Ausblenden lösen den Observer erneut aus)
      if (Math.abs(w - lastW) >= 1) {
        lastW = w;
        if (fitColumns(scroller.clientWidth || w - 2)) return;
      }
      if (virtual() && !measured) renderBody();
    });
    ro.observe(root);
  }

  root.update = (newRows) => {
    rows = newRows || [];
    rebuildIndex();
    const keys = new Set(rows.map(keyOf));
    let changed = false;
    for (const k of [...selection]) if (!keys.has(k)) { selection.delete(k); changed = true; }
    compute();
    renderHead();
    renderBody();
    // neue Inhalte können breiter sein (lange Namen): dann weitere entbehrliche Spalten ausblenden
    if (root.isConnected) hideWhileOverflowing();
    if (changed) o.onSelectionChange?.([...selection]);
  };
  root.refresh = () => { rebuildIndex(); compute(); renderBody(); if (root.isConnected) hideWhileOverflowing(); };
  // Nur die Zellen dieser Spalten neu zeichnen (z. B. laufende Zustände). Ändert sich dadurch die Reihenfolge (Sortierung,
  // Filter), wird der Körper ganz neu gezeichnet; der Fokus bleibt in beiden Fällen, wo er war.
  root.refreshCells = (keys) => {
    const before = view;
    rebuildIndex();
    compute();
    const same = before.length === view.length && before.every((r, i) => r === view[i]);
    if (!same || !tbody.querySelector('tr[data-i]')) { renderBody(); return; }
    const want = new Set(keys);
    const colsNow = visibleCols().filter(c => want.has(c.key));
    if (!colsNow.length) return;
    for (const tr of tbody.rows) {
      if (tr.dataset.i == null) continue;
      const r = view[Number(tr.dataset.i)];
      if (!r) continue;
      for (const td of [...tr.cells]) {
        const c = colsNow.find(x => x.key === td.dataset.col);
        if (!c) continue;
        const a = /** @type {HTMLElement} */ (document.activeElement);
        const memo = a && td.contains(a)
          ? { action: /** @type {HTMLElement} */ (a.closest('[data-action]'))?.dataset.action, idx: [...td.querySelectorAll(FOCUSABLE_IN_CELL)].indexOf(a) }
          : null;
        const fresh = cell(c, r);
        td.replaceWith(fresh);
        if (memo && !focusInCell(fresh, memo)) tr.focus({ preventScroll: true });
      }
    }
  };
  root.setQuery = (q) => { query = q; if (filterInput) filterInput.value = q; compute(true); renderBody(); o.onQueryChange?.(q); };
  root.focusFilter = () => filterInput?.focus();
  root.getView = () => view.slice();
  root.getSelection = () => [...selection];
  root.clearSelection = () => { selection.clear(); selectionChanged(); };
  root.select = (keys) => { selection.clear(); for (const r of rows) if (keys.includes(keyOf(r))) selection.add(keyOf(r)); selectionChanged(); };
  root.exportCsv = () => {
    const cs = cols.filter(c => c.csv !== false);
    const csv = toCsv(cs.map(c => (c.label ? t(c.label) : c.text || c.key)), view.map(r => cs.map(c => csvValue(c, r))));
    saveBlob(new Blob([csv], { type: 'text/csv;charset=utf-8' }), o.csvName || 'export.csv');
  };
  if (o.filter === false && !o.csvName && !o.toolbar?.length) toolbar.hidden = true;
  root.update(rows);
  return root;
}
