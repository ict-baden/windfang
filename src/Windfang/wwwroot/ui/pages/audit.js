// SPDX-License-Identifier: MIT
// Systemverlauf: wer hat wann was geändert. Liste mit Filtern, Einzelheiten daneben, Prüfung der Kette, Export.

import { t, h, api, seg, can, has, fmt, dataList, pageHeader, split, kv, notice, toast, button, setBusy, person, statusDot, errorNotice, isAbort, replace, chip, sideName, sourceName, LANGUAGES } from '../kit.js';

const name = (prefix, value) => { const key = prefix + '.' + value; return has(key) ? t(key) : String(value ?? ''); };
const when = (e) => name('audit.action', e.action);
const targetText = (e) => (e.target ? [name('audit.target', e.target.type), targetName(e.target)].filter(Boolean).join(': ') : '');

/** Mitgelieferte Rollen stehen mit ihrem englischen Namen im Verlauf. */
const BUILT_IN_ROLES = ['Administrator', 'Sender', 'Approver', 'Inspector', 'Collector', 'Viewer'];
const role = (x) => (BUILT_IN_ROLES.includes(x) ? t('security.role.' + x.toLowerCase()) : String(x));

/** Einstellungen, Aufgaben und mitgelieferte Rollen stehen mit ihrem Schlüssel im Verlauf: Bezeichnung zeigen. */
function targetName(x) {
  if (x.type === 'role' && x.name) return role(x.name);
  const key = { settings: 'settings.', task: 'tasks.' }[x.type];
  return key && has(key + x.name) ? t(key + x.name) : x.name || x.id || '';
}
const result = (e) => statusDot(e.result === 'success' ? 'good' : 'critical', name('audit.result', e.result));

/** Wohin ein Ziel führt oder null. */
function targetHref(x) {
  if (!x?.id) return null;
  const to = { user: '#/benutzer/', group: '#/benutzer/gruppen/', role: '#/benutzer/rollen/', apiClient: '#/benutzer/api-zugaenge/' }[x.type];
  if (to) return can(x.type === 'apiClient' ? 'apiClients.manage' : 'users.view') ? to + seg(x.id) : null;
  if (x.type === 'route') return can('routes.view') ? '#/strecken/' + seg(x.id) : null;
  if (x.type === 'provider') return can('users.authentication') ? '#/benutzer/anmeldedienste/' + seg(x.id) : null;
  if (x.type === 'event') return can('operations.alertsView') ? '#/verwaltung/ereignisse/' + seg(x.id) : null;
  return x.type === 'settings' ? '#/verwaltung/einstellungen/' + seg(x.id) : null;
}

/** Werte, die im Verlauf als Kennung stehen, so zeigen, wie sie auch sonst auf der Oberfläche heißen. */
const VALUES = {
  permissions: (list) => list.map(x => name('security.permission', x)).join(', '),
  roles: (list) => list.map(role).join(', '),
  copiedFrom: role,
  role,
  side: sideName,
  sides: (list) => list.map(sideName).join(', '),
  routeRights: (list) => list.map(x => name('security.routeRight', x)).join(', '),
  status: (x) => name('security.status', x),
  reason: (x) => name('audit.reason', x),
  severity: (x) => name('operations.severity', x),
  theme: (x) => name('ui.theme', x),
  language: (x) => (LANGUAGES.includes(x) ? fmt.languageName(x) : x),
  defaultLanguage: (x) => (LANGUAGES.includes(x) ? fmt.languageName(x) : x),
  timeZone: (x) => x.replaceAll('_', ' '),
  source: sourceName,
  provider: sourceName,
  bytes: (x) => fmt.bytes(x),
  problem: (x) => t('audit.problem.' + x.kind, { number: x.number }),
  filters: (list) => list.map(x => name('audit.column', x.field) + ' ' + x.condition).join('; '),
};

/** Ein Wert aus dem Verlauf als Text. e: der Eintrag, zu dem er gehört. */
function valueText(e, field, v) {
  if (v == null || v === '' || (Array.isArray(v) && !v.length)) return h('span', { class: 'muted' }, '–');
  const setting = e.target?.type === 'settings' ? 'settings.' + e.target.id + '.' + field + '.' + v : null;
  if (setting && has(setting)) return t(setting);
  try { if (VALUES[field]) return VALUES[field](v); } catch { /* andere Form als erwartet, etwa aus einer älteren Fassung: zeigen, wie es ist */ }
  if (typeof v === 'boolean') return t(v ? 'ui.common.yes' : 'ui.common.no');
  if (typeof v === 'number') return fmt.number(v);
  if (typeof v === 'string') return /^\d{4}-\d\d-\d\dT[\d:.]+Z$/.test(v) ? fmt.dateTime(v) : v;
  if (Array.isArray(v) && v.every(x => typeof x !== 'object')) return v.join(', ');
  return h('code', { class: 'mono' }, JSON.stringify(v));
}

/** Bezeichnung eines Felds: eigenes Wort, bei Einstellungen das des Formulars, sonst der Name aus der API. */
function fieldName(e, field) {
  for (const key of ['audit.field.' + field, e.target?.type === 'settings' ? 'settings.' + e.target.id + '.' + field : null]) if (key && has(key)) return t(key);
  return field;
}

function details(e) {
  const href = targetHref(e.target);
  return h('div', { class: 'stack' },
    kv([
      [t('audit.column.result'), result(e)], [t('audit.column.at'), fmt.dateTime(e.at)],
      [t('audit.column.actor'), h('span', { class: 'row' }, person(e.actor), e.actor.apiClientId && e.actor.kind !== 'apiClient' ? chip(name('audit.actorKind', 'apiClient')) : null)], [t('audit.column.address'), e.actor.address, { mono: true }],
      e.target ? [t('audit.column.target'), href ? h('a', { href }, targetText(e)) : targetText(e)] : null, [t('audit.column.area'), name('audit.area', e.area)], [t('audit.column.node'), e.node],
    ], { skipEmpty: true }),
    e.changes?.length ? h('section', {}, h('h3', { class: 'section-label' }, t('audit.column.changes')), h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table changes' },
      h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t('audit.change.field')), h('th', { scope: 'col' }, t('audit.change.old')), h('th', { scope: 'col' }, t('audit.change.new')))),
      h('tbody', {}, e.changes.map(c => h('tr', {}, h('th', { scope: 'row' }, fieldName(e, c.field)), c.secret ? h('td', { colspan: '2', class: 'muted' }, t('audit.change.secret')) : [h('td', { class: 'wrap' }, valueText(e, c.field, c.old)), h('td', { class: 'wrap' }, valueText(e, c.field, c.new))])))))) : null,
    e.details && Object.keys(e.details).length ? h('section', {}, h('h3', { class: 'section-label' }, t('audit.column.details')), kv(Object.entries(e.details).map(([k, v]) => [fieldName(e, k), valueText(e, k, v)]))) : null,
    h('section', {}, h('h3', { class: 'section-label' }, t('audit.chain')), kv([[t('audit.column.number'), String(e.number)], [t('audit.hash'), h('span', { class: 'mono hash' }, e.hash)], [t('audit.previousHash'), e.previousHash ? h('span', { class: 'mono hash' }, e.previousHash) : null]])));
}

export default {
  id: 'audit', route: '/verwaltung/verlauf/:number?', nav: { section: 'operations', label: 'ui.nav.audit', icon: 'history', order: 10, permission: 'audit.view' },
  async render(el, ctx) {
    const facets = await api.get('/audit/facets', { signal: ctx.signal });
    const options = (list, prefix) => list.map(x => ({ value: x, text: name(prefix, x) })).sort((a, b) => a.text.localeCompare(b.text));
    const outcome = h('div', { 'aria-live': 'polite' });
    const list = dataList({
      id: 'audit', ctx, path: '/audit', sort: '-number', live: 'audit', key: (e) => String(e.number), name: (e) => String(e.number), label: t('ui.nav.audit'), search: 'audit.search',
      exportPath: can('audit.export') ? '/audit/export' : undefined, exportFormats: ['csv', 'jsonl'], onOpen: (e) => open(e.number),
      columns: [
        { key: 'at', label: 'audit.column.at', primary: true, width: 165, format: 'dateTimeSeconds' },
        { key: 'action', label: 'audit.column.action', minWidth: 170, render: when },
        { key: 'target', label: 'audit.column.target', minWidth: 170, render: targetText, hideBelow: 700 },
        { key: 'actor', label: 'audit.column.actor', width: 180, render: (e) => person({ ...e.actor, name: e.actor.name || name('audit.actorKind', e.actor.kind) }) },
        { key: 'result', label: 'audit.column.result', width: 140, hideBelow: 900, render: result },
        { key: 'area', label: 'audit.column.area', width: 130, hidden: true, render: (e) => name('audit.area', e.area) },
        { key: 'address', label: 'audit.column.address', width: 140, mono: true, hideBelow: 1200, value: (e) => e.actor.address },
        { key: 'number', label: 'audit.column.number', width: 90, align: 'end', format: 'integer', sort: true, sortDesc: true, hidden: true },
        { key: 'node', label: 'audit.column.node', width: 140, hidden: true },
      ],
      filters: [
        { name: 'at', type: 'period', label: 'audit.column.at', pinned: true },
        { name: 'action', type: 'multi', label: 'audit.column.action', pinned: true, options: options(facets.actions, 'audit.action') },
        { name: 'actor', type: 'person', label: 'audit.column.actor', pinned: true },
        { name: 'result', type: 'select', label: 'audit.column.result', options: ['success', 'failure'].map(x => ({ value: x, label: 'audit.result.' + x })) },
        { name: 'area', type: 'multi', label: 'audit.column.area', options: options(facets.areas, 'audit.area') },
        { name: 'targetType', type: 'multi', label: 'audit.column.targetType', options: options(facets.targetTypes, 'audit.target') },
        { name: 'target', type: 'person', label: 'audit.column.target' },
        { name: 'actorKind', type: 'multi', label: 'audit.column.actorKind', options: ['user', 'apiClient', 'system', 'anonymous'].map(x => ({ value: x, label: 'audit.actorKind.' + x })) },
        { name: 'address', type: 'text', label: 'audit.column.address' },
      ],
      views: [{ id: 'failed', label: 'audit.viewFailed', query: { result: 'failure' } }, { id: 'signins', label: 'audit.viewSignIns', query: { action: 'session.created,session.failed,session.denied', at: 'last7d' } }, { id: 'rights', label: 'audit.viewRights', query: { targetType: 'role,group,user,route' } }],
    });
    const view = split(list, { onClose: () => list.setActive(null) });
    async function open(number) {
      list.setActive(String(number));
      try { const e = await api.get('/audit/' + seg(number), { signal: ctx.signal }); view.show({ title: when(e), body: details(e) }); } catch (e) { if (!isAbort(e)) view.show({ title: String(number), body: errorNotice(e) }); }
    }
    const verify = button({ label: 'audit.verify', icon: 'shield', onClick: async () => {
      setBusy(verify, true);
      try {
        const r = await api.post('/audit/verify');
        replace(outcome, r.ok ? notice('success', t('audit.verified', { count: r.checked })) : notice('error', t('audit.problem.' + r.problem.kind, { number: r.problem.number })));
      } catch (e) { toast(e); } finally { setBusy(verify, false); }
    } });
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.audit'), subtitle: t('audit.intro'), actions: [verify] }), outcome, view);
    if (ctx.params.number) open(ctx.params.number);
  },
};
