// SPDX-License-Identifier: MIT
// Suche über alles (Strg+K): Seiten, Befehle und die Suchquellen der Module (registry.js). Pfeiltasten, Enter, Esc.

import { t } from './i18n.js';
import { icon } from './icons.js';
import { isAbort } from './api.js';
import { can, canOnRoute } from './store.js';
import { bestMatch, debounce, scoreMatch } from './util.js';
import { getCommands, getSearches } from './registry.js';
import { h, add, replace } from './kit/dom.js';
import { errorText } from './kit/controls.js';
import { dialog } from './kit/dialog.js';
import { PAGES, SECTIONS } from './pages.js';
import { hrefOf, inNav } from './shell.js';

function pages() {
  return PAGES.filter(inNav).map((p) => {
    const section = SECTIONS.find(s => s.id === p.nav.section);
    const sub = section && section.label !== p.nav.label ? t(section.label) : '';
    return { title: t(p.nav.label), sub, icon: p.nav.icon || section?.icon, href: hrefOf(p) };
  });
}

/**
 * Öffnet die Suche.
 * @param {{navigate: (hash: string) => void}} app
 */
export function openPalette(app) {
  const list = h('ul', { class: 'pal-list', id: 'pal-list', role: 'listbox', 'aria-label': t('ui.search.results') });
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'pal-input', role: 'combobox', 'aria-expanded': 'true', 'aria-autocomplete': 'list', 'aria-controls': 'pal-list', autocomplete: 'off', spellcheck: 'false', placeholder: t('ui.search.placeholder'), 'aria-label': t('ui.search.label') }));
  const status = h('div', { class: 'sr-only', role: 'status' });
  const sources = getSearches().filter(s => can(s.permission) && canOnRoute(s.right));
  let items = [];
  let active = 0;
  /** Hat jemand selbst gewählt? Bis dahin ist der beste Treffer markiert, gleich welche Quelle zuerst antwortet. */
  let picked = false;
  let abort = null;
  /** Treffer der Module je Quelle; bleibt stehen, bis die neuen da sind. */
  let found = new Map();
  let open = 0;

  function draw() {
    const q = input.value.trim();
    const rank = (arr, word) => arr.map(c => ({ c, s: scoreMatch([c.title, c.sub, c.words].filter(Boolean).join(' '), word) })).filter(x => x.s > 0).sort((a, b) => b.s - a.s).map(x => x.c);
    const commands = getCommands().filter(c => can(c.permission) && canOnRoute(c.right)).map(c => ({ title: t(c.label), words: c.words && t(c.words), icon: c.icon, href: c.href, run: c.run }));
    const groups = [
      ...(q ? sources.map(s => [t(s.label), (found.get(s.id) || []).map(x => ({ icon: s.icon, ...x }))]) : []),
      [t('ui.search.pages'), rank(pages(), q)], [t('ui.search.commands'), rank(commands, q)],
    ].filter(g => g[1].length);
    const keep = items[active];
    items = [];
    replace(list);
    for (const [label, arr] of groups) {
      add(list, h('li', { class: 'pal-group', role: 'presentation' }, label));
      for (const it of arr) {
        const i = items.push(it) - 1;
        add(list, h('li', { id: 'pal-' + i, class: 'pal-item', role: 'option', 'aria-selected': 'false', dataset: { i: String(i) } }, icon(it.icon || 'arrowRight', { size: 16 }),
          h('span', { class: 'pal-main' }, h('span', { class: 'pal-title' }, it.title), it.sub ? h('span', { class: 'pal-sub' }, it.sub) : null)));
      }
    }
    if (!items.length) add(list, h('li', { class: 'pal-empty', role: 'presentation' }, open ? t('ui.common.loading') : t('ui.search.none', { query: q })));
    status.textContent = open ? '' : t('ui.table.rows', { count: items.length });
    active = picked && keep?.href ? items.findIndex(x => x.href === keep.href) : -1;
    if (active < 0) active = q ? bestMatch(items.map(x => x.title), q) : 0;
    mark();
  }

  const ask = debounce(() => {
    const q = input.value.trim();
    abort?.abort();
    abort = new AbortController();
    const { signal } = abort;
    if (q.length < 2) { found = new Map(); open = 0; draw(); return; }
    open = sources.length;
    for (const s of sources) {
      Promise.resolve(s.search(q, signal)).then(r => r, (e) => (isAbort(e) ? null : [{ title: errorText(e), icon: 'alert' }])).then((r) => {
        if (signal.aborted) return;
        open--;
        if (r) found.set(s.id, r);
        draw();
      });
    }
  }, 180);

  function mark() {
    for (const li of list.querySelectorAll('.pal-item')) li.setAttribute('aria-selected', String(Number(li.dataset.i) === active));
    const cur = list.querySelector('#pal-' + active);
    if (cur) { input.setAttribute('aria-activedescendant', cur.id); cur.scrollIntoView({ block: 'nearest' }); } else input.removeAttribute('aria-activedescendant');
  }
  function choose(i) {
    const it = items[i];
    if (!it || (!it.href && !it.run)) return;
    ctrl.close(null);
    if (it.run) it.run(); else app.navigate(it.href);
  }

  input.addEventListener('input', () => { active = 0; picked = false; items = []; draw(); ask(); });
  input.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown') active = Math.min(items.length - 1, active + 1);
    else if (e.key === 'ArrowUp') active = Math.max(0, active - 1);
    else if (e.key === 'Enter') { e.preventDefault(); choose(active); return; }
    else return;
    picked = true;
    e.preventDefault();
    mark();
  });
  list.addEventListener('click', (e) => { const li = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('.pal-item')); if (li) choose(Number(li.dataset.i)); });
  list.addEventListener('mousemove', (e) => {
    const li = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('.pal-item'));
    if (li && Number(li.dataset.i) !== active) { active = Number(li.dataset.i); picked = true; mark(); }
  });

  const ctrl = dialog({
    title: t('ui.search.label'), className: 'palette', actions: [], initialFocus: input,
    body: h('div', {}, h('div', { class: 'pal-input-row' }, icon('search', { size: 18 }), input, h('kbd', { class: 'kbd' }, 'Esc')), list, status,
      h('div', { class: 'pal-foot' }, h('span', {}, h('kbd', { class: 'kbd' }, '↑↓'), t('ui.search.hintMove')), h('span', {}, h('kbd', { class: 'kbd' }, '↵'), t('ui.search.hintOpen')))),
    onClose: () => { abort?.abort(); ask.cancel(); },
  });
  draw();
  return ctrl;
}
