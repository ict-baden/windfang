// SPDX-License-Identifier: MIT
// Alarme: Regeln (wer wird wann benachrichtigt) und Webhook-Ziele.

import {
  t, h, replace, api, seg, can, fmt, dataList, table, form, saveBar, pageHeader, breadcrumb, card, tabs, dialog, confirm, confirmDangerous, toast, notice, statusDot, button, copyButton, personPicker, showBulkResult,
  ago, isAbort, registerSearch, roleName,
} from '../kit.js';
import { SEVERITIES, choices, named, typeName } from './operations-common.js';
import { throwRest } from './security-users.js';

const RULES = '/verwaltung/alarme';
const HOOKS = '/verwaltung/webhooks';
const rulePath = (id) => '#' + RULES + '/' + seg(id);
const MAIL = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

registerSearch({
  id: 'alerts.rules', order: 90, label: 'alerts.rules', icon: 'bell', permission: 'operations.alertsView',
  search: async (q, signal) => (await api.get('/alert-rules', { query: { q, limit: 5 }, signal, background: true })).items.map(r => ({ title: r.name, sub: when(r.definition), href: rulePath(r.id) })),
});

/** Auslöser einer Regel als Text. */
function when(d) {
  return [
    d.events && (d.events.types.length ? d.events.types.map(typeName).join(', ') : t('alerts.when.events', { severity: named('events.severity.', d.events.minSeverity) })),
    d.taskFailed && t('alerts.when.task'), d.storageBelowGigabytes != null && t('alerts.when.storage', { size: d.storageBelowGigabytes }),
  ].filter(Boolean).join(' · ');
}

/** Name eines Empfängers; eingebaute Rollen kommen als Sprachschlüssel. */
const recipientName = (name) => (name == null ? t('alerts.recipientGone') : roleName({ name, nameKey: name }) || name);

function recipients(r) {
  const names = [...r.recipientNames.map(recipientName), ...(r.definition.webhookIds.length ? [t('alerts.webhookCount', { count: r.definition.webhookIds.length })] : [])];
  return names.length > 3 ? t('ui.list.filterCount', { first: names.slice(0, 2).join(', '), more: names.length - 2 }) : names.join(', ');
}

/** Umschalter zwischen Regeln und Zielen. */
const switcher = (ctx, active) => tabs({ items: [{ id: RULES, label: 'alerts.rules' }, { id: HOOKS, label: 'alerts.webhooks' }], active, label: t('alerts.nav'), onChange: (id) => ctx.navigate('#' + id) });

/** Schickt einen Testalarm an alle Empfänger der Regel. */
async function sendTest(r) {
  if (!await confirm({ title: t('alerts.test'), text: t('alerts.testText', { name: r.name, recipients: recipients(r) }), confirmLabel: 'alerts.test' })) return;
  try {
    const { id } = await api.post('/alert-rules/' + seg(r.id) + '/test');
    toast(t('alerts.testSent'), 'success', { action: { label: 'alerts.testShow', onClick: () => { location.hash = '#/verwaltung/alarmverlauf/' + seg(id); } } });
  } catch (e) { toast(e); }
}

const rules = {
  id: 'operations.alerts', route: RULES, nav: { section: 'operations', label: 'alerts.nav', icon: 'bell', order: 24, permission: 'operations.alertsView' },
  render(el, ctx) {
    const edit = can('operations.alerts');
    const run = (action) => (ids) => api.post('/alert-rules/bulk', { action, ids });
    const one = (action, r) => run(action)([r.id]).then(x => { showBulkResult(x, () => r.name, 'alerts.done.' + action); list.reload(); }).catch(toast);
    const askDelete = (list) => ({ title: t('alerts.delete', { count: list.length }), text: t('alerts.deleteText'), confirmLabel: 'ui.common.delete' });
    const list = dataList({
      id: 'operations.alerts', ctx, path: '/alert-rules', sort: 'name', label: t('alerts.rules'), href: (r) => rulePath(r.id),
      columns: [
        { key: 'name', label: 'alerts.field.name', primary: true, sort: true, minWidth: 180 },
        { key: 'enabled', label: 'alerts.field.state', width: 130, hideBelow: 500, render: (r) => statusDot(r.enabled ? 'good' : 'off', t(r.enabled ? 'alerts.on' : 'alerts.off')), under: (r) => (r.enabled ? null : t('alerts.off')) },
        { key: 'when', label: 'alerts.field.when', width: 360, wrap: true, hideBelow: 760, render: (r) => when(r.definition), under: (r) => when(r.definition) },
        { key: 'recipients', label: 'alerts.field.recipients', width: 260, wrap: true, hideBelow: 950, render: recipients },
        { key: 'lastAt', label: 'alerts.field.last', width: 150, hideBelow: 1200, render: (r) => ago(r.lastAt, t('alerts.never')) },
        { key: 'updatedAt', label: 'alerts.field.updated', width: 200, sort: true, sortDesc: true, hidden: true, render: (r) => fmt.dateTimeShort(r.updatedAt) + (r.updatedBy?.name ? ' · ' + r.updatedBy.name : '') },
      ],
      filters: [{ name: 'enabled', type: 'select', label: 'alerts.field.state', pinned: true, options: [{ value: 'true', label: 'alerts.on' }, { value: 'false', label: 'alerts.off' }] }],
      bulk: edit ? [
        { id: 'enable', label: 'alerts.enable', icon: 'check', run: run('enable'), done: 'alerts.done.enable' }, { id: 'disable', label: 'alerts.disable', icon: 'block', run: run('disable'), done: 'alerts.done.disable' },
        { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, confirm: askDelete, run: run('delete'), done: 'alerts.done.delete' }] : [],
      rowActions: (r) => (edit ? [
        { label: 'alerts.test', icon: 'mail', onClick: () => sendTest(r) }, { label: 'alerts.duplicate', icon: 'copy', onClick: () => ctx.navigate('#' + RULES + '/neu?von=' + seg(r.id)) },
        r.enabled ? { label: 'alerts.disable', icon: 'block', onClick: () => one('disable', r) } : { label: 'alerts.enable', icon: 'check', onClick: () => one('enable', r) },
        { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: async () => { if (await confirm({ ...askDelete([r]), danger: true })) one('delete', r); } }] : []),
      empty: { icon: 'bell', title: t('alerts.rulesEmpty'), text: t('alerts.rulesEmptyText'), actions: edit ? [{ label: 'alerts.create', kind: 'primary', icon: 'plus', onClick: () => ctx.navigate('#' + RULES + '/neu') }] : [] },
    });
    const hint = h('div');
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('alerts.nav'), subtitle: t('alerts.rulesIntro'), actions: edit ? [{ label: 'alerts.create', icon: 'plus', kind: 'primary', onClick: () => ctx.navigate('#' + RULES + '/neu') }] : [] }), switcher(ctx, RULES), hint, list);
    api.get('/alert-rules/options', { signal: ctx.signal, background: true }).then(o => {
      if (!o.mailConfigured) hint.append(notice('warning', t('alerts.noMailServer'), can('operations.mail') ? { label: 'mail.setup', onClick: () => ctx.navigate('#/verwaltung/einstellungen/operations.mail') } : undefined));
    }).catch(e => { if (!isAbort(e)) console.warn(e); });
  },
};

/** Empfänger der API ↔ Einträge des Personenwählers. */
const toPeople = (rule) => rule.definition.recipients.map((r, i) => ({ id: r.userId || r.groupId || r.roleId || r.address, kind: r.userId ? 'user' : r.groupId ? 'group' : r.roleId ? 'role' : 'address', name: recipientName(rule.recipientNames[i]) }));
const fromPeople = (list) => list.map(p => ({ [p.kind === 'address' ? 'address' : p.kind + 'Id']: p.id }));

function recipientPicker({ id, value, changed, describedBy, disabled }) {
  const picker = /** @type {any} */ (personPicker({
    id, labelledBy: id + '-label', describedBy, values: value || [], disabled, onChange: changed,
    free: (text) => (MAIL.test(text) ? { id: text, kind: 'address', name: text, detail: t('alerts.recipientAddress') } : null),
    search: async (q, signal) => {
      const [people, roles] = await Promise.all([api.get('/principals', { query: { q, limit: 20 }, signal }), can('roles.manage') ? api.get('/roles', { query: { q, limit: 5 }, signal }) : { items: [] }]);
      return { items: [...people.items.filter(p => p.kind !== 'apiClient'), ...roles.items.map(r => ({ id: r.id, kind: 'role', name: roleName(r), detail: t('alerts.recipientRole') }))], more: people.more };
    },
  }));
  picker.getValue = picker.getValues;
  picker.setValue = picker.setValues;
  return picker;
}

/** Textfeld mit Platzhaltern zum Einfügen. */
function bodyInput(options) {
  return ({ id, value, changed, describedBy, disabled }) => {
    const area = /** @type {HTMLTextAreaElement} */ (h('textarea', { class: 'input', id, rows: 9, maxlength: 10000, 'aria-describedby': describedBy, 'aria-labelledby': id + '-label', disabled }));
    area.value = value ?? '';
    area.addEventListener('input', changed);
    const insert = (name) => { area.setRangeText('{' + name + '}', area.selectionStart, area.selectionEnd, 'end'); area.focus(); changed(); };
    const box = /** @type {any} */ (h('div', { class: 'stack stack-tight' }, area, h('details', { class: 'help' }, h('summary', {}, t('alerts.placeholders')),
      h('ul', { class: 'token-list' }, options.placeholders.map(p => h('li', {}, button({ text: '{' + p + '}', size: 'small', disabled, onClick: () => insert(p) }), h('span', { class: 'muted small' }, t('alerts.placeholder.' + p))))))));
    box.getValue = () => area.value;
    box.setValue = (v) => { area.value = v ?? ''; };
    return box;
  };
}

const EMPTY = { events: { minSeverity: 'error', types: [], sources: [] }, taskFailed: false, storageBelowGigabytes: null, recipients: [], webhookIds: [], cooldownMinutes: 15, recovery: true };

/** Regel → Werte des Formulars. */
function values(rule, options) {
  const d = rule.definition;
  return {
    name: rule.name, enabled: rule.enabled, onEvents: !!d.events, minSeverity: d.events?.minSeverity || 'error', types: d.events?.types || [], sources: d.events?.sources || [],
    taskFailed: d.taskFailed, onStorage: d.storageBelowGigabytes != null, storageBelowGigabytes: d.storageBelowGigabytes ?? 5,
    recipients: toPeople(rule), webhookIds: d.webhookIds, senderName: d.senderName, ownText: !!(d.subject || d.body), subject: d.subject || options.subject, body: d.body || options.body, cooldownMinutes: d.cooldownMinutes, recovery: d.recovery,
  };
}

/** Werte des Formulars → Anfrage. */
function input(v) {
  return { name: v.name, enabled: v.enabled, definition: {
    events: v.onEvents ? { minSeverity: v.minSeverity, types: v.types, sources: v.sources } : null,
    taskFailed: v.taskFailed, storageBelowGigabytes: v.onStorage ? v.storageBelowGigabytes : null,
    recipients: fromPeople(v.recipients), webhookIds: v.webhookIds || [], subject: v.ownText ? v.subject : null, body: v.ownText ? v.body : null, senderName: v.senderName, cooldownMinutes: v.cooldownMinutes, recovery: v.recovery } };
}

function fields(options, hooks) {
  const by = (name) => 'definition.' + name;
  const minutes = t('common.unit.minutes');
  const gone = () => t('alerts.choiceGone');
  const list = (items, text) => items.map(x => ({ value: x.id ?? x, text: text(x) })).sort((a, b) => a.text.localeCompare(b.text));
  return [
    { name: 'name', type: 'text', label: 'alerts.field.name', maxLength: 100, wide: true },
    { name: 'enabled', type: 'bool', label: 'alerts.field.enabled', wide: true },
    { type: 'heading', label: 'alerts.section.when', help: 'alerts.section.whenHelp' },
    { name: 'onEvents', type: 'bool', label: 'alerts.field.onEvents', help: 'alerts.field.onEventsHelp', wide: true },
    { name: 'minSeverity', field: by('events.minSeverity'), type: 'select', label: 'alerts.field.minSeverity', options: choices(SEVERITIES, 'events.severity.'), visibleIf: (v) => v.onEvents, wide: true, width: 'medium' },
    { name: 'types', field: by('events.types'), type: 'multi', label: 'alerts.field.types', help: 'alerts.field.allIfEmpty', optional: true, hideOptional: true, scroll: true, options: list(options.types, typeName), textOf: typeName, visibleIf: (v) => v.onEvents },
    { name: 'sources', field: by('events.sources'), type: 'multi', label: 'alerts.field.sources', help: 'alerts.field.allIfEmpty', optional: true, hideOptional: true, scroll: true, options: list(options.sources, x => named('audit.area.', x)), textOf: (x) => named('audit.area.', x), visibleIf: (v) => v.onEvents },
    { name: 'onStorage', type: 'bool', label: 'alerts.field.onStorage', help: 'alerts.field.onStorageHelp', newRow: true },
    { name: 'storageBelowGigabytes', field: by('storageBelowGigabytes'), type: 'int', label: 'alerts.field.lessThan', min: 1, max: 100000, unit: t('common.unit.gigabytes'), width: 'short', visibleIf: (v) => v.onStorage },
    { name: 'taskFailed', field: by('taskFailed'), type: 'bool', label: 'alerts.field.onTask', help: 'alerts.field.onTaskHelp', wide: true },
    { type: 'heading', label: 'alerts.section.who' },
    { name: 'recipients', field: by('recipients'), type: 'custom', label: 'alerts.field.recipients', optional: true, hideOptional: true, help: 'alerts.field.recipientsHelp', control: recipientPicker, wide: true },
    { name: 'webhookIds', field: by('webhookIds'), type: 'multi', label: 'alerts.webhooks', optional: true, hideOptional: true, scroll: true, options: hooks.map(x => ({ value: x.id, text: x.name, helpText: x.enabled ? undefined : t('alerts.off') })), textOf: gone, emptyText: t('alerts.webhooksNone') },
    { name: 'senderName', field: by('senderName'), type: 'text', label: 'alerts.field.senderName', optional: true, maxLength: 100, help: 'alerts.field.senderNameHelp' },
    { type: 'heading', label: 'alerts.section.repeat' },
    { name: 'cooldownMinutes', field: by('cooldownMinutes'), type: 'int', label: 'alerts.field.cooldown', min: 0, max: 10080, unit: minutes, width: 'short', help: 'alerts.field.cooldownHelp' },
    { name: 'recovery', field: by('recovery'), type: 'bool', label: 'alerts.field.recovery', help: 'alerts.field.recoveryHelp' },
    { type: 'heading', label: 'alerts.section.text' },
    { name: 'ownText', type: 'bool', label: 'alerts.field.ownText', help: 'alerts.field.ownTextHelp', wide: true },
    { name: 'subject', field: by('subject'), type: 'text', label: 'alerts.field.subject', maxLength: 300, wide: true, visibleIf: (v) => v.ownText },
    { name: 'body', field: by('body'), type: 'custom', label: 'alerts.field.body', wide: true, visibleIf: (v) => v.ownText, control: bodyInput(options) },
  ];
}

const rule = {
  id: 'operations.alertRule', parent: 'operations.alerts', route: RULES + '/:id', permission: 'operations.alertsView', narrow: true,
  async render(el, ctx) {
    const fresh = ctx.params.id === 'neu';
    const url = '/alert-rules/' + seg(ctx.params.id);
    const source = fresh ? ctx.query.von : null;
    let [current, options, hooks] = await Promise.all([
      !fresh ? api.get(url, { signal: ctx.signal }) : source ? api.get('/alert-rules/' + seg(source), { signal: ctx.signal }) : { name: '', enabled: true, definition: EMPTY, recipientNames: [] },
      api.get('/alert-rules/options', { signal: ctx.signal }), api.get('/webhooks', { signal: ctx.signal }).then(r => r.items)]);
    if (source) current = { ...current, name: t('alerts.copyName', { name: current.name }) };
    const edit = can('operations.alerts');
    const f = form({ columns: 2, values: values(current, options), fields: fields(options, hooks), disabled: !edit, onChange: () => bar?.update() });
    const head = h('div');
    let bar = null;
    async function save() {
      const v = f.getValues();
      if (!v.ok) return false;
      try {
        if (fresh) {
          const made = await api.post('/alert-rules', input(v.values));
          ctx.guard(() => false);
          toast(t('alerts.created', { name: made.name }), 'success');
          ctx.navigate(rulePath(made.id));
        } else {
          const sent = f.raw();
          const next = await api.put(url, input(v.values), { version: current.version });
          f.settle(sent);
          apply(next, true);
          toast(t('ui.common.saved'), 'success');
        }
        return true;
      } catch (e) { return throwRest(f, e); }
    }
    /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
    function apply(next, keep = false) {
      current = next;
      if (keep) f.rebase(values(next, options)); else f.markSaved(values(next, options));
      bar.update();
      draw();
    }
    function draw() {
      const title = fresh ? t('alerts.create') : current.name;
      ctx.title(title);
      replace(head, breadcrumb([{ text: t('alerts.nav'), href: ctx.listHref(RULES) }, { text: title }]), pageHeader({
        title, icon: 'bell', subtitle: fresh ? t('alerts.createIntro') : h('span', { class: 'row' }, statusDot(current.enabled ? 'good' : 'off', t(current.enabled ? 'alerts.on' : 'alerts.off')), h('span', {}, t('alerts.field.last'), ': ', ago(current.lastAt, t('alerts.never')))),
        actions: !edit || fresh ? [] : [{ label: 'alerts.test', icon: 'mail', focus: 'test', onClick: () => (f.isDirty() ? toast(t('alerts.testSaveFirst'), 'warning') : sendTest(current)) },
          { label: 'alerts.duplicate', icon: 'copy', focus: 'copy', onClick: () => ctx.navigate('#' + RULES + '/neu?von=' + seg(current.id)) }, { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: remove }],
      }), options.mailConfigured ? null : notice('warning', t('alerts.noMailServer')));
    }
    async function remove() {
      if (!await confirm({ title: t('alerts.delete', { count: 1 }), text: t('alerts.deleteText'), confirmLabel: 'ui.common.delete', danger: true })) return;
      try { await api.del(url); ctx.guard(() => false); toast(t('alerts.done.delete', { count: 1 }), 'success'); ctx.navigate(ctx.listHref(RULES)); } catch (e) { toast(e); }
    }
    draw();
    if (fresh) {
      ctx.guard(() => f.isDirty());
      const error = h('div');
      const go = async () => { replace(error); try { await save(); } catch (e) { if (!isAbort(e)) replace(error, notice('error', typeof e === 'string' ? e : e.message)); } };
      const create = button({ label: 'ui.common.create', icon: 'check', kind: 'primary', onClick: go });
      ctx.onSave(go);
      el.append(head, card({ body: [f, error, h('div', { class: 'form-actions' }, button({ label: 'ui.common.cancel', onClick: () => ctx.navigate(ctx.listHref(RULES)) }), create)] }));
      f.focusFirst();
    } else {
      bar = saveBar({ ctx, isDirty: f.isDirty, onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep), onSave: async () => { await save(); } });
      el.append(head, card({ body: edit ? [f, bar] : f }));
    }
  },
};

/** Zeigt das Geheimnis eines Ziels; es ist nur dieses eine Mal zu sehen. */
function showSecret(name, secret) {
  return dialog({
    title: t('alerts.webhook.secretTitle', { name }), icon: 'key', dismissable: false, isDirty: () => true,
    body: h('div', { class: 'stack' }, notice('warning', t('alerts.webhook.secretOnce')), h('div', { class: 'secret-box' }, h('code', { class: 'mono', dataset: { secret: 'webhook' } }, secret), copyButton(secret)), h('p', { class: 'muted small' }, t('alerts.webhook.secretUse'))),
    actions: [{ label: 'alerts.webhook.secretSaved', kind: 'primary', submit: true, value: true }],
  }).closed;
}

const webhooks = {
  id: 'operations.webhooks', parent: 'operations.alerts', route: HOOKS, permission: 'operations.alertsView',
  async render(el, ctx) {
    const edit = can('operations.alerts');
    const load = () => api.get('/webhooks', { signal: ctx.signal }).then(r => r.items);
    const reload = async () => { try { list.update(await load()); } catch (e) { if (!isAbort(e)) toast(e); } };
    async function change(x) {
      const f = form({ values: x || {}, fields: [
        { name: 'name', type: 'text', label: 'alerts.field.name', maxLength: 100 },
        { name: 'url', type: 'url', label: 'alerts.webhook.url', maxLength: 2000, help: 'alerts.webhook.urlHelp', example: 'https://service.example/windfang' },
        { name: 'enabled', type: 'bool', label: 'alerts.field.enabled', default: true },
      ] });
      const r = await dialog({
        title: t(x ? 'alerts.webhook.edit' : 'alerts.webhook.create'), icon: 'link', body: f,
        actions: [{ label: 'ui.common.cancel', value: null }, { label: x ? 'ui.common.save' : 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
          const v = f.getValues();
          if (!v.ok) return false;
          try { return await (x ? api.put('/webhooks/' + seg(x.id), v.values, { version: x.version }) : api.post('/webhooks', v.values)); } catch (e) { return throwRest(f, e); }
        } }],
      }).closed;
      if (!r) return;
      reload();
      if (r.secret) await showSecret(r.webhook.name, r.secret);
    }
    async function renew(x) {
      if (!await confirm({ title: t('alerts.webhook.renew'), text: t('alerts.webhook.renewText', { name: x.name }), confirmLabel: 'alerts.webhook.renew' })) return;
      try { const r = await api.post('/webhooks/' + seg(x.id) + '/secret'); reload(); await showSecret(x.name, r.secret); } catch (e) { toast(e); }
    }
    async function remove(x) {
      if (!await confirmDangerous({ title: t('alerts.webhook.delete'), text: t('alerts.webhook.deleteText'), typeToConfirm: x.name, confirmLabel: 'ui.common.delete' })) return;
      try { await api.del('/webhooks/' + seg(x.id)); reload(); } catch (e) { toast(e); }
    }
    const list = table({
      rows: await load(), label: t('alerts.webhooks'), onRowClick: edit ? change : undefined, sort: { key: 'name' },
      columns: [
        { key: 'name', label: 'alerts.field.name', minWidth: 180 }, { key: 'url', label: 'alerts.webhook.url', width: 380, hideBelow: 640, wrap: true, mono: true, under: (x) => x.url },
        { key: 'enabled', label: 'alerts.field.state', width: 130, hideBelow: 500, value: (x) => t(x.enabled ? 'alerts.on' : 'alerts.off'), render: (x) => statusDot(x.enabled ? 'good' : 'off', t(x.enabled ? 'alerts.on' : 'alerts.off')) },
        { key: 'updatedAt', label: 'alerts.field.updated', width: 150, format: 'dateTime', hideBelow: 1000 },
      ],
      rowActions: edit ? [{ id: 'edit', label: 'ui.common.edit', icon: 'edit', onClick: change }, { id: 'renew', label: 'alerts.webhook.renew', icon: 'key', onClick: renew }, { id: 'delete', label: 'ui.common.delete', icon: 'trash', danger: true, onClick: remove }] : undefined,
      empty: { icon: 'link', title: t('alerts.webhook.empty'), text: t('alerts.webhook.emptyText') },
    });
    el.append(pageHeader({ title: t('alerts.nav'), subtitle: t('alerts.webhook.intro'), actions: edit ? [{ label: 'alerts.webhook.create', icon: 'plus', kind: 'primary', onClick: () => change(null) }] : [] }), switcher(ctx, HOOKS), list);
  },
};

export default [rules, rule, webhooks];
