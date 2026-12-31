// SPDX-License-Identifier: MIT
// Sicherung der Datenbank: Zeitplan, Dateien auf dem Server, sofort sichern.

import { t, h, replace, api, button, card, live, fmt, isAbort, kv, notice, pageHeader, table, toast } from '../kit.js';

/** Sicherungen: Zeitplan, Dateien auf dem Server, sofort sichern. */
async function backupCard(ctx) {
  const body = h('div', { class: 'stack' });
  const now = button({ label: 'operations.backup.now', icon: 'download', onClick: async () => {
    try { await api.post('/operations/backups', {}); await load(); } catch (e) { toast(e); }
  } });
  async function load(background = false) {
    const o = await api.get('/operations/backups', { signal: ctx.signal, background });
    now.hidden = !o.supported;
    if (!o.supported) { replace(body, notice('info', t('operations.backup.postgres'))); return; }
    now.disabled = o.pending;
    replace(body,
      h('p', { class: 'muted' }, t('operations.backup.intro')),
      o.error ? notice('error', t('operations.backup.failed', { message: o.error })) : null,
      o.pending ? notice('info', t('operations.backup.pending')) : null,
      kv([
        { label: t('operations.backup.schedule'), value: h('span', { class: 'row' }, o.enabled ? t('operations.backup.daily', { time: String(o.hour).padStart(2, '0') + ':00', keep: o.keep }) : t('operations.backup.off'),
          h('a', { class: 'small', href: '#/verwaltung/einstellungen/operations.backup', 'aria-label': t('operations.backup.change', { name: t('settings.operations.backup') }) }, t('ui.common.edit'))) },
        { label: t('operations.backup.folder'), value: h('code', {}, o.folder) }]),
      table({
        label: t('operations.backup.title'), rows: o.items, key: (x) => x.name, filter: o.items.length > 10, maxHeight: '360px', sort: { key: 'createdAt', dir: 'desc' }, empty: { icon: 'save', title: t('operations.backup.none'), text: t('operations.backup.noneText') },
        columns: [
          { key: 'name', label: 'operations.backup.name', minWidth: 150, wrap: true, value: (x) => x.name },
          { key: 'kind', label: 'operations.backup.kind', width: 200, value: (x) => t('operations.backup.kind.' + x.kind), hideBelow: 700 },
          { key: 'createdAt', label: 'operations.backup.at', width: 170, value: (x) => x.createdAt, render: (x) => fmt.dateTime(x.createdAt), hideBelow: 520 },
          { key: 'bytes', label: 'operations.backup.size', width: 110, align: 'end', value: (x) => x.bytes, render: (x) => fmt.bytes(x.bytes) }],
      }),
      h('p', { class: 'muted small' }, t('operations.backup.elsewhere')));
  }
  await load();
  const again = () => load(true).catch(e => { if (!isAbort(e)) console.warn(e); });
  ctx.onDispose(live.on('backups', again));
  ctx.onDispose(live.onResync(again));
  return card({ title: t('operations.backup.title'), actions: [now], body });
}

export default {
  id: 'operations.backup', route: '/verwaltung/sicherung', nav: { section: 'operations', label: 'ui.nav.backup', icon: 'save', order: 47, permission: 'operations.backup' },
  async render(el, ctx) {
    el.append(pageHeader({ title: t('ui.nav.backup') }), await backupCard(ctx));
  },
};
