// SPDX-License-Identifier: MIT
// Wiederkehrende Aufgaben des Servers: letzter und nächster Lauf, jetzt ausführen.

import { t, api, seg, fmt, has, live, table, toast, pageHeader, statusDot, ago, debounce, isAbort, h } from '../kit.js';

const label = (x) => (has(x.labelKey) ? t(x.labelKey) : x.name);

function state(x) {
  if (x.state === 'running') return statusDot('busy', t('operations.task.running'));
  if (x.lastResult === 'failure') return statusDot('critical', t('operations.task.failed'), { title: x.lastError });
  return x.lastResult === 'success' ? statusDot('good', t('operations.task.ok')) : statusDot('unknown', t('operations.task.never'));
}

export default {
  id: 'operations.tasks', route: '/verwaltung/aufgaben', nav: { section: 'operations', label: 'ui.nav.tasks', icon: 'clock', order: 40, permission: 'operations.tasks' },
  async render(el, ctx) {
    const load = () => api.get('/tasks', { signal: ctx.signal, background: true }).then(r => r.items);
    const list = table({
      rows: await load(), key: 'name', label: t('ui.nav.tasks'), sort: { key: 'name' },
      columns: [
        { key: 'name', label: 'operations.task.name', minWidth: 240, value: label, wrap: true, render: (x) => h('span', { class: 'person-text' }, h('span', {}, label(x)), x.lastError ? h('span', { class: 'field-error' }, x.lastError) : null) },
        { key: 'state', label: 'security.field.status', width: 150, value: (x) => x.state, render: state, hideBelow: 500, under: state },
        { key: 'intervalSeconds', label: 'operations.task.interval', width: 120, value: (x) => x.intervalSeconds * 1000, format: 'duration', hideBelow: 900 },
        { key: 'lastFinishedAt', label: 'operations.task.last', width: 150, render: (x) => ago(x.lastFinishedAt), hideBelow: 600 },
        { key: 'lastDurationMs', label: 'operations.task.duration', width: 100, align: 'end', format: 'duration', hideBelow: 1000 },
        { key: 'nextRunAt', label: 'operations.task.next', width: 150, render: (x) => ago(x.nextRunAt), hideBelow: 700 },
        { key: 'node', label: 'audit.column.node', width: 150, hideBelow: 1200 },
      ],
      rowActions: [{ id: 'run', label: 'operations.task.run', icon: 'play', disabled: (x) => x.state === 'running', onClick: async (x) => {
        try { await api.post('/tasks/' + seg(x.name) + '/run'); toast(t('operations.task.started', { name: label(x) }), 'success'); reload(); } catch (e) { toast(e); }
      } }],
    });
    const reload = debounce(async () => { try { list.update(await load()); } catch (e) { if (!isAbort(e)) toast(e); } }, 150);
    ctx.onDispose(live.on('tasks', reload));
    ctx.onDispose(live.onResync(reload));
    ctx.onDispose(() => reload.cancel());
    el.append(pageHeader({ title: t('ui.nav.tasks'), subtitle: t('operations.task.intro', { zone: Intl.DateTimeFormat().resolvedOptions().timeZone, now: fmt.time(new Date()) }) }), list);
  },
};
