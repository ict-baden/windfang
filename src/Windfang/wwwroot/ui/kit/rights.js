// SPDX-License-Identifier: MIT
// Rechte einer Rolle nach Bereichen. Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { matchQuery, mergeList } from '../util.js';
import { h, add, uniqueId } from './dom.js';
import { chip, emptyState, notice, registerFilter } from './controls.js';

/** Alles, was ein Recht mitbringt (transitiv), aus dem Katalog des Servers. */
export function closure(items, key) {
  const by = new Map(items.map(p => [p.key, p]));
  const out = new Set();
  const open = [key];
  while (open.length) for (const r of by.get(open.pop())?.requires || []) if (!out.has(r)) { out.add(r); open.push(r); }
  return out;
}

/** Setzt oder entfernt ein Recht samt Folgen: Voraussetzungen kommen dazu, Rechte, die darauf bauen, fallen weg. */
export function withRight(items, value, key, on) {
  const next = new Set(value);
  if (on) { next.add(key); for (const k of closure(items, key)) next.add(k); }
  else { next.delete(key); for (const p of items) if (next.has(p.key) && closure(items, p.key).has(key)) next.delete(p.key); }
  return items.filter(p => next.has(p.key)).map(p => p.key);
}

/**
 * Allgemeine Rechte nach Bereichen, mit Suche und Schalter je Bereich.
 * @param {{catalog: {areas: object[], permissions: object[]}, value: string[], disabled?: boolean, onChange?: (value: string[]) => void}} o
 * @returns {HTMLElement & {getValue: () => string[], setValue: (v: string[]) => void, rebase: (base: string[], next: string[]) => void}}
 *   rebase überträgt die eigenen Änderungen gegenüber base auf den neueren Stand next
 */
export function permissionMatrix(o) {
  const all = o.catalog.permissions;
  let value = [...o.value];
  let query = '';
  const boxes = new Map();
  const groups = [];
  const search = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input', placeholder: t('ui.rights.search'), 'aria-label': t('ui.rights.search'), autocomplete: 'off', spellcheck: 'false' }));
  const none = h('div', { hidden: true }, emptyState({ icon: 'filter', title: t('ui.table.noMatch'), compact: true }));
  const list = h('div', { class: 'rights' });
  const count = h('span', { class: 'tbl-count', role: 'status' });
  const root = /** @type {any} */ (h('div', { class: 'stack' }, h('div', { class: 'tbl-bar' }, h('div', { class: 'search-box' }, icon('search', { size: 15 }), search, h('kbd', { class: 'kbd' }, '/')), count), list, none));
  registerFilter(search);

  function change(next) {
    value = next;
    sync();
    o.onChange?.(value);
  }
  for (const area of o.catalog.areas) {
    const items = all.filter(p => p.area === area.id);
    if (!items.length) continue;
    const head = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', disabled: !!o.disabled, 'aria-label': t('ui.rights.wholeArea', { area: t(area.labelKey) }) }));
    head.addEventListener('change', () => { let next = value; const on = head.checked; for (const p of items) next = withRight(all, next, p.key, on); change(next); });
    const rows = items.map((p) => {
      const id = uniqueId('perm');
      const box = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', id, disabled: !!o.disabled, 'aria-describedby': id + '-d', dataset: { permission: p.key } }));
      box.addEventListener('change', () => change(withRight(all, value, p.key, box.checked)));
      boxes.set(p.key, box);
      const needs = p.requires?.length ? t('ui.rights.includes', { names: p.requires.map(k => t('security.permission.' + k)).join(', ') }) : '';
      const row = h('label', { class: 'right-row', for: id }, box, h('span', { class: 'right-text' },
        h('span', { class: 'right-name' }, t(p.labelKey), p.elevated ? chip(t('ui.rights.elevated'), { tone: 'warning', icon: 'shield', title: t('ui.rights.elevatedHelp') }) : null),
        h('span', { class: 'field-help', id: id + '-d' }, [t(p.descriptionKey), needs].filter(Boolean).join(' '))));
      return { el: row, text: [t(p.labelKey), t(p.descriptionKey), p.key, t(area.labelKey)].join(' ') };
    });
    const n = h('span', { class: 'muted small' });
    const el = h('section', { class: 'right-area' }, h('div', { class: 'right-head' }, head, h('h3', {}, t(area.labelKey)), n), h('div', { class: 'right-list' }, rows.map(r => r.el)));
    groups.push({ el, head, items, rows, n });
    list.append(el);
  }
  function sync() {
    const have = new Set(value);
    for (const [k, box] of boxes) box.checked = have.has(k);
    for (const g of groups) {
      const on = g.items.filter(p => have.has(p.key)).length;
      g.head.checked = on === g.items.length;
      g.head.indeterminate = on > 0 && on < g.items.length;
      g.n.textContent = t('ui.rights.count', { on, total: g.items.length });
    }
    count.textContent = t('ui.rights.count', { on: have.size, total: all.length });
  }
  search.addEventListener('input', () => {
    query = search.value;
    for (const g of groups) {
      for (const r of g.rows) r.el.hidden = !matchQuery(r.text, query);
      g.el.hidden = g.rows.every(r => r.el.hidden);
    }
    none.hidden = groups.some(g => !g.el.hidden);
  });
  root.getValue = () => [...value];
  root.setValue = (v) => { value = [...v]; sync(); };
  root.rebase = (base, next) => {
    const merged = mergeList(base, value, next);
    // was ein Recht voraussetzt, gehört auch nach dem Zusammenführen dazu
    root.setValue(merged.reduce((v, key) => withRight(all, v, key, true), merged));
  };
  sync();
  return root;
}

/**
 * Tatsächliche Rechte mit Herkunft (Antwort von GET /users/{id}/access), nur zum Lesen.
 * @param {{catalog: object, access: object, roleName: (role: object) => string}} o
 */
export function accessView(o) {
  const via = new Map(o.access.permissions.map(p => [p.key, p.roles]));
  const root = h('div', { class: 'stack' });
  if (o.access.administrator) add(root, notice('info', t('ui.rights.isAdministrator')));
  const areas = o.catalog.areas.map(a => ({ a, items: o.catalog.permissions.filter(p => p.area === a.id && via.has(p.key)) })).filter(x => x.items.length);
  if (!areas.length) add(root, emptyState({ icon: 'shield', title: t('ui.rights.nothing'), compact: true }));
  add(root, areas.map(({ a, items }) => h('section', { class: 'right-area' }, h('div', { class: 'right-head' }, h('h3', {}, t(a.labelKey))),
    h('ul', { class: 'right-have' }, items.map(p => h('li', {}, icon('check', { size: 14 }), h('span', { title: t(p.descriptionKey) }, t(p.labelKey)),
      o.access.administrator ? null : h('span', { class: 'muted small' }, via.get(p.key).map(o.roleName).join(', '))))))));
  return root;
}
