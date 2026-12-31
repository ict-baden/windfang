// SPDX-License-Identifier: MIT
// Rangfolge als waagerechte Balken: lange Namen haben Platz, jeder Wert steht am Balken. Ein Strich zeigt den Vergleichszeitraum.
// Beschreibung: ui/KIT.md.

import { fmt } from '../i18n.js';
import { h, replace } from './dom.js';

/**
 * Rangfolge.
 * @param {{label: string, rows: Array<{label: string, value: number, previous?: number|null, onClick?: () => void, title?: string}>,
 *   format?: (v: number) => string, previousLabel?: string}} o fertige Texte; title: Hinweis für Klick; previousLabel: Name des
 *   Vergleichszeitraums, erscheint als Legende
 * @returns {HTMLElement & {update: (rows: object[]) => void}}
 */
export function rankChart(o) {
  const text = o.format || ((v) => fmt.number(v));
  const list = h('ol', { class: 'rank', 'aria-label': o.label });
  const root = /** @type {any} */ (h('div', { class: 'rank-chart' }, list,
    o.previousLabel ? h('p', { class: 'rank-legend muted small' }, h('span', { class: 'rank-mark', 'aria-hidden': 'true' }), o.previousLabel) : null));
  root.update = (rows) => {
    const max = Math.max(1, ...rows.map(r => Math.max(r.value, r.previous || 0)));
    const share = (v) => (100 * v / max).toFixed(2) + '%';
    replace(list, rows.map(r => h('li', {}, h(r.onClick ? 'button' : 'div', { type: r.onClick ? 'button' : undefined, class: 'rank-row', onclick: r.onClick, title: r.title },
      h('span', { class: 'rank-label' }, r.label),
      h('span', { class: 'rank-track', 'aria-hidden': 'true' }, h('span', { class: 'rank-bar', style: { width: share(r.value) } }), r.previous != null ? h('span', { class: 'rank-prev', style: { left: share(r.previous) } }) : null),
      h('span', { class: 'rank-value' }, text(r.value))))));
  };
  root.update(o.rows || []);
  return root;
}
