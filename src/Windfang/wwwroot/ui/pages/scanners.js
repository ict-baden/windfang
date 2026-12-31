// SPDX-License-Identifier: MIT
// Scanner: Zustand in einem Satz, Alter der Signaturen, was die Proben gezeigt haben, einrichten und testen.

import { t, h, api, seg, can, has, live, fmt, form, card, dialog, toast, button, notice, confirm, menu, replace, keepFocus, pageHeader, emptyState, chip, icon, spinner, ago, isAbort, registerCommand } from '../kit.js';
import { windfangStrip } from './windfang-scene.js';
import { checked, throwRest } from './security-users.js';

const HREF = '#/scanner';
/** Proben in der Reihenfolge, in der sie laufen. */
const STEPS = ['selfTest', 'harmless', 'limit', 'overrun'];
const DEFAULTS = { address: '', maxMegabytes: 2000, parallel: 4, timeoutSeconds: 900, connectSeconds: 10, stallSeconds: 60, warnDays: 3, maxDays: 7, allowSilentLimits: false };
const EXAMPLE = { clamAv: 'unix:/run/clamav/clamd.ctl', icap: 'icap://scanner.example:1344/avscan' };
const DAY = 86400000;

registerCommand({ id: 'scanners.create', label: 'scanners.create', icon: 'plus', permission: 'scanners.manage', href: HREF + '?neu=1' });

// ---------- Einrichten ----------

/** Einstellungen heißen beim Server „settings.…“; so finden Fehler ihr Feld. */
const setting = (f) => ({ ...f, field: 'settings.' + f.name });

/** Legt einen Scanner an oder ändert ihn. Liefert den neuen Stand oder nichts. */
async function edit(options, scanner) {
  const kindOf = (v) => scanner?.kind || v.kind;
  const network = (v) => ['clamAv', 'icap'].includes(kindOf(v));
  const found = options.found[0];
  const first = options.kinds[0];
  const values = scanner ? { ...DEFAULTS, ...scanner.settings } : { ...DEFAULTS, address: found || '' };
  const main = form({
    columns: 2,
    values: scanner ? { name: scanner.name, kind: scanner.kind, required: scanner.required, ...values, command: values.address } : { name: t('scanners.kind.' + first), kind: first, required: true, ...values, command: options.commands[0] },
    fields: [
      scanner ? null : { name: 'kind', type: 'radio', cards: true, label: 'scanners.field.kind', wide: true, options: options.kinds.map(k => ({ value: k, label: 'scanners.kind.' + k, help: `scanners.kind.${k}.help` })) },
      { name: 'name', type: 'text', label: 'scanners.field.name', maxLength: 100, wide: true },
      setting({ name: 'address', type: 'text', mono: true, label: 'scanners.field.address', help: 'scanners.field.address.help', example: EXAMPLE[kindOf({ kind: first })], maxLength: 500, wide: true, visibleIf: network }),
      options.commands.length || scanner?.kind === 'command' ? { name: 'command', type: 'select', label: 'scanners.field.command', help: 'scanners.field.command.help', options: options.commands.map(c => ({ value: c, text: c })), wide: true, visibleIf: (v) => kindOf(v) === 'command' } : null,
      { name: 'required', type: 'bool', label: 'scanners.field.required', help: 'scanners.field.required.help', wide: true },
    ],
    onChange(name, v) {
      // Der vorgeschlagene Name geht mit der Art mit, ein eigener bleibt stehen
      if (name !== 'kind') return;
      if (options.kinds.some(k => v.name === t('scanners.kind.' + k))) main.setValues({ name: t('scanners.kind.' + v.kind) });
      main.input('address').placeholder = EXAMPLE[v.kind] || '';
    },
  });
  const more = form({
    columns: 2, values,
    fields: [
      { name: 'maxMegabytes', type: 'int', label: 'scanners.field.maxMegabytes', help: 'scanners.field.maxMegabytes.help', unit: 'MB', min: 1, max: 65536, wide: true },
      { name: 'warnDays', type: 'int', label: 'scanners.field.warnDays', unit: t('routes.unit.days'), min: 1, max: 365 },
      { name: 'maxDays', type: 'int', label: 'scanners.field.maxDays', unit: t('routes.unit.days'), min: 1, max: 365 },
      { name: 'parallel', type: 'int', label: 'scanners.field.parallel', min: 1, max: 64 },
      { name: 'timeoutSeconds', type: 'int', label: 'scanners.field.timeoutSeconds', unit: t('scanners.unit.seconds'), min: 1, max: 86400 },
      { name: 'connectSeconds', type: 'int', label: 'scanners.field.connectSeconds', unit: t('scanners.unit.seconds'), min: 1, max: 300 },
      { name: 'stallSeconds', type: 'int', label: 'scanners.field.stallSeconds', unit: t('scanners.unit.seconds'), min: 1, max: 3600 },
      { name: 'allowSilentLimits', type: 'bool', label: 'scanners.field.allowSilentLimits', help: 'scanners.field.allowSilentLimits.help', wide: true },
    ].map(setting),
  });
  const details = h('details', { class: 'more-fields' }, h('summary', {}, t('scanners.more')), more);
  const reveal = () => { details.open = true; };
  return dialog({
    title: scanner ? t('scanners.editNamed', { name: scanner.name }) : t('scanners.create'), icon: 'scan', size: 'wide', isDirty: () => main.isDirty() || more.isDirty(),
    body: h('div', { class: 'stack' }, scanner ? null : h('p', { class: 'muted' }, t('scanners.create.text')), !scanner && found ? notice('info', t('scanners.found', { address: found })) : null, main, details),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: scanner ? 'ui.common.save' : 'scanners.create.submit', kind: 'primary', submit: true, onClick: async () => {
      if (!checked(main, () => {}) || !checked(more, reveal)) return false;
      const { kind = scanner?.kind, name, required, command, address } = main.getValues().values;
      const settings = { ...more.getValues().values, address: kind === 'command' ? command : address || '' };
      const input = { name, required, settings };
      try { return scanner ? await api.patch('/scanners/' + seg(scanner.id), input, { version: scanner.version }) : await api.post('/scanners', { ...input, kind }); } catch (e) {
        const inside = Object.keys(e.fields || {}).some(n => more.input(n.replace(/^settings\./, '')));
        return throwRest(inside ? more : main, e, inside ? reveal : undefined);
      }
    } }],
  }).closed;
}

// ---------- Anzeigen ----------

/** Rat zu einem Grund, wenn es einen gibt: scanners.reason.x → scanners.advice.x */
const advice = (reason) => { const key = reason?.replace('.reason.', '.advice.'); return key && has(key) ? t(key) : null; };

/** Alter der Signaturen als Strecke von heute bis zum Tag, an dem der Scanner nicht mehr gilt. */
function signatureAge(s) {
  const box = h('div', { class: 'sc-age' });
  if (!s.signaturesAt) return h('div', { class: 'sc-age' }, h('strong', {}, t('scanners.age.unknown')), h('p', { class: 'muted small' }, t(s.engineVersion ? 'scanners.age.unknownText' : 'scanners.age.notYet')));
  const days = Math.max(0, (Date.now() - new Date(s.signaturesAt).getTime()) / DAY);
  const { warnDays, maxDays } = s.settings;
  const state = days >= maxDays ? 'stale' : days >= warnDays ? 'aging' : 'fresh';
  box.style.setProperty('--sc-warn', Math.min(100, warnDays / maxDays * 100) + '%');
  box.style.setProperty('--sc-at', Math.min(100, days / maxDays * 100) + '%');
  box.append(h('strong', {}, t('scanners.age.' + state)), h('p', { class: 'muted small' }, t('scanners.age.from', { date: fmt.dateTimeShort(s.signaturesAt) })),
    h('div', { class: 'sc-scale', 'aria-hidden': 'true' }), h('div', { class: 'sc-marks', 'aria-hidden': 'true' }, h('span', {}, t('scanners.age.today')), warnDays < maxDays * 0.8 && warnDays > maxDays * 0.2 ? h('span', {}, t('scanners.age.days', { count: warnDays })) : h('span', {}), h('span', {}, t('scanners.age.days', { count: maxDays }))));
  return box;
}

function probes(s) {
  const test = s.tests[0];
  if (!test) return h('p', { class: 'muted' }, t(s.testing ? 'scanners.testing.text' : 'scanners.probes.none'));
  return h('ul', { class: 'sc-probes' }, STEPS.map((step) => {
    const x = test.steps.find(p => p.step === step);
    const state = !x ? 'open' : x.passed ? 'passed' : 'failed';
    const args = { size: fmt.bytes(s.settings.maxMegabytes * 1048576) };
    return h('li', { class: 'is-' + state }, icon({ passed: 'success', failed: 'critical', open: 'record' }[state], { size: 18 }),
      h('span', {}, t(`scanners.probe.${step}.${state}`, args), h('small', {}, state === 'failed' && x.reason ? t(x.reason) : t(`scanners.probe.${step}.why`, args))),
      h('span', { class: 'sc-took' }, x?.milliseconds >= 100 ? fmt.duration(x.milliseconds) : ''));
  }));
}

function scannerCard(s, manage, act) {
  const state = !s.enabled ? 'off' : s.testing && !s.ready ? 'testing' : s.ready ? 'ready' : 'broken';
  const tone = { ready: s.warnings.some(w => !w.endsWith('.demo')) ? 'warning' : 'good', broken: 'critical' }[state];
  const sentence = state === 'broken' && s.reason ? t(s.reason) : t('scanners.state.' + state + '.text');
  const about = [...new Set([t('scanners.kind.' + s.kind), s.engineVersion])].filter(x => x && x !== s.name).join(' · ');
  return card({ className: 'sc-card', id: 'scanner-' + s.id, body: [
    h('div', { class: 'sc-head' }, h('span', { class: ['sc-lamp', tone && 'tone-' + tone, state === 'testing' && 'is-testing'], 'aria-hidden': 'true' }, state === 'testing' ? spinner() : icon({ ready: 'shield', broken: 'alert', off: 'power' }[state], { size: 22 })),
      h('div', { class: 'sc-title' }, h('h2', {}, s.name), h('span', { class: 'muted small' }, about)),
      h('span', { class: 'row' }, chip(t('scanners.state.' + state), { tone }), chip(t(s.required ? 'scanners.required' : 'scanners.optional')))),
    h('div', { class: 'stack' }, h('p', { class: 'answer-text' }, sentence), state === 'broken' && advice(s.reason) ? notice('warning', advice(s.reason)) : null, s.warnings.map(w => notice(w.endsWith('.demo') ? 'info' : 'warning', t(w)))),
    s.enabled || s.tests.length ? h('div', { class: 'sc-columns' },
      h('div', {}, h('h3', {}, t('scanners.probes')), probes(s)),
      h('div', {}, h('h3', {}, t('scanners.age')), signatureAge(s),
        s.tests.length ? h('div', { class: 'sc-tests' }, h('h3', {}, t('scanners.history')), h('p', { class: 'sc-history' }, [...s.tests].reverse().map(x => h('span', { class: !x.ready && 'is-failed', title: fmt.dateTimeShort(x.at) + (x.reason ? ' – ' + t(x.reason) : '') }, icon(x.ready ? 'success' : 'critical', { size: 16, title: t(x.ready ? 'scanners.test.passed' : 'scanners.test.failed') }))), h('span', {}, t('scanners.lastTest'), ' ', ago(s.tests[0].at)))) : null)) : null,
    manage ? h('div', { class: 'sc-foot' },
      button({ label: s.testing ? 'scanners.testing' : 'scanners.test', icon: 'play', focus: 'test-' + s.id, disabled: s.testing, onClick: () => act.test(s) }),
      button({ label: 'scanners.settings', icon: 'settings', kind: 'quiet', focus: 'edit-' + s.id, onClick: () => act.edit(s) }),
      h('span', { class: 'grow' }),
      button({ icon: 'more', title: 'scanners.moreActions', kind: 'ghost', focus: 'more-' + s.id, onClick: (e) => menu(e.currentTarget, [
        { id: 'power', label: s.enabled ? 'scanners.disable' : 'scanners.enable', icon: 'power', onClick: () => act.enable(s, !s.enabled) },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, onClick: () => act.remove(s) }]) })) : null,
  ] });
}

/** Die Antwort oben: Kann gerade etwas geprüft werden? */
function overall(items) {
  const required = items.filter(s => s.enabled && s.required);
  const waiting = required.filter(s => !s.ready);
  const state = !required.length ? 'none' : !waiting.length ? 'ready' : waiting.every(s => s.testing || !s.tests.length) ? 'testing' : 'broken';
  return card({ body: h('div', { class: 'sc-overall' }, windfangStrip({ state: { ready: 'available', testing: 'checking', broken: 'held', none: 'draft' }[state] }),
    h('div', { class: 'stack stack-tight' }, h('p', { class: 'answer-title' }, t('scanners.overall.' + state)), h('p', { class: 'answer-text' }, t(`scanners.overall.${state}.text`, { names: fmt.list(waiting.map(s => s.name)), count: waiting.length })))) });
}

export default {
  id: 'scanners', route: '/scanner', sides: ['management'],
  nav: { section: 'scanners', label: 'ui.nav.scanners', icon: 'scan', order: 10, permission: 'scanners.view' },
  async render(el, ctx) {
    const manage = can('scanners.manage');
    let items = (await api.get('/scanners', { signal: ctx.signal })).items;
    const options = manage ? await api.get('/scanners/options', { signal: ctx.signal }) : null;
    const box = h('div', { class: 'stack' });
    const put = (s) => { items = items.some(x => x.id === s.id) ? items.map(x => (x.id === s.id ? s : x)) : [...items, s]; draw(); };
    const act = {
      async create() { const s = await edit(options); if (s) { toast(t('scanners.created', { name: s.name }), 'success'); put(s); refresh(); } },
      async edit(s) { const next = await edit(options, s); if (next) { put(next); refresh(); } },
      async test(s) { try { put(await api.post(`/scanners/${seg(s.id)}/test`)); } catch (e) { toast(e); } },
      async enable(s, enabled) {
        if (!enabled && !await confirm({ title: t('scanners.disable'), text: t('scanners.disableText', { name: s.name }), confirmLabel: 'scanners.disable' })) return;
        try { put(await api.patch('/scanners/' + seg(s.id), { enabled }, { version: s.version })); refresh(); } catch (e) { toast(e); }
      },
      async remove(s) {
        if (!await confirm({ title: t('scanners.delete'), text: t('scanners.deleteText', { name: s.name }), confirmLabel: 'ui.common.delete', danger: true })) return;
        try { await api.del('/scanners/' + seg(s.id), { version: s.version }); items = items.filter(x => x.id !== s.id); draw(); toast(t('scanners.deleted', { name: s.name }), 'success'); } catch (e) { toast(e); }
      },
    };
    function draw() {
      keepFocus(box, () => replace(box, items.length ? [overall(items), items.map(s => scannerCard(s, manage, act)), h('p', { class: 'muted small' }, t('scanners.honest'))]
        : card({ body: emptyState({ icon: 'scan', title: t('scanners.empty'), text: t('scanners.emptyText'), actions: manage ? [{ label: 'scanners.create', icon: 'plus', kind: 'primary', onClick: act.create }] : [] }) })), document.getElementById('main'));
    }
    let loading = null;
    /** Meldungen kommen dicht hintereinander; geladen wird immer nur einmal zugleich, danach noch einmal, wenn inzwischen etwas geschah. */
    async function refresh() {
      if (loading) { loading = 'again'; return; }
      do {
        loading = 'now';
        try { items = (await api.get('/scanners', { signal: ctx.signal, background: true })).items; draw(); } catch (e) { if (isAbort(e)) return; console.warn(e); }
      } while (loading === 'again');
      loading = null;
    }
    ctx.onDispose(live.on('scanners', refresh));
    ctx.onDispose(live.onResync(refresh));
    draw();
    el.append(pageHeader({ title: t('ui.nav.scanners'), subtitle: t('scanners.intro'), actions: manage && items.length ? [{ label: 'scanners.create', icon: 'plus', onClick: act.create }] : [] }), box);
    if (ctx.query.neu && manage) { ctx.setQuery({ neu: null }); act.create(); }
  },
};
