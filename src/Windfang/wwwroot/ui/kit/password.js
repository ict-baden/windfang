// SPDX-License-Identifier: MIT
// Neues Kennwort: Regeln des Servers als Liste, die sich beim Tippen abhakt, und ein Vorschlag aus zufälligen Zeichen.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { checkPassword } from '../util.js';
import { h, replace } from './dom.js';

/**
 * Liste der Kennwortregeln.
 * @param {object} policy Antwort von GET /password-policy
 * @returns {HTMLElement & {update: (password: string, userName?: string) => boolean}} update liefert true, wenn alle Regeln stimmen
 */
export function passwordRules(policy) {
  const root = /** @type {any} */ (h('ul', { class: 'pw-rules' }));
  root.update = (password, userName = '') => {
    const rules = checkPassword(password, policy, userName);
    replace(root, rules.map(r => h('li', { class: r.ok && 'is-ok' }, icon(r.ok ? 'check' : 'minus', { size: 13 }), h('span', {}, t('ui.password.rule.' + r.rule, r.args)), h('span', { class: 'sr-only' }, t(r.ok ? 'ui.password.met' : 'ui.password.open')))),
      policy.forbidCommon ? h('li', { class: 'muted' }, icon('info', { size: 13 }), h('span', {}, t('ui.password.rule.common'))) : null);
    return rules.every(r => r.ok);
  };
  root.update('');
  return root;
}

// ohne Zeichen, die man leicht verwechselt (0 O, 1 l I)
const SETS = ['ABCDEFGHJKLMNPQRSTUVWXYZ', 'abcdefghijkmnpqrstuvwxyz', '23456789', '-+#!?%='];

/** Zufälliges Kennwort, das die Regeln erfüllt: mindestens 16 Zeichen aus allen Zeichenarten. */
export function suggestPassword(policy = {}) {
  const pick = (max) => {
    const limit = Math.floor(256 / max) * max; // gleiche Wahrscheinlichkeit für jedes Zeichen
    for (;;) { const [b] = crypto.getRandomValues(new Uint8Array(1)); if (b < limit) return b % max; }
  };
  const chars = SETS.map(s => s[pick(s.length)]);
  const all = SETS.join('');
  while (chars.length < Math.max(16, policy.minLength || 0)) chars.push(all[pick(all.length)]);
  for (let i = chars.length - 1; i > 0; i--) { const j = pick(i + 1); [chars[i], chars[j]] = [chars[j], chars[i]]; }
  return chars.join('');
}
