// SPDX-License-Identifier: MIT
// Regeln einer Strecke: Felder für Assistent und Einzelansicht, Auswahl der Dateitypen, und dieselben Regeln in ganzen Sätzen.

import { t, h, fmt, icon, replace } from '../kit.js';

/** Gruppen der eingebauten Dateitypen, die zur Auswahl stehen. Skripte sind nie dabei: Sie bleiben immer gesperrt. */
const GROUPS = ['text', 'document', 'image', 'archive', 'program'];

/** Endungen, wie jemand sie liest: „.csv, .tsv“. */
export const endings = (list, max = 3) => list.slice(0, max).map(e => '.' + e).join(', ') + (list.length > max ? ' …' : '');

/** Name eines Dateityps. types: { known, custom } */
export function typeName(types, id) {
  return types.custom.find(c => c.id === id)?.name || (types.known.some(k => k.id === id) ? t('findings.type.' + id) : id);
}

/** Auswahl „alles, was die Prüfung kennt“ oder nur bestimmte Arten. Wert: Liste der Kennungen, leer für alles. */
function typePicker(types, o) {
  let chosen = new Set(o.value || []);
  let limited = chosen.size > 0;
  const root = /** @type {any} */ (h('div', { class: 'type-pick', role: 'group', 'aria-describedby': o.describedBy }));
  const name = o.id + '-all';
  const shown = (k) => ({ id: k.id, text: t('findings.type.' + k.id), extensions: k.extensions });
  // Was die Prüfung nur erkennt, steht eingeklappt am Ende: Es zu erlauben hilft nur, wo jemand Angehaltenes weitergeben darf
  const only = types.known.filter(k => !k.inspected && k.group !== 'script').map(shown);
  const groups = [{ id: 'own', items: types.custom.map(c => ({ id: c.id, text: c.name, extensions: c.extensions })) }, ...GROUPS.map(g => ({ id: g, items: types.known.filter(k => k.group === g && k.inspected).map(shown) }))].filter(g => g.items.length);
  const list = h('div', { class: 'type-pick' });
  const mode = (value, label, help) => h('label', { class: 'choice' }, h('input', { type: 'radio', name, checked: limited === value, disabled: o.disabled, onchange: () => { limited = value; drawList(); o.changed(); } }),
    h('span', { class: 'choice-text' }, h('span', {}, t(label)), h('span', { class: 'field-help' }, t(help))));
  function drawList() {
    list.hidden = !limited;
    const toggle = (i) => h('label', { class: 'type-toggle' }, h('input', { type: 'checkbox', checked: chosen.has(i.id), disabled: o.disabled, onchange: (e) => { if (e.target.checked) chosen.add(i.id); else chosen.delete(i.id); o.changed(); } }),
      h('span', {}, i.text, ' ', h('small', {}, endings(i.extensions, 2))));
    replace(list, limited ? [groups.map(g => h('fieldset', { class: 'type-group' }, h('legend', {}, t('routes.typeGroup.' + g.id), g.id === 'program' ? h('span', { class: 'muted small' }, t('routes.typeGroup.program.help')) : null), h('div', { class: 'type-row' }, g.items.map(toggle)))),
      h('details', { class: 'type-rest', open: only.some(i => chosen.has(i.id)) }, h('summary', {}, t('routes.typeGroup.rest')), h('p', { class: 'muted small' }, t('routes.typeGroup.rest.help')), h('div', { class: 'type-row' }, only.map(toggle)))] : null);
  }
  function draw() {
    replace(root, h('div', { class: 'choices choices-cards' }, mode(false, 'routes.types.all', 'routes.types.all.help'), mode(true, 'routes.types.some', 'routes.types.some.help')), list);
    drawList();
  }
  root.getValue = () => (limited ? [...chosen].sort() : []);
  /** „Nur diese“ ohne eine Auswahl hieße für den Server „alles“ – das Gegenteil des Gemeinten. */
  root.isEmpty = () => limited && !chosen.size;
  root.setValue = (v) => { chosen = new Set(v || []); limited = chosen.size > 0; draw(); };
  root.setDisabled = (b) => { o.disabled = b; draw(); };
  draw();
  return root;
}

const DECISION = ['always', 'whenNotice'];

/**
 * Felder in Gruppen: way, content, decision, limits. Namen wie in der API, Regeln der Prüfung mit „policy.“ davor.
 * @param {{known: object[], custom: object[]}} types
 * @param {{hasShipments?: boolean}} [route]
 */
export function ruleFields(types, route) {
  let picker;
  return {
    way: [
      { name: 'name', type: 'text', label: 'routes.field.name', example: t('routes.field.name.example'), maxLength: 100, wide: true },
      { name: 'from', type: 'radio', cards: true, label: 'routes.field.direction', wide: true, locked: !!route?.hasShipments, lockedHint: 'routes.field.direction.locked', options: [
        { value: 'office', label: 'routes.direction.toPlant', help: 'routes.direction.toPlant.help', icon: 'factory' }, { value: 'plant', label: 'routes.direction.toOffice', help: 'routes.direction.toOffice.help', icon: 'building' }] },
      { name: 'description', type: 'textarea', label: 'routes.field.description', help: 'routes.field.description.help', maxLength: 1000, rows: 2, optional: true, wide: true },
    ],
    content: [
      { name: 'policy.allowedTypes', type: 'custom', label: 'routes.field.allowedTypes', wide: true, optional: true, hideOptional: true, control: (o) => (picker = typePicker(types, o)), validate: () => (picker.isEmpty() ? 'routes.types.none' : null) },
      { name: 'maxMegabytes', type: 'int', label: 'routes.field.maxMegabytes', help: 'routes.field.maxMegabytes.help', unit: 'MB', min: 1, max: 10000000, optional: true },
      { name: 'policy.allowExecutables', type: 'bool', label: 'routes.field.allowExecutables', help: 'routes.field.allowExecutables.help', wide: true },
      { name: 'policy.allowActiveContent', type: 'bool', label: 'routes.field.allowActiveContent', help: 'routes.field.allowActiveContent.help', wide: true },
    ],
    decision: [
      { name: 'approval', type: 'radio', cards: true, label: 'routes.field.approval', wide: true, options: DECISION.map(x => ({ value: x, label: 'routes.approval.' + x, help: `routes.approval.${x}.help` })) },
      { name: 'availableDays', type: 'int', label: 'routes.field.availableDays', help: 'routes.field.availableDays.help', unit: t('routes.unit.days'), min: 1, max: 365 },
      { name: 'officeDecides', type: 'bool', label: 'routes.field.officeDecides', help: 'routes.field.officeDecides.help', wide: true },
      { name: 'allowUnchecked', type: 'bool', label: 'routes.field.allowUnchecked', help: 'routes.field.allowUnchecked.help', wide: true },
      { name: 'emergencyAllowed', type: 'bool', label: 'routes.field.emergencyAllowed', help: 'routes.field.emergencyAllowed.help', wide: true },
      { name: 'ownAllowed', type: 'bool', label: 'routes.field.ownAllowed', help: 'routes.field.ownAllowed.help', wide: true },
    ],
    limits: [
      { name: 'policy.maxDepth', type: 'int', label: 'routes.field.maxDepth', min: 1, max: 20 },
      { name: 'policy.maxEntries', type: 'int', label: 'routes.field.maxEntries', min: 1, max: 1000000 },
      { name: 'policy.maxExpandedMegabytes', type: 'int', label: 'routes.field.maxExpandedMegabytes', help: 'routes.field.maxExpandedMegabytes.help', unit: 'MB', min: 1, max: 1000000 },
      { name: 'policy.maxRatio', type: 'int', label: 'routes.field.maxRatio', help: 'routes.field.maxRatio.help', min: 2, max: 100000 },
      { name: 'policy.timeoutMinutes', type: 'int', label: 'routes.field.timeoutMinutes', unit: t('routes.unit.minutes'), min: 1, max: 240 },
      { name: 'policy.trustedCertificates', type: 'chips', label: 'routes.field.trustedCertificates', help: 'routes.field.trustedCertificates.help', optional: true, wide: true },
    ],
  };
}

/** Werte einer Strecke für das Formular: Regeln der Prüfung als „policy.…“. */
export function flat(route) {
  const { policy, ...rest } = route;
  return { ...rest, ...Object.fromEntries(Object.entries(policy).map(([k, v]) => ['policy.' + k, v])) };
}

/** Zurück in die Form der API. Regeln der Prüfung gehen immer vollständig hin. */
export function nested(values, policy) {
  const out = {};
  const rules = {};
  for (const [k, v] of Object.entries(values)) if (k.startsWith('policy.')) rules[k.slice(7)] = v; else out[k] = v;
  return Object.keys(rules).length ? { ...out, policy: { ...policy, ...rules } } : out;
}

/** Was die Regeln bedeuten, in ganzen Sätzen: So lässt sich eine Strecke vorlesen, bevor sie in Betrieb geht. */
export function ruleList(route, types) {
  const from = route.from === 'office' ? 'office' : 'plant';
  const p = route.policy;
  const kinds = p.allowedTypes.map(id => typeName(types, id));
  const item = (name, text, small, warning) => h('li', { class: warning && 'is-warning' }, h('span', { class: 'rule-icon', 'aria-hidden': 'true' }, icon(name, { size: 17 })), h('span', { class: 'rule-text' }, text, small ? h('small', {}, small) : null));
  return h('ul', { class: 'rule-list' },
    item('send', t('routes.rule.from.' + from), route.maxMegabytes ? t('routes.rule.max', { size: fmt.bytes(route.maxMegabytes * 1048576) }) : null),
    item('file', kinds.length ? t('routes.rule.types', { types: fmt.list(kinds.slice(0, 6)) + (kinds.length > 6 ? ' …' : '') }) : t('routes.rule.allTypes'), t(p.allowExecutables ? 'routes.rule.executables' : 'routes.rule.noExecutables'), false),
    p.allowActiveContent ? item('alert', t('routes.rule.activeContent'), null, true) : null,
    item('stamp', t(`routes.rule.approval.${route.approval}`), t(route.officeDecides ? 'routes.rule.bothDecide' : 'routes.rule.plantDecides')),
    route.ownAllowed ? item('alert', t('routes.rule.own'), null, true) : item('users', t('routes.rule.fourEyes')),
    route.allowUnchecked ? item('alert', t('routes.rule.unchecked'), null, true) : null,
    route.emergencyAllowed ? item('alert', t('routes.rule.emergency'), null, true) : null,
    item('pickup', t('routes.rule.to.' + (from === 'office' ? 'plant' : 'office'), { days: route.availableDays })));
}
