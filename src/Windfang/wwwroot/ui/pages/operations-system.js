// SPDX-License-Identifier: MIT
// Angaben zum Server: Version, Laufzeit, Datenbank, Knoten, Speicherplatz.

import { t, api, fmt, has, pageHeader, card, kv, table, button, copyText, toast, stat, h, ago, isAbort } from '../kit.js';
export default {
  id: 'operations.system', route: '/verwaltung/system', nav: { section: 'operations', label: 'ui.nav.system', icon: 'monitor', order: 50, permission: 'operations.system' },
  async render(el, ctx) {
    const s = await api.get('/system', { signal: ctx.signal });
    const db = { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[s.database.kind] || s.database.kind;
    // zum Einfügen in eine Anfrage: nur technische Angaben, keine Namen
    const text = [`Windfang ${s.version} (${s.commit || '-'})`, s.runtime, `${s.os} ${s.architecture}`, `${db} ${s.database.version}`, ...s.database.schema.map(x => `${x.module} ${x.number}`)].join('\n');
    const copy = button({ label: 'operations.system.copy', icon: 'copy', onClick: () => copyText(text).then(() => toast(t('ui.common.copied'), 'success')).catch((e) => { if (!isAbort(e)) toast(e); }) });
    el.append(pageHeader({ title: t('ui.nav.system'), subtitle: 'Windfang ' + s.version, actions: [copy] }),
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
