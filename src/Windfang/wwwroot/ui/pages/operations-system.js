// SPDX-License-Identifier: MIT
// Angaben zum Server: Version, Laufzeit, Datenbank, Knoten, Speicherplatz.

import { t, api, fmt, has, pageHeader, card, kv, table, button, copyText, toast, stat, h, ago, isAbort, notice, replace, confirmDangerous, store, live } from '../kit.js';
/** Fehlt der richtige Tresor: was los ist, was zu tun ist, und für Administratoren der Weg, ihn aufzugeben. Sonst leer. */
async function vaultCard(ctx) {
  const box = h('div', { class: 'card-ahead' });
  async function load(background = false) {
    const v = await api.get('/vault/folder', { signal: ctx.signal, background });
    if (v.state === 'ready') { box.hidden = true; replace(box); return; }
    const giveUp = button({ label: 'vault.lost.giveUp', icon: 'alert', kind: 'danger', onClick: async () => {
      const name = v.folder.split(/[\\/]/).filter(Boolean).pop() || v.folder;
      if (!await confirmDangerous({ title: t('vault.lost.giveUpTitle'), text: t('vault.lost.giveUpText', { missing: v.missing, folder: v.folder }), typeToConfirm: name, confirmLabel: 'vault.lost.giveUpConfirm' })) return;
      try { await api.post('/vault/give-up', {}); toast(t('vault.lost.done'), 'success'); } catch (e) { toast(e); }
      await load();
    } });
    box.hidden = false;
    replace(box, card({ title: t('vault.lost.title'), body: h('div', { class: 'stack' },
      notice('info', t('vault.lost.text')),
      kv([[t('vault.lost.state'), t('vault.lost.state.' + v.state)], [t('vault.lost.folder'), v.folder, { mono: true }], [t('vault.lost.contents'), fmt.integer(v.contents)], [t('vault.lost.missing'), fmt.integer(v.missing)]]),
      store.me.administrator ? h('div', { class: 'row' }, giveUp) : h('p', { class: 'muted' }, t('vault.lost.administrator'))) }));
  }
  await load();
  const again = () => load(true).catch(e => { if (!isAbort(e)) console.warn(e); });
  ctx.onDispose(live.on('notices', again));
  ctx.onDispose(live.onResync(again));
  return box;
}

export default {
  id: 'operations.system', route: '/verwaltung/system', nav: { section: 'operations', label: 'ui.nav.system', icon: 'monitor', order: 50, permission: 'operations.system' },
  async render(el, ctx) {
    const s = await api.get('/system', { signal: ctx.signal });
    const db = { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[s.database.kind] || s.database.kind;
    // zum Einfügen in eine Anfrage: nur technische Angaben, keine Namen
    const text = [`Windfang ${s.version} (${s.commit || '-'})`, s.runtime, `${s.os} ${s.architecture}`, `${db} ${s.database.version}`, ...s.database.schema.map(x => `${x.module} ${x.number}`)].join('\n');
    const copy = button({ label: 'operations.system.copy', icon: 'copy', onClick: () => copyText(text).then(() => toast(t('ui.common.copied'), 'success')).catch((e) => { if (!isAbort(e)) toast(e); }) });
    el.append(pageHeader({ title: t('ui.nav.system'), subtitle: 'Windfang ' + s.version, actions: [copy] }), await vaultCard(ctx),
      h('div', { class: 'stats' }, stat({ label: t('operations.system.database'), value: s.database.sizeBytes == null ? t('operations.system.measuring') : fmt.bytes(s.database.sizeBytes), sub: db + ' ' + s.database.version, icon: 'table' }),
        stat({ label: t('operations.system.content'), value: fmt.integer(s.content.objects), sub: fmt.bytes(s.content.bytes), icon: 'package' }),
        s.dataFolderFreeBytes != null ? stat({ label: t('operations.system.free'), value: fmt.bytes(s.dataFolderFreeBytes), sub: t('operations.system.dataFolder'), icon: 'folder', tone: s.dataFolderFreeBytes < 1e9 ? 'warning' : undefined }) : null,
        stat({ label: t('operations.system.running'), value: ago(s.startedAt), sub: fmt.dateTime(s.startedAt), icon: 'clock' })),
      h('div', { class: 'grid-2' },
        card({ title: t('operations.system.program'), body: kv([[t('operations.system.version'), s.version], [t('operations.system.commit'), s.commit, { mono: true }], [t('operations.system.runtime'), s.runtime], [t('operations.system.os'), s.os], [t('operations.system.architecture'), s.architecture], [t('audit.column.node'), s.node]]) }),
        card({ title: t('operations.system.schema'), body: kv(s.database.schema.map(x => [x.module === 'data' ? t('operations.system.basics') : has('audit.area.' + x.module) ? t('audit.area.' + x.module) : x.module, fmt.integer(x.number)])) })),
      card({ title: t('operations.system.nodes'), body: table({
        rows: s.nodes, filter: false, label: t('operations.system.nodes'),
        columns: [{ key: 'id', label: 'audit.column.node', minWidth: 160 }, { key: 'version', label: 'operations.system.version', width: 120 }, { key: 'startedAt', label: 'operations.system.started', width: 160, format: 'dateTime' }, { key: 'seenAt', label: 'operations.system.seen', width: 160, render: (n) => ago(n.seenAt) }],
      }) }));
  },
};
