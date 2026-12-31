// SPDX-License-Identifier: MIT
// Rahmen: Kopfzeile, Seitenleiste, Hinweise des Servers, Benutzermenü.

import { LANGUAGES, fmt, getLanguage, t, tx } from './i18n.js';
import { appIcon, icon } from './icons.js';
import { api, isAbort } from './api.js';
import { live } from './live.js';
import { can, canOnRoute, setMe, store } from './store.js';
import { debounce } from './util.js';
import { h, replace } from './kit/dom.js';
import { button, modKey, notice } from './kit/controls.js';
import { menu, toast } from './kit/dialog.js';
import { shortcuts } from './kit/layout.js';
import { avatar } from './kit/pickers.js';
import { applyLanguage, environmentBadge, environmentColor, isMarked, sideBadge, signOut } from './session.js';
import { PAGES, SECTIONS } from './pages.js';

const TONE = { info: 'info', warning: 'warning', critical: 'error' };
/** Gibt es die Seite an diesem Anschluss (Büro, Anlage, Verwaltung)? */
export const onSide = (p) => (p.sides || (p.permission || p.nav?.permission ? ['management'] : [store.info.side])).includes(store.info.side);
/** Darf diese Person die Seite öffnen? */
export const allowed = (p) => onSide(p) && can(p.permission ?? p.nav?.permission) && canOnRoute(p.right);
/** Steht die Seite für diese Person in der Seitenleiste und in der Suche? */
export const inNav = (p) => !!p.nav && allowed(p);
/** Adresse einer Seite ohne Platzhalter. */
export const hrefOf = (p) => '#/' + [p.route].flat()[0].split('/').filter(x => x && !/^[:*]/.test(x)).join('/');
const byOrder = (a, b) => (a.nav.order ?? 100) - (b.nav.order ?? 100);

/** Seiten eines Bereichs in ihrer Reihenfolge, so wie diese Person sie sieht. */
const pagesOf = (section) => PAGES.filter(p => p.nav?.section === section.id && inNav(p)).sort(byOrder);

/** Womit es ohne eigene Adresse losgeht: die erste Seite der Seitenleiste, notfalls das eigene Konto. */
export function home() {
  const first = SECTIONS.flatMap(pagesOf)[0];
  return first ? hrefOf(first) : '#/konto';
}

/** Abmelden des vorigen Rahmens, wenn er neu gebaut wird (Sprachwechsel). */
let off = [];

/** Speichert Sprache oder Design am Konto; gilt sofort. mayLeave fragt vor einem Sprachwechsel, weil er die Seite neu zeichnet. */
async function saveProfile(patch, mayLeave) {
  if (patch.language && patch.language !== getLanguage() && !await mayLeave()) return;
  try {
    const me = await api.patch('/me', patch);
    setMe(me);
    if (patch.language) await applyLanguage(patch.language);
  } catch (e) { if (!isAbort(e)) toast(e); }
}

/**
 * Baut den Rahmen.
 * @param {HTMLElement} root
 * @param {{navigate: (hash: string) => void, mayLeave: () => Promise<boolean>, search: () => void}} app
 */
export function createShell(root, app) {
  for (const fn of off) fn();
  off = [];
  let active = null;
  const main = h('main', { class: 'main-content', id: 'main', tabindex: '-1' });
  const scroller = h('div', { class: 'main' });
  const nav = h('nav', { class: 'nav', 'aria-label': t('ui.nav.label') });
  const side = h('aside', { class: 'side', id: 'side' }, nav);
  const notices = h('section', { class: 'notices', 'aria-label': t('ui.notices.label'), hidden: true });
  const offline = h('div', { class: 'offline', role: 'status', hidden: true });
  const badges = h('div', { class: 'top-badges' });
  const where = sideBadge();
  const name = h('span', { class: 'brand-name' });
  const toggle = button({ icon: 'menu', title: 'ui.nav.toggle', kind: 'ghost', className: 'side-toggle', attrs: { 'aria-controls': 'side', 'aria-expanded': 'false' }, onClick: () => setSide(!frame.classList.contains('side-open')) });
  const user = h('button', { type: 'button', class: 'user-button', 'aria-haspopup': 'menu', 'aria-expanded': 'false', onclick: () => userMenu() });
  const top = h('header', { class: 'top' }, toggle, h('a', { class: 'brand', href: home() }, appIcon(28), name), where, badges, h('span', { class: 'top-spacer' }),
    h('button', { type: 'button', class: 'search-trigger', onclick: () => app.search(), 'aria-label': t('ui.search.label') }, icon('search', { size: 15 }), h('span', { class: 'st-text' }, t('ui.search.placeholder')), h('kbd', { class: 'kbd' }, modKey('K'))),
    button({ icon: 'keyboard', title: 'ui.keys.title', kind: 'ghost', className: 'top-keys', onClick: () => shortcuts() }), user);
  const backdrop = h('div', { class: 'backdrop', onclick: () => setSide(false) });
  const frame = h('div', { class: 'app' }, h('a', { class: 'skip', href: '#main', onclick: (e) => { e.preventDefault(); main.focus(); } }, t('ui.nav.skip')), top, side, backdrop, scroller);
  scroller.append(offline, notices, main);
  replace(root, frame);

  function setSide(open) {
    frame.classList.toggle('side-open', open);
    toggle.setAttribute('aria-expanded', String(open));
    if (open) /** @type {HTMLElement} */ (nav.querySelector('a'))?.focus();
  }
  side.addEventListener('keydown', (e) => { if (e.key === 'Escape') { setSide(false); toggle.focus(); } });

  // ----- Seitenleiste -----
  function drawNav() {
    const focus = nav.contains(document.activeElement) ? document.activeElement.getAttribute('href') : null;
    const items = SECTIONS.map((s) => {
      const pages = pagesOf(s);
      if (!pages.length) return null;
      const here = pages.includes(active);
      const link = (p, label, ic, sub) => h('a', { class: ['nav-item', sub && 'nav-sub'], href: hrefOf(p), 'aria-current': p === active ? 'page' : undefined, onclick: () => setSide(false) }, ic ? icon(ic, { size: 17 }) : null, h('span', { class: 'nav-label' }, t(label)));
      if (pages.length === 1) return link(pages[0], s.label, s.icon);
      return h('div', { class: ['nav-section', here && 'is-here'] }, h('a', { class: 'nav-item nav-head', href: hrefOf(pages[0]) }, icon(s.icon, { size: 17 }), h('span', { class: 'nav-label' }, t(s.label)), icon('chevronDown', { size: 13, className: 'nav-chevron' })),
        here ? h('div', { class: 'nav-pages' }, pages.map(p => link(p, p.nav.label, null, true))) : null);
    });
    replace(nav, items);
    if (focus) /** @type {HTMLElement} */ (nav.querySelector('a[href="' + CSS.escape(focus) + '"]'))?.focus({ preventScroll: true });
  }

  // ----- Kopfzeile -----
  function drawTop() {
    const { info, me } = store;
    name.textContent = info.instanceName || info.product;
    const env = info.environment;
    replace(badges, isMarked(env) ? environmentBadge(env) : null);
    frame.style.setProperty('--env', environmentColor(env) || 'transparent');
    frame.classList.toggle('has-env', !!environmentColor(env));
    replace(user, avatar({ name: me.displayName }), h('span', { class: 'user-name' }, me.displayName), icon('chevronDown', { size: 13 }));
    user.setAttribute('aria-label', t('ui.user.menu', { name: me.displayName }));
  }
  function userMenu() {
    const { me } = store;
    menu(user, [
      { heading: me.displayName + ' (' + me.userName + ')' },
      { label: 'ui.nav.account', icon: 'user', onClick: () => app.navigate('#/konto') },
      null, { heading: t('ui.common.theme') },
      ...['system', 'light', 'dark'].map(x => ({ label: 'ui.theme.' + x, checked: me.theme === x, onClick: () => saveProfile({ theme: x }) })),
      null, { heading: t('ui.common.language') },
      ...LANGUAGES.map(l => ({ text: fmt.languageName(l), checked: getLanguage() === l, onClick: () => saveProfile({ language: l }, app.mayLeave) })),
      null, { label: 'ui.keys.title', icon: 'keyboard', onClick: () => shortcuts() },
      { label: 'ui.nav.about', icon: 'info', onClick: () => app.navigate('#/info') },
      { label: 'ui.user.signOut', icon: 'logout', onClick: async () => { if (await app.mayLeave()) signOut(); } },
    ]);
  }

  // ----- Hinweise des Servers -----
  let items = [];
  let all = false;
  const MAX = 2;
  function drawNotices() {
    notices.hidden = !items.length;
    const shown = all ? items : items.slice(0, MAX);
    replace(notices, shown.map((n) => {
      const args = n.args?.task ? { ...n.args, task: { key: 'tasks.' + n.args.task } } : n.args;
      return notice(TONE[n.severity] || 'info', n.text ?? tx({ key: n.key, args }), [
        n.link ? h('a', { class: 'btn btn-small', href: n.link }, t('ui.notices.open')) : null,
        n.dismissible ? button({ icon: 'close', title: 'ui.notices.dismiss', size: 'small', kind: 'ghost', onClick: () => dismiss(n) }) : null]);
    }), items.length > MAX ? button({ text: all ? t('ui.notices.less') : t('ui.notices.more', { count: items.length - MAX }), size: 'small', kind: 'ghost', onClick: () => { all = !all; drawNotices(); } }) : null);
  }
  async function loadNotices() {
    try {
      items = (await api.get('/notices', { background: true, reLogin: false })).items;
      drawNotices();
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  async function dismiss(n) {
    try {
      await api.post('/notices/' + encodeURIComponent(n.id) + '/dismiss');
      items = items.filter(x => x !== n);
      drawNotices();
    } catch (e) { toast(e); }
  }
  const later = debounce(loadNotices, 200);
  let wait = null;
  off.push(live.on('notices', later), live.onResync(later), () => later.cancel(), () => clearTimeout(wait), live.onState((state) => {
    clearTimeout(wait);
    if (state !== 'waiting') { offline.hidden = true; return; }
    // kurze Unterbrechungen (Neustart, Funkloch) nicht gleich melden
    wait = setTimeout(() => { offline.hidden = false; replace(offline, icon('network', { size: 15 }), t('ui.common.offline')); }, 4000);
  }));

  drawNav();
  drawTop();
  loadNotices();
  return {
    main,
    /** Markiert die Seite in der Seitenleiste; Seiten ohne eigenen Eintrag nennen mit parent die id der übergeordneten. */
    setActive(page) { active = !page || page.nav ? page : PAGES.find(p => p.id === page.parent) || null; drawNav(); },
    /** Zeigt den Inhalt einer Seite. */
    show(el) { setSideQuiet(); replace(main, el); scroller.scrollTop = 0; },
    /** Zeichnet Kopf und Seitenleiste neu (Name, Rechte, Einstellungen geändert). */
    update() { drawNav(); drawTop(); },
  };
  function setSideQuiet() { frame.classList.remove('side-open'); toggle.setAttribute('aria-expanded', 'false'); }
}
