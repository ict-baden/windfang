// SPDX-License-Identifier: MIT
// API-Zugänge: Liste, Anlegen, Angaben, Schlüssel. Ein neuer Schlüssel ist nur einmal zu sehen.

import { t, h, replace, api, seg, live, dataList, pageHeader, breadcrumb, card, kv, form, saveBar, dialog, confirm, toast, notice, accountStatus, roleOptions, roleChips, roleName, ago, fmt, chip, table, copyButton, registerSearch, isAbort, sideName, sideOptions, statusDot, keepFocus } from '../kit.js';
import { created, throwRest } from './security-users.js';

const path = (id) => '#/benutzer/api-zugaenge/' + seg(id);
const everyRole = (signal) => api.all('/roles', { query: { sort: 'name' }, signal });

registerSearch({
  id: 'apiClients', order: 86, label: 'ui.nav.apiClients', icon: 'key', permission: 'apiClients.manage',
  search: async (q, signal) => (await api.get('/api-clients', { query: { q, limit: 5 }, signal, background: true })).items.map(c => ({ title: c.name, sub: c.description, href: path(c.id) })),
});

/** nameOf: Name einer schon vergebenen Rolle, die nicht in roles steht. fixed: Die Seite steht nach dem Anlegen fest. */
const fields = (roles, nameOf, fixed = false) => [
  { name: 'name', type: 'text', label: 'security.field.name', maxLength: 200 },
  { name: 'contact', type: 'text', label: 'security.apiClient.contact', maxLength: 200, optional: true, help: 'security.apiClient.contactHelp' },
  { name: 'side', type: 'radio', label: 'security.side', wide: true, help: 'security.apiClient.sideHelp', options: sideOptions(), locked: fixed, lockedHint: 'security.sideFixed' },
  { name: 'description', type: 'textarea', label: 'security.field.description', maxLength: 1000, optional: true, rows: 2, wide: true },
  { name: 'roleIds', type: 'multi', label: 'security.roles', optional: true, hideOptional: true, scroll: true, wide: true, help: 'security.apiClient.rolesHelp', options: roleOptions(roles), textOf: nameOf },
  { name: 'allowedNetworks', type: 'chips', label: 'security.apiClient.networks', example: '10.0.0.0/8', optional: true, wide: true, help: 'security.apiClient.networksHelp' },
  { name: 'requestsPerMinute', type: 'int', label: 'security.apiClient.limit', min: 0, max: 100_000, default: 600, help: 'security.apiClient.limitHelp' },
  { name: 'expiresAt', type: 'datetime', label: 'security.apiClient.expires', optional: true },
];
const values = (c) => ({ name: c.name, side: c.side, contact: c.contact, description: c.description, roleIds: c.roles.map(r => r.id), allowedNetworks: c.allowedNetworks, requestsPerMinute: c.requestsPerMinute, expiresAt: c.expiresAt });
const status = (c) => (c.expired ? statusDot('critical', t('security.apiClient.expired')) : accountStatus(c.status));

/** Zeigt den neuen Schlüssel, bis man ihn bestätigt gesehen hat. */
function showKey(name, key) {
  return dialog({
    title: t('security.apiClient.newKey', { name }), icon: 'key', dismissable: false, isDirty: () => true,
    body: h('div', { class: 'stack' }, notice('warning', t('security.apiClient.keyOnce')), h('div', { class: 'secret-box' }, h('code', { class: 'mono', dataset: { secret: 'key' } }, key), copyButton(key)),
      h('p', { class: 'muted small' }, t('security.apiClient.keyUse')), h('pre', { class: 'code-block' }, 'Authorization: Bearer ' + key.slice(0, 8) + '…')),
    actions: [{ label: 'security.apiClient.keySaved', kind: 'primary', submit: true, value: true }],
  }).closed;
}

async function createClient(ctx) {
  try {
    const f = form({ columns: 2, fields: fields(await everyRole()) });
    const r = await dialog({
      title: t('security.apiClient.create'), icon: 'key', size: 'wide', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post('/api-clients', v.values); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (!r) return;
    await showKey(r.client.name, r.key);
    ctx.navigate(path(r.client.id));
  } catch (e) { toast(e); }
}

const list = {
  id: 'security.apiClients', route: '/benutzer/api-zugaenge', nav: { section: 'users', label: 'ui.nav.apiClients', icon: 'key', order: 50, permission: 'apiClients.manage' },
  render(el, ctx) {
    const bulk = (action) => (ids) => api.post('/api-clients/bulk', { action, ids });
    const clients = dataList({
      id: 'apiClients', ctx, path: '/api-clients', live: 'apiClients', sort: 'name', href: (c) => path(c.id), label: t('ui.nav.apiClients'),
      columns: [
        { key: 'name', label: 'security.field.name', primary: true, sort: true, minWidth: 180 },
        { key: 'description', label: 'security.field.description', width: 240, hideBelow: 1200 },
        { key: 'status', label: 'security.field.status', sort: true, width: 130, hideBelow: 500, render: status, under: status },
        { key: 'side', label: 'security.side', sort: true, width: 140, hideBelow: 700, render: (c) => sideName(c.side) },
        { key: 'roles', label: 'security.roles', width: 200, hideBelow: 800, render: (c) => (c.roles.length ? roleChips(c.roles, 2) : null) },
        { key: 'lastUsedAt', label: 'security.apiClient.lastUsed', sort: true, sortDesc: true, width: 150, hideBelow: 550, render: (c) => ago(c.lastUsedAt, t('security.never')) },
        { key: 'expiresAt', label: 'security.apiClient.expires', sort: true, width: 150, format: 'dateTime', hideBelow: 1000 },
        { key: 'contact', label: 'security.apiClient.contact', hidden: true, width: 180 },
        { key: 'createdAt', label: 'security.field.created', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [{ name: 'status', type: 'select', label: 'security.field.status', pinned: true, options: ['active', 'disabled'].map(x => ({ value: x, label: 'security.status.' + x })) }, { name: 'side', type: 'select', label: 'security.side', options: sideOptions() }],
      empty: { icon: 'key', title: t('security.apiClient.empty'), text: t('security.apiClient.intro'), actions: [{ label: 'security.apiClient.create', icon: 'plus', kind: 'primary', onClick: () => createClient(ctx) }] },
      bulk: [
        { id: 'enable', label: 'security.enable', icon: 'check', run: bulk('enable') }, { id: 'disable', label: 'security.disable', icon: 'block', run: bulk('disable') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, confirm: (rows) => ({ title: t('security.apiClient.delete'), text: t('security.apiClient.deleteText', { count: rows.length }), confirmLabel: 'ui.common.delete' }), run: bulk('delete') },
      ],
    });
    ctx.onQuery(clients.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.apiClients'), subtitle: t('security.apiClient.intro'), actions: [{ label: 'security.apiClient.create', icon: 'plus', kind: 'primary', onClick: () => createClient(ctx) }] }), clients);
  },
};

const detail = {
  id: 'security.apiClient', parent: 'security.apiClients', route: '/benutzer/api-zugaenge/:id', permission: 'apiClients.manage', narrow: true,
  async render(el, ctx) {
    const url = '/api-clients/' + seg(ctx.params.id);
    let [client, roles] = await Promise.all([api.get(url, { signal: ctx.signal }), everyRole(ctx.signal)]);
    ctx.title(client.name);
    const nameOf = (id) => roleName(client.roles.find(r => r.id === id)) || id;
    const f = form({ columns: 2, values: values(client), fields: fields(roles, nameOf, true), onChange: () => bar.update() });
    const bar = saveBar({
      ctx, isDirty: f.isDirty, onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!f.getValues().ok) return;
        const sent = f.raw();
        try { const next = await api.patch(url, f.changes(), { version: client.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e); }
      },
    });
    const head = h('div');
    const keys = table({
      label: t('security.apiClient.keys'), filter: false, rows: client.keys, empty: { icon: 'key', title: t('security.apiClient.noKeys') },
      columns: [
        { key: 'prefix', label: 'security.apiClient.key', mono: true, width: 140, render: (k) => k.prefix + '…' },
        { key: 'createdAt', label: 'security.field.created', format: 'dateTime', width: 150 },
        { key: 'lastUsedAt', label: 'security.apiClient.lastUsed', width: 150, render: (k) => ago(k.lastUsedAt, t('security.never')) },
        { key: 'expiresAt', label: 'security.apiClient.expires', width: 180, render: (k) => (k.expiresAt ? h('span', { class: 'row' }, fmt.dateTimeShort(k.expiresAt), new Date(k.expiresAt) < new Date() ? chip(t('security.apiClient.expired'), { tone: 'critical' }) : null) : t('security.never')) },
      ],
      rowActions: [{ id: 'delete', label: 'security.apiClient.deleteKey', icon: 'trash', danger: true, onClick: async (k) => {
        if (!await confirm({ title: t('security.apiClient.deleteKey'), text: t('security.apiClient.deleteKeyText', { key: k.prefix }), confirmLabel: 'ui.common.delete', danger: true })) return;
        try { quiet(await api.del(url + '/keys/' + seg(k.id))); } catch (e) { toast(e); }
      } }],
    });
    /** Übernimmt einen Stand, ohne offene Eingaben zu überschreiben. */
    function quiet(c) { if (f.isDirty()) { client = c; keys.update(c.keys); draw(); } else apply(c); }
    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(c, keep = false) {
      client = c;
      if (keep) f.rebase(values(c)); else f.markSaved(values(c));
      keys.update(c.keys);
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      const off = client.status === 'disabled';
      replace(head, breadcrumb([{ text: t('ui.nav.apiClients'), href: ctx.listHref('/benutzer/api-zugaenge') }, { text: client.name }]),
        pageHeader({ title: client.name, icon: 'key', subtitle: h('span', { class: 'row' }, status(client), sideName(client.side), client.lastUsedAt ? h('span', {}, t('security.apiClient.lastUsed'), ': ', ago(client.lastUsedAt), client.lastUsedAddress ? ' · ' + client.lastUsedAddress : '') : t('security.apiClient.neverUsed')), actions: [
          { label: off ? 'security.enable' : 'security.disable', icon: off ? 'check' : 'block', focus: 'status', onClick: () => setStatus(off ? 'active' : 'disabled') }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] }),
        client.expired ? notice('warning', t('security.apiClient.expiredText')) : null);
    }
    async function setStatus(s) {
      if (s === 'disabled' && !await confirm({ title: t('security.disable'), text: t('security.apiClient.disableText', { name: client.name }), confirmLabel: 'security.disable' })) return;
      try { quiet(await api.patch(url, { status: s }, { version: client.version })); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('security.apiClient.delete'), text: t('security.apiClient.deleteNamed', { name: client.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: client.version }); ctx.guard(() => false); toast(t('security.apiClient.deleted', { name: client.name }), 'success'); ctx.navigate(ctx.listHref('/benutzer/api-zugaenge')); } catch (e) { toast(e); }
    }
    async function renew() {
      const g = form({ fields: [{ name: 'graceHours', type: 'int', label: 'security.apiClient.grace', min: 0, max: 720, default: 24, unit: t('common.unit.hours'), help: 'security.apiClient.graceHelp', width: 'short' }] });
      const r = await dialog({
        title: t('security.apiClient.renew'), icon: 'key', body: g,
        actions: [{ label: 'ui.common.cancel', value: null }, { label: 'security.apiClient.renew', kind: 'primary', submit: true, onClick: async () => {
          const v = g.getValues();
          if (!v.ok) return false;
          try { return await api.post(url + '/keys', v.values); } catch (e) { return throwRest(g, e); }
        } }],
      }).closed;
      if (!r) return;
      quiet(r.client);
      await showKey(r.client.name, r.key);
    }
    const refresh = async () => {
      try {
        const c = await api.get(url, { signal: ctx.signal, background: true });
        if (c.version !== client.version) { if (f.isDirty()) bar.outdated(); else apply(c); }
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('apiClients', (d) => { if (d?.id === client.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    draw();
    bar.update();
    el.append(head, card({ body: [f, bar] }), card({ title: t('security.apiClient.keys'), actions: [{ label: 'security.apiClient.renew', icon: 'refresh', onClick: renew }], body: keys }),
      card({ body: kv([[t('security.field.created'), created(client.createdAt, client.createdBy)]]) }));
  },
};

export default [list, detail];
