// SPDX-License-Identifier: MIT
// Meldungen (Toast), Dialoge, Rückfragen, Menü. Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { ApiError, isAbort } from '../api.js';
import { clamp } from '../util.js';
import { h, add, uniqueId } from './dom.js';
import { NOTICE_ICON, announce, button, errorText, focusKey, notice, restoreFocus, setBusy } from './controls.js';

// ---------- Toast ----------

let toastHost = null;

/**
 * Kurze Meldung unten. Screenreader hören sie über die dauerhafte Live-Region (announce()); die sichtbare Meldung ist
 * nur die Darstellung. Fehlerobjekte werden mit errorText() angezeigt.
 * @param {string|ApiError|Error} message fertiger Text oder Fehler
 * @param {'info'|'success'|'warning'|'error'} [kind]
 * @param {{action?: {label: string, onClick: () => void}, duration?: number}} [opts]
 * @returns {() => void} Schließen
 */
export function toast(message, kind = 'info', opts = {}) {
  if (!toastHost || !toastHost.isConnected) {
    toastHost = h('div', { class: 'toasts', popover: 'manual' });
    document.body.append(toastHost);
  }
  const isErr = message instanceof Error || (message && typeof message === 'object');
  const text = isErr ? errorText(message) : String(message);
  const k = isErr ? 'error' : kind;
  announce(text, { assertive: k === 'error' });
  let timer = null;
  let returnTo = null;
  const close = () => {
    clearTimeout(timer);
    // lag der Fokus in der Meldung, kehrt er dorthin zurück, wo er vorher war (sonst landet er auf body)
    const hadFocus = el.contains(document.activeElement);
    el.remove();
    if (!toastHost.childElementCount && toastHost.matches(':popover-open')) toastHost.hidePopover();
    if (hadFocus) {
      if (returnTo?.isConnected) returnTo.focus({ preventScroll: true });
      else document.getElementById('main')?.focus({ preventScroll: true });
    }
  };
  const el = h('div', { class: 'toast toast-' + k },
    icon(NOTICE_ICON[k] || 'info', { size: 16, className: 'toast-icon' }),
    h('span', { class: 'toast-text' }, text),
    opts.action ? button({ label: opts.action.label, size: 'small', kind: 'quiet', onClick: () => { close(); opts.action.onClick(); } }) : null,
    button({ icon: 'close', title: 'ui.common.close', size: 'small', kind: 'ghost', onClick: close }));
  toastHost.append(el);
  while (toastHost.childElementCount > 4) toastHost.firstElementChild.remove();
  // in die oberste Ebene holen (auch über offene Dialoge)
  try {
    if (toastHost.matches(':popover-open')) toastHost.hidePopover();
    toastHost.showPopover();
  } catch { /* ohne Popover-API: bleibt im Dokument */ }
  // Meldungen mit Aktion bleiben länger (die Aktion muss man auch per Tastatur erreichen können). Der Zeitgeber ruht,
  // solange Maus oder Tastaturfokus auf der Meldung sind, und läuft danach mit 2,5 s weiter.
  const ms = opts.duration ?? (opts.action ? 15000 : k === 'error' ? 9000 : 4500);
  let hovered = false;
  let focused = false;
  const pause = () => clearTimeout(timer);
  const resume = () => {
    if (hovered || focused) return;
    clearTimeout(timer);
    timer = setTimeout(close, 2500);
  };
  timer = setTimeout(close, ms);
  el.addEventListener('mouseenter', () => { hovered = true; pause(); });
  el.addEventListener('mouseleave', () => { hovered = false; resume(); });
  el.addEventListener('focusin', (e) => {
    if (!focused && e.relatedTarget instanceof HTMLElement && !el.contains(e.relatedTarget)) returnTo = e.relatedTarget;
    focused = true;
    pause();
  });
  el.addEventListener('focusout', (e) => {
    if (e.relatedTarget instanceof Node && el.contains(e.relatedTarget)) return;
    focused = false;
    if (el.isConnected) resume();
  });
  return close;
}

// ---------- Dialoge ----------

/** Offene Dialoge, der oberste zuletzt. */
const open = [];

/** Steht in einem offenen Dialog etwas, das beim Schließen verloren ginge? */
export function dialogsDirty() {
  return open.some(d => d.isDirty());
}

/** Hält ein Dialog die Seite fest (Pflichtdialog wie die Neuanmeldung oder eine laufende Aktion)? */
export function dialogsHeld() {
  return open.some(d => d.isHeld());
}

/** Schließt alle Dialoge, die sich schließen lassen, und offene Menüs und Aufklappflächen, ohne nachzufragen (Seitenwechsel). */
export function closeDialogs() {
  for (const p of /** @type {NodeListOf<HTMLElement>} */ (document.querySelectorAll('.pop:popover-open, .menu:popover-open'))) p.hidePopover();
  for (const d of [...open].reverse()) if (!d.isHeld()) d.close(null);
}

/**
 * Gibt den Fokus an ein Element zurück. Wurde es inzwischen neu gezeichnet, an das neue mit demselben Schlüssel (data-focus),
 * sonst an den Inhalt der Seite.
 * @param {HTMLElement|null} el
 * @param {{focus?: string, href?: string}|null} key aus focusKey()
 */
function giveFocusBack(el, key) {
  if (el?.isConnected && el !== document.body) { el.focus({ preventScroll: true }); if (document.activeElement === el) return; }
  if (!restoreFocus(key)) document.getElementById('main')?.focus({ preventScroll: true });
}

const FOCUSABLE = 'a[href], button:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function trapTab(e, root) {
  if (e.key !== 'Tab') return;
  const items = [...root.querySelectorAll(FOCUSABLE)].filter(n => n.offsetParent !== null || n === document.activeElement);
  if (!items.length) return;
  const first = items[0];
  const last = items[items.length - 1];
  if (e.shiftKey && document.activeElement === first) { e.preventDefault(); last.focus(); }
  else if (!e.shiftKey && document.activeElement === last) { e.preventDefault(); first.focus(); }
}

/**
 * Modaler Dialog (Fokusfalle, Esc schließt, Fokus kehrt zurück).
 * Knöpfe: { label (Schlüssel) | text, kind, icon, submit (Enter löst ihn aus), value, onClick(ctrl), id, disabled }.
 * onClick darf async sein: Rückgabe false = offen lassen, sonst schließt der Dialog mit dem Rückgabewert (oder value);
 * ein Fehler erscheint im Dialog (mit Fehlercode) und der Dialog bleibt offen.
 * Steht schon etwas in einem Formular des Dialogs, fragen Esc, X und ein Seitenwechsel nach; der Knopf „Abbrechen“ nicht.
 * @param {{title: string, body: Node|string|((ctrl: object) => Node), actions?: object[], size?: 'small'|'normal'|'wide'|'full',
 *   icon?: string, dismissable?: boolean, isDirty?: () => boolean, initialFocus?: HTMLElement|string, onClose?: (v: any) => void, className?: string}} o
 *   title: fertiger Text; dismissable: false = nur die Knöpfe schließen, auch Esc nicht; isDirty: für Eingaben außerhalb von form()
 * @returns {{el: HTMLDialogElement, body: HTMLElement, closed: Promise<any>, close: (v?: any) => void, isDirty: () => boolean, isHeld: () => boolean,
 *   setError: (err: any) => void, setBusy: (b: boolean) => void, buttons: Record<string, HTMLButtonElement>}}
 */
export function dialog(o) {
  const titleId = uniqueId('dlg');
  const prevFocus = /** @type {HTMLElement|null} */ (document.activeElement);
  const prevKey = focusKey(prevFocus);
  let resolve;
  const closed = new Promise(r => { resolve = r; });
  const errorBox = h('div', { class: 'dlg-error', hidden: true });
  const bodyEl = h('div', { class: 'dlg-body' });
  const foot = h('div', { class: 'dlg-foot' });
  const dismissable = o.dismissable !== false;
  let done = false;
  let busy = false;
  let asking = false;
  /** Zuletzt benutztes Element im Dialog, falls der Browser ihn von sich aus schließt und er wieder aufgeht. */
  let inside = null;
  const form = h('form', { class: 'dlg-form', novalidate: true },
    h('header', { class: 'dlg-head' },
      o.icon ? icon(o.icon, { size: 20, className: 'dlg-icon' }) : null,
      h('h2', { id: titleId, class: 'dlg-title' }, o.title),
      dismissable ? button({ icon: 'close', title: 'ui.common.close', kind: 'ghost', size: 'small', className: 'dlg-x', onClick: () => dismiss() }) : null),
    bodyEl, errorBox, foot, h('div', { class: 'sr-only dlg-live', 'aria-live': 'polite' }));
  const el = /** @type {HTMLDialogElement} */ (h('dialog', { class: ['dlg', 'dlg-' + (o.size || 'normal'), o.className], 'aria-labelledby': titleId, closedby: dismissable ? undefined : 'none' }, form));
  const ctrl = {
    el, body: bodyEl, closed, buttons: {},
    close(value) {
      if (done) return;
      done = true;
      open.splice(open.indexOf(ctrl), 1);
      try { el.close(); } catch { /* schon zu */ }
      el.remove();
      try { o.onClose?.(value); } finally { resolve(value); }
      giveFocusBack(prevFocus, prevKey);
    },
    isDirty: () => (o.isDirty ? o.isDirty() : [...bodyEl.querySelectorAll('.form')].some(f => /** @type {any} */ (f).isDirty?.())),
    isHeld: () => !dismissable || busy,
    setError(err) {
      errorBox.replaceChildren();
      errorBox.hidden = !err;
      if (err) {
        errorBox.append(err instanceof Node ? err : notice('error', errorText(err)));
        errorBox.scrollIntoView({ block: 'nearest' });
      }
    },
    setBusy(b) {
      busy = b;
      // der gedrückte Knopf behält den Fokus und zeigt selbst, dass etwas läuft
      for (const x of foot.querySelectorAll('button')) if (x !== document.activeElement) x.disabled = b || x.dataset.disabled === '1';
    },
  };
  const actions = o.actions || [{ label: 'ui.common.close', value: null }];
  let submitAction = null;
  for (const a of actions) {
    const isSubmit = !!a.submit;
    const b = button({ label: a.label, text: a.text, icon: a.icon, kind: a.kind, type: isSubmit ? 'submit' : 'button', disabled: a.disabled });
    if (a.disabled) b.dataset.disabled = '1';
    if (a.id) ctrl.buttons[a.id] = b;
    if (isSubmit && !submitAction) submitAction = { a, b };
    else b.addEventListener('click', (e) => { e.preventDefault(); run(a, b); });
    foot.append(b);
  }
  async function run(a, b) {
    if (busy || done) return;
    ctrl.setError(null);
    if (!a.onClick) { ctrl.close(a.value === undefined ? null : a.value); return; }
    try {
      ctrl.setBusy(true);
      setBusy(b, true);
      const r = await a.onClick(ctrl);
      setBusy(b, false);
      ctrl.setBusy(false);
      if (r === false) return;
      ctrl.close(r === undefined ? (a.value === undefined ? true : a.value) : r);
    } catch (e) {
      setBusy(b, false);
      ctrl.setBusy(false);
      if (!isAbort(e)) ctrl.setError(e);
    }
  }
  form.addEventListener('submit', (e) => {
    e.preventDefault();
    if (submitAction && !submitAction.b.disabled) run(submitAction.a, submitAction.b);
  });
  /** Esc, X und die Zurück-Geste: schließt, fragt aber nach, wenn schon etwas eingegeben ist. */
  async function dismiss() {
    if (done || asking || ctrl.isHeld()) return;
    if (ctrl.isDirty()) {
      asking = true;
      const ok = await confirm({ title: t('ui.dialog.unsaved'), text: t('ui.dialog.unsavedText'), confirmLabel: 'ui.common.discard', danger: true });
      asking = false;
      if (!ok) return;
    }
    ctrl.close(null);
  }
  el.addEventListener('keydown', (e) => {
    trapTab(e, el);
    // Esc selbst behandeln: Nach mehrmaligem Esc schließt der Browser sonst auch Dialoge, die offen bleiben müssen.
    // Eine offene Fläche (Menü, Auswahl) schließt zuerst.
    if (e.key !== 'Escape' || e.defaultPrevented || el.querySelector(':popover-open')) return;
    e.preventDefault();
    dismiss();
  });
  el.addEventListener('focusin', (e) => { inside = e.target; });
  el.addEventListener('cancel', (e) => {
    if (e.target !== el) return;
    e.preventDefault();
    dismiss();
  });
  el.addEventListener('close', (e) => {
    // Der Browser hat den Dialog ohne unser Zutun geschlossen: wieder zeigen, damit nichts endlos auf ihn wartet.
    if (done || e.target !== el || !el.isConnected) return;
    const back = inside;
    el.showModal();
    if (back?.isConnected) back.focus({ preventScroll: true });
    dismiss();
  });
  const content = typeof o.body === 'function' ? o.body(ctrl) : o.body;
  add(bodyEl, content);
  document.body.append(el);
  open.push(ctrl);
  el.showModal();
  let focusEl = typeof o.initialFocus === 'string' ? (o.initialFocus === 'cancel' ? foot.querySelector('button') : el.querySelector(o.initialFocus)) : o.initialFocus;
  if (!focusEl) focusEl = bodyEl.querySelector('input:not([type=hidden]):not([disabled]), select, textarea') || foot.querySelector('button[type=submit]') || foot.querySelector('button');
  focusEl?.focus();
  return ctrl;
}

/**
 * Einfache Rückfrage.
 * @param {{title: string, text: string|Node, confirmLabel?: string, danger?: boolean}} o title/text fertig, confirmLabel Schlüssel
 * @returns {Promise<boolean>}
 */
export async function confirm(o) {
  const r = await dialog({
    title: o.title, icon: o.danger ? 'alert' : undefined, size: 'small',
    body: typeof o.text === 'string' ? h('p', { class: 'dlg-text' }, o.text) : o.text,
    actions: [{ label: 'ui.common.cancel', value: false }, { label: o.confirmLabel || 'ui.common.ok', kind: o.danger ? 'danger' : 'primary', submit: true, value: true }],
    initialFocus: o.danger ? 'cancel' : undefined,
  }).closed;
  return r === true;
}

/**
 * Fragt einen Text ab (z. B. Name einer Ansicht).
 * @param {{title: string, label: string, value?: string, required?: boolean, maxLength?: number, confirmLabel?: string}} o
 *   title fertig, label/confirmLabel Schlüssel
 * @returns {Promise<string|null>} null bei Abbruch
 */
export async function prompt(o) {
  const id = uniqueId('prompt');
  const input = h('input', { id, type: 'text', class: 'input', value: o.value || '', maxlength: o.maxLength || 200, autocomplete: 'off' });
  const r = await dialog({
    title: o.title, size: 'small', isDirty: () => input.value !== (o.value || ''),
    body: h('div', { class: 'field' }, h('label', { for: id, class: 'field-label' }, t(o.label)), input),
    actions: [{ label: 'ui.common.cancel', value: null }, {
      label: o.confirmLabel || 'ui.common.save', kind: 'primary', submit: true,
      onClick: () => {
        const v = input.value.trim();
        if (!v && o.required !== false) throw ApiError.ui('input');
        return v;
      },
    }],
  }).closed;
  return typeof r === 'string' ? r : null;
}

/**
 * Schwer umkehrbare Aktion (endgültig löschen, alles zurücksetzen): verlangt das Eintippen eines Namens.
 * @param {{title?: string, text: string|Node, typeToConfirm: string, confirmLabel?: string}} o
 *   title/text fertig, confirmLabel Schlüssel (Standard „Ausführen“)
 * @returns {Promise<boolean>}
 */
export async function confirmDangerous(o) {
  const id = uniqueId('danger');
  const input = h('input', { id, type: 'text', class: 'input mono', autocomplete: 'off', spellcheck: 'false' });
  const r = await dialog({
    title: o.title || t('ui.danger.title'), icon: 'alert', className: 'dlg-danger',
    body: (ctrl) => {
      const update = () => {
        const ok = input.value.trim() === String(o.typeToConfirm).trim();
        const b = ctrl.el.querySelector('button[type=submit]');
        if (b) { b.disabled = !ok; b.dataset.disabled = ok ? '0' : '1'; }
      };
      input.addEventListener('input', update);
      queueMicrotask(update);
      return h('div', { class: 'danger' },
        typeof o.text === 'string' ? h('p', { class: 'dlg-text' }, o.text) : o.text,
        h('div', { class: 'field' },
          h('label', { for: id, class: 'field-label' }, t('ui.danger.typeName', { name: o.typeToConfirm })),
          input));
    },
    actions: [{ label: 'ui.common.cancel', value: false }, { label: o.confirmLabel || 'ui.danger.confirm', kind: 'danger', submit: true, value: true, disabled: true }],
    initialFocus: input,
  }).closed;
  return r === true;
}

// ---------- Aufklappflächen ----------

/** Setzt eine offene Fläche unter (oder über) ihren Anker, innerhalb des Fensters. */
function place(el, anchor, align = 'end') {
  const r = anchor.getBoundingClientRect();
  const w = el.offsetWidth;
  const hgt = el.offsetHeight;
  el.style.left = clamp(align === 'start' ? r.left : r.right - w, 8, Math.max(8, innerWidth - w - 8)) + 'px';
  el.style.top = (r.bottom + 4 + hgt > innerHeight - 8 && r.top - hgt - 4 > 8 ? r.top - hgt - 4 : Math.min(r.bottom + 4, Math.max(8, innerHeight - hgt - 8))) + 'px';
}

/**
 * Fläche an einem Knopf mit eigenem Inhalt (Filter, Spaltenwahl). Esc und Klick daneben schließen, der Fokus kehrt zurück.
 * @param {HTMLElement} anchor
 * @param {(close: () => void) => Node} content
 * @param {{label: string, align?: 'start'|'end', className?: string, onClose?: () => void}} o label: fertiger Text für Screenreader
 * @returns {{close: () => void, update: () => void}}
 */
export function popover(anchor, content, o) {
  const key = focusKey(anchor);
  const el = h('div', { class: ['pop', o.className], role: 'dialog', 'aria-label': o.label, popover: 'auto' });
  const close = () => { if (el.matches(':popover-open')) el.hidePopover(); };
  add(el, content(close));
  // im offenen Dialog bleiben, sonst wäre die Fläche dort nicht bedienbar
  (anchor.closest('dialog') || document.body).append(el);
  el.addEventListener('toggle', (e) => {
    if (/** @type {any} */ (e).newState !== 'closed') return;
    const inside = el.contains(document.activeElement) || document.activeElement === document.body;
    el.remove();
    anchor.setAttribute('aria-expanded', 'false');
    if (inside) giveFocusBack(anchor, key);
    o.onClose?.();
  });
  el.showPopover();
  anchor.setAttribute('aria-expanded', 'true');
  place(el, anchor, o.align || 'start');
  (el.querySelector('[autofocus], input:checked, input, select, button'))?.focus({ preventScroll: true });
  return { close, update: () => place(el, anchor, o.align || 'start') };
}

// ---------- Menü ----------

/**
 * Aufklappmenü an einem Knopf (Pfeiltasten, Esc, Klick daneben schließt).
 * @param {HTMLElement} anchor
 * @param {Array<{label?: string, text?: string, hint?: string, icon?: string, onClick?: () => void, danger?: boolean, disabled?: boolean, checked?: boolean, heading?: string}|null>} items
 *   label: Schlüssel; null = Trennlinie; checked: Eintrag mit Häkchen; heading: Überschrift (fertiger Text); hint: blasser Zusatz
 * @param {{x: number, y: number}} [at] Stelle im Fenster statt am Knopf (rechte Maustaste)
 */
export function menu(anchor, items, at) {
  const key = focusKey(anchor);
  const m = h('div', { class: 'menu', role: 'menu', popover: 'auto' });
  const buttons = [];
  for (const it of items) {
    if (!it) { if (m.lastElementChild && !m.lastElementChild.matches('hr')) m.append(h('hr', { class: 'menu-sep' })); continue; }
    if (it.heading) { m.append(h('div', { class: 'menu-heading', role: 'presentation' }, it.heading)); continue; }
    const check = it.checked != null;
    const b = h('button', { type: 'button', role: check ? 'menuitemradio' : 'menuitem', 'aria-checked': check ? String(it.checked) : undefined, class: ['menu-item', it.danger && 'danger'], disabled: !!it.disabled, tabindex: '-1' },
      check ? (it.checked ? icon('check') : h('span', { class: 'ic-space' })) : it.icon ? icon(it.icon) : h('span', { class: 'ic-space' }),
      h('span', { class: 'menu-text' }, it.label ? t(it.label) : it.text), it.hint ? h('span', { class: 'menu-hint' }, it.hint) : null);
    b.addEventListener('click', () => { m.hidePopover(); it.onClick(); });
    buttons.push(b);
    m.append(b);
  }
  (anchor.closest('dialog') || document.body).append(m);
  m.addEventListener('toggle', (e) => {
    if (e.newState === 'closed') {
      m.remove();
      anchor.setAttribute('aria-expanded', 'false');
      if (document.activeElement === document.body || !document.activeElement) giveFocusBack(anchor, key);
    }
  });
  m.addEventListener('keydown', (e) => {
    const enabled = buttons.filter(b => !b.disabled);
    const i = enabled.indexOf(/** @type {any} */ (document.activeElement));
    if (e.key === 'ArrowDown') { e.preventDefault(); enabled[(i + 1) % enabled.length]?.focus(); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); enabled[(i - 1 + enabled.length) % enabled.length]?.focus(); }
    else if (e.key === 'Home') { e.preventDefault(); enabled[0]?.focus(); }
    else if (e.key === 'End') { e.preventDefault(); enabled[enabled.length - 1]?.focus(); }
    else if (e.key === 'Tab') m.hidePopover();
  });
  m.showPopover();
  anchor.setAttribute('aria-expanded', 'true');
  place(m, at ? /** @type {any} */ ({ getBoundingClientRect: () => new DOMRect(at.x, at.y - 4, 0, 4) }) : anchor, at ? 'start' : 'end');
  buttons.find(b => !b.disabled)?.focus();
  return m;
}
