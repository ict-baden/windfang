// SPDX-License-Identifier: MIT
// Aufbau größerer Seiten: Zustandspunkt, Kennzahl, Brotkrumen, Detailbereich neben einer Liste, Speicherleiste für Formulare,
// Assistent, Übersicht der Tastenkürzel. Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { isAbort } from '../api.js';
import { h, add, replace, uniqueId } from './dom.js';
import { announce, button, errorNotice, modKey, notice, setBusy } from './controls.js';
import { dialog } from './dialog.js';

// ---------- Zustand, Kennzahl, Brotkrumen ----------

/**
 * Zustandspunkt mit Text. Form und Text tragen die Bedeutung, nicht nur die Farbe.
 * @param {'good'|'warning'|'critical'|'off'|'busy'|'unknown'} state
 * @param {string} text fertiger Text
 * @param {{title?: string}} [opts]
 */
export function statusDot(state, text, opts = {}) {
  return h('span', { class: ['status', 'status-' + state], title: opts.title }, h('span', { class: ['dot', 'dot-' + state], 'aria-hidden': 'true' }), h('span', { class: 'status-text' }, text));
}

/**
 * Kennzahl: Beschriftung, große Zahl, Zusatz. Mit href als Link.
 * @param {{label: string, value: string|Node, sub?: string|Node, href?: string, icon?: string, tone?: 'good'|'warning'|'critical'}} o fertige Texte
 */
export function stat(o) {
  return h(o.href ? 'a' : 'div', { class: ['stat', o.tone && 'stat-' + o.tone], href: o.href },
    h('span', { class: 'stat-label' }, o.icon ? icon(o.icon, { size: 15 }) : null, o.label),
    h('span', { class: 'stat-value' }, o.value),
    o.sub ? h('span', { class: 'stat-sub' }, o.sub) : null);
}

/**
 * Weg zurück über dem Seitentitel.
 * @param {Array<{text: string, href?: string}>} items von oben nach unten; das letzte ohne href
 */
export function breadcrumb(items) {
  return h('nav', { class: 'crumbs', 'aria-label': t('ui.common.breadcrumb') }, h('ol', {}, items.map((it) => h('li', {},
    it.href ? h('a', { href: it.href }, it.text) : h('span', { 'aria-current': 'page' }, it.text)))));
}

// ---------- Detailbereich ----------

/**
 * Liste mit Detailbereich rechts daneben; auf schmalen Fenstern liegt er über der Liste. Esc schließt ihn.
 * @param {HTMLElement} main
 * @param {{onClose?: () => void, label?: string}} [o] label: fertiger Text für Screenreader
 * @returns {HTMLElement & {show: (c: {title: string|Node, body: any, actions?: Array<Node|object>, focus?: boolean}) => void, hide: () => void, isOpen: () => boolean}}
 */
export function split(main, o = {}) {
  const titleId = uniqueId('detail');
  const head = h('div', { class: 'detail-head' });
  const body = h('div', { class: 'detail-body' });
  const aside = h('aside', { class: 'detail', hidden: true, tabindex: '-1', 'aria-labelledby': titleId }, head, body);
  const root = /** @type {any} */ (h('div', { class: 'split' }, h('div', { class: 'split-main' }, main), aside));
  let back = null;
  root.isOpen = () => !aside.hidden;
  root.show = (c) => {
    if (aside.hidden) back = document.activeElement;
    replace(head, h('h2', { class: 'detail-title', id: titleId }, c.title),
      c.actions?.length ? h('div', { class: 'card-actions' }, c.actions.filter(Boolean).map(a => (a instanceof Node ? a : button({ size: 'small', ...a })))) : null,
      button({ icon: 'close', title: 'ui.common.close', kind: 'ghost', size: 'small', onClick: () => root.hide() }));
    replace(body, c.body);
    body.scrollTop = 0;
    aside.hidden = false;
    root.classList.add('is-open');
    if (c.focus !== false) aside.focus({ preventScroll: true });
  };
  root.hide = () => {
    if (aside.hidden) return;
    const inside = aside.contains(document.activeElement);
    aside.hidden = true;
    root.classList.remove('is-open');
    if (inside && back?.isConnected) back.focus({ preventScroll: true });
    o.onClose?.();
  };
  aside.addEventListener('keydown', (e) => { if (e.key === 'Escape' && !e.defaultPrevented) { e.preventDefault(); root.hide(); } });
  return root;
}

// ---------- Speicherleiste ----------

/**
 * Leiste „Ungespeicherte Änderungen“ mit Verwerfen und Speichern. Erscheint, sobald isDirty() stimmt; Strg+S speichert,
 * das Verlassen der Seite fragt nach. Nach Änderungen update() aufrufen (form: onChange).
 * Hat jemand anderes den Eintrag geändert (Fehler common.changed oder outdated() nach einem Live-Ereignis), bietet die Leiste
 * „Neuen Stand laden“ an. onReload(keep) holt ihn; keep: die eigenen Änderungen bleiben eingetragen (form: rebase), sonst
 * verwirft es sie. „Verwerfen“ lädt dann ebenfalls den neuen Stand statt des überholten.
 * @param {{ctx: object, isDirty: () => boolean, onSave: () => Promise<any>, onReset: () => void, onReload?: (keep: boolean) => Promise<any>}} o
 *   onSave: false = nicht gespeichert (Fehler stehen schon an den Feldern); ein Fehler erscheint in der Leiste
 * @returns {HTMLElement & {update: () => void, save: () => Promise<void>, isDirty: () => boolean, outdated: () => void}}
 */
export function saveBar(o) {
  const error = h('div', { class: 'savebar-error', hidden: true });
  const save = button({ label: 'ui.common.save', icon: 'save', kind: 'primary', attrs: { title: modKey('S') }, onClick: () => root.save() });
  const reset = button({ label: 'ui.common.discard', kind: 'quiet', onClick: () => { if (outdated) reload(false); else { o.onReset(); showError(null); root.update(); } } });
  const root = /** @type {any} */ (h('div', { class: 'savebar', hidden: true }, error,
    h('div', { class: 'savebar-row' }, icon('edit', { size: 16 }), h('span', { class: 'grow' }, t('ui.common.unsaved')), reset, save)));
  let busy = false;
  /** Der Stand, auf dem die Eingaben beruhen, ist überholt. */
  let outdated = false;
  function showError(err) {
    error.hidden = !err;
    replace(error, err ? errorNotice(err) : null);
  }
  function showOutdated() {
    if (outdated && !error.hidden) return;
    outdated = true;
    error.hidden = false;
    replace(error, notice('warning', t('ui.conflict.text'), { label: 'ui.conflict.load', icon: 'refresh', onClick: () => reload(true) }));
    announce(t('ui.conflict.text'));
  }
  /** Führt fn aus, solange nichts anderes läuft; btn zeigt es an und bekommt den Fokus zurück, solange die Leiste noch da ist. */
  async function run(btn, fn) {
    if (busy) return;
    const inside = root.contains(document.activeElement);
    busy = true;
    setBusy(btn, true);
    try {
      await fn();
    } catch (e) {
      if (isAbort(e)) { /* Seite verlassen */ } else if (e?.isConflict && o.onReload) showOutdated(); else showError(e);
    } finally {
      busy = false;
      setBusy(btn, false);
      root.update();
      const now = document.activeElement;
      if (inside && (!now || now === document.body || root.hidden)) (root.hidden ? document.getElementById('main') : btn)?.focus({ preventScroll: true });
    }
  }
  const reload = (keep) => run(keep ? save : reset, async () => {
    await o.onReload(keep);
    outdated = false;
    showError(null);
    if (!keep || !o.isDirty()) return;
    replace(error, notice('info', t('ui.conflict.loaded')));
    error.hidden = false;
    announce(t('ui.conflict.loaded'));
  });
  root.update = () => {
    const dirty = o.isDirty();
    if (dirty === !root.hidden) return;
    // verschwindet die Leiste unter dem Fokus, geht es im Inhalt weiter
    const inside = root.contains(document.activeElement);
    root.hidden = !dirty;
    if (dirty) { announce(t('ui.common.unsaved')); return; }
    showError(null);
    outdated = false;
    if (inside) document.getElementById('main')?.focus({ preventScroll: true });
  };
  root.save = async () => {
    if (busy || !o.isDirty()) return;
    showError(null);
    await run(save, o.onSave);
  };
  root.outdated = () => { if (o.onReload && !busy && o.isDirty()) showOutdated(); };
  root.isDirty = o.isDirty;
  o.ctx.guard(() => o.isDirty());
  o.ctx.onSave(() => root.save());
  return root;
}

// ---------- Assistent ----------

/**
 * Mehrere Schritte nacheinander. Schritt: { id, label (Schlüssel), render(): Node, next?(): Promise<boolean|void> } – next prüft und
 * liefert false, um stehen zu bleiben; ein Fehler erscheint unter dem Schritt. render läuft bei jedem Betreten, leave vor
 * „Zurück“: Dort merkt sich die Seite die Eingaben, auch ungültige (form: raw).
 * @param {{steps: object[], onFinish: () => Promise<void>, start?: string, leave?: () => void, finishLabel?: string, actions?: Array<Node|object>}} o
 *   start: id des ersten gezeigten Schritts; finishLabel: Schlüssel
 * @returns {HTMLElement & {goTo: (id: string) => void, showError: (err: any) => void}}
 */
export function wizard(o) {
  let at = Math.max(0, o.steps.findIndex(s => s.id === o.start));
  let busy = false;
  const bar = h('ol', { class: 'wiz-steps' });
  const title = h('h2', { class: 'wiz-title', tabindex: '-1' });
  const body = h('div', { class: 'wiz-body' });
  const error = h('div', { class: 'wiz-error', hidden: true });
  const foot = h('div', { class: 'wiz-foot' });
  const root = /** @type {any} */ (h('form', { class: 'wiz', novalidate: true }, bar, title, body, error, foot));

  root.showError = (err) => { error.hidden = !err; replace(error, err ? errorNotice(err) : null); };
  function draw(focus) {
    const step = o.steps[at];
    const last = at === o.steps.length - 1;
    replace(bar, o.steps.map((s, i) => h('li', { class: [i === at && 'is-now', i < at && 'is-done'], 'aria-current': i === at ? 'step' : undefined },
      h('span', { class: 'wiz-n', 'aria-hidden': 'true' }, i < at ? icon('check', { size: 13 }) : String(i + 1)), h('span', { class: 'wiz-label' }, t(s.label)))));
    replace(title, t(step.label));
    root.showError(null);
    replace(body, step.render());
    replace(foot, at ? button({ label: 'ui.common.back', kind: 'quiet', icon: 'arrowLeft', onClick: () => { if (busy) return; o.leave?.(); at--; draw(true); } }) : null,
      h('span', { class: 'grow' }), button({ label: last ? o.finishLabel || 'ui.common.finish' : 'ui.common.next', kind: 'primary', type: 'submit' }));
    if (focus) (/** @type {HTMLElement} */ (body.querySelector('input:not([type=hidden]):not([disabled]), select, textarea')) || title).focus();
  }
  root.addEventListener('submit', async (e) => {
    e.preventDefault();
    if (busy) return;
    busy = true;
    root.showError(null);
    const go = /** @type {HTMLButtonElement} */ (foot.querySelector('button[type=submit]'));
    setBusy(go, true);
    let ok = false;
    try {
      ok = await o.steps[at].next?.() !== false;
      if (ok && at === o.steps.length - 1) { await o.onFinish(); return; }
    } catch (err) {
      ok = false;
      if (!isAbort(err)) root.showError(err);
    } finally {
      busy = false;
      setBusy(go, false);
    }
    if (ok) { at++; draw(true); }
  });
  root.goTo = (id) => { const i = o.steps.findIndex(s => s.id === id); if (i >= 0) { at = i; draw(true); } };
  draw(false);
  return root;
}

// ---------- Tastenkürzel ----------

/** Zeigt alle Tastenkürzel (Taste ?). extra: weitere Zeilen einer Seite als [Tasten, fertiger Text]. */
export function shortcuts(extra = []) {
  const rows = [
    [modKey('K'), t('ui.keys.search')], ['/', t('ui.keys.filter')], [modKey('S'), t('ui.keys.save')],
    ['↑ ↓', t('ui.keys.move')], ['↵', t('ui.keys.open')], [t('ui.keys.space'), t('ui.keys.select')], [modKey('A'), t('ui.keys.selectAll')],
    ['Esc', t('ui.keys.close')], ['?', t('ui.keys.help')], ...extra,
  ];
  const list = h('dl', { class: 'keys' });
  for (const [k, text] of rows) add(list, h('dt', {}, h('kbd', { class: 'kbd' }, k)), h('dd', {}, text));
  return dialog({ title: t('ui.keys.title'), icon: 'keyboard', body: list });
}
