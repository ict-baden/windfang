// SPDX-License-Identifier: MIT
// Auswahl aus vielen Werten, die der Server zur Suche liefert (Filterart „pick“ der Listen, Filter der Auswertungen).
// In der Adresse stehen Wert und Name: wert~name,wert~name. So lässt sich der Filter zeigen, ohne nachzufragen.

import { t, fmt } from '../i18n.js';
import { isAbort } from '../api.js';
import { debounce } from '../util.js';
import { h, replace } from './dom.js';
import { errorNotice, loading } from './controls.js';

const enc = (v) => encodeURIComponent(v).replace(/~/g, '%7E');

/** Gewählte Werte aus der Adresse: [{ value, label }]. */
export function parsePicks(text) {
  return (text || '').split(',').filter(Boolean).map(x => { const [value, label] = x.split('~').map(decodeURIComponent); return { value, label: label || null }; });
}

/** Gewählte Werte für die Adresse, auch für Verweise auf eine gefilterte Liste. */
export function formatPicks(picks) {
  return picks.map(p => enc(p.value) + (p.label && p.label !== p.value ? '~' + enc(p.label) : '')).join(',');
}

/** Beschriftung einer Auswahl, ab drei Werten gekürzt. text(value, label): eigene Beschriftung. */
export function picksText(value, text) {
  const names = parsePicks(value).map(p => text?.(p.value, p.label) ?? p.label ?? p.value);
  return names.length > 2 ? t('ui.list.filterCount', { first: names[0], more: names.length - 1 }) : names.join(', ');
}

/**
 * Inhalt einer Aufklappfläche: Suche und Liste zum Ankreuzen; Gewähltes steht oben.
 * @param {{label: string, value?: string|null, load: (q: string, signal: AbortSignal) => Promise<Array<{value: string, label?: string|null, count?: number}>>,
 *   text?: (value: string, label: string|null) => string|null, onChange: (value: string|null) => void}} o label: fertiger Text; value wie in der Adresse
 */
export function pickPanel(o) {
  const picked = new Map(parsePicks(o.value).map(p => [p.value, p]));
  const later = debounce(() => o.onChange(formatPicks([...picked.values()]) || null), 250);
  const search = /** @type {HTMLInputElement} */ (h('input', { type: 'search', class: 'input', autocomplete: 'off', spellcheck: 'false', placeholder: t('ui.list.search'), 'aria-label': o.label }));
  const box = h('div', { class: 'pop-list pop-picks' }, loading());
  let run = null;
  const row = (x) => {
    const cb = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: picked.has(x.value) }));
    cb.addEventListener('change', () => { if (cb.checked) picked.set(x.value, { value: x.value, label: x.label ?? null }); else picked.delete(x.value); later(); });
    return h('label', { class: 'pop-check' }, cb, h('span', { class: 'pop-pick-text' }, o.text?.(x.value, x.label ?? null) ?? x.label ?? x.value), x.count != null ? h('span', { class: 'pop-count' }, fmt.compact(x.count)) : null);
  };
  async function fetchItems() {
    run?.abort();
    run = new AbortController();
    const { signal } = run;
    try {
      const q = search.value.trim();
      const items = await o.load(q, signal);
      if (signal.aborted) return;
      const known = new Map(items.map(x => [x.value, x]));
      const top = q ? [] : [...picked.values()].map(p => ({ ...p, count: known.get(p.value)?.count }));
      const rest = items.filter(x => q || !picked.has(x.value));
      replace(box, top.length + rest.length ? [...top, ...rest].map(row) : h('p', { class: 'muted small' }, t('ui.form.nothingToChoose')));
    } catch (e) { if (!isAbort(e)) replace(box, errorNotice(e)); }
  }
  search.addEventListener('input', debounce(fetchItems, 200));
  search.addEventListener('keydown', (e) => { if (e.key === 'Enter') e.preventDefault(); });
  fetchItems();
  return h('div', { class: 'pop-form pop-wide' }, search, box);
}
