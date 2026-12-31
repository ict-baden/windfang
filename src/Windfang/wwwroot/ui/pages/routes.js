// SPDX-License-Identifier: MIT
// Strecken: Karte, Assistent, Regeln, Rechte (security-route-rights.js).

import { t, h, api, seg, can, live, form, card, tabs, toast, button, notice, confirm, menu, saveBar, wizard, replace, keepFocus, pageHeader, breadcrumb, statusDot, kv, ago, loading, roleName, isAbort, registerCommand, registerSearch } from '../kit.js';
import { ROUTE_RIGHTS, rightName, routeRightsCard } from './security-route-rights.js';
import { routesMap, directionText } from './routes-map.js';
import { ruleFields, ruleList, flat, nested } from './routes-form.js';
import { checked, throwRest } from './security-users.js';

const HREF = '#/strecken';
const path = (id) => HREF + '/' + seg(id);
const DOT = { active: 'good', paused: 'warning', draft: 'unknown', archived: 'off' };
const stateDot = (route) => statusDot(DOT[route.state], t('routes.state.' + route.state));

registerSearch({
  id: 'routes', order: 20, label: 'ui.nav.routes', icon: 'route', permission: 'routes.view',
  search: async (q, signal) => (await api.get('/routes', { signal, background: true })).items.filter(r => r.name.toLowerCase().includes(q.toLowerCase())).slice(0, 5).map(r => ({ title: r.name, sub: directionText(r.from), href: path(r.id) })),
});
registerCommand({ id: 'routes.create', label: 'routes.create', icon: 'plus', permission: 'routes.manage', href: HREF + '/neu' });

/** Eingebaute und eigene Dateitypen. */
async function loadTypes(signal) {
  const [known, custom] = await Promise.all([api.get('/file-types/known', { signal, background: true }), api.get('/file-types', { signal, background: true })]);
  return { known: known.items, custom: custom.items };
}

// ---------- Karte ----------

const overview = {
  id: 'routes', route: '/strecken', sides: ['management'],
  nav: { section: 'routes', label: 'ui.nav.routes', icon: 'route', order: 10, permission: 'routes.view' },
  async render(el, ctx) {
    const manage = can('routes.manage');
    let all = (await api.get('/routes', { signal: ctx.signal })).items;
    let archived = false;
    const map = routesMap({ empty: h('div', {}, h('strong', {}, t('routes.empty')), h('p', {}, t('routes.emptyText')), manage ? h('a', { class: 'btn btn-primary', href: HREF + '/neu' }, t('routes.create')) : null) });
    const below = h('div', { class: 'stack' });
    function draw() {
      // Hin vor zurück, darin nach Namen: Wege in dieselbe Richtung liegen beieinander
      const shown = all.filter(r => archived || r.state !== 'archived').sort((a, b) => Number(a.from !== 'office') - Number(b.from !== 'office'));
      map.update(shown);
      const retired = all.filter(r => r.state === 'archived').length;
      const hints = shown.filter(r => r.state === 'active' && r.missing.length);
      replace(below, retired ? h('div', {}, button({ text: t(archived ? 'routes.map.hideArchived' : 'routes.map.showArchived', { count: retired }), icon: archived ? 'eyeOff' : 'eye', kind: 'quiet', size: 'small', focus: 'archived', onClick: () => { archived = !archived; keepFocus(below, draw); } })) : null,
        hints.map(r => notice('warning', t('routes.missing.' + r.missing[0], { name: r.name }), { label: 'routes.missing.go', onClick: () => ctx.navigate(path(r.id) + '?tab=rechte') })));
    }
    draw();
    const refresh = async () => { try { all = (await api.get('/routes', { signal: ctx.signal, background: true })).items; draw(); } catch (e) { if (!isAbort(e)) console.warn(e); } };
    for (const topic of ['routes', 'users']) ctx.onDispose(live.on(topic, refresh));
    ctx.onDispose(live.onResync(refresh));
    el.append(pageHeader({ title: t('ui.nav.routes'), subtitle: t('routes.intro'), actions: manage ? [h('a', { class: 'btn btn-primary', href: HREF + '/neu' }, h('span', { class: 'btn-label' }, t('routes.create')))] : [] }), map, below);
  },
};

// ---------- Assistent ----------

/** Rechte vor dem Anlegen: Vorschlag des Servers, als Tabelle wie später an der Strecke. */
function rightsDraft(roles, emergency) {
  const shown = ROUTE_RIGHTS.filter(r => r !== 'emergency' || emergency);
  const usable = roles.filter(r => r.status === 'active');
  return h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table rights-draft' },
    h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t('security.role.one')), shown.map(r => h('th', { scope: 'col', title: t('security.routeRight.' + r + '.description') }, rightName(r))))),
    h('tbody', {}, usable.map(role => h('tr', {}, h('th', { scope: 'row' }, roleName(role), h('span', { class: 'cell-under' }, t('security.memberCount', { count: role.memberCount }))),
      shown.map(right => h('td', {}, h('input', { type: 'checkbox', class: 'check', checked: role.rights.includes(right), 'aria-label': rightName(right) + ', ' + roleName(role),
        onchange: (e) => { role.rights = e.target.checked ? [...role.rights, right] : role.rights.filter(x => x !== right); } }))))))));
}

const create = {
  id: 'routes.new', parent: 'routes', route: '/strecken/neu', sides: ['management'], permission: 'routes.manage', narrow: true,
  async render(el, ctx) {
    const [types, template] = await Promise.all([loadTypes(ctx.signal), api.get('/routes/template', { signal: ctx.signal })]);
    const policy = { allowedTypes: [], allowExecutables: false, allowActiveContent: false, trustedCertificates: [], maxDepth: 5, maxEntries: 10000, maxExpandedMegabytes: 4096, maxRatio: 200, timeoutMinutes: 10 };
    const data = { name: '', description: null, from: 'office', approval: 'always', ownAllowed: false, allowUnchecked: false, emergencyAllowed: false, officeDecides: false, maxMegabytes: null, availableDays: 14, ...flat({ policy }) };
    const fields = ruleFields(types);
    let current = null;
    let touched = false;
    let done = false;
    let start = template.scannerReady;
    const remember = () => { if (current) Object.assign(data, current.raw()); };
    const step = (id, label, intro, group, more) => ({
      id, label,
      render() { current = form({ columns: 2, values: data, fields: group, onChange: () => { touched = true; } }); return h('div', { class: 'stack' }, h('p', { class: 'muted' }, t(intro)), current, more?.()); },
      next() { const v = current.getValues(); if (!v.ok) return false; Object.assign(data, v.values); return true; },
    });
    const guide = wizard({
      leave: remember, finishLabel: 'routes.wizard.finish',
      steps: [
        step('way', 'routes.wizard.way', 'routes.wizard.way.text', fields.way),
        step('content', 'routes.wizard.content', 'routes.wizard.content.text', fields.content),
        step('decision', 'routes.wizard.decision', 'routes.wizard.decision.text', fields.decision),
        { id: 'people', label: 'routes.wizard.people', render() {
          current = null;
          return h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('routes.wizard.people.text')), rightsDraft(template.roles, data.emergencyAllowed), h('p', { class: 'muted small' }, t('security.routeRight.sides')));
        } },
        { id: 'check', label: 'routes.wizard.check', render() {
          current = null;
          const go = h('input', { type: 'checkbox', class: 'switch', role: 'switch', id: 'route-start', checked: start, disabled: !template.scannerReady, onchange: (e) => { start = e.target.checked; } });
          return h('div', { class: 'stack' }, h('p', { class: 'answer-title' }, data.name), ruleList(nested(data, policy), types),
            template.scannerReady ? null : notice('warning', t('routes.wizard.noScanner'), { label: 'routes.wizard.toScanners', onClick: () => ctx.navigate('#/scanner') }),
            h('label', { class: 'switch-row route-start', for: 'route-start' }, go, h('span', { class: 'choice-text' }, h('span', {}, t('routes.wizard.start')), h('span', { class: 'field-help' }, t('routes.wizard.start.help')))));
        } },
      ],
      onFinish: async () => {
        const roles = template.roles.filter(r => r.status === 'active').map(r => ({ roleId: r.roleId, rights: r.rights.filter(x => x !== 'emergency' || data.emergencyAllowed) })).filter(r => r.rights.length);
        try {
          const route = await api.post('/routes', { ...nested(data, policy), roles, state: start && template.scannerReady ? 'active' : 'draft' });
          done = true;
          toast(t(route.state === 'active' ? 'routes.created.active' : 'routes.created.draft', { name: route.name }), 'success');
          ctx.navigate(path(route.id));
        } catch (e) {
          if (!e.fields) throw e;
          // Feldfehler gehören in den Schritt, in dem das Feld steht
          const name = Object.keys(e.fields)[0];
          const at = ['way', 'content', 'decision'].find(s => fields[s].some(f => name === f.name || name.startsWith(f.name + '.')));
          if (!at) throw e;
          guide.goTo(at);
          current.setErrors(e);
        }
      },
    });
    ctx.guard(() => touched && !done);
    el.append(breadcrumb([{ text: t('ui.nav.routes'), href: HREF }, { text: t('routes.create') }]), pageHeader({ title: t('routes.create'), subtitle: t('routes.wizard.intro') }), card({ body: guide }));
    current.focusFirst();
  },
};

// ---------- Einzelansicht ----------

const detail = {
  id: 'routes.one', parent: 'routes', route: '/strecken/:id', sides: ['management'], permission: 'routes.view',
  async render(el, ctx) {
    const url = '/routes/' + seg(ctx.params.id);
    const manage = can('routes.manage');
    let [route, types] = await Promise.all([api.get(url, { signal: ctx.signal }), loadTypes(ctx.signal)]);
    ctx.title(route.name);
    const groups = ruleFields(types, route);
    const heading = (label) => ({ type: 'heading', label });
    const f = form({ columns: 2, values: flat(route), disabled: !manage, onChange: () => bar.update(), fields: [heading('routes.wizard.way'), ...groups.way, heading('routes.wizard.content'), ...groups.content, heading('routes.wizard.decision'), ...groups.decision] });
    const limits = form({ columns: 2, values: flat(route), disabled: !manage, onChange: () => bar.update(), fields: groups.limits });
    const both = [f, limits];
    const more = h('details', { class: 'more-fields' }, h('summary', {}, t('routes.limits')), h('p', { class: 'muted small' }, t('routes.limits.text')), limits);
    const reveal = () => { if (panels.regeln.hidden) { tabBar.select('regeln'); show('regeln'); } };
    const revealLimits = () => { reveal(); more.open = true; };
    const bar = saveBar({
      ctx, isDirty: () => manage && both.some(x => x.isDirty()), onReset: () => both.forEach(x => x.reset()), onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
      onSave: async () => {
        if (!checked(f, reveal) || !checked(limits, revealLimits)) return;
        const sent = both.map(x => x.raw());
        try {
          const next = await api.patch(url, nested({ ...f.changes(), ...limits.changes() }, route.policy), { version: route.version });
          both.forEach((x, i) => x.settle(sent[i]));
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        } catch (e) { throwRest(f, e, reveal); }
      },
    });
    const head = h('div');
    const map = routesMap({ routes: [route], single: true });
    const facts = h('div', { class: 'stack' });
    const rights = h('div', { class: 'route-rights' });
    const panels = { ueberblick: facts, regeln: h('div', { class: 'stack' }, card({ body: f }), card({ body: more })), rechte: rights };
    let shownEmergency = null;
    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(next, keep = false) {
      route = next;
      for (const x of both) if (keep) x.rebase(flat(route)); else x.markSaved(flat(route));
      if (!manage) both.forEach(x => x.setDisabled(true));
      bar.update();
      draw();
    }
    const draw = () => keepFocus(head, drawHead, document.getElementById('main'));
    function drawHead() {
      ctx.title(route.name);
      map.update([route]);
      replace(head, breadcrumb([{ text: t('ui.nav.routes'), href: HREF }, { text: route.name }]), pageHeader({ title: route.name, subtitle: h('span', { class: 'row' }, stateDot(route), directionText(route.from)), icon: 'route', actions: manage ? stateActions() : [] }));
      replace(facts,
        route.state !== 'archived' ? route.missing.map(r => notice('warning', t('routes.missing.' + r, { name: route.name }), { label: 'routes.missing.go', onClick: () => { tabBar.select('rechte'); ctx.setQuery({ tab: 'rechte' }); show('rechte'); } })) : null,
        route.state === 'draft' ? notice('info', t('routes.draftText')) : route.state === 'paused' ? notice('info', t('routes.pausedText', { count: route.openShipments })) : null,
        h('div', { class: 'with-aside route-facts' }, card({ title: t('routes.rules'), body: h('div', { class: 'stack' }, route.description ? h('p', { class: 'answer-text' }, route.description) : null, ruleList(route, types)) }),
          card({ title: t('routes.facts'), body: kv([[t('routes.field.openShipments'), t('routes.map.open', { count: route.openShipments })], [t('routes.field.created'), h('span', {}, ago(route.createdAt), route.createdBy?.name ? ', ' + route.createdBy.name : '')],
            [t('routes.field.updated'), h('span', {}, ago(route.updatedAt), route.updatedBy?.name ? ', ' + route.updatedBy.name : '')]]) })));
      if (shownEmergency !== route.emergencyAllowed) {
        shownEmergency = route.emergencyAllowed;
        replace(rights, routeRightsCard({ routeId: route.id, editable: manage, emergency: route.emergencyAllowed, ctx }));
      }
    }
    function stateActions() {
      const rest = [
        ['active', 'draft', 'paused'].includes(route.state) && { id: 'archive', label: 'routes.action.archive', icon: 'lock', onClick: () => move('archived') },
        !route.hasShipments && { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove },
      ].filter(Boolean);
      return [
        route.state === 'active' ? { label: 'routes.action.pause', icon: 'pause', focus: 'state', onClick: () => move('paused') } : { label: route.state === 'draft' ? 'routes.action.start' : 'routes.action.resume', icon: 'play', kind: 'primary', focus: 'state', onClick: () => move('active') },
        rest.length ? { icon: 'more', title: 'routes.action.more', focus: 'more', onClick: (e) => menu(e.currentTarget, rest) } : null,
      ];
    }
    async function move(state) {
      if (bar.isDirty()) { bar.outdated(); toast(t('routes.saveFirst'), 'warning'); return; }
      if (state !== 'active' && !await confirm({ title: t('routes.action.' + (state === 'paused' ? 'pause' : 'archive')), text: t(`routes.confirm.${state}`, { name: route.name }), confirmLabel: 'routes.action.' + (state === 'paused' ? 'pause' : 'archive') })) return;
      try { apply(await api.patch(url, { state }, { version: route.version })); toast(t('routes.moved.' + state, { name: route.name }), 'success'); } catch (e) { toast(e); }
    }
    async function remove() {
      if (!await confirm({ title: t('routes.delete'), text: t('routes.deleteText', { name: route.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url, { version: route.version }); ctx.guard(() => false); toast(t('routes.deleted', { name: route.name }), 'success'); ctx.navigate(HREF); } catch (e) { toast(e); }
    }
    const refresh = async () => {
      try {
        const next = await api.get(url, { signal: ctx.signal, background: true });
        if (next.version !== route.version && bar.isDirty()) { bar.outdated(); return; }
        if (JSON.stringify(next) !== JSON.stringify(route)) apply(next, true);
      } catch (e) { if (!isAbort(e) && e.status === 404) ctx.missing(); }
    };
    ctx.onDispose(live.on('routes', (d) => { if (d?.refresh || d?.id === route.id) refresh(); }));
    ctx.onDispose(live.on('users', refresh));
    ctx.onDispose(live.onResync(refresh));
    const show = (id) => { for (const [k, x] of Object.entries(panels)) x.hidden = k !== id; };
    const start = panels[ctx.query.tab] ? ctx.query.tab : 'ueberblick';
    const tabBar = tabs({ label: route.name, active: start, onChange: (id) => { ctx.setQuery({ tab: id === 'ueberblick' ? null : id }); show(id); if (id === 'ueberblick') refresh(); }, items: [
      { id: 'ueberblick', label: 'routes.tab.overview', icon: 'route' }, { id: 'regeln', label: 'routes.tab.rules', icon: 'settings' }, { id: 'rechte', label: 'routes.tab.rights', icon: 'users' }] });
    replace(rights, loading());
    draw();
    bar.update();
    el.append(head, map, tabBar, ...Object.values(panels), bar);
    show(start);
  },
};

export default [overview, create, detail];
