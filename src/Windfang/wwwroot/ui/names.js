// SPDX-License-Identifier: MIT
// Anzeigenamen, die mehrere Seiten brauchen: Seiten des Servers, Rollen, Herkunft eines Kontos, Zustände, Verweise auf Personen.

import { has, t, fmt } from './i18n.js';
import { store } from './store.js';
import { chipList } from './kit/controls.js';
import { statusDot } from './kit/layout.js';

/** Alle Seiten des Servers in der Reihenfolge der Darstellung. */
export const SIDES = ['office', 'plant', 'management'];

/** Name einer Seite: Büroseite, Anlagenseite, Verwaltung. */
export const sideName = (side) => t('ui.side.' + side);

/** Seiten als Auswahl für Formulare und Filter. */
export const sideOptions = () => SIDES.map(x => ({ value: x, label: 'ui.side.' + x }));

/** Name von etwas, das Windfang mitliefert ({ name, nameKey }): übersetzt, solange ihn niemand geändert hat. */
export function shownName(item) {
  return item?.nameKey && has(item.nameKey) ? t(item.nameKey) : item?.name || '';
}

/** Name einer Rolle. */
export const roleName = shownName;

/** Wozu eine Rolle da ist; bei einer mitgelieferten übersetzt. */
export const roleAbout = (r) => (r.descriptionKey && has(r.descriptionKey) ? t(r.descriptionKey) : r.description);

/** Rollen als Auswahl für Formulare, mit der Erklärung darunter. */
export const roleOptions = (roles) => roles.map(r => ({ value: r.id, text: roleName(r), helpText: [r.status === 'disabled' && t('security.status.disabled'), roleAbout(r)].filter(Boolean).join(' · ') || undefined }));

/** Rollen als Chips. */
export function roleChips(roles, max) {
  return chipList((roles || []).map(roleName), { max });
}

/** Herkunft eines Kontos oder einer Gruppe: „Windfang“ oder der Name des Anmeldedienstes. */
export function sourceName(source) {
  if (!source || source === 'local') return t('security.source.local');
  return [...(store.info?.sources || []), ...(store.info?.login?.providers || [])].find(p => p.id === source)?.name || source;
}

const TONES = { active: 'good', locked: 'critical', disabled: 'off' };

/** Zustand eines Kontos, einer Gruppe, einer Rolle oder eines API-Zugangs. detail: Zusatz, z. B. der Grund einer Sperre. */
export function accountStatus(status, detail) {
  return statusDot(TONES[status] || 'unknown', t('security.status.' + status), { title: detail });
}

/** Grund einer Sperre als Text oder leer. */
export function lockReason(reason) {
  return reason ? t('security.lockReason.' + reason) : '';
}

/** Zeitpunkt als „vor 5 Minuten“ mit genauer Zeit im Hinweis. */
export function ago(value, none = '–') {
  if (!value) return none;
  const el = document.createElement('time');
  el.dateTime = String(value);
  el.title = fmt.dateTime(value);
  el.textContent = fmt.relative(value);
  return el;
}
