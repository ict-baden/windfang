// SPDX-License-Identifier: MIT
// Rechte der Rollen an einer Strecke: Tabelle mit Häkchen, für die Seite der Strecke. Gespeichert wird jede Änderung gleich, wie bei Mitgliedern.

import { t, h, api, card, errorNotice, live, loading, replace, roleName, seg, toast, isAbort } from '../kit.js';

/** Alle Rechte an einer Strecke in der Reihenfolge der Darstellung. */
export const ROUTE_RIGHTS = ['send', 'approve', 'inspect', 'collect', 'view', 'emergency'];

/** Name eines Rechts an einer Strecke. */
export const rightName = (right) => t('security.routeRight.' + right);

/**
 * Karte „Wer darf was an dieser Strecke“.
 * @param {{routeId: string, editable: boolean, ctx: object, emergency?: boolean}} o emergency: Die Strecke erlaubt die Notfreigabe; sonst fehlt diese Spalte, solange niemand das Recht hat
 * @returns {HTMLElement}
 */
export function routeRightsCard(o) {
  const url = '/routes/' + seg(o.routeId) + '/roles';
  const box = h('div', {}, loading());
  let roles = [];
  function draw() {
    const shown = ROUTE_RIGHTS.filter(r => r !== 'emergency' || o.emergency || roles.some(x => x.rights.includes(r)));
    replace(box, h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table' },
      h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t('security.role.one')), shown.map(r => h('th', { scope: 'col', title: t('security.routeRight.' + r + '.description') }, rightName(r))))),
      h('tbody', {}, roles.map(role => h('tr', {}, h('th', { scope: 'row' }, h('a', { href: '#/benutzer/rollen/' + seg(role.roleId) }, roleName(role)), h('span', { class: 'cell-under' }, t('security.memberCount', { count: role.memberCount }))),
        shown.map((right) => {
          const checkbox = /** @type {HTMLInputElement} */ (h('input', { type: 'checkbox', class: 'check', checked: role.rights.includes(right), disabled: !o.editable, 'aria-label': rightName(right) + ', ' + roleName(role) }));
          checkbox.addEventListener('change', () => set(role, right, checkbox));
          return h('td', {}, checkbox);
        })))))), h('p', { class: 'muted small' }, t('security.routeRight.sides')));
  }
  async function set(role, right, checkbox) {
    const rights = checkbox.checked ? [...role.rights, right] : role.rights.filter(r => r !== right);
    try {
      roles = (await api.put(url, { roles: [{ roleId: role.roleId, rights }] })).items;
      role.rights = rights;
    } catch (e) { checkbox.checked = !checkbox.checked; toast(e); }
  }
  async function load() {
    try { roles = (await api.get(url, { signal: o.ctx.signal, background: true })).items; draw(); } catch (e) { if (!isAbort(e)) replace(box, errorNotice(e, load)); }
  }
  o.ctx.onDispose(live.on('users', load));
  load();
  return card({ title: t('security.routeRight.title'), body: box });
}
