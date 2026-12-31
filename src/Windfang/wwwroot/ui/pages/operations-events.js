// SPDX-License-Identifier: MIT
// Ereignisse und Fehler des Betriebs: Liste mit Einzelheiten daneben, als erledigt kennzeichnen.

import { t, h, api, seg, can, fmt, live, dataList, dialog, form, kv, notice, pageHeader, split, button, isAbort, errorNotice, errorText, toast } from '../kit.js';
import { SEVERITIES, choices, eventStatus, named, severity, textOf } from './operations-common.js';

const PATH = '/operations/events';
const SOURCES = ['sync', 'content', 'computers', 'approvals', 'transfer', 'operations'];

/** Fragt nach einer Bemerkung und kennzeichnet das Ereignis als erledigt. Liefert es danach oder null. */
async function resolve(id) {
  const f = form({ fields: [{ name: 'comment', type: 'textarea', label: 'events.column.comment', optional: true, maxLength: 1000, rows: 3, help: 'events.commentHelp' }] });
  return await dialog({
    title: t('events.resolveTitle'), icon: 'check', size: 'small', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'events.resolve', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      return v.ok ? api.post(PATH + '/' + seg(id) + '/resolve', { comment: v.values.comment }) : false;
    } }],
  }).closed || null;
}

function body(e, actions) {
  return h('div', { class: 'stack' },
    e.error ? notice(e.severity === 'warning' ? 'warning' : 'error', errorText(e.error)) : null,
    kv([
      [t('events.column.severity'), severity(e)], [t('events.column.at'), fmt.dateTime(e.at)], [t('events.column.status'), eventStatus(e)], [t('events.column.source'), named('audit.area.', e.source)],
      [t('events.column.subject'), e.subject?.name], [t('events.column.actor'), e.actor?.name], e.resolvedAt ? [t('events.column.resolvedAt'), fmt.dateTime(e.resolvedAt)] : null, [t('events.column.resolvedBy'), e.resolvedBy?.name],
      [t('events.column.comment'), e.resolvedComment],
    ], { skipEmpty: true }),
    e.detail ? h('section', {}, h('h3', { class: 'section-label' }, t('events.column.detail')), h('pre', { class: 'code-block' }, e.detail)) : null,
    h('p', { class: 'muted small' }, t('events.column.id'), ' ', h('span', { class: 'mono' }, e.id)),
    actions.length ? h('div', { class: 'row' }, actions) : null);
}

export default {
  id: 'operations.events', route: '/verwaltung/ereignisse/:id?', nav: { section: 'operations', label: 'ui.nav.events', icon: 'alert', order: 22, permission: 'operations.alertsView' },
  render(el, ctx) {
    const done = async (id) => { const r = await resolve(id); if (r) list.reload(); return r; };
    const list = dataList({
      id: 'operations.events', ctx, path: PATH, live: 'operationalEvents', sort: '-at', label: t('ui.nav.events'), name: (e) => textOf(e.message), onOpen: (e) => open(e.id),
      exportPath: PATH + '/export', exportFormats: ['xlsx', 'csv', 'jsonl'],
      columns: [
        { key: 'message', label: 'events.column.message', primary: true, minWidth: 220, wrap: true, render: (e) => textOf(e.message) },
        { key: 'severity', label: 'events.column.severity', width: 120, hideBelow: 560, render: severity, under: severity },
        { key: 'status', label: 'events.column.status', width: 130, hideBelow: 640, render: eventStatus, under: (e) => (e.status === 'closed' ? null : eventStatus(e)) },
        { key: 'at', label: 'events.column.at', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 500, under: (e) => fmt.dateTimeShort(e.at) },
        { key: 'source', label: 'events.column.source', width: 160, hideBelow: 1000, render: (e) => named('audit.area.', e.source) },
        { key: 'subject', label: 'events.column.subject', width: 180, sort: 'subjectName', hideBelow: 1200, render: (e) => e.subject?.name },
      ],
      filters: [
        { name: 'at', type: 'period', label: 'events.column.at', pinned: true },
        { name: 'severity', type: 'multi', label: 'events.column.severity', pinned: true, options: choices(SEVERITIES, 'events.severity.') },
        { name: 'status', type: 'multi', label: 'events.column.status', pinned: true, options: choices(['open', 'resolved', 'closed'], 'events.status.') },
        { name: 'source', type: 'multi', label: 'events.column.source', options: choices(SOURCES, 'audit.area.') },
      ],
      rowActions: (e) => (e.status === 'open' && can('operations.alerts') ? [{ label: 'events.resolve', icon: 'check', onClick: () => done(e.id).catch(toast) }] : []),
      empty: { icon: 'success', title: t('events.empty'), text: t('events.emptyText') },
      views: [{ id: 'open', label: 'events.view.open', query: { status: 'open' } }, { id: 'today', label: 'events.view.today', query: { at: 'today' } }],
    });
    let shown = null;
    const view = split(list, { onClose: () => { shown = null; list.setActive(null); } });
    async function open(id, quiet = false) {
      shown = id;
      list.setActive(id);
      try {
        const e = await api.get(PATH + '/' + seg(id), { signal: ctx.signal, background: quiet });
        if (shown !== id) return;
        const actions = e.status === 'open' && can('operations.alerts') ? [button({ label: 'events.resolve', icon: 'check', kind: 'primary', onClick: async () => { const r = await done(id).catch(toast); if (r) open(id, true); } })] : [];
        view.show({ title: textOf(e.message), focus: !quiet, body: body(e, actions) });
      } catch (e) { if (!isAbort(e) && shown === id && !quiet) view.show({ title: t('events.gone'), body: errorNotice(e) }); }
    }
    ctx.onQuery(list.applyQuery);
    ctx.onDispose(live.on('operationalEvents', (x) => { if (x?.event && x.event === shown) open(shown, true); }));
    el.append(pageHeader({ title: t('ui.nav.events'), subtitle: t('events.intro') }), view);
    if (ctx.params.id) open(ctx.params.id);
  },
};
