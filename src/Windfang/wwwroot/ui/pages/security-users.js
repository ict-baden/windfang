// SPDX-License-Identifier: MIT
// Benutzer: Liste, Anlegen, Angaben und Rollen, tatsächliche Rechte, Sitzungen.

import {
  t, h, replace, fmt, api, download, seg, can, store, live, LANGUAGES, dataList, pageHeader, breadcrumb, card, kv, form, saveBar, tabs, button, dialog, confirm, toast, notice, person, avatar,
  accountStatus, lockReason, roleOptions, roleChips, roleName, sourceName, ago, chipList, table, passwordRules, suggestPassword, accessView, loading, errorNotice, isAbort, sideName, sideOptions, copyButton, keepFocus, menu, registerSearch, registerCommand,
} from '../kit.js';
import { sessionColumns } from './security-account.js';

const path = (id) => '#/benutzer/' + seg(id);
const everything = (what, signal) => api.all(what, { query: { sort: 'name' }, signal });

registerSearch({
  id: 'users', order: 80, label: 'ui.nav.accounts', icon: 'user', permission: 'users.view',
  search: async (q, signal) => (await api.get('/users', { query: { q, limit: 8 }, signal, background: true })).items.map(u => ({ title: u.displayName, sub: [u.userName, u.email].filter(Boolean).join(' · '), href: path(u.id) })),
});
registerCommand({ id: 'users.create', order: 80, label: 'security.user.create', icon: 'plus', permission: 'users.manage', run: () => createUser((u) => { location.hash = path(u.id); }) });

/** Kennwortfeld mit Regeln und Vorschlag. */
async function passwordFields(getUserName) {
  const policy = await api.get('/password-policy');
  const rules = passwordRules(policy);
  const suggest = button({ label: 'ui.password.suggest', icon: 'key', size: 'small', kind: 'quiet' });
  const attach = (f) => {
    const input = /** @type {HTMLInputElement} */ (f.input('password'));
    input.closest('.field').after(rules, h('div', { class: 'row' }, suggest, copyButton(() => input.value)));
    suggest.addEventListener('click', () => { input.value = suggestPassword(policy); input.type = 'text'; rules.update(input.value, getUserName()); });
    return () => rules.update(input.value, getUserName());
  };
  return attach;
}

/** Fehler eines Formulars: Feldfehler ans Feld, der Rest unten. reveal zeigt das Formular, falls es in einem anderen Reiter liegt. */
export function throwRest(f, e, reveal) {
  if (e.fields) reveal?.();
  const rest = f.setErrors(e);
  if (e.fields && !rest.length) return false;
  throw rest.length ? rest.join(' ') : e;
}

/** Prüft ein Formular vor dem Speichern; bei Fehlern kommt es nach vorn und das erste falsche Feld bekommt den Fokus. */
export function checked(f, reveal) {
  if (f.getValues({ quiet: true }).ok) return true;
  reveal();
  f.getValues();
  return false;
}

async function createUser(onDone) {
  try {
    const [roles, groups] = await Promise.all([everything('/roles'), everything('/groups')]);
    let check = () => {};
    let hint = () => {};
    const attach = await passwordFields(() => f.input('userName').value);
    const f = form({
      columns: 2, onChange: () => { check(); hint(); },
      fields: [
        { name: 'userName', type: 'text', label: 'security.field.userName', maxLength: 100, help: 'security.user.userNameHelp' },
        { name: 'displayName', type: 'text', label: 'security.field.displayName', maxLength: 200, optional: true },
        { name: 'email', type: 'email', label: 'security.field.email', maxLength: 254, optional: true, wide: true },
        { name: 'password', type: 'password', label: 'security.user.firstPassword', wide: true },
        { name: 'passwordChangeRequired', type: 'bool', label: 'security.user.mustChange', default: true, wide: true },
        { name: 'sides', type: 'multi', label: 'security.sides', wide: true, help: 'security.user.sidesHelp', options: sideOptions() },
        { name: 'roleIds', type: 'multi', label: 'security.roles', optional: true, hideOptional: true, scroll: true, wide: true, options: roleOptions(roles) },
        { name: 'groupIds', type: 'multi', label: 'security.groups', optional: true, hideOptional: true, scroll: true, options: groups.map(g => ({ value: g.id, text: g.name })), emptyText: t('security.groupsEmpty') },
      ],
    });
    check = attach(f);
    const lonely = h('div', { class: 'field-wide' }, notice('warning', t('security.user.withoutRole')));
    hint = () => { const { roleIds, groupIds } = f.raw(); lonely.hidden = !!(roleIds?.length || groupIds?.length); };
    f.input('roleIds').closest('.field').after(lonely);
    hint();
    const r = await dialog({
      title: t('security.user.create'), icon: 'user', size: 'wide', body: f,
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { return await api.post('/users', v.values); } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (r) { toast(t('security.user.created', { name: r.displayName }), 'success'); onDone(r); }
  } catch (e) { toast(e); }
}

const list = {
  id: 'security.users', route: '/benutzer', nav: { section: 'users', label: 'ui.nav.accounts', icon: 'users', order: 10, permission: 'users.view' },
  async render(el, ctx) {
    const manage = can('users.manage');
    const [roles, groups] = await Promise.all([everything('/roles', ctx.signal), everything('/groups', ctx.signal)]);
    const report = button({ label: 'security.report.title', icon: 'report', attrs: { 'aria-haspopup': 'menu' } });
    report.addEventListener('click', () => menu(report, ['xlsx', 'csv', 'json'].map(format => ({ text: t('ui.list.exportAs', { format: format.toUpperCase() }), icon: 'download', onClick: () => download('/users/report', { query: { format, language: ctx.lang() }, filename: 'windfang-users.' + format }).catch(e => toast(e)) }))));
    const users = dataList({
      id: 'users', ctx, path: '/users', live: 'users', sort: 'displayName', name: (u) => u.displayName, href: (u) => path(u.id), label: t('ui.nav.accounts'), search: 'security.user.search',
      columns: [
        { key: 'displayName', label: 'security.field.name', primary: true, sort: true, minWidth: 210, render: (u) => person({ name: u.displayName }, u.userName) },
        { key: 'userName', label: 'security.field.userName', sort: true, hidden: true, width: 160 },
        { key: 'email', label: 'security.field.email', sort: true, width: 220, hideBelow: 1300 },
        { key: 'status', label: 'security.field.status', sort: true, width: 120, hideBelow: 500, render: (u) => accountStatus(u.status, lockReason(u.lockReason)), under: (u) => accountStatus(u.status, lockReason(u.lockReason)) },
        { key: 'roles', label: 'security.roles', width: 220, hideBelow: 800, render: (u) => (u.roles.length ? roleChips(u.roles, 2) : null) },
        { key: 'sides', label: 'security.sides', width: 200, hideBelow: 1000, render: (u) => (u.sides.length ? chipList(u.sides.map(sideName)) : null) },
        { key: 'groups', label: 'security.groups', width: 180, hideBelow: 1200, render: (u) => (u.groups.length ? chipList(u.groups.map(g => g.name), { max: 2 }) : null) },
        { key: 'source', label: 'security.field.source', sort: true, hidden: true, width: 140, render: (u) => sourceName(u.source) },
        { key: 'lastLoginAt', label: 'security.field.lastLogin', sort: true, sortDesc: true, width: 140, hideBelow: 900, render: (u) => ago(u.lastLoginAt, t('security.never')) },
        { key: 'createdAt', label: 'security.field.created', sort: true, sortDesc: true, hidden: true, width: 150, format: 'dateTime' },
      ],
      filters: [
        { name: 'status', type: 'select', label: 'security.field.status', pinned: true, options: ['active', 'locked'].map(x => ({ value: x, label: 'security.status.' + x })) },
        { name: 'role', type: 'select', label: 'security.role.one', pinned: true, options: roles.map(r => ({ value: r.id, text: roleName(r) })) },
        { name: 'group', type: 'select', label: 'security.group.one', options: groups.map(g => ({ value: g.id, text: g.name })) },
        ...(store.info.sources?.length ? [{ name: 'source', type: 'select', label: 'security.field.source', options: ['local', ...store.info.sources.map(p => p.id)].map(x => ({ value: x, text: sourceName(x) })) }] : []),
        { name: 'login', field: 'lastLoginAt', type: 'period', label: 'security.field.lastLogin' },
        { name: 'created', field: 'createdAt', type: 'period', label: 'security.field.created' },
      ],
      views: [{ id: 'locked', label: 'security.user.viewLocked', query: { status: 'locked' } }, { id: 'recent', label: 'security.user.viewRecent', query: { sort: '-lastLoginAt' } }],
      bulk: manage ? [
        { id: 'lock', label: 'security.user.lock', icon: 'lock', confirm: (rows) => ({ title: t('security.user.lock'), text: t('security.user.lockText', { count: rows.length }), confirmLabel: 'security.user.lock' }), run: (ids) => api.post('/users/bulk', { action: 'lock', ids }) },
        { id: 'unlock', label: 'security.user.unlock', icon: 'unlock', run: (ids) => api.post('/users/bulk', { action: 'unlock', ids }) },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, done: 'ui.list.bulkDeleted', confirm: (rows) => ({ title: t('security.user.delete'), text: t('security.user.deleteText', { count: rows.length }), confirmLabel: 'ui.common.delete' }), run: (ids) => api.post('/users/bulk', { action: 'delete', ids }) },
      ] : [],
    });
    ctx.onQuery(users.applyQuery);
    el.append(pageHeader({ title: t('ui.nav.accounts'), subtitle: t('security.user.intro'), actions: [report, manage && { label: 'security.user.create', icon: 'plus', kind: 'primary', onClick: () => createUser((u) => ctx.navigate(path(u.id))) }] }), users);
  },
};

const detail = {
  id: 'security.user', parent: 'security.users', route: '/benutzer/:id', permission: 'users.view',
  async render(el, ctx) {
    const url = '/users/' + seg(ctx.params.id);
    let [user, roles, groups] = await Promise.all([api.get(url, { signal: ctx.signal }), everything('/roles', ctx.signal), everything('/groups', ctx.signal)]);
    const manage = can('users.manage');
    const own = user.id === store.me.id;
    const foreign = user.source !== 'local';
    ctx.title(user.displayName);
    const values = (u) => ({ userName: u.userName, displayName: u.displayName, email: u.email, description: u.description, language: u.language, sides: u.sides, roleIds: u.roles.map(r => r.id), groupIds: u.groups.map(g => g.id) });
    const f = form({
      columns: 2, values: values(user), disabled: !manage, onChange: () => bar.update(),
      fields: [
        { name: 'userName', type: 'text', label: 'security.field.userName', maxLength: 100, locked: foreign, lockedHint: 'security.externalHint' },
        { name: 'displayName', type: 'text', label: 'security.field.displayName', maxLength: 200, locked: foreign, lockedHint: 'security.externalHint' },
        { name: 'email', type: 'email', label: 'security.field.email', maxLength: 254, optional: true, locked: foreign, lockedHint: 'security.externalHint' },
        { name: 'language', type: 'select', label: 'ui.common.language', optional: true, hideOptional: true, emptyLabel: 'ui.account.browserLanguage', options: LANGUAGES.map(l => ({ value: l, text: fmt.languageName(l) })) },
        { name: 'description', type: 'textarea', label: 'security.field.description', maxLength: 1000, optional: true, rows: 2, wide: true },
        { name: 'sides', type: 'multi', label: 'security.sides', wide: true, help: 'security.user.sidesHelp', options: sideOptions(), locked: foreign, lockedHint: 'security.user.sidesProvider' },
        { name: 'roleIds', type: 'multi', label: 'security.roles', optional: true, hideOptional: true, scroll: true, wide: true, options: roleOptions(roles), textOf: (id) => roleName(user.roles.find(r => r.id === id)) || id },
        { name: 'groupIds', type: 'multi', label: 'security.groups', optional: true, hideOptional: true, scroll: true, options: groups.map(g => ({ value: g.id, text: g.name })), textOf: (id) => user.groups.find(g => g.id === id)?.name || id, emptyText: t('security.groupsEmpty') },
      ],
    });
    const reveal = () => { if (panels.profile.hidden) { tabBar.select('profile'); ctx.setQuery({ tab: null }); show('profile'); } };
    const bar = saveBar({
      ctx, isDirty: () => manage && f.isDirty(), onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, reveal)) return;
        const sent = f.raw();
        try { const next = await api.patch(url, f.changes(), { version: user.version }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); } catch (e) { throwRest(f, e, reveal); }
      },
    });
    const head = h('div');
    const info = h('div');
    const panels = { profile: h('div', { class: 'stack' }, card({ body: f }), info), rights: h('div'), sessions: h('div') };
    const loaders = { rights: showRights, sessions: showSessions };

    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(next, keep = false) {
      user = next;
      if (keep) f.rebase(values(user)); else f.markSaved(values(user));
      if (!manage) f.setDisabled(true);
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      const locked = user.status === 'locked';
      const blocked = locked ? [] : user.blockedAddresses;
      replace(head, breadcrumb([{ text: t('ui.nav.accounts'), href: ctx.listHref('/benutzer') }, { text: user.displayName }]),
        pageHeader({
          title: user.displayName, subtitle: h('span', { class: 'row' }, avatar({ name: user.displayName }), user.userName, accountStatus(user.status, lockReason(user.lockReason)), foreign ? chipList([sourceName(user.source)]) : null),
          actions: manage ? [
            locked ? { label: 'security.user.unlock', icon: 'unlock', kind: 'primary', focus: 'status', onClick: () => setStatus('active') } : { label: 'security.user.lock', icon: 'lock', focus: 'status', disabled: own || user.lastAdministrator, onClick: () => setStatus('locked') },
            // das eigene Kennwort nur dort, wo auch das bisherige verlangt wird
            foreign ? null : own ? { label: 'ui.password.change', icon: 'key', focus: 'password', onClick: () => ctx.navigate('#/konto') } : { label: 'security.user.setPassword', icon: 'key', focus: 'password', onClick: setPassword },
            { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', disabled: own || user.lastAdministrator, onClick: remove },
          ] : [],
        }),
        locked ? notice('warning', t('security.user.isLocked', { reason: lockReason(user.lockReason) })) : null,
        blocked.length ? notice('warning', [t('security.user.blocked'), h('ul', { class: 'plain-list' }, blocked.map(b => h('li', {}, t('security.user.blockedUntil', { address: b.address, time: fmt.dateTime(b.until) }))))],
          manage ? { label: 'security.user.unblock', icon: 'unlock', focus: 'unblock', onClick: unblock } : null) : null,
        user.lastAdministrator ? notice('info', t('security.user.lastAdministrator')) : null);
      replace(info, card({ title: t('security.user.facts'), body: kv([
        [t('security.field.source'), sourceName(user.source)], [t('security.field.lastLogin'), user.lastLoginAt ? fmt.dateTime(user.lastLoginAt) : t('security.never')],
        [t('security.user.failedLogins'), fmt.integer(user.failedLogins)], [t('security.user.passwordChanged'), user.passwordChangedAt ? fmt.dateTime(user.passwordChangedAt) : null],
        [t('security.user.passwordExpires'), user.passwordExpiresAt ? fmt.dateTime(user.passwordExpiresAt) : null], user.passwordChangeRequired ? [t('security.user.password'), t('security.user.mustChange')] : null,
        [t('security.field.created'), created(user.createdAt, user.createdBy)], [t('security.field.updated'), created(user.updatedAt, user.updatedBy)],
        can('audit.view') ? [t('ui.nav.audit'), h('a', { href: '#/verwaltung/verlauf?target=' + seg(user.id + '~' + user.userName) }, t('security.showAudit'))] : null,
      ], { skipEmpty: true }) }));
    }
    async function setStatus(status) {
      if (status === 'locked' && !await confirm({ title: t('security.user.lock'), text: t('security.user.lockText', { count: 1 }), confirmLabel: 'security.user.lock' })) return;
      try { user = await api.patch(url, { status }, { version: user.version }); draw(); toast(t(status === 'locked' ? 'security.user.locked' : 'security.user.unlocked'), 'success'); } catch (e) { toast(e); }
    }
    async function unblock() {
      try {
        const { results: [r] } = await api.post('/users/bulk', { action: 'unlock', ids: [user.id] });
        if (!r.ok) throw r.error;
        toast(t('security.user.unblocked'), 'success');
        await reload();
      } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('security.user.delete'), text: t('security.user.deleteNamed', { name: user.displayName }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: user.version }); ctx.guard(() => false); toast(t('security.user.deleted', { name: user.displayName }), 'success'); ctx.navigate(ctx.listHref('/benutzer')); } catch (e) { toast(e); }
    }
    async function setPassword() {
      try {
        let check = () => {};
        const attach = await passwordFields(() => user.userName);
        const p = form({ onChange: () => check(), fields: [{ name: 'password', type: 'password', label: 'ui.password.new' }, { name: 'passwordChangeRequired', type: 'bool', label: 'security.user.mustChange', default: true }] });
        check = attach(p);
        const ok = await dialog({
          title: t('security.user.setPassword'), icon: 'key', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('security.user.setPasswordText', { name: user.displayName })), p),
          actions: [{ label: 'ui.common.cancel', value: null }, { label: 'security.user.setPassword', kind: 'primary', submit: true, onClick: async () => {
            const v = p.getValues();
            if (!v.ok) return false;
            try { await api.put(url + '/password', v.values); return true; } catch (e) { return throwRest(p, e); }
          } }],
        }).closed;
        if (ok) { toast(t('security.user.passwordSet'), 'success'); reload(); }
      } catch (e) { toast(e); }
    }
    async function showRights() {
      const [catalog, access] = await Promise.all([api.get('/permissions', { signal: ctx.signal }), api.get(url + '/access', { signal: ctx.signal })]);
      const origin = (r) => (r.direct ? [t('security.report.direct')] : []).concat(r.viaGroups.map(g => t('security.viaGroup', { name: g.name }))).join(', ');
      replace(panels.rights, h('div', { class: 'stack' }, card({ title: t('security.roles'), body: access.roles.length ? kv(access.roles.map(r => [roleName(roles.find(x => x.id === r.id) || r), h('span', { class: 'row' }, origin(r), r.status === 'disabled' ? accountStatus('disabled') : null)])) : h('p', { class: 'muted' }, t('security.user.noRoles')) }),
        accessView({ catalog, access, roleName: (r) => roleName(roles.find(x => x.id === r.id) || r) })));
    }
    async function showSessions() {
      const { items } = await api.get(url + '/sessions', { signal: ctx.signal });
      const view = table({ columns: sessionColumns(), rows: items, filter: false, label: t('ui.nav.sessions'), empty: { icon: 'monitor', title: t('security.session.none') } });
      replace(panels.sessions, card({ title: t('ui.nav.sessions'), actions: items.length ? [{ label: 'security.session.endAll', icon: 'logout', onClick: async () => {
        if (!await confirm({ title: t('security.session.endAll'), text: t('security.session.endAllText', { name: user.displayName }), confirmLabel: 'security.session.end' })) return;
        try { const r = await api.del(url + '/sessions'); toast(t('security.session.ended', { count: r.ended }), 'success'); if (!own) await showSessions(); } catch (e) { toast(e); }
      } }] : [], body: view }));
    }
    async function show(id) {
      for (const [k, p] of Object.entries(panels)) p.hidden = k !== id;
      if (!loaders[id]) return;
      if (!panels[id].childElementCount) replace(panels[id], loading());
      try { await loaders[id](); } catch (e) { if (!isAbort(e)) replace(panels[id], errorNotice(e, () => show(id))); }
    }
    async function reload() {
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        if (!f.isDirty()) { apply(next); return; }
        // Die Eingaben beruhen auf der alten Fassung; gespeichert wird erst nach „Neuen Stand laden“.
        if (next.version !== user.version) bar.outdated();
        user = { ...next, version: user.version };
        draw();
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    }
    ctx.onDispose(live.on('users', (d) => { if (d?.type === 'user' && d.id === user.id || d?.refresh) reload(); }));
    ctx.onDispose(live.onResync(reload));

    const items = [{ id: 'profile', label: 'security.user.profile', icon: 'user' }, { id: 'rights', label: 'ui.rights.title', icon: 'shield' }, can('users.sessions') ? { id: 'sessions', label: 'ui.nav.sessions', icon: 'monitor' } : null].filter(Boolean);
    const start = items.some(i => i.id === ctx.query.tab) ? ctx.query.tab : 'profile';
    const tabBar = tabs({ items, active: start, label: user.displayName, onChange: (id) => { ctx.setQuery({ tab: id === 'profile' ? null : id }); show(id); } });
    draw();
    bar.update();
    el.append(head, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

/** „23.12.2026, 10:15 · Anna Berger“. */
export function created(at, by) {
  return [at && fmt.dateTime(at), by?.name].filter(Boolean).join(' · ');
}

export default [list, detail];
