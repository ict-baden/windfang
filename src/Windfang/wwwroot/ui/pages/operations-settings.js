// SPDX-License-Identifier: MIT
// Einstellungen: Bereiche links, daneben ein Formular aus der Beschreibung des Servers. Module ergänzen eigene Ansichten mit registerSettings().

import { t, h, has, replace, api, seg, can, fmt, live, store, LANGUAGES, form, saveBar, card, pageHeader, toast, confirm, notice, emptyState, isAbort, errorNotice, loading, button, registerSearch, registerSettings } from '../kit.js';
import { scoreMatch } from '../util.js';
import { getSettingsView, getSettingsViews } from '../registry.js';
import { created, throwRest } from './security-users.js';

/** Zeitzonen des Browsers als Auswahl; extra: Werte, die auf jeden Fall dabei sind. */
export function timeZoneOptions(extra = []) {
  const known = typeof Intl.supportedValuesOf === 'function' ? Intl.supportedValuesOf('timeZone') : [];
  return [...new Set(['UTC', ...known, ...extra.filter(Boolean)])].sort().map(z => ({ value: z, text: z.replaceAll('_', ' ') }));
}

/** Feldbeschreibung des Servers → Feld des Formulars (null: braucht einen eigenen Editor). */
function toField(f, value) {
  const base = { name: f.name, label: f.labelKey, help: f.descriptionKey, optional: !f.required, maxLength: f.maxLength ?? undefined, min: f.min ?? undefined, max: f.max ?? undefined, unit: f.unitKey ? t(f.unitKey) : undefined, width: f.type === 'integer' || f.type === 'number' ? 'short' : undefined,
    locked: !!f.permission && !can(f.permission), lockedHint: 'ui.settings.needsPermission', lockedArgs: f.permission ? { permission: t('security.permission.' + f.permission) } : undefined };
  switch (f.type) {
    case 'string': return { ...base, type: 'text' };
    case 'text': return { ...base, type: 'textarea' };
    case 'integer': return { ...base, type: 'int' };
    case 'number': return { ...base, type: 'number' };
    case 'boolean': return { ...base, type: 'bool' };
    case 'enum': return { ...base, type: 'select', options: f.options.map(x => ({ value: x.value, label: x.labelKey })) };
    case 'list': return { ...base, type: 'chips', max: f.max ?? undefined };
    case 'secret': return { ...base, type: 'password', secretSet: !!value?.set, autocomplete: 'off' };
    case 'language': return { ...base, type: 'select', options: LANGUAGES.map(l => ({ value: l, text: fmt.languageName(l) })) };
    case 'timeZone': return { ...base, type: 'select', options: timeZoneOptions([value]) };
    case 'color': case 'email': case 'url': return { ...base, type: f.type };
    default: return null;
  }
}

registerSettings({
  id: 'operations.general',
  extra(el) { if (store.info.insecureTransport) el.append(notice('warning', t('operations.notice.insecure'))); },
});

/** Bereiche nach dem, womit man zu tun hat; innerhalb einer Gruppe in dieser Reihenfolge. Unbekannte stehen beim Server. */
const GROUPS = [
  ['server', ['operations.general', 'shipments.retention', 'operations.mail', 'operations.backup', 'operations.retention']],
  ['signIn', ['security.login', 'security.passwords', 'security.sessions']],
];
/** Alle Bereiche in ihrer Reihenfolge, als Sprachschlüssel. */
export const ORDER = GROUPS.flatMap(([, keys]) => keys.map(k => 'settings.' + k));
const place = (e) => { const i = ORDER.indexOf('settings.' + e.key); return i < 0 ? ORDER.length : i; };
const groupOf = (key) => GROUPS.find(([, keys]) => keys.includes(key))?.[0] || 'server';
const groupLabel = (group) => t('ui.settings.group.' + group);
const sectionHref = (key, field) => '#/verwaltung/einstellungen/' + seg(key) + (field ? '?feld=' + seg(field) : '');

/**
 * Bereiche und Felder, die zur Eingabe passen, das Beste zuerst; ein Treffer im Namen zählt vor einem in der Erklärung.
 * @param {Array<{key: string, labelKey: string, descriptionKey: string, fields: string[]}>} sections was der Server diesem Konto zeigt
 * @param {string} q
 */
export function findSettings(sections, q) {
  const rate = (name, about) => { const s = scoreMatch(name, q); return s > 0 ? s : scoreMatch(name + ' ' + about, q) > 0 ? 5 : 0; };
  const found = [];
  for (const s of sections) {
    const name = t(s.labelKey);
    const own = rate(name, t(s.descriptionKey));
    if (own) found.push({ score: own + 1, title: name, sub: groupLabel(groupOf(s.key)), href: sectionHref(s.key) });
    for (const field of s.fields) {
      const key = 'settings.' + s.key + '.' + field;
      const label = t(key);
      const score = rate(label, has(key + '.description') ? t(key + '.description') : '');
      if (score) found.push({ score, title: label, sub: name, href: sectionHref(s.key, field) });
    }
  }
  return found.sort((a, b) => b.score - a.score).slice(0, 8).map(({ score: _score, ...x }) => x);
}

/** Rechte, mit denen es überhaupt Bereiche gibt; welche es sind, sagt der Server. */
const PERMISSIONS = ['operations.settings', 'users.passwordPolicy', 'users.authentication', 'operations.mail', 'operations.backup'];

registerSearch({
  id: 'settings', order: 60, label: 'ui.nav.settings', icon: 'settings', permission: PERMISSIONS,
  search: async (q, signal) => findSettings((await api.get('/settings', { signal, background: true })).items, q),
});

export default {
  id: 'operations.settings', route: '/verwaltung/einstellungen/:key?',
  // welche Rechte es gibt, bestimmen die Bereiche; der Server zeigt nur die erlaubten
  nav: { section: 'operations', label: 'ui.nav.settings', icon: 'settings', order: 20, permission: PERMISSIONS },
  async render(el, ctx) {
    const { items } = await api.get('/settings', { signal: ctx.signal });
    const extra = getSettingsViews().filter(v => v.render && v.label && can(v.permission) && !items.some(i => i.key === v.id));
    const entries = [...items.map(i => ({ key: i.key, label: t(i.labelKey) })), ...extra.map(v => ({ key: v.id, label: t(v.label) }))].sort((a, b) => place(a) - place(b));
    el.append(pageHeader({ title: t('ui.nav.settings') }));
    if (!entries.length) { el.append(emptyState({ icon: 'settings', title: t('ui.table.empty') })); return; }
    const key = entries.some(e => e.key === ctx.params.key) ? ctx.params.key : entries[0].key;
    const body = h('div', { class: 'settings-body' }, loading());
    const groups = GROUPS.map(([group]) => /** @type {const} */ ([group, entries.filter(e => groupOf(e.key) === group)])).filter(([, list]) => list.length);
    // schmal statt der Liste; wer mit ungespeicherten Änderungen wählt und dann doch bleibt, sieht wieder den offenen Bereich
    const choice = h('select', { class: 'input settings-choice', 'aria-label': t('ui.settings.section'), onchange: () => { const to = choice.value; choice.value = key; if (to !== key) ctx.navigate(sectionHref(to)); } },
      groups.map(([group, list]) => h('optgroup', { label: groupLabel(group) }, list.map(e => h('option', { value: e.key, selected: e.key === key }, e.label)))));
    el.append(h('div', { class: 'settings' }, h('nav', { class: 'settings-nav', 'aria-label': t('ui.nav.settings') }, groups.map(([group, list]) => h('div', { class: 'settings-group' }, h('h2', { class: 'section-label' }, groupLabel(group)),
      list.map(e => h('a', { class: 'nav-item', href: sectionHref(e.key), 'aria-current': e.key === key ? 'page' : undefined }, h('span', { class: 'nav-label' }, e.label)))))), choice, body));
    ctx.title(entries.find(e => e.key === key).label);
    try { await section(body, ctx, key); } catch (e) { if (!isAbort(e)) replace(body, errorNotice(e, () => ctx.navigate(location.hash))); }
  },
};

async function section(body, ctx, key) {
  const view = getSettingsView(key);
  const url = '/settings/' + seg(key);
  let setting = view?.render && view.label ? null : await api.get(url, { signal: ctx.signal });
  if (view?.render) { replace(body); await view.render(body, ctx, setting); return; }
  const f = form({
    values: setting.value, onChange: () => bar.update(),
    fields: setting.fields.map((x) => { const own = view?.fields?.[x.name]; const made = toField(x, setting.value[x.name]); return own ? { ...made, name: x.name, label: x.labelKey, help: x.descriptionKey, ...own } : made; }).filter(Boolean),
  });
  const meta = h('p', { class: 'muted small' });
  const reset = button({ label: 'ui.settings.reset', icon: 'undo', size: 'small', kind: 'ghost', onClick: async () => {
    if (!await confirm({ title: t('ui.settings.reset'), text: t('ui.settings.resetText', { name: t(setting.labelKey) }), confirmLabel: 'ui.settings.reset' })) return;
    try { apply(await api.del(url, { version: setting.version })); toast(t('ui.common.saved'), 'success'); } catch (e) { toast(e); }
  } });
  const bar = saveBar({
    ctx, isDirty: f.isDirty, onReset: f.reset, onReload: async (keep) => apply(await api.get(url, { signal: ctx.signal }), keep),
    onSave: async () => {
      if (!f.getValues().ok) return;
      const sent = f.raw();
      try { const next = await api.put(url, { version: setting.version, value: f.changes() }); f.settle(sent); apply(next, true); toast(t('ui.common.saved'), 'success'); }
      catch (e) { if (e.fields) e.fields = Object.fromEntries(Object.entries(e.fields).map(([k, v]) => [k.replace(/^value\./, ''), v])); throwRest(f, e); }
    },
  });
  /** Übernimmt einen Stand vom Server. keep: Eigene, noch nicht gespeicherte Änderungen bleiben eingetragen. */
  function apply(next, keep = false) {
    setting = next;
    if (keep) f.rebase(next.value); else f.markSaved(next.value);
    bar.update();
    draw();
  }
  function draw() {
    meta.textContent = setting.updatedAt ? t('ui.settings.updated', { by: created(setting.updatedAt, setting.updatedBy) }) : t('ui.settings.defaults');
    reset.hidden = !setting.version;
  }
  const refresh = async () => {
    try {
      const next = await api.get(url, { signal: ctx.signal, background: true });
      if (next.version !== setting.version) { if (f.isDirty()) bar.outdated(); else apply(next); }
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  };
  ctx.onDispose(live.on('settings', (d) => { if (d?.key === key && d.version !== setting.version) refresh(); }));
  ctx.onDispose(live.onResync(refresh));
  draw();
  const more = h('div', { class: 'stack' });
  replace(body, card({ title: t(setting.labelKey), actions: [reset], body: [h('p', { class: 'muted settings-about' }, t(setting.descriptionKey)), f, bar, meta] }), more);
  view?.extra?.(more, ctx, setting, f);
  const wanted = ctx.query.feld && f.input(ctx.query.feld);
  if (wanted) requestAnimationFrame(() => { wanted.closest('.field')?.scrollIntoView({ block: 'center' }); (wanted.matches('input, select, textarea, button') ? wanted : wanted.querySelector('input, select, textarea, button'))?.focus({ preventScroll: true }); });
}
