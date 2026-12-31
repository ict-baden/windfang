// SPDX-License-Identifier: MIT
// Erneutes Ausweisen der angemeldeten Person, etwa für eine Notfreigabe: mit dem Kennwort oder in einem Fenster des Anmeldedienstes.

import { api } from './api.js';
import { h, replace } from './kit/dom.js';
import { icon } from './icons.js';
import { button, notice } from './kit/controls.js';
import { form } from './kit/form.js';
import { store } from './store.js';
import { has, t } from './i18n.js';

/** Kanal, über den sich das Fenster des Anmeldedienstes meldet. Er erreicht nur dieselbe Herkunft, also nur dieselbe Seite des Servers. */
export const CONFIRM_CHANNEL = 'windfang-confirm';

/** So lange gilt eine Bestätigung auf dem Server; vorher erneuern ist besser als eine Absage nach dem Klick. */
const VALID = 4.5 * 60_000;

/**
 * Eingabe zum erneuten Ausweisen. `proof()` liefert, was mit in den Aufruf gehört, oder `null`, wenn noch etwas fehlt (die Eingabe zeigt es
 * dann an). Nach einem gescheiterten Aufruf `failed()` rufen: Jeder Nachweis gilt einmal.
 * @param {{onReady?: () => void, signal?: AbortSignal}} [o] onReady: die Person hat sich beim Anmeldedienst ausgewiesen
 * @returns {Promise<{el: HTMLElement, method: string, proof: () => {password?: string}|null, failed: () => void, focus: () => void, dispose: () => void}>}
 */
export async function confirmationInput(o = {}) {
  const { method } = await api.get('/me/confirmation', { signal: o.signal });
  if (method === 'password') {
    const f = form({ fields: [{ name: 'password', type: 'password', label: 'security.confirm.password', labelArgs: { name: store.me.displayName }, autocomplete: 'current-password', required: true, wide: true }] });
    return {
      el: f, method,
      proof: () => { const v = f.getValues(); return v.ok ? { password: v.values.password } : null; },
      failed: () => { f.setValues({ password: '' }); f.input('password').focus(); },
      focus: () => f.input('password').focus(),
      dispose: () => {},
    };
  }
  const el = h('div', { class: 'stack', 'aria-live': 'polite' });
  if (method !== 'redirect') {
    replace(el, notice('warning', t('security.confirm.none')));
    return { el, method, proof: () => null, failed: () => {}, focus: () => {}, dispose: () => {} };
  }

  let until = 0;
  let popup = null;
  const draw = (error) => {
    const done = Date.now() < until;
    const open = button({ label: done ? 'security.confirm.again' : 'security.confirm.open', icon: 'login', kind: done ? undefined : 'primary', onClick: () => {
      popup = window.open('/api/v1/me/confirmation/start', 'windfang-confirm', 'popup,width=520,height=680');
      if (!popup) draw('security.confirm.blocked');
    } });
    replace(el, error ? notice('error', t(has(error) ? error : 'security.externalSignInFailed')) : null,
      done ? h('p', { class: 'row' }, icon('check', { className: 'text-good' }), t('security.confirm.done', { name: store.me.displayName })) : h('p', { class: 'muted' }, t('security.confirm.text')), h('div', {}, open));
  };
  const channel = new BroadcastChannel(CONFIRM_CHANNEL);
  channel.onmessage = (e) => {
    until = e.data?.error ? 0 : Date.now() + VALID;
    draw(e.data?.error);
    window.focus();
    if (!e.data?.error) o.onReady?.();
  };
  draw();
  return {
    el, method,
    proof: () => { if (Date.now() < until) return {}; draw('security.confirm.missing'); return null; },
    failed: () => { until = 0; draw(); },
    focus: () => el.querySelector('button')?.focus(),
    dispose: () => { channel.close(); popup?.close(); },
  };
}
