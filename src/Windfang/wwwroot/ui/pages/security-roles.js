// SPDX-License-Identifier: MIT
// Rollen: Liste, Anlegen und Kopieren, Rechte, Mitglieder.

import { t, h, replace, api, seg, can, live, dataList, pageHeader, breadcrumb, card, kv, form, saveBar, tabs, dialog, prompt, confirm, toast, notice, chip, accountStatus, roleAbout, roleName, registerSearch, isAbort, permissionMatrix, sameValue, keepFocus } from '../kit.js';
import { membersCard } from './security-members.js';
import { checked, throwRest } from './security-users.js';
import { rightName } from './security-route-rights.js';

const path = (id) => '#/benutzer/rollen/' + seg(id);

registerSearch({
  id: 'roles', order: 84, label: 'ui.nav.roles', icon: 'role', permission: ['users.view', 'roles.manage'],
  search: async (q, signal) => (await api.get('/roles', { query: { q, limit: 5 }, signal, background: true })).items.map(r => ({ title: roleName(r), sub: roleAbout(r), href: path(r.id) })),
});

const fields = () => [
  { name: 'name', type: 'text', label: 'security.field.name', maxLength: 200 },
  { name: 'description', type: 'textarea', label: 'security.field.description', maxLength: 1000, optional: true, rows: 2 },
];

async function createRole(ctx) {
  const f = form({ fields: fields() });
  const r = await dialog({
    title: t('security.role.create'), icon: 'role', body: h('div', { class: 'stack' }, f, h('p', { class: 'muted small' }, t('security.role.createHelp'))),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/roles', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (r) { toast(t('security.role.created', { name: r.name }), 'success'); ctx.navigate(path(r.id)); }
}

async function duplicate(ctx, role) {
  const name = await prompt({ title: t('security.role.duplicate'), label: 'security.field.name', value: t('security.role.copyName', { name: roleName(role) }), confirmLabel: 'security.role.duplicate' });
  if (!name) return;
  try { const r = await api.post('/roles/' + seg(role.id) + '/duplicate', { name }); toast(t('security.role.created', { name: r.name }), 'success'); ctx.navigate(path(r.id)); } catch (e) { toast(e.fields?.name ? t(e.fields.name[0].key, e.fields.name[0].args) : e, 'error'); }
}

/** Rechte in der Verwaltung und an Strecken sind zweierlei: Ein Absender hat keine allgemeinen, darf aber an seinen Strecken abgeben. */
const rightsText = (r) => [r.permissionCount ? t('security.role.rightsGeneral', { count: r.permissionCount }) : null, r.routeCount ? t('security.role.rightsRoutes', { count: r.routeCount }) : null].filter(Boolean).join(' · ') || t('security.role.rightsNone');

const list = {
  id: 'security.roles', route: '/benutzer/rollen', nav: { section: 'users', label: 'ui.nav.roles', icon: 'role', order: 30, permission: ['users.view', 'roles.manage'] },
  render(el, ctx) {
    const manage = can('roles.manage');
    const bulk = (action) => (ids) => api.post('/roles/bulk', { action, ids });
    const roles = dataList({
      id: 'roles', ctx, path: '/roles', live: 'users', sort: 'name', name: roleName, href: (r) => path(r.id), label: t('ui.nav.roles'),
      columns: [
        { key: 'name', label: 'security.field.name', primary: true, sort: true, minWidth: 200, render: (r) => h('span', { class: 'row' }, roleName(r), r.elevated ? chip(t('ui.rights.elevated'), { tone: 'warning', icon: 'shield', title: t('ui.rights.elevatedHelp') }) : null) },
        { key: 'description', label: 'security.field.description', width: 360, hideBelow: 800, wrap: true, render: roleAbout, under: roleAbout },
        { key: 'status', label: 'security.field.status', sort: true, width: 130, hideBelow: 500, render: (r) => accountStatus(r.status), under: (r) => accountStatus(r.status) },
        { key: 'memberCount', label: 'security.members', align: 'end', format: 'integer', width: 110, hideBelow: 500, under: (r) => t('security.memberCount', { count: r.memberCount }) },
        { key: 'permissionCount', label: 'ui.rights.title', width: 230, hideBelow: 700, render: rightsText },
        { key: 'builtIn', label: 'security.role.kind', width: 130, hideBelow: 1000, render: (r) => t(r.builtIn ? 'security.role.builtIn' : 'security.role.own') },
        { key: 'createdAt', label: 'security.field.created', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [{ name: 'status', type: 'select', label: 'security.field.status', pinned: true, options: ['active', 'disabled'].map(x => ({ value: x, label: 'security.status.' + x })) }],
      rowActions: manage ? (r) => [{ label: 'security.role.duplicate', icon: 'copy', onClick: () => duplicate(ctx, r) }] : undefined,
      bulk: manage ? [
        { id: 'enable', label: 'security.enable', icon: 'check', run: bulk('enable') }, { id: 'disable', label: 'security.disable', icon: 'block', run: bulk('disable') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: (rows) => ({ title: t('security.role.delete'), text: t('security.role.deleteText', { count: rows.length }), confirmLabel: 'ui.common.delete' }), run: bulk('delete') },
      ] : [],
    });
    ctx.onQuery(roles.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.roles'), subtitle: t('security.role.intro'), actions: [manage && { label: 'security.role.create', icon: 'plus', kind: 'primary', onClick: () => createRole(ctx) }] }), roles);
  },
};

const detail = {
  id: 'security.role', parent: 'security.roles', route: '/benutzer/rollen/:id', permission: ['users.view', 'roles.manage'],
  async render(el, ctx) {
    const url = '/roles/' + seg(ctx.params.id);
    const manage = can('roles.manage');
    let [role, catalog] = await Promise.all([api.get(url, { signal: ctx.signal }), api.get('/permissions', { signal: ctx.signal })]);
    const editable = manage && role.editable;
    ctx.title(roleName(role));
    const shown = (r) => ({ name: roleName(r), description: roleAbout(r) });
    const f = form({ values: shown(role), fields: fields(), disabled: !editable, onChange: () => bar.update() });
    const matrix = permissionMatrix({ catalog, value: role.permissions, disabled: !editable, onChange: () => bar.update() });
    const changes = () => ({
      ...f.changes(),
      ...(sameValue([...matrix.getValue()].sort(), [...role.permissions].sort()) ? {} : { permissions: matrix.getValue() }),
    });
    const fill = () => { f.markSaved(shown(role)); matrix.setValue(role.permissions); };
    /** Überträgt die eigenen, noch nicht gespeicherten Änderungen auf einen neueren Stand. */
    const rebase = (was) => { f.rebase(shown(role)); matrix.rebase(was.permissions, role.permissions); };
    const reveal = () => { if (panels.profile.hidden) { tabBar.select('profile'); ctx.setQuery({ tab: null }); show('profile'); } };
    const bar = saveBar({
      ctx, isDirty: () => editable && (f.isDirty() || Object.keys(changes()).length > 0), onReset: fill, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, reveal)) return;
        const [sent, text] = [changes(), f.raw()];
        try {
          const next = await api.patch(url, sent, { version: role.version });
          // Grundlage der eigenen Änderungen ist ab jetzt, was abgeschickt wurde.
          f.settle(text);
          role = { ...role, ...sent };
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        } catch (e) { throwRest(f, e, reveal); }
      },
    });
    const head = h('div');
    const taken = (r) => { role = { ...role, members: r.members, version: r.version }; draw(); return r.members; };
    const members = membersCard({
      members: role.members, kind: null, editable: manage, removeText: (name) => t('security.role.removeText', { name, role: roleName(role) }),
      add: async (people) => taken(await api.post(url + '/members', { members: people.map(p => ({ kind: p.kind, id: p.id })) })), remove: async (m) => taken(await api.del(url + '/members/' + seg(m.kind) + '/' + seg(m.id))),
    });
    const routes = h('div');
    const panels = { profile: card({ body: f }), rights: h('div', { class: 'stack' }, routes, card({ title: t('security.role.general'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('security.role.generalText')), matrix) })), members };
    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(r, keep = false) {
      const was = role;
      role = r;
      if (keep) rebase(was); else fill();
      members.update(r.members);
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      replace(routes, card({ title: t('security.routeRight.title'), body: role.routes.length ? kv(role.routes.map(r => [h('a', { href: '#/strecken/' + seg(r.routeId) }, r.name), r.rights.map(rightName).join(', ')])) : h('p', { class: 'muted' }, t('security.role.noRoutes')) }));
      const off = role.status === 'disabled';
      replace(head, breadcrumb([{ text: t('ui.nav.roles'), href: ctx.listHref('/benutzer/rollen') }, { text: roleName(role) }]),
        pageHeader({ title: roleName(role), icon: 'role', subtitle: h('span', { class: 'row' }, accountStatus(role.status), t(role.builtIn ? 'security.role.builtIn' : 'security.role.own') + ' · ' + t('security.memberCount', { count: role.members.length })), actions: manage ? [
          { label: 'security.role.duplicate', icon: 'copy', focus: 'duplicate', onClick: () => duplicate(ctx, role) },
          role.editable ? { label: off ? 'security.enable' : 'security.disable', icon: off ? 'check' : 'block', focus: 'status', onClick: () => setStatus(off ? 'active' : 'disabled') } : null,
          role.builtIn ? null : { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] : [] }),
        role.editable ? null : notice('info', t('security.role.fixed')));
    }
    async function setStatus(status) {
      if (status === 'disabled' && !await confirm({ title: t('security.disable'), text: t('security.role.disableText', { name: roleName(role) }), confirmLabel: 'security.disable' })) return;
      try { const r = await api.patch(url, { status }, { version: role.version }); role = { ...role, status: r.status, version: r.version }; draw(); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('security.role.delete'), text: t('security.role.deleteNamed', { name: roleName(role), count: role.members.length }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: role.version }); ctx.guard(() => false); toast(t('security.role.deleted', { name: roleName(role) }), 'success'); ctx.navigate(ctx.listHref('/benutzer/rollen')); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      try {
        const r = await api.get(url, { signal: ctx.signal, background: true });
        if (r.version !== role.version) { if (bar.isDirty()) bar.outdated(); else apply(r); }
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('users', (d) => { if (d?.type === 'role' && d.id === role.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    const show = (id) => { for (const [k, p] of Object.entries(panels)) p.hidden = k !== id; };
    const items = [{ id: 'profile', label: 'security.user.profile', icon: 'role' }, { id: 'rights', label: 'ui.rights.title', icon: 'shield' }, { id: 'members', label: 'security.members', icon: 'users' }];
    const start = items.some(i => i.id === ctx.query.tab) ? ctx.query.tab : 'profile';
    const tabBar = tabs({ items, active: start, label: roleName(role), onChange: (id) => { ctx.setQuery({ tab: id === 'profile' ? null : id }); show(id); } });
    draw();
    bar.update();
    el.append(head, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

export default [list, detail];
