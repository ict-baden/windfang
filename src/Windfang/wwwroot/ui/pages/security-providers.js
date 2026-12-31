// SPDX-License-Identifier: MIT
// Anmeldedienste: Verzeichnisse (Active Directory, LDAP) und OpenID Connect. Angaben, Probe, Zuordnung von Gruppen, Abgleich.

import {
  t, h, replace, fmt, api, apiUrl, seg, live, dataList, pageHeader, breadcrumb, card, form, saveBar, tabs, dialog, confirm, toast, notice, errorText, errorNotice, ago, chip, chipList, table, statusDot, button, setBusy, kv, loading, icon,
  roleOptions, roleChips, roleName, isAbort, keepFocus, copyButton, emptyState, debounce, sideName, sideOptions,
} from '../kit.js';
import { checked, created, throwRest } from './security-users.js';

const LIST = '/benutzer/anmeldedienste';
const NEW = '/benutzer/anmeldedienst-neu/';
const path = (id) => '#' + LIST + '/' + seg(id);

/** Vorlagen für die häufigsten Dienste. claims: Name der Angabe, aus der ein Konto entsteht. */
const PRESETS = {
  activeDirectory: { icon: 'layers', kind: 'ldap', id: 'firma', ldap: { directory: 'activeDirectory', security: 'ldaps', bind: 'service', servers: [], baseDn: '', timeoutSeconds: 10, syncMinutes: 60 } },
  ldap: { icon: 'layers', kind: 'ldap', id: 'ldap', ldap: { directory: 'generic', security: 'ldaps', bind: 'service', servers: [], baseDn: '', timeoutSeconds: 10, syncMinutes: 60 } },
  entraId: { icon: 'globe', kind: 'oidc', id: 'entra', oidc: { service: 'entraId', issuer: '', clientId: '', scopes: 'openid profile email', subjectClaim: 'oid', userNameClaim: 'preferred_username', displayNameClaim: 'name', emailClaim: 'email', groupClaims: ['groups', 'roles'], userInfo: false, signOut: false } },
  oidc: { icon: 'globe', kind: 'oidc', id: 'sso', oidc: { service: 'generic', issuer: '', clientId: '', scopes: 'openid profile email', subjectClaim: 'sub', userNameClaim: 'preferred_username', displayNameClaim: 'name', emailClaim: 'email', groupClaims: ['groups', 'roles'], userInfo: false, signOut: false } },
};
const presetOf = (p) => (p.kind === 'ldap' ? (p.ldap.directory === 'activeDirectory' ? 'activeDirectory' : 'ldap') : p.oidc.service === 'entraId' ? 'entraId' : 'oidc');
const presetName = (id) => t('security.provider.preset.' + id);
const TENANT = /^https:\/\/login\.microsoftonline\.com\/([^/]+)\/v2\.0$/i;

const syncState = (p) => (p.kind !== 'ldap' ? null : p.ldap.bind !== 'service' || !p.ldap.syncMinutes ? h('span', { class: 'muted' }, t('security.provider.syncOff')) : !p.lastSync ? h('span', { class: 'muted' }, t('security.provider.syncNever'))
  : statusDot(p.lastSync.ok ? 'good' : 'critical', p.lastSync.ok ? fmt.relative(p.lastSync.at) : t('security.provider.syncFailed'), { title: p.lastSync.error ? errorText(p.lastSync.error) : fmt.dateTime(p.lastSync.at) }));
const enabled = (p) => statusDot(p.enabled ? 'good' : 'off', t(p.enabled ? 'security.status.active' : 'security.status.disabled'));

async function create(ctx) {
  const f = form({ fields: [{ name: 'preset', type: 'radio', cards: true, label: 'security.provider.which', default: 'activeDirectory', options: Object.entries(PRESETS).map(([id, p]) => ({ value: id, text: presetName(id), help: 'security.provider.preset.' + id + '.help', icon: p.icon })) }] });
  const id = await dialog({
    title: t('security.provider.create'), icon: 'login', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.next', kind: 'primary', submit: true, onClick: () => { const v = f.getValues(); return v.ok && v.values.preset; } }],
  }).closed;
  if (id) ctx.navigate('#' + NEW + id);
}

const list = {
  id: 'security.providers', route: LIST, nav: { section: 'users', label: 'ui.nav.providers', icon: 'login', order: 60, permission: 'users.authentication' },
  render(el, ctx) {
    const add = { label: 'security.provider.create', icon: 'plus', kind: 'primary', onClick: () => create(ctx) };
    const providers = dataList({
      id: 'providers', ctx, live: 'loginProviders', search: false, href: (p) => path(p.id), label: t('ui.nav.providers'),
      load: async (_, signal) => { const { items } = await api.get('/providers', { signal }); return { items, next: null, total: items.length }; },
      columns: [
        { key: 'name', label: 'security.field.name', primary: true, minWidth: 170 },
        { key: 'kind', label: 'security.field.kind', width: 180, hideBelow: 600, render: (p) => presetName(presetOf(p)) },
        { key: 'enabled', label: 'security.field.status', width: 130, hideBelow: 420, render: enabled, under: enabled },
        { key: 'userCount', label: 'ui.nav.accounts', width: 110, align: 'end', format: 'integer', hideBelow: 750 },
        { key: 'groupCount', label: 'security.provider.linked', width: 150, align: 'end', format: 'integer', hideBelow: 900 },
        { key: 'lastSync', label: 'security.provider.lastSync', width: 180, hideBelow: 800, render: syncState },
      ],
      empty: { icon: 'login', title: t('security.provider.empty'), text: t('security.provider.intro'), actions: [add] },
    });
    el.append(pageHeader({ title: t('ui.nav.providers'), subtitle: t('security.provider.intro'), actions: [add] }), notice('info', t('security.provider.localStays')), providers);
  },
};

// ---------- Angaben ----------

const values = (p) => ({
  id: p.id, name: p.name, enabled: p.enabled, position: p.position, createUsers: p.createUsers, sides: p.sides, roleIds: (p.roles || []).map(r => r.id),
  ...(p.kind === 'ldap' ? { ...p.ldap, sync: p.ldap.bind === 'service' && p.ldap.syncMinutes > 0, syncMinutes: p.ldap.syncMinutes || 60 }
    : { ...p.oidc, tenant: TENANT.exec(p.oidc.issuer)?.[1] ?? (p.oidc.issuer || null) }),
});

const LDAP = ['directory', 'servers', 'security', 'certificates', 'bind', 'serviceUser', 'directName', 'baseDn', 'userFilter', 'groupBaseDn', 'subjectAttribute', 'userNameAttribute', 'displayNameAttribute', 'emailAttribute', 'groupSubjectAttribute', 'timeoutSeconds', 'syncMinutes'];
const OIDC = ['service', 'issuer', 'clientId', 'scopes', 'subjectClaim', 'userNameClaim', 'displayNameClaim', 'emailClaim', 'groupClaims', 'userInfo', 'signOut'];
const COMMON = ['name', 'position', 'createUsers', 'sides', 'roleIds'];
const pick = (o, names) => Object.fromEntries(names.filter(n => o[n] !== undefined).map(n => [n, o[n]]));

/** Eingaben des Formulars für die Schnittstelle. */
function toInput(p, v) {
  const body = pick(v, COMMON);
  if (v.secret) body.secret = v.secret;
  if (p.kind === 'ldap') body.ldap = { ...pick(v, LDAP), directory: p.ldap.directory, syncMinutes: v.bind === 'service' && v.sync ? v.syncMinutes : 0 };
  else body.oidc = { ...pick(v, OIDC), service: p.oidc.service, issuer: p.oidc.service === 'entraId' ? (/^https?:/i.test(v.tenant) ? v.tenant : 'https://login.microsoftonline.com/' + v.tenant + '/v2.0') : v.issuer };
  return body;
}

function fields(p, isNew, roles) {
  const ad = p.kind === 'ldap' && p.ldap.directory === 'activeDirectory';
  const entra = p.kind === 'oidc' && p.oidc.service === 'entraId';
  const L = (name) => 'ldap.' + name;
  const O = (name) => 'oidc.' + name;
  return [
    { name: 'name', type: 'text', label: 'security.provider.name', maxLength: 60, help: 'security.provider.nameHelp' },
    isNew ? { name: 'id', type: 'text', mono: true, label: 'security.provider.id', maxLength: 40, pattern: '[a-z][a-z0-9\\-]{1,39}', patternError: 'security.providerIdInvalid', help: 'security.provider.idHelp' } : null,
    ...(p.kind === 'ldap' ? [
      { type: 'heading', label: 'security.provider.group.server' },
      { name: 'servers', field: L('servers'), type: 'chips', label: 'security.provider.servers', example: ad ? 'dc1.firma.example' : 'ldap.firma.example', max: 10, help: 'security.provider.serversHelp', wide: true },
      { name: 'security', field: L('security'), type: 'select', label: 'security.provider.encryption', options: ['ldaps', 'startTls', 'none'].map(x => ({ value: x, label: 'security.provider.encryption.' + x })) },
      { name: 'timeoutSeconds', field: L('timeoutSeconds'), type: 'int', label: 'security.provider.timeout', min: 1, max: 120, width: 'short', unit: t('common.unit.seconds') },
      { name: 'certificates', field: L('certificates'), type: 'textarea', mono: true, rows: 3, wide: true, optional: true, label: 'security.provider.certificates', example: '-----BEGIN CERTIFICATE-----', help: 'security.provider.certificatesHelp', visibleIf: (v) => v.security !== 'none' },
      { type: 'heading', label: 'security.provider.group.search' },
      { name: 'bind', field: L('bind'), type: 'radio', wide: true, label: 'security.provider.bind', options: ['service', 'direct'].map(x => ({ value: x, label: 'security.provider.bind.' + x, help: 'security.provider.bind.' + x + '.help' })) },
      { name: 'serviceUser', field: L('serviceUser'), type: 'text', label: 'security.provider.serviceUser', maxLength: 500, example: ad ? 'svc-windfang@firma.example' : 'cn=windfang,ou=services,dc=firma,dc=example', visibleIf: (v) => v.bind === 'service' },
      { name: 'secret', type: 'password', label: 'security.provider.servicePassword', maxLength: 2000, secretSet: p.hasSecret, visibleIf: (v) => v.bind === 'service' },
      { name: 'directName', field: L('directName'), type: 'text', mono: true, wide: true, label: 'security.provider.directName', maxLength: 500, example: ad ? '{user}@firma.example' : 'uid={user},ou=people,dc=firma,dc=example', help: 'security.provider.directNameHelp', helpArgs: { placeholder: '{user}' }, visibleIf: (v) => v.bind === 'direct' },
      { name: 'baseDn', field: L('baseDn'), type: 'text', mono: true, label: 'security.provider.baseDn', maxLength: 500, example: 'DC=firma,DC=example', help: 'security.provider.baseDnHelp' },
      { name: 'groupBaseDn', field: L('groupBaseDn'), type: 'text', mono: true, label: 'security.provider.groupBaseDn', maxLength: 500, optional: true, help: 'security.provider.groupBaseDnHelp' },
    ] : [
      { type: 'heading', label: 'security.provider.group.application' },
      entra ? { name: 'tenant', field: O('issuer'), type: 'text', mono: true, label: 'security.provider.tenant', maxLength: 300, example: '00000000-0000-0000-0000-000000000000', help: 'security.provider.tenantHelp' }
        : { name: 'issuer', field: O('issuer'), type: 'url', label: 'security.provider.issuer', maxLength: 500, example: 'https://login.firma.example/realms/firma', help: 'security.provider.issuerHelp' },
      { name: 'clientId', field: O('clientId'), type: 'text', mono: true, label: 'security.provider.clientId', maxLength: 200, help: entra ? 'security.provider.clientIdEntraHelp' : undefined },
      { name: 'secret', type: 'password', label: 'security.provider.clientSecret', maxLength: 2000, secretSet: p.hasSecret, optional: true, help: entra ? 'security.provider.clientSecretEntraHelp' : 'security.provider.clientSecretHelp' },
      { name: 'signOut', field: O('signOut'), type: 'bool', label: 'security.provider.signOut', help: 'security.provider.signOutHelp' },
    ]),
    { type: 'heading', label: 'security.provider.group.accounts' },
    { name: 'sides', type: 'multi', label: 'security.sides', wide: true, help: 'security.provider.sidesHelp', options: sideOptions() },
    { name: 'createUsers', type: 'bool', label: 'security.provider.createUsers', help: 'security.provider.createUsersHelp' },
    p.kind === 'ldap' ? { name: 'sync', type: 'bool', label: 'security.provider.sync', help: 'security.provider.syncHelp', visibleIf: (v) => v.bind === 'service' } : null,
    p.kind === 'ldap' ? { name: 'syncMinutes', field: L('syncMinutes'), type: 'int', label: 'security.provider.syncMinutes', min: 5, max: 10080, width: 'short', unit: t('common.unit.minutes'), visibleIf: (v) => v.bind === 'service' && v.sync } : null,
    { name: 'roleIds', type: 'multi', label: 'security.provider.roles', optional: true, hideOptional: true, scroll: true, wide: true, help: 'security.provider.rolesHelp', options: roleOptions(roles), textOf: (id) => roleName((p.roles || []).find(r => r.id === id)) || id },
  ].filter(Boolean);
}

/** Selten gebrauchte Angaben, zugeklappt. */
function expertFields(p) {
  const ad = p.kind === 'ldap' && p.ldap.directory === 'activeDirectory';
  const attribute = (name, example) => ({ name, field: 'ldap.' + name, type: 'text', mono: true, label: 'security.provider.' + name, maxLength: 100, optional: true, hideOptional: true, example });
  const claim = (name) => ({ name, field: 'oidc.' + name, type: 'text', mono: true, label: 'security.provider.' + name, maxLength: 200 });
  return [
    { name: 'position', type: 'int', label: 'security.provider.position', min: 0, max: 1000, width: 'short', help: 'security.provider.positionHelp' },
    ...(p.kind === 'ldap' ? [
      { name: 'userFilter', field: 'ldap.userFilter', type: 'textarea', mono: true, rows: 2, wide: true, label: 'security.provider.userFilter', optional: true, hideOptional: true, maxLength: 2000, help: 'security.provider.userFilterHelp', helpArgs: { placeholder: '{user}' },
        example: ad ? '(&(objectCategory=person)(objectClass=user)(sAMAccountName={user}))' : '(&(objectClass=person)(uid={user}))' },
      { type: 'heading', label: 'security.provider.group.attributes', help: 'security.provider.group.attributesHelp' },
      attribute('subjectAttribute', ad ? 'objectGUID' : 'entryUUID'), attribute('userNameAttribute', ad ? 'sAMAccountName' : 'uid'), attribute('displayNameAttribute', ad ? 'displayName' : 'cn'), attribute('emailAttribute', 'mail'), attribute('groupSubjectAttribute', ad ? 'objectSid' : 'entryUUID'),
    ] : [
      { name: 'scopes', field: 'oidc.scopes', type: 'text', mono: true, label: 'security.provider.scopes', maxLength: 500 },
      { name: 'userInfo', field: 'oidc.userInfo', type: 'bool', label: 'security.provider.userInfo', help: 'security.provider.userInfoHelp' },
      { type: 'heading', label: 'security.provider.group.claims', help: 'security.provider.group.claimsHelp' },
      claim('subjectClaim'), claim('userNameClaim'), claim('displayNameClaim'), claim('emailClaim'),
      { name: 'groupClaims', field: 'oidc.groupClaims', type: 'chips', label: 'security.provider.groupClaims', optional: true, hideOptional: true, max: 10, wide: true },
    ]),
  ];
}

// ---------- Probe ----------

const OUTCOME = { signIn: 'good', create: 'good', noAccount: 'warning', conflict: 'critical', locked: 'critical', disabled: 'critical' };

/** Wen der Dienst gemeldet hat und, wenn alle Schritte gelangen, was die Anmeldung bewirken würde. */
function personView(p, passed = true) {
  const linked = p.groups.filter(g => g.name);
  const others = p.groups.filter(g => !g.name);
  return h('div', { class: 'stack' }, passed ? h('div', { class: 'row' }, chip(t('security.provider.outcome.' + p.outcome), { tone: OUTCOME[p.outcome] }), h('span', { class: 'muted' }, t('security.provider.outcome.' + p.outcome + '.help'))) : null,
    kv([[t('security.field.userName'), p.userName], [t('security.field.displayName'), p.displayName], [t('security.field.email'), p.email], [t('security.provider.subject'), p.subject, { mono: true }],
      [t('security.provider.linked'), linked.length ? chipList(linked.map(g => g.name), { max: 10 }) : t('security.provider.noLinked')],
      others.length ? [t('security.provider.unlinked'), h('details', {}, h('summary', {}, t('security.provider.unlinkedCount', { count: others.length })), h('ul', { class: 'plain-list mono small' }, others.map(g => h('li', {}, g.id))))] : null,
    ].filter(Boolean)),
    p.claims ? h('details', { class: 'more', open: true }, h('summary', {}, t('security.provider.claims')), table({ label: t('security.provider.claims'), rows: p.claims, key: 'name', filter: false, maxHeight: '320px', columns: [{ key: 'name', label: 'security.provider.claim', mono: true, width: 150 }, { key: 'value', label: 'security.provider.claimValue', mono: true, wrap: true, minWidth: 140 }] })) : null);
}

const stepsView = (r) => h('ul', { class: 'check-steps' }, r.steps.map(s => h('li', { class: s.ok ? 'is-ok' : 'is-bad' }, icon(s.ok ? 'check' : 'error', { size: 16 }), h('span', { class: 'grow' }, h('span', {}, t('security.provider.step.' + s.step)), h('span', { class: 'sr-only' }, ': ', t(s.ok ? 'security.provider.stepOk' : 'security.provider.stepBad')),
  s.detail ? h('div', { class: ['small', s.ok ? 'muted' : 'step-detail'] }, s.detail) : null), h('span', { class: 'muted small' }, t('security.provider.ms', { ms: s.milliseconds })))));

function testCard(ctx, provider, read) {
  const out = h('div', { class: 'stack', 'aria-live': 'polite' });
  const ldap = provider().kind === 'ldap';
  const f = ldap ? form({ columns: 2, fields: [{ name: 'userName', type: 'text', label: 'security.field.userName', optional: true, maxLength: 200, help: 'security.provider.testUserHelp' }, { name: 'password', type: 'password', label: 'security.provider.testPassword', optional: true, autocomplete: 'off', maxLength: 500, help: 'security.provider.testPasswordHelp' }] }) : null;
  const go = button({ label: 'security.provider.test', icon: 'play', kind: 'primary', type: 'submit' });
  const el = h('form', { class: 'stack', novalidate: true }, h('p', { class: 'muted' }, t(ldap ? 'security.provider.testText' : 'security.provider.testOidcText')), f,
    h('div', { class: 'row' }, go, ldap ? null : button({ label: 'security.provider.tryout', icon: 'login', onClick: tryout })), out);
  el.addEventListener('submit', async (e) => {
    e.preventDefault();
    const change = read();
    if (change === null) return;
    setBusy(go, true);
    replace(out, loading(t('security.provider.testing')));
    try {
      const r = await api.post('/providers/test', { id: provider().id || undefined, provider: change || undefined, userName: f?.getValues().values.userName, password: f?.getValues().values.password });
      replace(out, stepsView(r), r.person ? personView(r.person, r.ok) : null);
    } catch (x) { replace(out, errorNotice(x)); }
    setBusy(go, false);
  });
  /** Führt über den Dienst und zurück hierher; gespeichert muss die Einstellung dafür sein. */
  async function tryout() {
    if (!provider().id || read()) { toast(t('security.provider.saveFirst'), 'warning'); return; }
    location.assign(apiUrl('/providers/' + seg(provider().id) + '/try'));
  }
  const root = /** @type {any} */ (card({ title: t('security.provider.test'), body: el }));
  root.showTrial = async (result) => {
    replace(out, loading());
    try {
      const r = await api.post('/providers/' + seg(provider().id) + '/trial', { result }, { signal: ctx.signal });
      replace(out, r.error ? notice('error', errorText(r.error)) : null, r.person ? personView(r.person) : null);
    } catch (x) { if (!isAbort(x)) replace(out, errorNotice(x)); }
  };
  return root;
}

// ---------- Gruppen ----------

function groupsCard(ctx, provider, roles) {
  const url = () => '/providers/' + seg(provider().id);
  const ldap = provider().kind === 'ldap';
  const entra = presetOf(provider()) === 'entraId';
  const view = table({
    label: t('security.provider.linked'), rows: [], sort: { key: 'name' }, onRowClick: (g) => ctx.navigate('#/benutzer/gruppen/' + seg(g.id)), empty: { icon: 'group', title: t('security.provider.groupsEmpty') },
    columns: [
      { key: 'name', label: 'security.field.name', minWidth: 160, render: (g) => h('a', { class: 'row-link', href: '#/benutzer/gruppen/' + seg(g.id) }, g.name) },
      { key: 'externalId', label: 'security.provider.externalId', mono: true, width: 300, hideBelow: 850 },
      { key: 'roles', label: 'security.roles', width: 220, hideBelow: 600, value: (g) => g.roles.map(roleName).join(', '), render: (g) => (g.roles.length ? roleChips(g.roles, 2) : null) },
      { key: 'memberCount', label: 'security.members', width: 110, align: 'end', format: 'integer', hideBelow: 500 },
    ],
    rowActions: [{ id: 'unlink', label: 'security.provider.unlink', icon: 'close', danger: true, onClick: async (g) => {
      if (!await confirm({ title: t('security.provider.unlink'), text: t('security.provider.unlinkText', { name: g.name }), confirmLabel: 'security.provider.unlink', danger: true })) return;
      try { await api.del(url() + '/groups/' + seg(g.id)); await load(); } catch (e) { toast(e); }
    } }],
  });
  async function load() {
    try { view.update((await api.get(url() + '/groups', { signal: ctx.signal })).items); } catch (e) { if (!isAbort(e)) toast(e); }
  }
  /** Gruppe aus dem Verzeichnis wählen (LDAP) oder ihre Kennung eintragen. */
  async function linkGroup() {
    const f = form({ fields: [
      { name: 'externalId', type: 'text', mono: true, label: 'security.provider.externalId', maxLength: 500, help: ldap ? 'security.provider.externalIdLdapHelp' : entra ? 'security.provider.externalIdEntraHelp' : 'security.provider.externalIdHelp' },
      { name: 'name', type: 'text', label: 'security.provider.groupName', maxLength: 200, help: 'security.provider.groupNameHelp' },
      { name: 'roleIds', type: 'multi', label: 'security.roles', optional: true, hideOptional: true, scroll: true, options: roleOptions(roles) },
    ] });
    const ok = await dialog({
      title: t('security.provider.link'), icon: 'group', size: ldap ? 'wide' : 'normal', body: h('div', { class: 'stack' }, ldap ? directoryPicker(url(), (g) => f.setValues({ externalId: g.id, name: g.name })) : null, f),
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'security.provider.link', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!v.ok) return false;
        try { await api.post(url() + '/groups', v.values); return true; } catch (e) { return throwRest(f, e); }
      } }],
    }).closed;
    if (ok) { toast(t('security.provider.linkedDone'), 'success'); load(); }
  }
  load();
  ctx.onDispose(live.on('users', (d) => { if (d?.type === 'group') load(); }));
  return card({ title: t('security.provider.linked'), actions: [{ label: 'security.provider.link', icon: 'plus', onClick: linkGroup }], body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('security.provider.groupsText')), view) });
}

/** Sucht Gruppen im Verzeichnis. */
function directoryPicker(url, onPick) {
  const input = /** @type {HTMLInputElement} */ (h('input', { class: 'input', type: 'search', placeholder: t('security.provider.groupSearch'), 'aria-label': t('security.provider.groupSearch') }));
  const out = h('div', { class: 'choose-list', role: 'group', 'aria-label': t('security.provider.groupResults'), 'aria-live': 'polite' });
  let run = 0;
  const search = async () => {
    const now = ++run;
    replace(out, loading());
    try {
      const { items } = await api.get(url + '/directory-groups', { query: { q: input.value.trim() || undefined } });
      if (now !== run) return;
      replace(out, items.length ? items.map(g => h('button', { type: 'button', class: 'choose', onclick: (e) => { for (const b of out.children) b.setAttribute('aria-pressed', String(b === e.currentTarget)); onPick(g); }, 'aria-pressed': 'false' }, icon('group', { size: 16 }), h('span', { class: 'grow' }, h('span', {}, g.name), h('span', { class: 'muted small' }, g.description || g.path)))) : emptyState({ title: t('security.provider.groupNone'), compact: true }));
    } catch (e) { if (now === run) replace(out, errorNotice(e, search)); }
  };
  input.addEventListener('input', debounce(search, 300));
  input.addEventListener('keydown', (e) => { if (e.key === 'Enter') { e.preventDefault(); search(); } });
  search();
  return h('div', { class: 'stack' }, input, out);
}

// ---------- Seite ----------

async function renderProvider(el, ctx, initial, roles, preset) {
  let provider = initial;
  const isNew = !initial.version;
  const url = '/providers/' + seg(provider.id || '');
  const update = () => bar.update();
  const f = form({ columns: 2, values: values(provider), fields: fields(provider, isNew, roles), onChange: (name) => { update(); if (name === 'sides' && provider.kind === 'oidc') drawCallback(); } });
  const x = form({ columns: 2, values: values(provider), fields: expertFields(provider), onChange: update });
  const isDirty = () => f.isDirty() || x.isDirty();
  const expert = /** @type {HTMLDetailsElement} */ (h('details', { class: 'more' }, h('summary', {}, t('security.provider.expert')), x));
  /** Formular → Eingabe; null, wenn etwas fehlt. */
  const read = () => {
    if (!x.getValues({ quiet: true }).ok) { reveal(); expert.open = true; x.getValues(); return null; }
    if (!checked(f, reveal)) return null;
    const v = { ...x.getValues({ quiet: true }).values, ...f.getValues({ quiet: true }).values };
    return isNew ? { id: v.id, kind: provider.kind, ...toInput(provider, v) } : toInput(provider, v);
  };
  const failed = (e) => {
    if (!e.fields) throw e;
    const names = expertFields(provider).map(n => n.field || n.name);
    const there = Object.fromEntries(Object.entries(e.fields).filter(([k]) => names.includes(k)));
    if (Object.keys(there).length) { reveal(); expert.open = true; x.setErrors({ fields: there }); }
    const rest = Object.fromEntries(Object.entries(e.fields).filter(([k]) => !names.includes(k)));
    return Object.keys(rest).length ? throwRest(f, Object.assign(e, { fields: rest }), reveal) : false;
  };
  const bar = saveBar({
    ctx, isDirty: () => isNew || isDirty(), onReset: () => { if (isNew) { ctx.guard(() => false); ctx.navigate('#' + LIST); return; } f.reset(); x.reset(); },
    onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
    onSave: async () => {
      const body = read();
      if (!body) return false;
      try {
        if (isNew) {
          const p = await api.post('/providers', body);
          ctx.guard(() => false);
          toast(t('security.provider.created', { name: p.name }), 'success');
          ctx.navigate(path(p.id) + '?tab=test');
          return true;
        }
        const sent = [f, x].map(each => each.raw());
        const next = await api.patch(url, body, { version: provider.version });
        [f, x].forEach((each, i) => each.settle(sent[i]));
        apply(next, true);
        toast(t('ui.common.saved'), 'success');
        return true;
      } catch (e) { return failed(e); }
    },
  });
  if (isNew) ctx.guard(isDirty);
  const head = h('div');
  const callback = h('div');
  const test = testCard(ctx, () => (isNew ? { ...provider, id: null } : provider), () => (isNew || isDirty() ? read() : undefined));
  const settings = h('div', {}, provider.kind === 'oidc' ? card({ title: t('security.provider.callback'), body: callback }) : null, card({ body: h('div', { class: 'stack' }, f, expert) }));
  /** @type {Record<string, HTMLElement>} */
  const panels = { settings, groups: h('div'), test, info: h('div') };

  function apply(p, keep = false) {
    provider = p;
    for (const each of [f, x]) if (keep) each.rebase(values(p)); else each.markSaved(values(p));
    bar.update();
    draw();
  }
  const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
  function drawHead() {
    const p = provider;
    replace(head, breadcrumb([{ text: t('ui.nav.providers'), href: ctx.listHref(LIST) }, { text: isNew ? presetName(preset) : p.name }]),
      pageHeader({ title: isNew ? t('security.provider.create') : p.name, icon: PRESETS[preset].icon, subtitle: h('span', { class: 'row' }, chipList([presetName(preset)]), isNew ? null : enabled(p)), actions: isNew ? [] : [
        ...(p.kind === 'ldap' && p.enabled && p.ldap.bind === 'service' ? [{ label: 'security.provider.syncNow', icon: 'refresh', focus: 'sync', onClick: (e) => sync(e.currentTarget) }] : []),
        { label: p.enabled ? 'security.disable' : 'security.enable', icon: p.enabled ? 'block' : 'check', focus: 'enabled', kind: p.enabled ? undefined : 'primary', onClick: toggle },
        { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', disabled: p.userCount > 0, title: p.userCount > 0 ? 'security.provider.deleteBlocked' : undefined, onClick: remove }] }),
      isNew ? notice('info', t('security.provider.guide.' + preset)) : !p.enabled ? notice('info', t('security.provider.isOff')) : null,
      p.lastSync && !p.lastSync.ok ? notice('error', t('security.provider.syncFailedText', { reason: errorText(p.lastSync.error) })) : null);
    if (isNew) return;
    replace(panels.info, card({ title: t('security.provider.facts'), body: kv([
      [t('ui.nav.accounts'), h('a', { href: '#/benutzer?source=' + seg(p.id) }, fmt.integer(p.userCount))], [t('security.provider.id'), p.id, { mono: true }],
      p.kind === 'ldap' ? [t('security.provider.lastSync'), p.lastSync ? h('span', {}, ago(p.lastSync.at), p.lastSync.ok ? ' · ' + syncText(p.lastSync) : '') : syncState(p)] : null,
      [t('security.field.created'), created(p.createdAt, p.createdBy)], [t('security.field.updated'), created(p.updatedAt, p.updatedBy)],
    ].filter(Boolean)) }));
  }
  const syncText = (r) => t('security.provider.syncResult', { checked: r.checked, updated: r.updated, locked: r.locked, unlocked: r.unlocked });
  async function sync(btn) {
    setBusy(btn, true);
    try {
      const r = await api.post(url + '/sync');
      if (r.ok) toast(syncText(r), 'success'); else toast(errorText(r.error), 'error');
    } catch (e) { toast(e); }
    setBusy(btn, false);
    refresh();
  }
  async function toggle() {
    if (provider.enabled && !await confirm({ title: t('security.disable'), text: t('security.provider.disableText', { name: provider.name, count: provider.userCount }), confirmLabel: 'security.disable', danger: true })) return;
    try { quiet(await api.patch(url, { enabled: !provider.enabled }, { version: provider.version }), true); } catch (e) { toast(e); }
  }
  async function remove() {
    if (!await confirm({ title: t('security.provider.delete'), text: t('security.provider.deleteText', { name: provider.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
    try { await api.del(url, { version: provider.version }); ctx.guard(() => false); toast(t('security.provider.deleted', { name: provider.name }), 'success'); ctx.navigate(ctx.listHref(LIST)); } catch (e) { toast(e); }
  }
  /** mine: eigene Aktion; offene Eingaben bleiben, die neue Fassung gilt trotzdem. */
  function quiet(p, mine = false) {
    if (!isDirty()) { apply(p); return; }
    if (mine) provider = p; else { if (p.version !== provider.version) bar.outdated(); provider = { ...p, version: provider.version }; }
    draw();
  }
  async function refresh() {
    try { quiet(await api.get(url, { signal: ctx.signal, background: true })); } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
  }
  /** Rücksprungadresse, die beim Anbieter einzutragen ist. */
  async function drawCallback() {
    const id = isNew ? f.raw().id : provider.id;
    if (!/^[a-z][a-z0-9-]{1,39}$/.test(id)) return;
    try {
      const r = await api.get('/providers/' + seg(id) + '/callback-url', { signal: ctx.signal, background: true });
      replace(callback, h('p', { class: 'muted' }, t(preset === 'entraId' ? 'security.provider.callbackEntraText' : 'security.provider.callbackText')), Object.entries(r.urls).filter(([side]) => (isNew ? f.raw().sides || [] : provider.sides).includes(side)).map(([side, url]) => h('div', { class: 'stack' }, h('strong', { class: 'small' }, sideName(side)),
          url ? h('div', { class: 'secret-box' }, h('code', { class: 'mono' }, url), copyButton(url)) : notice('info', t('security.provider.callbackMissing')))));
    } catch (e) { if (!isAbort(e)) replace(callback, errorNotice(e, drawCallback)); }
  }
  if (provider.kind === 'oidc') { drawCallback(); if (isNew) f.input('id').addEventListener('input', debounce(drawCallback, 300)); }

  function show(id) {
    for (const [k, p] of Object.entries(panels)) p.hidden = k !== id;
    if (id === 'groups' && !panels.groups.childElementCount) replace(panels.groups, groupsCard(ctx, () => provider, roles));
  }
  const items = [{ id: 'settings', label: 'security.provider.settings', icon: 'settings' }, isNew ? null : { id: 'groups', label: 'security.groups', icon: 'group' }, { id: 'test', label: 'security.provider.test', icon: 'play' }, isNew ? null : { id: 'info', label: 'security.provider.facts', icon: 'info' }].filter(Boolean);
  const start = ctx.query.probe ? 'test' : items.some(i => i.id === ctx.query.tab) ? ctx.query.tab : 'settings';
  const tabBar = tabs({ items, active: start, label: provider.name || presetName(preset), onChange: (id) => { ctx.setQuery({ tab: id === 'settings' ? null : id }); show(id); } });
  function reveal() { if (settings.hidden) { tabBar.select('settings'); ctx.setQuery({ tab: null }); show('settings'); } }
  if (!isNew) {
    ctx.onDispose(live.on('loginProviders', (d) => { if (d?.id === provider.id) refresh(); }));
    ctx.onDispose(live.onResync(refresh));
  }
  drawHead();
  bar.update();
  el.append(head, tabBar, ...Object.values(panels), bar);
  show(start);
  if (ctx.query.probe) {
    const result = ctx.query.probe;
    ctx.setQuery({ tab: 'test' });
    test.showTrial(result);
  }
}

const everyRole = (signal) => api.all('/roles', { query: { sort: 'name' }, signal });

const detail = {
  id: 'security.provider', parent: 'security.providers', route: LIST + '/:id', permission: 'users.authentication', narrow: true,
  async render(el, ctx) {
    const [provider, roles] = await Promise.all([api.get('/providers/' + seg(ctx.params.id), { signal: ctx.signal }), everyRole(ctx.signal)]);
    ctx.title(provider.name);
    await renderProvider(el, ctx, provider, roles, presetOf(provider));
  },
};

const fresh = {
  id: 'security.providerNew', parent: 'security.providers', route: NEW + ':preset', permission: 'users.authentication', narrow: true,
  async render(el, ctx) {
    const preset = Object.hasOwn(PRESETS, ctx.params.preset) ? PRESETS[ctx.params.preset] : null;
    if (!preset) { ctx.missing(); return; }
    const [roles, { items }] = await Promise.all([everyRole(ctx.signal), api.get('/providers', { signal: ctx.signal })]);
    ctx.title(t('security.provider.create'));
    let { id } = preset;
    for (let n = 2; items.some(p => p.id === id); n++) id = preset.id + '-' + n;
    await renderProvider(el, ctx, { ...preset, id, name: '', enabled: false, position: 10, createUsers: true, sides: ['office'], roles: [], hasSecret: false }, roles, ctx.params.preset);
  },
};

export default [list, detail, fresh];
