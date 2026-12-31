// SPDX-License-Identifier: MIT
// Sendungen: die Liste mit Filtern. Die Einzelansicht steht in shipments-detail.js.

import { ago, dataList, fmt, h, pageHeader, person, registerSearch, t } from '../kit.js';
import { store } from '../store.js';
import { seg } from '../util.js';
import detail from './shipments-detail.js';
import { listShipments, loadRoutes } from './shipments-data.js';
import { STATES, amountText, directionOf, stateLook, stateName } from './shipments-words.js';
import { windfangStrip } from './windfang-scene.js';

const RIGHTS = ['send', 'approve', 'inspect', 'collect', 'view', 'emergency'];

/** Zustand mit Streifen: Tür, Paket, Tür. Der Text steht immer daneben. */
export function stateCell(s) {
  return h('span', { class: 'shp-state tone-' + (stateLook(s.state).tone || 'none') }, windfangStrip({ state: s.state, direction: directionOf(s), progress: s.state === 'draft' ? 0.4 : 1 }), h('span', { class: 'shp-state-name' }, stateName(s.state)));
}

registerSearch({
  id: 'shipments', label: 'ui.nav.shipments', icon: 'package', right: RIGHTS,
  search: async (q, signal) => (await listShipments({ q, limit: 8 }, signal)).items.map(s => ({ title: `${s.number} · ${s.subject}`, sub: stateName(s.state), href: '#/sendungen/' + seg(s.id), icon: 'package' })),
});

const list = {
  id: 'shipments', route: '/sendungen', sides: ['office', 'plant', 'management'], right: RIGHTS,
  nav: { section: 'shipments', label: 'ui.nav.shipments', icon: 'package', order: 10 },
  async render(el, ctx) {
    // Die Verwaltung hat keine Strecken „für mich“; dort filtert die Suche
    const routes = store.info.side === 'management' ? [] : await loadRoutes({ signal: ctx.signal });
    el.append(pageHeader({ title: t('ui.nav.shipments'), subtitle: t('shipmentlist.about') }), dataList({
      id: 'shipments', ctx, live: 'shipments', sort: '-createdAt', search: 'shipmentlist.search', name: s => s.number, load: listShipments,
      href: s => '#/sendungen/' + seg(s.id), rowClass: s => 'shp-row is-' + s.state,
      columns: [
        { key: 'subject', label: 'shipmentlist.field.subject', primary: true, minWidth: 260, value: s => s.subject, render: s => s.subject },
        { key: 'state', label: 'shipmentlist.field.state', width: 236, render: stateCell, value: s => stateName(s.state), sort: true, hideBelow: 640, under: stateCell },
        { key: 'number', label: 'shipmentlist.field.number', width: 90, sort: true, value: s => s.number, hideBelow: 720, under: s => s.number },
        { key: 'route', label: 'shipmentlist.field.route', width: 190, value: s => s.routeName, hideBelow: 900, under: s => s.routeName },
        { key: 'sender', label: 'shipmentlist.field.sender', width: 170, value: s => s.sender.name, render: s => person(s.sender), hideBelow: 1120 },
        { key: 'files', label: 'shipmentlist.field.files', width: 150, value: s => amountText(s.fileCount, s.size), hideBelow: 1360 },
        { key: 'submittedAt', label: 'shipmentlist.field.submitted', width: 130, sort: true, value: s => (s.submittedAt ? fmt.dateTime(s.submittedAt) : ''), render: s => ago(s.submittedAt), hideBelow: 760, under: s => (s.submittedAt ? fmt.relative(s.submittedAt) : null) },
      ],
      filters: [
        { name: 'state', label: 'shipmentlist.field.state', type: 'multi', pinned: true, options: STATES.map(x => ({ value: x, label: 'shipmentlist.state.' + x })) },
        routes.length ? { name: 'route', label: 'shipmentlist.field.route', type: 'select', pinned: true, options: routes.map(r => ({ value: r.id, text: r.name })) } : null,
        { name: 'submitted', field: 'submittedAt', label: 'shipmentlist.field.submitted', type: 'period' },
      ].filter(Boolean),
      views: [
        { id: 'moving', label: 'shipmentlist.view.moving', query: { state: 'draft,checking,awaitingApproval,available' } },
        { id: 'trouble', label: 'shipmentlist.view.trouble', query: { state: 'held,rejected,declined' } },
      ],
      empty: { icon: 'package', title: t('shipmentlist.empty'), text: t('shipmentlist.empty.text') },
    }));
  },
};

export default [list, detail];
