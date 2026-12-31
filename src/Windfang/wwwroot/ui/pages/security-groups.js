// SPDX-License-Identifier: MIT
// Gruppen: Liste, Anlegen, Angaben, Mitglieder.

import { t, h, replace, api, seg, can, live, dataList, pageHeader, breadcrumb, card, kv, form, saveBar, tabs, dialog, confirm, toast, accountStatus, roleOptions, roleChips, roleName, sourceName, fmt, registerSearch, isAbort, chipList, keepFocus } from '../kit.js';
import { membersCard } from './security-members.js';
import { checked, created, throwRest } from './security-users.js';

const path = (id) => '#/benutzer/gruppen/' + seg(id);
const everyRole = (signal) => api.all('/roles', { query: { sort: 'name' }, signal });

registerSearch({
  id: 'groups', order: 82, label: 'ui.nav.groups', icon: 'group', permission: 'users.view',
  search: async (q, signal) => (await api.get('/groups', { query: { q, limit: 5 }, signal, background: true })).items.map(g => ({ title: g.name, sub: g.description, href: path(g.id) })),
});

/** nameOf: Name einer schon vergebenen Rolle, die nicht in roles steht. */
const fields = (roles, foreign, nameOf) => [
  { name: 'name', type: 'text', label: 'security.field.name', maxLength: 200, locked: foreign, lockedHint: 'security.externalHint' },
  { name: 'email', type: 'email', label: 'security.field.email', maxLength: 254, optional: true, help: 'security.group.emailHelp' },
  { name: 'description', type: 'textarea', label: 'security.field.description', maxLength: 1000, optional: true, rows: 2, wide: true },
  { name: 'roleIds', type: 'multi', label: 'security.roles', help: 'security.group.rolesHelp', optional: true, hideOptional: true, scroll: true, wide: true, options: roleOptions(roles), textOf: nameOf },
];

async function createGroup(ctx) {
  try {
    const f = form({ columns: 2, fields: [...fields(await everyRole()), { name: 'members', type: 'people', kind: 'user', label: 'security.members', optional: true, wide: true }] });
    const r = await dialog({
      title: t('security.group.create'), icon: 'group', size: 'wide', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        const { members, ...rest } = v.values;
        try { return await api.post('/groups', { ...rest, memberIds: members.map(m => m.id) }); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (r) { toast(t('security.group.created', { name: r.name }), 'success'); ctx.navigate(path(r.id)); }
  } catch (e) { toast(e); }
}

const list = {
  id: 'security.groups', route: '/benutzer/gruppen', nav: { section: 'users', label: 'ui.nav.groups', icon: 'group', order: 20, permission: 'users.view' },
  render(el, ctx) {
    const manage = can('users.manage');
    const bulk = (action) => (ids) => api.post('/groups/bulk', { action, ids });
    const groups = dataList({
      id: 'groups', ctx, path: '/groups', live: 'users', sort: 'name', href: (g) => path(g.id), label: t('ui.nav.groups'),
      columns: [
        { key: 'name', label: 'security.field.name', primary: true, sort: true, minWidth: 200 },
        { key: 'description', label: 'security.field.description', width: 260, hideBelow: 1000 },
        { key: 'status', label: 'security.field.status', sort: true, width: 130, hideBelow: 500, render: (g) => accountStatus(g.status), under: (g) => accountStatus(g.status) },
        { key: 'memberCount', label: 'security.members', align: 'end', format: 'integer', width: 110, hideBelow: 500, under: (g) => t('security.memberCount', { count: g.memberCount }) },
        { key: 'roles', label: 'security.roles', width: 220, hideBelow: 800, render: (g) => (g.roles.length ? roleChips(g.roles, 2) : null) },
        { key: 'email', label: 'security.field.email', sort: true, hidden: true, width: 220 },
        { key: 'source', label: 'security.field.source', sort: true, hidden: true, width: 140, render: (g) => sourceName(g.source) },
        { key: 'createdAt', label: 'security.field.created', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [{ name: 'status', type: 'select', label: 'security.field.status', pinned: true, options: ['active', 'disabled'].map(x => ({ value: x, label: 'security.status.' + x })) }],
      empty: { icon: 'group', title: t('security.groupsEmpty'), text: t('security.group.intro'), actions: manage ? [{ label: 'security.group.create', icon: 'plus', onClick: () => createGroup(ctx) }] : [] },
      bulk: manage ? [
        { id: 'enable', label: 'security.enable', icon: 'check', run: bulk('enable') }, { id: 'disable', label: 'security.disable', icon: 'block', run: bulk('disable') },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: (rows) => ({ title: t('security.group.delete'), text: t('security.group.deleteText', { count: rows.length }), confirmLabel: 'ui.common.delete' }), run: bulk('delete') },
      ] : [],
    });
    ctx.onQuery(groups.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.groups'), subtitle: t('security.group.intro'), actions: [manage && { label: 'security.group.create', icon: 'plus', kind: 'primary', onClick: () => createGroup(ctx) }] }), groups);
  },
};

const detail = {
  id: 'security.group', parent: 'security.groups', route: '/benutzer/gruppen/:id', permission: 'users.view',
  async render(el, ctx) {
    const url = '/groups/' + seg(ctx.params.id);
    let [group, roles] = await Promise.all([api.get(url, { signal: ctx.signal }), everyRole(ctx.signal)]);
    const manage = can('users.manage');
    const foreign = group.source !== 'local';
    ctx.title(group.name);
    const values = (g) => ({ name: g.name, email: g.email, description: g.description, roleIds: g.roles.map(r => r.id) });
    const nameOf = (id) => roleName(group.roles.find(r => r.id === id)) || id;
    const f = form({ columns: 2, values: values(group), disabled: !manage, fields: fields(roles, foreign, nameOf), onChange: () => bar.update() });
    const reveal = () => { if (panels.profile.hidden) { tabBar.select('profile'); ctx.setQuery({ tab: null }); show('profile'); } };
    const bar = saveBar({
      ctx, isDirty: () => manage && f.isDirty(), onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, reveal)) return;
        const sent = f.raw();
        try { const next = await api.patch(url, f.changes(), { version: group.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e, reveal); }
      },
    });
    const head = h('div');
    const facts = h('div');
    const taken = (g) => { group = g; draw(); return g.members.map(m => ({ kind: 'user', ...m })); };
    const members = membersCard({
      members: group.members.map(m => ({ kind: 'user', ...m })), kind: 'user', editable: manage && !foreign, removeText: (name) => t('security.group.removeText', { name, group: group.name }),
      add: async (people) => taken(await api.post(url + '/members', { ids: people.map(p => p.id) })), remove: async (m) => taken(await api.del(url + '/members/' + seg(m.id))),
    });
    const panels = { profile: h('div', { class: 'stack' }, card({ body: f }), facts), members };
    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(g, keep = false) {
      group = g;
      if (keep) f.rebase(values(g)); else f.markSaved(values(g));
      if (!manage) f.setDisabled(true);
      members.update(g.members.map(m => ({ kind: 'user', ...m })));
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      const off = group.status === 'disabled';
      replace(head, breadcrumb([{ text: t('ui.nav.groups'), href: ctx.listHref('/benutzer/gruppen') }, { text: group.name }]),
        pageHeader({ title: group.name, subtitle: h('span', { class: 'row' }, accountStatus(group.status), t('security.memberCount', { count: group.members.length }), foreign ? chipList([sourceName(group.source)]) : null), icon: 'group', actions: manage ? [
          { label: off ? 'security.enable' : 'security.disable', icon: off ? 'check' : 'block', focus: 'status', onClick: () => setStatus(off ? 'active' : 'disabled') },
          { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }] : [] }));
      replace(facts, card({ body: kv([[t('security.field.source'), sourceName(group.source)], [t('security.field.created'), created(group.createdAt, group.createdBy)], [t('security.field.updated'), created(group.updatedAt, group.updatedBy)]], { skipEmpty: true }) }));
    }
    async function setStatus(status) {
      if (status === 'disabled' && !await confirm({ title: t('security.disable'), text: t('security.group.disableText', { name: group.name }), confirmLabel: 'security.disable' })) return;
      try { group = await api.patch(url, { status }, { version: group.version }); draw(); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('security.group.delete'), text: t('security.group.deleteNamed', { name: group.name, count: fmt.integer(group.members.length) }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: group.version }); ctx.guard(() => false); toast(t('security.group.deleted', { name: group.name }), 'success'); ctx.navigate(ctx.listHref('/benutzer/gruppen')); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      try {
        const g = await api.get(url, { signal: ctx.signal, background: true });
        if (g.version !== group.version) { if (f.isDirty()) bar.outdated(); else apply(g); }
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('users', (d) => { if (d?.type === 'group' && d.id === group.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
    const show = (id) => {
      for (const [k, p] of Object.entries(panels)) p.hidden = k !== id;
    };
    const start = panels[ctx.query.tab] ? ctx.query.tab : 'profile';
    const tabBar = tabs({ items: [{ id: 'profile', label: 'security.user.profile', icon: 'group' }, { id: 'members', label: 'security.members', icon: 'users' }], active: start, label: group.name, onChange: (id) => { ctx.setQuery({ tab: id === 'profile' ? null : id }); show(id); } });
    draw();
    bar.update();
    el.append(head, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

export default [list, detail];
