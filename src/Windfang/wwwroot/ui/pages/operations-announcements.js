// SPDX-License-Identifier: MIT
// Mitteilungen des Verwalters, die alle Benutzer oben auf jeder Seite sehen.

import { t, h, api, seg, fmt, live, table, form, dialog, confirm, toast, pageHeader, chip, statusDot, isAbort } from '../kit.js';
import { throwRest } from './security-users.js';

const TONE = { info: undefined, warning: 'warning', critical: 'critical' };

const severity = (a) => chip(t('operations.severity.' + a.severity), { tone: TONE[a.severity] });

function state(a) {
  if (a.active) return statusDot('good', t('operations.announcement.active'));
  return a.startsAt && new Date(a.startsAt) > new Date() ? statusDot('busy', t('operations.announcement.planned')) : statusDot('off', t('operations.announcement.over'));
}

export default {
  id: 'operations.announcements', route: '/verwaltung/mitteilungen', nav: { section: 'operations', label: 'ui.nav.announcements', icon: 'info', order: 30, permission: 'operations.notices' },
  async render(el, ctx) {
    const load = () => api.get('/announcements', { signal: ctx.signal, background: true }).then(r => r.items);
    const list = table({
      rows: await load(), label: t('ui.nav.announcements'), onRowClick: edit, sort: { key: 'createdAt', dir: 'desc' },
      empty: { icon: 'info', title: t('operations.announcement.empty'), text: t('operations.announcement.intro') },
      columns: [
        { key: 'text', label: 'operations.announcement.text', minWidth: 240, wrap: true },
        { key: 'severity', label: 'operations.announcement.severity', width: 120, hideBelow: 600, value: (a) => t('operations.severity.' + a.severity), render: severity, under: severity },
        { key: 'active', label: 'security.field.status', width: 120, hideBelow: 500, render: state, under: state, csv: false },
        { key: 'startsAt', label: 'operations.announcement.from', width: 150, format: 'dateTime', hideBelow: 900 },
        { key: 'endsAt', label: 'operations.announcement.until', width: 150, format: 'dateTime', hideBelow: 800 },
        { key: 'createdAt', label: 'security.field.created', width: 200, hideBelow: 1100, render: (a) => fmt.dateTimeShort(a.createdAt) + (a.createdBy?.name ? ' · ' + a.createdBy.name : '') },
      ],
      rowActions: [{ id: 'edit', label: 'ui.common.edit', icon: 'edit', onClick: edit }, { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove }],
    });
    const reload = async () => { try { list.update(await load()); } catch (e) { if (!isAbort(e)) toast(e); } };
    async function edit(a) {
      const f = form({
        values: a || {}, columns: 2,
        fields: [
          { name: 'text', type: 'textarea', label: 'operations.announcement.text', maxLength: 2000, rows: 3, wide: true },
          { name: 'severity', type: 'select', label: 'operations.announcement.severity', default: 'info', options: ['info', 'warning', 'critical'].map(x => ({ value: x, label: 'operations.severity.' + x })), help: 'operations.announcement.severityHelp', wide: true },
          { name: 'startsAt', type: 'datetime', label: 'operations.announcement.from', optional: true, hideOptional: true, help: 'operations.announcement.fromHelp' },
          { name: 'endsAt', type: 'datetime', label: 'operations.announcement.until', optional: true, hideOptional: true, help: 'operations.announcement.untilHelp' },
        ],
      });
      const r = await dialog({
        title: t(a ? 'operations.announcement.edit' : 'operations.announcement.create'), icon: 'info', body: f,
        actions: [{ label: 'ui.common.cancel', value: null }, { label: a ? 'ui.common.save' : 'operations.announcement.publish', kind: 'primary', submit: true, onClick: async () => {
          const v = f.getValues();
          if (!v.ok) return false;
          try { return await (a ? api.patch('/announcements/' + seg(a.id), v.values, { version: a.version }) : api.post('/announcements', v.values)); } catch (e) { return throwRest(f, e); }
        } }],
      }).closed;
      if (r) reload();
    }
    async function remove(a) {
      if (!await confirm({ title: t('operations.announcement.delete'), text: h('blockquote', { class: 'quote' }, a.text), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del('/announcements/' + seg(a.id), { version: a.version }); reload(); } catch (e) { toast(e); }
    }
    ctx.onDispose(live.on('notices', reload));
    el.append(pageHeader({ title: t('ui.nav.announcements'), subtitle: t('operations.announcement.intro'), actions: [{ label: 'operations.announcement.create', icon: 'plus', kind: 'primary', onClick: () => edit(null) }] }), list);
  },
};
