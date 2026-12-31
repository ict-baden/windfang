// SPDX-License-Identifier: MIT
// Mitglieder einer Gruppe oder Rolle: Liste, Hinzufügen über den Personenwähler, Entfernen. Änderungen gelten sofort.

import { t, h, accountStatus, card, confirm, dialog, person, personPicker, seg, table, toast, button } from '../kit.js';

/**
 * Karte „Mitglieder“.
 * @param {{members: object[], kind: 'user'|null, editable: boolean, add: (people: object[]) => Promise<object[]>, remove: (m: object) => Promise<object[]>, removeText: (name: string) => string}} o
 *   kind: 'user' = nur Benutzer; add und remove liefern die neue Liste
 */
export function membersCard(o) {
  const open = (m) => { if (m.kind === 'apiClient') location.hash = '#/benutzer/api-zugaenge/' + seg(m.id); else if (m.kind === 'group') location.hash = '#/benutzer/gruppen/' + seg(m.id); else location.hash = '#/benutzer/' + seg(m.id); };
  const list = table({
    label: t('security.members'), rows: o.members, key: (m) => (m.kind || 'user') + ':' + m.id, sort: { key: 'name' }, onRowClick: open, empty: { icon: 'users', title: t('security.membersEmpty') },
    columns: [
      { key: 'name', label: 'security.field.name', minWidth: 140, render: (m) => person({ name: m.name, kind: m.kind || 'user' }, m.userName) },
      { key: 'kind', label: 'security.field.kind', width: 140, value: (m) => t('ui.people.kind.' + (m.kind || 'user')), hideBelow: 600 },
      { key: 'status', label: 'security.field.status', width: 110, value: (m) => t('security.status.' + m.status), render: (m) => accountStatus(m.status) },
    ],
    rowActions: o.editable ? [{ id: 'remove', label: 'security.memberRemove', icon: 'close', onClick: async (m) => {
      if (!await confirm({ title: t('security.memberRemove'), text: o.removeText(m.name), confirmLabel: 'ui.common.remove', danger: true })) return;
      try { list.update(await o.remove(m)); } catch (e) { toast(e); }
    } }] : undefined,
    toolbar: o.editable ? [button({ icon: 'plus', label: 'security.memberAdd', size: 'small', onClick: addMembers })] : [],
  });
  async function addMembers() {
    const have = new Set(list.getView().map(m => (m.kind || 'user') + ':' + m.id));
    const picker = personPicker({ kind: o.kind || undefined, exclude: (p) => have.has(p.kind + ':' + p.id) });
    await dialog({
      title: t('security.memberAdd'), icon: 'users', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(o.kind === 'user' ? 'security.memberAddUsers' : 'security.memberAddAny')), picker),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.add', kind: 'primary', submit: true, onClick: async () => {
        const people = picker.getValues();
        if (!people.length) return true;
        list.update(await o.add(people));
        toast(t('security.memberAdded', { count: people.length }), 'success');
        return true;
      } }],
    }).closed;
  }
  const root = /** @type {any} */ (card({ body: list }));
  root.update = (members) => list.update(members);
  return root;
}
