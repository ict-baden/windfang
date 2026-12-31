// SPDX-License-Identifier: MIT
// Zeitraumwähler: feste Zeiträume und eigener Bereich. Wert ist Text für die Adresse: „last7d“ oder „2026-12-01..2026-12-23“.

import { t, fmt } from '../i18n.js';
import { icon } from '../icons.js';
import { PERIODS, isoDay, parseDay, resolvePeriod } from '../util.js';
import { h, replace } from './dom.js';
import { button, field } from './controls.js';
import { popover } from './dialog.js';

/** Beschriftung eines Zeitraums, z. B. „Letzte 7 Tage“ oder „01.12.2026 – 23.12.2026“. */
export function periodLabel(value) {
  if (!value) return t('ui.period.any');
  if (PERIODS.includes(value)) return t('ui.period.' + value);
  const r = resolvePeriod(value);
  if (!r) return t('ui.period.any');
  const last = r.to ? new Date(r.to.getTime() - 1) : null;
  if (r.from && last) return isoDay(r.from) === isoDay(last) ? fmt.date(r.from) : t('ui.period.range', { from: fmt.date(r.from), to: fmt.date(last) });
  return r.from ? t('ui.period.since', { from: fmt.date(r.from) }) : t('ui.period.until', { to: fmt.date(last) });
}

/**
 * Inhalt des Zeitraumwählers (für eigene Flächen; sonst periodPicker()).
 * @param {string|null} value
 * @param {(value: string|null) => void} onPick
 * @param {{optional?: boolean, periods?: string[]}} [o]
 */
export function periodPanel(value, onPick, o = {}) {
  const custom = value && !PERIODS.includes(value) ? value.split('..') : ['', ''];
  const from = /** @type {HTMLInputElement} */ (h('input', { type: 'date', class: 'input', value: custom[0] || '' }));
  const to = /** @type {HTMLInputElement} */ (h('input', { type: 'date', class: 'input', value: custom[1] || '' }));
  const err = h('div', { class: 'field-error', hidden: true, 'aria-live': 'polite' });
  const item = (id, text) => h('button', { type: 'button', class: 'pop-item', 'aria-pressed': String((value || null) === id), onclick: () => onPick(id) }, text);
  const apply = () => {
    const a = parseDay(from.value);
    const b = parseDay(to.value);
    if ((!a && !b) || (a && b && a > b)) {
      err.textContent = t(a && b ? 'ui.period.errOrder' : 'ui.period.errEmpty');
      err.hidden = false;
      return;
    }
    onPick((a ? from.value : '') + '..' + (b ? to.value : ''));
  };
  return h('div', { class: 'period' },
    h('div', { class: 'period-list' }, o.optional === false ? null : item(null, t('ui.period.any')), (o.periods || PERIODS).map(id => item(id, t('ui.period.' + id)))),
    h('div', { class: 'period-custom' }, h('div', { class: 'section-label' }, t('ui.period.custom')),
      field(t('ui.period.from'), from), field(t('ui.period.to'), to), err,
      button({ label: 'ui.common.apply', kind: 'primary', size: 'small', onClick: apply })));
}

/**
 * Zeitraumwähler als Knopf.
 * @param {{value?: string|null, onChange?: (value: string|null) => void, optional?: boolean, periods?: string[], label?: string}} o
 *   label: fertiger Text für Screenreader; optional: false = „Beliebig“ fehlt
 * @returns {HTMLButtonElement & {getValue: () => string|null, setValue: (v: string|null) => void}}
 */
export function periodPicker(o = {}) {
  let value = o.value ?? null;
  const btn = /** @type {any} */ (h('button', { type: 'button', class: 'btn btn-pick', 'aria-haspopup': 'dialog', 'aria-expanded': 'false' }));
  const draw = () => replace(btn, icon('calendar', { size: 15 }), h('span', { class: 'btn-label' }, periodLabel(value)), icon('chevronDown', { size: 13 }));
  btn.addEventListener('click', () => popover(btn, (close) => periodPanel(value, (v) => { value = v; draw(); close(); o.onChange?.(v); }, o), { label: o.label || t('ui.period.label') }));
  btn.getValue = () => value;
  btn.setValue = (v) => { value = v; draw(); };
  draw();
  return btn;
}
