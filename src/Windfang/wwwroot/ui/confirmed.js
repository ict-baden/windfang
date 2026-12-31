// SPDX-License-Identifier: MIT
// Fenster nach der erneuten Anmeldung bei einem Anmeldedienst: meldet das Ergebnis der wartenden Seite und schließt sich.
// Der Kanal erreicht nur Seiten derselben Herkunft; die Bestätigung selbst steht in einem Cookie, das Skripte nicht sehen.

import { applyLanguage, savedLanguage } from './session.js';
import { has, resolveLanguage, t } from './i18n.js';
import { h, replace } from './kit/dom.js';
import { button, notice } from './kit/controls.js';
import { CONFIRM_CHANNEL } from './confirmation.js';

const error = new URLSearchParams(location.search).get('error');
history.replaceState(null, '', location.pathname);
const channel = new BroadcastChannel(CONFIRM_CHANNEL);
channel.postMessage({ error });
channel.close();
if (!error) window.close();

// Hier geht es nur weiter, wenn der Browser das Fenster nicht schließen lässt oder es einen Fehler zu lesen gibt.
await applyLanguage(savedLanguage() || resolveLanguage([...navigator.languages])).catch(() => {});
const root = document.getElementById('app');
replace(root, h('div', { class: 'gate' }, h('main', { class: 'gate-card' }, h('div', { class: 'stack' },
  error ? notice('error', t(has(error) ? error : 'security.externalSignInFailed')) : notice('success', t('security.confirmed.done')),
  h('p', { class: 'muted' }, t('security.confirmed.close')),
  button({ label: 'ui.common.close', kind: 'primary', onClick: () => window.close() })))));
