// SPDX-License-Identifier: MIT
// Eingaben mit mehreren Werten: Chips (freie Wörter) und Personenwähler (Benutzer und Gruppen). Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { api, isAbort } from '../api.js';
import { debounce, initials } from '../util.js';
import { h, replace, uniqueId } from './dom.js';
import { announce, button, chip, errorText, notice, spinner } from './controls.js';
import { dialog } from './dialog.js';

/**
 * Eingabe mehrerer Wörter als Chips. Enter, Komma oder Semikolon übernehmen, Rücktaste im leeren Feld entfernt den letzten,
 * Einfügen mehrerer Zeilen ergibt mehrere Chips.
 * @param {{values?: string[], placeholder?: string, id?: string, name?: string, max?: number, disabled?: boolean, separator?: RegExp, suggestions?: string[],
 *   validate?: (v: string) => string|{key: string, args?: object}|null, onChange?: (values: string[]) => void}} o
 *   validate: Sprachschlüssel bei Fehler; suggestions: Vorschläge beim Tippen
 * @returns {HTMLElement & {getValues: () => string[], setValues: (v: string[]) => void, flush: () => object|null}}
 *   flush() übernimmt noch nicht bestätigten Text und liefert bei Fehler { key, args }
 */
export function chipsInput(o = {}) {
  let values = [...(o.values || [])];
  const sep = o.separator || /[\n\r\t,;]+/;
  const input = h('input', { type: 'text', class: 'chips-field', id: o.id, name: o.name, autocomplete: 'off', spellcheck: 'false', placeholder: values.length ? '' : o.placeholder, disabled: o.disabled, 'aria-describedby': o['aria-describedby'] });
  const known = o.suggestions?.length ? h('datalist', { id: uniqueId('known') }) : null;
  if (known) input.setAttribute('list', known.id);
  const hint = h('span', { class: 'sr-only', role: 'status' });
  const root = /** @type {any} */ (h('div', { class: 'chips-input', onclick: (e) => { if (e.target === root) input.focus(); } }));

  function draw() {
    const had = document.activeElement === input;
    replace(root, values.map((v, i) => chip(v, { onRemove: input.disabled ? undefined : () => remove(i) })), input, known, hint);
    if (known) replace(known, o.suggestions.filter(x => !values.includes(x)).map(x => h('option', { value: x })));
    input.placeholder = values.length ? '' : o.placeholder || '';
    if (had) input.focus();
  }
  function remove(i) {
    const [gone] = values.splice(i, 1);
    draw();
    input.focus();
    hint.textContent = t('ui.chips.removed', { name: gone });
    o.onChange?.(values);
  }
  function check(v) {
    const e = o.validate?.(v);
    return e ? (typeof e === 'string' ? { key: e, args: { value: v } } : e) : null;
  }
  /** Übernimmt Wörter; liefert den ersten Fehler, das fehlerhafte Wort bleibt im Feld stehen. */
  function take(text) {
    let bad = null;
    const rest = [];
    let added = 0;
    for (const w of text.split(sep).map(x => x.trim()).filter(Boolean)) {
      const e = check(w) || (o.max && values.length >= o.max && !values.includes(w) ? { key: 'ui.chips.tooMany', args: { max: o.max } } : null);
      if (e) { bad ||= e; rest.push(w); continue; }
      if (!values.some(x => x.toLowerCase() === w.toLowerCase())) { values.push(w); added++; }
    }
    input.value = rest.join(', ');
    root.classList.toggle('is-bad', !!bad);
    if (bad) hint.textContent = t(bad.key, bad.args);
    draw();
    if (added) o.onChange?.(values);
    return bad;
  }
  input.addEventListener('keydown', (e) => {
    if ((e.key === 'Enter' || e.key === ',' || e.key === ';') && input.value.trim()) { e.preventDefault(); take(input.value); }
    else if (e.key === 'Backspace' && !input.value && values.length) { e.preventDefault(); remove(values.length - 1); }
  });
  input.addEventListener('input', () => { root.classList.remove('is-bad'); });
  input.addEventListener('paste', (e) => {
    const text = e.clipboardData?.getData('text') || '';
    if (sep.test(text)) { e.preventDefault(); take(input.value + text); }
  });
  input.addEventListener('blur', () => { if (input.value.trim()) take(input.value); });
  root.getValues = () => [...values];
  root.setValues = (v) => { values = [...(v || [])]; input.value = ''; root.classList.remove('is-bad'); draw(); };
  root.flush = () => (input.value.trim() ? take(input.value) : null);
  root.setDisabled = (b) => { input.disabled = b; draw(); };
  draw();
  return root;
}

/**
 * Rundes Zeichen einer Person (Anfangsbuchstaben) oder Gruppe.
 * @param {{name?: string, kind?: string}} p
 * @param {{size?: 'small'|'large'}} [opts]
 */
export function avatar(p, opts = {}) {
  const ic = { group: 'group', role: 'role', address: 'mail', apiClient: 'key', system: 'settings', anonymous: 'help' }[p?.kind || 'user'];
  return h('span', { class: ['avatar', ic && 'avatar-group', opts.size && 'avatar-' + opts.size], 'aria-hidden': 'true' },
    ic ? icon(ic, { size: opts.size === 'large' ? 20 : 13 }) : initials(p?.name));
}

/** Person mit Zeichen und Name (Tabellen, Verlauf). detail: zweite, blasse Zeile. */
export function person(p, detail) {
  if (!p?.name) return h('span', { class: 'muted' }, '–');
  return h('span', { class: 'person' }, avatar(p), h('span', { class: 'person-text' }, h('span', { class: 'person-name' }, p.name), detail ? h('span', { class: 'person-detail' }, detail) : null));
}

/**
 * Personenwähler: gewählte Benutzer und Gruppen als Chips, Suche beim Tippen, dazu „Liste einfügen“ (ein Name je Zeile).
 * @param {{values?: Array<{id: string, kind: string, name: string}>, kind?: 'user'|'group'|null, single?: boolean, disabled?: boolean,
 *   id?: string, labelledBy?: string, describedBy?: string, exclude?: (p: object) => boolean, onChange?: (values: object[]) => void,
 *   search?: (q: string, signal: AbortSignal) => Promise<{items: object[], more: boolean}>, free?: (text: string) => object|null, paste?: boolean}} o
 *   paste: false lässt „Liste einfügen“ weg (dort sucht der Server in allen Konten)
 *   free: macht aus einer Eingabe einen Eintrag, z. B. aus einer E-Mail-Adresse; null, wenn sie keiner ist
 * @returns {HTMLElement & {getValues: () => object[], setValues: (v: object[]) => void, setDisabled: (b: boolean) => void}}
 */
export function personPicker(o = {}) {
  let values = [...(o.values || [])];
  let items = [];
  let active = -1;
  let ctrl = null;
  let disabled = !!o.disabled;
  const listId = uniqueId('pp');
  const search = o.search || ((q, signal) => api.get('/principals', { query: { q, kind: o.kind, limit: 20 }, signal }));
  const input = h('input', { type: 'text', class: 'chips-field', id: o.id, role: 'combobox', 'aria-expanded': 'false', 'aria-autocomplete': 'list', 'aria-controls': listId, 'aria-labelledby': o.labelledBy, 'aria-describedby': o.describedBy, autocomplete: 'off', spellcheck: 'false' });
  const list = h('ul', { class: 'pick-list', id: listId, role: 'listbox', 'aria-label': t('ui.people.results'), popover: 'manual' });
  const bulk = o.single || o.paste === false ? null : button({ icon: 'list', title: 'ui.people.paste', kind: 'ghost', size: 'small', className: 'pick-bulk', onClick: pasteList });
  const box = h('div', { class: 'chips-input', role: 'group', 'aria-labelledby': o.labelledBy, onclick: (e) => { if (e.target === box) input.focus(); } });
  const root = /** @type {any} */ (h('div', { class: 'people-input' }, box, list));
  const same = (a, b) => a.id === b.id && (a.kind || 'user') === (b.kind || 'user');

  function draw() {
    const had = document.activeElement === input;
    input.disabled = disabled;
    input.placeholder = values.length ? '' : t(o.kind === 'group' ? 'ui.people.searchGroups' : o.kind === 'user' ? 'ui.people.searchUsers' : 'ui.people.search');
    replace(box, values.map(p => chip(p.name, { icon: { group: 'group', role: 'role', address: 'mail' }[p.kind] || 'user', onRemove: disabled ? undefined : () => { values = values.filter(x => !same(x, p)); draw(); input.focus(); o.onChange?.(values); } })),
      o.single && values.length ? null : input, disabled ? null : bulk);
    if (had) input.focus();
  }
  function add(p, keepFocus = true) {
    if (!values.some(x => same(x, p))) {
      values = o.single ? [p] : [...values, p];
      announce(t('ui.people.added', { name: p.name }));
      o.onChange?.(values);
    }
    input.value = '';
    hide();
    draw();
    if (keepFocus && input.isConnected) input.focus();
    later.cancel(); // nach der Wahl nicht gleich wieder aufklappen: Die Liste läge über dem nächsten Knopf
  }
  /** Vollständige freie Eingabe (z. B. eine Adresse) im Feld oder null. */
  const typed = () => (input.value.trim() && o.free?.(input.value.trim())) || null;
  function hide() {
    ctrl?.abort();
    active = -1;
    input.setAttribute('aria-expanded', 'false');
    input.removeAttribute('aria-activedescendant');
    if (list.matches(':popover-open')) list.hidePopover();
  }
  function show(...content) {
    replace(list, ...content);
    if (!list.matches(':popover-open')) list.showPopover();
    input.setAttribute('aria-expanded', 'true');
    const r = box.getBoundingClientRect();
    list.style.width = Math.max(240, r.width) + 'px';
    list.style.left = Math.min(r.left, innerWidth - Math.max(240, r.width) - 8) + 'px';
    const below = innerHeight - r.bottom - 12;
    const up = below < 200 && r.top > below;
    list.style.maxHeight = Math.min(300, up ? r.top - 12 : below) + 'px';
    list.style.top = (up ? r.top - 4 - list.offsetHeight : r.bottom + 4) + 'px';
  }
  function mark() {
    [...list.querySelectorAll('[role=option]')].forEach((li, i) => {
      li.setAttribute('aria-selected', String(i === active));
      if (i === active) { input.setAttribute('aria-activedescendant', li.id); li.scrollIntoView({ block: 'nearest' }); }
    });
  }
  async function run() {
    const q = input.value.trim();
    ctrl?.abort();
    ctrl = new AbortController();
    const { signal } = ctrl;
    try {
      const r = await search(q, signal);
      if (signal.aborted || document.activeElement !== input) return;
      const own = q ? o.free?.(q) : null;
      items = [own, ...(r.items || [])].filter(Boolean).filter(p => !values.some(x => same(x, p)) && !o.exclude?.(p));
      active = items.length ? 0 : -1;
      show(items.length ? items.map((p, i) => h('li', { role: 'option', id: listId + '-' + i, class: 'pick-item', onmousedown: (e) => { e.preventDefault(); add(p); } },
        avatar(p), h('span', { class: 'person-text' }, h('span', { class: 'person-name' }, p.name), h('span', { class: 'person-detail' }, [p.detail, p.email].filter(Boolean).join(' · ') || t('ui.people.kind.' + (p.kind || 'user')))),
        p.status && p.status !== 'active' ? chip(t('ui.people.inactive'), { tone: 'warning' }) : null)) : h('li', { class: 'pick-note', role: 'presentation' }, q ? t('ui.people.none', { query: q }) : t('ui.people.noMore')),
      r.more ? h('li', { class: 'pick-note', role: 'presentation' }, t('ui.people.more')) : null);
      mark();
    } catch (e) {
      if (!isAbort(e)) show(h('li', { class: 'pick-note', role: 'presentation' }, errorText(e)));
    }
  }
  const later = debounce(run, 180);
  // alte Treffer gelten nicht mehr: Enter vor der neuen Antwort darf niemanden Falsches wählen
  input.addEventListener('input', () => { items = []; active = -1; if (!list.matches(':popover-open')) show(h('li', { class: 'pick-note', role: 'presentation' }, spinner({ small: true }))); later(); });
  input.addEventListener('focus', () => { if (!disabled) later(); });
  input.addEventListener('blur', () => { later.cancel(); hide(); const own = typed(); if (own) add(own, false); });
  input.addEventListener('keydown', (e) => {
    const open = list.matches(':popover-open');
    if (e.key === 'ArrowDown') { e.preventDefault(); if (!open) run(); else { active = Math.min(items.length - 1, active + 1); mark(); } }
    else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); mark(); }
    else if (e.key === 'Enter' && ((open && items[active]) || typed())) { e.preventDefault(); e.stopPropagation(); later.cancel(); add((open && items[active]) || typed()); }
    else if (e.key === 'Escape' && open) { e.preventDefault(); e.stopPropagation(); hide(); }
    else if (e.key === 'Backspace' && !input.value && values.length) { values = values.slice(0, -1); draw(); input.focus(); o.onChange?.(values); }
  });

  async function pasteList() {
    const area = h('textarea', { class: 'input', rows: 8, 'aria-label': t('ui.people.pasteLabel') });
    const result = h('div', {});
    await dialog({
      title: t('ui.people.paste'), icon: 'list',
      body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('ui.people.pasteHelp')), area, result),
      actions: [{ label: 'ui.common.cancel', value: null }, {
        label: 'ui.people.pasteApply', kind: 'primary', submit: true,
        onClick: async () => {
          let names = [...new Set(area.value.split(/[\n\r;]+/).map(x => x.trim()).filter(Boolean))];
          for (const p of names.map(x => o.free?.(x)).filter(Boolean)) if (!values.some(x => same(x, p))) values.push(p);
          names = names.filter(x => !o.free?.(x));
          if (!names.length) { draw(); o.onChange?.(values); return true; }
          const r = await api.post('/principals/resolve', { names, kind: o.kind || null });
          for (const p of r.found) if (!values.some(x => same(x, p)) && !o.exclude?.(p)) values.push({ id: p.id, kind: p.kind, name: p.name });
          draw();
          o.onChange?.(values);
          const open = [...r.missing, ...(r.ambiguous || []).map(x => (typeof x === 'string' ? x : x.input))];
          if (!open.length) return true;
          area.value = open.join('\n');
          replace(result, notice('warning', t('ui.people.pasteMissing', { found: r.found.length, missing: open.length })));
          return false;
        },
      }],
    }).closed;
  }

  root.getValues = () => values.map(p => ({ id: p.id, kind: p.kind || 'user', name: p.name }));
  root.setValues = (v) => { values = [...(v || [])]; draw(); };
  root.setDisabled = (b) => { disabled = b; draw(); };
  draw();
  return root;
}
