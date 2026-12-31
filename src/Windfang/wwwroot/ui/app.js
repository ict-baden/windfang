// SPDX-License-Identifier: MIT
// Start der Oberfläche und Router: Einrichtung → Anmeldung → Kennwort ändern → Rahmen mit Seiten (#/bereich/…).

import { getLanguage, loadLanguage, onLangChange, resolveLanguage, t } from './i18n.js';
import { api, isAbort, setBlockedHandler } from './api.js';
import { live } from './live.js';
import { can, onMe, reloadMe, setMe, store } from './store.js';
import { debounce, hashFor, matchRoute, parseHash, routeRank, sameValue } from './util.js';
import { h, replace } from './kit/dom.js';
import { emptyState, errorNotice, focusFilter, initLiveRegions, loading } from './kit/controls.js';
import { closeDialogs, confirm, dialogsDirty, dialogsHeld, toast } from './kit/dialog.js';
import { shortcuts } from './kit/layout.js';
import { applyLanguage, applyTheme, forcePassword, notReady, refreshTitle, returnToPlace, savedLanguage, signIn, watchSession, windowTitle } from './session.js';
import { PAGES } from './pages.js';
import { allowed, createShell, home, onSide } from './shell.js';
import { openPalette } from './palette.js';

const root = document.getElementById('app');
const routes = PAGES.flatMap(p => [p.route].flat().map(route => ({ route, page: p }))).sort((a, b) => routeRank(b.route) - routeRank(a.route));
/** Zuletzt benutzte Abfrage je Weg: der Rückweg von einem Eintrag zur Liste behält Filter und Suche. */
const lastQuery = new Map();

let shell = null;
/** Die offene Seite: { page, ctx, hash, dispose }. */
let current = null;
/** Die Seite wird mit Absicht neu geladen (Sitzung beendet): nicht mehr nachfragen. */
let leaving = false;

/** Gibt es auf der Seite oder in einem Dialog Eingaben, die noch nicht gespeichert sind? */
const unsaved = () => !leaving && (!!current?.ctx.dirty?.() || dialogsDirty());

/** Fragt nach, bevor ungespeicherte Eingaben verloren gehen. true: es darf weitergehen. */
const mayLeave = async () => !unsaved() || await confirm({ title: t('ui.common.unsaved'), text: t('ui.common.leaveText'), confirmLabel: 'ui.common.discard', danger: true });

// ---------- Router ----------

function createContext(page, params, loc) {
  const abort = new AbortController();
  const disposers = [];
  const ctx = {
    page, params, path: loc.path, query: loc.query, signal: abort.signal, can,
    dirty: null, save: null, queryChanged: null,
    /** Sprache der Oberfläche. */
    lang: getLanguage,
    /** Räumt beim Verlassen auf. */
    onDispose: (fn) => { disposers.push(fn); },
    /** Schreibt den Zustand der Seite in die Adresse, ohne sie neu zu laden. */
    setQuery(query) {
      if (abort.signal.aborted) return;
      ctx.query = Object.fromEntries(Object.entries(query).filter(([, v]) => v != null && v !== ''));
      history.replaceState(null, '', hashFor(ctx.path, ctx.query));
      if (current?.ctx === ctx) current.hash = location.hash;
      lastQuery.set(ctx.path, ctx.query);
    },
    /** Zurück/Vorwärts hat nur die Abfrage geändert. Ohne Empfänger wird die Seite neu gezeichnet. */
    onQuery: (fn) => { ctx.queryChanged = fn; },
    /** fn liefert true, solange ungespeicherte Änderungen da sind. */
    guard: (fn) => { ctx.dirty = fn; },
    /** Was Strg+S tut. */
    onSave: (fn) => { ctx.save = fn; },
    /** Titel im Browserfenster. */
    title: windowTitle,
    /** Den Eintrag der Seite gibt es nicht (mehr): Hinweis mit Weg zur Liste statt des Inhalts. */
    missing: () => {
      if (current?.ctx !== ctx) return;
      current.missing = true;
      const inside = shell.main.contains(document.activeElement);
      showMissing(shell.main.firstElementChild, ctx);
      if (inside) shell.main.focus({ preventScroll: true });
    },
    navigate, listHref,
  };
  return { ctx, dispose: () => { abort.abort(); for (const fn of disposers.reverse()) { try { fn(); } catch (e) { console.error(e); } } } };
}

/** Wechselt zu einer Adresse (#/…). */
function navigate(hash) {
  if (location.hash === hash) route(true); else location.hash = hash;
}

/** Adresse einer Liste samt der zuletzt benutzten Filter. */
function listHref(path) {
  return hashFor(path, lastQuery.get(path));
}

/** Zeigt statt einer Seite, dass es den Eintrag nicht gibt. */
function showMissing(el, ctx) {
  ctx.dirty = null;
  ctx.save = null;
  ctx.title(t('ui.page.entryMissing'));
  const list = PAGES.find(p => p.id === ctx.page?.parent);
  const path = list && [list.route].flat()[0];
  replace(el, emptyState({
    heading: true, icon: 'search', title: t('ui.page.entryMissing'), text: t('ui.page.entryMissingText'),
    actions: [path ? { text: t('ui.page.toList', { name: t(list.nav.label) }), kind: 'primary', onClick: () => navigate(listHref(path)) } : { label: 'ui.page.home', kind: 'primary', onClick: () => navigate(home()) }],
  }));
}

let asking = false;
async function route(force = false) {
  if (!shell || asking) return;
  const loc = parseHash(location.hash);
  if (current && !force) {
    if (location.hash === current.hash) return;
    // Neuanmeldung, ein nur einmal gezeigter Schlüssel oder eine laufende Aktion: erst dort abschließen
    if (dialogsHeld()) { history.replaceState(null, '', current.hash); return; }
    if (unsaved()) {
      const target = location.hash;
      asking = true;
      history.replaceState(null, '', current.hash);
      const ok = await mayLeave();
      asking = false;
      // wer während der Frage noch einmal „Zurück“ drückt, hat die Adresse schon wieder geändert
      if (location.hash !== current.hash) history.replaceState(null, '', current.hash);
      if (!ok) return;
      closeDialogs();
      current.ctx.dirty = null;
      if (location.hash !== target) { location.hash = target; return; }
    }
    closeDialogs();
    if (loc.path === current.ctx.path && current.ctx.queryChanged && !sameValue(loc.query, current.ctx.query)) {
      current.ctx.query = loc.query;
      current.hash = location.hash;
      current.ctx.queryChanged(loc.query);
      return;
    }
  }
  if (!loc.parts.length) { history.replaceState(null, '', home()); route(force); return; }
  let hit = null;
  for (const r of routes) {
    const params = matchRoute(r.route, loc.parts);
    if (params && onSide(r.page)) { hit = { page: r.page, params }; break; }
  }
  const first = !current;
  current?.dispose();
  lastQuery.set(loc.path, loc.query);
  const made = createContext(hit?.page || null, hit?.params || {}, loc);
  const entry = { page: hit?.page || null, ctx: made.ctx, dispose: made.dispose, hash: location.hash, missing: false };
  current = entry;
  shell.setActive(entry.page);
  const el = h('div', { class: ['page', hit?.page.narrow && 'page-narrow'] });
  const again = () => { if (current === entry) route(true); };
  shell.show(el);
  if (!hit || !allowed(hit.page)) {
    made.ctx.title(t(hit ? 'ui.page.forbidden' : 'ui.page.missing'));
    replace(el, emptyState({ heading: true, icon: hit ? 'lock' : 'search', title: t(hit ? 'ui.page.forbidden' : 'ui.page.missing'), text: t(hit ? 'ui.page.forbiddenText' : 'ui.page.missingText'), actions: [{ label: 'ui.page.home', kind: 'primary', onClick: () => navigate(home()) }] }));
  } else {
    if (hit.page.nav?.label) made.ctx.title(t(hit.page.nav.label));
    try {
      const wait = setTimeout(() => { if (!el.childElementCount && current === entry) replace(el, loading()); }, 150);
      const target = h('div', { class: 'page-content' });
      await hit.page.render(target, made.ctx);
      clearTimeout(wait);
      if (current !== entry) return;
      if (!entry.missing) replace(el, target); // sonst steht dort schon der Hinweis, dass es den Eintrag nicht gibt
    } catch (e) {
      if (isAbort(e) || current !== entry) return;
      if (!e?.code) console.error(e);
      if (e?.key === 'common.notFound') showMissing(el, made.ctx); else replace(el, errorNotice(e, again));
    }
  }
  if (current === entry && !document.querySelector('dialog[open]')) focusPage(el, first);
}

/** Fokus einer neuen Seite: das Formular, das ihn mit focusFirst() verlangt hat, sonst der Inhalt. */
function focusPage(el, first) {
  const wanted = /** @type {any} */ (el.querySelector('.form[data-autofocus]'));
  if (wanted) { delete wanted.dataset.autofocus; wanted.focusFirst(); }
  if (!first && !shell.main.contains(document.activeElement)) shell.main.focus({ preventScroll: true });
}

// ---------- Tasten ----------

function onKey(e) {
  if (e.defaultPrevented) return;
  const mod = (e.ctrlKey || e.metaKey) && !e.altKey;
  const inDialog = !!document.querySelector('dialog[open]');
  if (mod && e.key.toLowerCase() === 'k') { e.preventDefault(); if (!inDialog) openPalette({ navigate }); return; }
  if (mod && e.key.toLowerCase() === 's') { e.preventDefault(); if (!inDialog) current?.ctx.save?.(); return; }
  const target = /** @type {HTMLElement} */ (e.target);
  if (inDialog || mod || e.altKey || target.isContentEditable || target.matches('input:not([type=checkbox]):not([type=radio]), textarea, select')) return;
  if (e.key === '/') { if (focusFilter()) e.preventDefault(); }
  else if (e.key === '?') { e.preventDefault(); shortcuts(); }
}

// ---------- Start ----------

const language = () => resolveLanguage([store.me?.language, savedLanguage(), ...navigator.languages, store.info?.defaultLanguage].filter(Boolean));

async function loadInfo() {
  store.info = await api.get('/info', { reLogin: false, background: true });
}

const newShell = () => createShell(root, { navigate, mayLeave, search: () => openPalette({ navigate }) });

async function openShell() {
  setMe(store.me);
  await loadInfo(); // die Version steht erst nach der Anmeldung darin
  shell = newShell();
  current = null;
  live.start();
}

async function start() {
  initLiveRegions();
  try {
    await loadInfo();
    await applyLanguage(language());
  } catch (e) {
    // ohne Server gibt es auch keine Texte: dann reicht die Meldung des Browsers mit dem Fehlercode
    await loadLanguage(getLanguage()).catch(() => {});
    replace(root, h('div', { class: 'gate' }, h('main', { class: 'gate-card' }, errorNotice(e, () => location.reload()))));
    return;
  }
  if (store.info.setupRequired && store.info.side !== 'management') {
    await notReady(root);
    return;
  }
  if (store.info.setupRequired) {
    const { setup } = await import('./pages/setup.js');
    store.me = await setup(root);
    await loadInfo();
  } else {
    const { query } = parseHash(location.hash);
    if (query.signInError) history.replaceState(null, '', '#/');
    const s = await api.get('/session', { reLogin: false, background: true });
    if (s.authenticated) returnToPlace();
    store.me = s.authenticated ? s.me : await signIn(root, { errorKey: query.signInError });
  }
  const enter = async () => { applyTheme(store.me.theme); if (store.me.language) await applyLanguage(store.me.language); };
  await enter();
  while (store.me.passwordChangeRequired) {
    const changed = await forcePassword(root);
    // Sitzung inzwischen zu Ende: noch einmal anmelden, mit Grund
    store.me = changed || await signIn(root, { errorKey: 'ui.login.ended' });
    if (!changed) await enter();
  }
  watchSession();
  setBlockedHandler(() => { leaving = true; location.reload(); });
  await openShell();

  // Erst zuhören, dann die erste Seite zeichnen: Wer weiterklickt, während sie noch lädt, kommt sonst nicht an.
  window.addEventListener('hashchange', () => route());
  window.addEventListener('beforeunload', (e) => { if (unsaved()) e.preventDefault(); });
  window.addEventListener('windfang:leave', () => { leaving = true; });
  document.addEventListener('keydown', onKey);
  // wer die Sprache umschaltet, fragt vorher mit mayLeave() nach ungespeicherten Eingaben
  onLangChange(() => {
    document.documentElement.lang = getLanguage();
    if (current) current.ctx.dirty = null;
    current?.dispose();
    current = null;
    shell = newShell();
    route(true);
  });

  watchRights();
  await route(true);
}

/** Rechte und Einstellungen, die sich ändern, während jemand angemeldet ist. */
function watchRights() {
  const rightsOf = (me) => [...me.permissions, ...me.routeRights].join();
  let rights = rightsOf(store.me);
  const reload = debounce(() => { reloadMe().catch((e) => { if (!isAbort(e)) console.warn(e); }); }, 150);
  live.on('me', reload);
  live.onResync(reload);
  onMe((me) => {
    if (!me) return;
    shell.update();
    applyTheme(me.theme);
    const now = rightsOf(me);
    if (now === rights) return;
    rights = now;
    // Rechte geändert: Seite nur neu zeichnen, wenn dabei nichts verloren geht
    if (!unsaved()) route(true); else toast(t('ui.page.rightsChanged'), 'warning');
  });
  const refreshInfo = debounce(() => loadInfo().then(() => { shell.update(); refreshTitle(); }).catch(() => {}), 300);
  live.on('settings', refreshInfo);
  live.onResync(refreshInfo);
}

start().catch((e) => {
  console.error(e);
  replace(root, h('div', { class: 'gate' }, h('main', { class: 'gate-card' }, errorNotice(e, () => location.reload()))));
});
