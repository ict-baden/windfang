// SPDX-License-Identifier: MIT
// Sitzungen aller Benutzer.

import { t, h, api, seg, can, dataList, pageHeader, confirm, toast, person, chip, ago, sideName, sideOptions } from '../kit.js';

export default {
  id: 'security.sessions', route: '/benutzer/sitzungen', nav: { section: 'users', label: 'ui.nav.sessions', icon: 'monitor', order: 40, permission: 'users.sessions' },
  render(el, ctx) {
    const end = async (rows) => {
      if (!await confirm({ title: t('security.session.end'), text: t('security.session.endText', { count: rows.length }), confirmLabel: 'security.session.end' })) return;
      try { for (const s of rows) await api.del('/sessions/' + seg(s.id)); toast(t('security.session.ended', { count: rows.length }), 'success'); } catch (e) { toast(e); }
      sessions.reload();
    };
    const sessions = dataList({
      id: 'sessions', ctx, path: '/sessions', sort: '-lastSeenAt', search: false, name: (s) => s.user.name, label: t('ui.nav.sessions'),
      onOpen: (s) => { if (can('users.view')) ctx.navigate('#/benutzer/' + seg(s.user.id)); },
      columns: [
        { key: 'user', label: 'security.user.one', primary: true, minWidth: 180, render: (s) => h('span', { class: 'row' }, person(s.user), s.current ? chip(t('security.session.current'), { tone: 'good' }) : null) },
        { key: 'side', label: 'security.side', sort: true, width: 140, hideBelow: 600, render: (s) => sideName(s.side) },
        { key: 'client', label: 'security.session.client', width: 200, hideBelow: 700, render: (s) => s.client || t('security.session.unknownClient') },
        { key: 'address', label: 'security.session.address', mono: true, width: 150 },
        { key: 'createdAt', label: 'security.session.created', sort: true, sortDesc: true, width: 150, format: 'dateTime', hideBelow: 900 },
        { key: 'lastSeenAt', label: 'security.session.lastSeen', sort: true, sortDesc: true, width: 150, render: (s) => ago(s.lastSeenAt) },
        { key: 'expiresAt', label: 'security.session.expires', width: 150, format: 'dateTime', hideBelow: 1100, value: (s) => (s.idleExpiresAt < s.expiresAt ? s.idleExpiresAt : s.expiresAt) },
      ],
      filters: [can('users.view') ? { name: 'user', type: 'person', kind: 'user', label: 'security.user.one', pinned: true } : null, { name: 'side', type: 'select', label: 'security.side', pinned: true, options: sideOptions() }].filter(Boolean),
      rowActions: (s) => (s.current ? [] : [{ label: 'security.session.end', icon: 'logout', danger: true, onClick: () => end([s]) }]),
    });
    ctx.onQuery(sessions.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.sessions'), subtitle: t('security.session.intro') }), sessions);
  },
};
