// SPDX-License-Identifier: MIT
// Dateitypen: eigene anlegen, aus Beispieldateien vorschlagen lassen, und was die Prüfung schon kennt.

import { t, h, api, seg, can, live, fmt, form, card, dialog, toast, notice, confirm, replace, keepFocus, pageHeader, emptyState, chip, fileDrop, link, isAbort } from '../kit.js';
import { endings, typeName } from './routes-form.js';
import { throwRest } from './security-users.js';

/** So viel vom Anfang jeder Beispieldatei geht an den Server; mehr braucht der Vorschlag nicht. */
const HEAD = 64 * 1024;
const MAX_SAMPLES = 8;
const GROUPS = ['text', 'document', 'image', 'archive', 'program', 'other'];
const MB = 1048576;

/** „504b0304“ → „50 4B 03 04“ */
const spaced = (hex) => (hex || '').toUpperCase().replace(/(..)(?=.)/g, '$1 ');
/** Lesbarer Anfang, falls er einer ist: „CODESYS“. */
function readable(hex) {
  const text = (hex.match(/../g) || []).map(x => String.fromCharCode(parseInt(x, 16))).join('');
  return /^[\x21-\x7e]{3,}/.exec(text)?.[0] || null;
}

async function base64(blob) {
  const bytes = new Uint8Array(await blob.arrayBuffer());
  let text = '';
  for (let i = 0; i < bytes.length; i += 8192) text += String.fromCharCode(...bytes.subarray(i, i + 8192));
  return btoa(text);
}

/** Dialog für einen Typ. suggestion: Vorschlag aus Beispielen; samples: ihre Namen. */
function edit(containers, type, suggestion, samples) {
  const from = suggestion || type || { extensions: [], magic: '', container: null };
  const f = form({
    columns: 2,
    values: { name: type?.name || (suggestion?.extensions[0] ? t('filetypes.suggestedName', { extension: suggestion.extensions[0].toUpperCase() }) : ''), extensions: from.extensions, magic: spaced(from.magic), container: from.container || null, maxMegabytes: from.maxBytes ? Math.ceil(from.maxBytes / MB) : null },
    fields: [
      { name: 'name', type: 'text', label: 'filetypes.field.name', example: t('filetypes.field.name.example'), maxLength: 100, wide: true },
      { name: 'extensions', type: 'chips', label: 'filetypes.field.extensions', help: 'filetypes.field.extensions.help', wide: true },
      { name: 'container', type: 'select', label: 'filetypes.field.container', help: 'filetypes.field.container.help', optional: true, hideOptional: true, emptyLabel: 'filetypes.container.none', options: containers.map(c => ({ value: c, label: 'findings.type.' + c })) },
      { name: 'maxMegabytes', type: 'int', label: 'filetypes.field.maxMegabytes', unit: 'MB', min: 1, max: 100000000, optional: true },
      { name: 'magic', type: 'text', mono: true, label: 'filetypes.field.magic', help: 'filetypes.field.magic.help', example: '50 4B 03 04', maxLength: 191, optional: true, wide: true },
    ],
  });
  const remove = async (ctrl) => {
    if (!await confirm({ title: t('filetypes.delete'), text: t('filetypes.deleteText', { name: type.name }), confirmLabel: 'ui.common.delete', danger: true })) return false;
    await api.del('/file-types/' + seg(type.id), { version: type.version });
    toast(t('filetypes.deleted', { name: type.name }), 'success');
    ctrl.close(true);
    return true;
  };
  return dialog({
    title: type ? type.name : t('filetypes.create'), icon: 'file', size: 'wide', isDirty: () => f.isDirty() || !!suggestion,
    body: h('div', { class: 'stack' },
      suggestion ? h('div', { class: 'ft-hints' }, notice('success', t('filetypes.suggested', { count: samples.length, names: fmt.list(samples.slice(0, 3)) + (samples.length > 3 ? ' …' : '') })), suggestion.hints.map(x => notice(x === 'program' ? 'warning' : 'info', t('filetypes.hint.' + x)))) : h('p', { class: 'muted' }, t('filetypes.create.text')),
      f, type?.routes.length ? h('p', { class: 'muted small' }, t('filetypes.usedBy'), ' ', type.routes.map((r, i) => [i ? ', ' : null, link('#/strecken/' + seg(r.id), r.name)])) : null),
    actions: [type && !type.routes.length ? { label: 'ui.common.delete', icon: 'trash', kind: 'quiet', onClick: remove } : null, { label: 'ui.common.cancel', value: null }, { label: type ? 'ui.common.save' : 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const { maxMegabytes, ...rest } = v.values;
      const input = { ...rest, magic: rest.magic || '', maxBytes: maxMegabytes ? maxMegabytes * MB : null };
      try {
        const saved = type ? await api.patch('/file-types/' + seg(type.id), input, { version: type.version }) : await api.post('/file-types', input);
        toast(t(type ? 'ui.common.saved' : 'filetypes.created', { name: saved.name }), 'success');
        return saved;
      } catch (e) {
        if (e.fields?.maxBytes) e.fields.maxMegabytes = e.fields.maxBytes;
        return throwRest(f, e);
      }
    } }].filter(Boolean),
  }).closed;
}

function tile(type, open) {
  const word = readable(type.magic);
  const how = [type.container ? t('filetypes.tile.container', { container: t('findings.type.' + type.container) }) : null, !type.magic ? null : word ? t('filetypes.tile.word', { word }) : t('filetypes.tile.magic', { magic: spaced(type.magic.slice(0, 12)) + (type.magic.length > 12 ? ' …' : '') })].filter(Boolean);
  return h('li', {}, h('button', { type: 'button', class: 'ft-tile', 'data-focus': type.id, onclick: open }, h('span', { class: 'ft-sheet', 'aria-hidden': 'true' }, type.extensions[0].slice(0, 6)),
    h('strong', {}, type.name), h('span', { class: 'muted' }, [endings(type.extensions, 4), ...how].join(' · ') || null, how.length ? null : ' · ' + t('filetypes.tile.endingOnly')),
    h('span', { class: 'muted' }, type.routes.length ? t('filetypes.tile.routes', { count: type.routes.length }) : t('filetypes.tile.unused'))));
}

export default {
  id: 'filetypes', route: '/dateitypen/:id?', sides: ['management'],
  nav: { section: 'routes', label: 'ui.nav.filetypes', icon: 'file', order: 20, permission: 'routes.view' },
  async render(el, ctx) {
    const manage = can('routes.manage');
    const [known, own] = await Promise.all([api.get('/file-types/known', { signal: ctx.signal }), api.get('/file-types', { signal: ctx.signal })]);
    let items = own.items;
    const list = h('div', { class: 'stack' });
    const refresh = async () => { try { items = (await api.get('/file-types', { signal: ctx.signal, background: true })).items; draw(); } catch (e) { if (!isAbort(e)) console.warn(e); } };
    const open = async (type, suggestion, samples) => { if (await edit(known.containers, type, suggestion, samples)) refresh(); };
    async function suggest(files) {
      const taken = files.slice(0, MAX_SAMPLES);
      drop.setDisabled(true);
      try {
        const samples = await Promise.all(taken.map(async x => ({ name: x.name, size: x.size, head: await base64(x.slice(0, HEAD)) })));
        const answer = await api.post('/file-types/suggest', { samples });
        drop.setDisabled(false);
        await open(null, answer, taken.map(x => x.name));
      } catch (e) { toast(e); } finally { drop.setDisabled(false); }
    }
    const drop = fileDrop({ multiple: true, onFiles: suggest, text: t('filetypes.drop') });
    function draw() {
      keepFocus(list, () => replace(list, items.length ? h('ul', { class: 'ft-list' }, items.map(x => tile(x, () => (manage ? open(x) : null)))) : emptyState({ icon: 'file', title: t('filetypes.empty'), text: t('filetypes.emptyText') })), document.getElementById('main'));
    }
    draw();
    ctx.onDispose(live.on('routes', refresh));
    ctx.onDispose(live.onResync(refresh));
    const groups = GROUPS.map(g => ({ id: g, items: known.items.filter(k => k.group === g) })).filter(g => g.items.length);
    const types = { known: known.items, custom: [] };
    el.append(pageHeader({ title: t('ui.nav.filetypes'), subtitle: t('filetypes.intro'), actions: manage ? [{ label: 'filetypes.create', icon: 'plus', onClick: () => open(null) }] : [] }), h('div', { class: 'stack' },
      card({ title: t('filetypes.own'), body: list }),
      manage ? card({ title: t('filetypes.fromSample'), body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('filetypes.fromSample.text')), drop) }) : null,
      card({ title: t('filetypes.known'), body: h('div', { class: 'ft-known' }, h('p', { class: 'muted' }, t('filetypes.known.text')), groups.map(g => h('div', {}, h('h3', {}, t('routes.typeGroup.' + g.id)), h('div', { class: 'chips' }, g.items.map(k => chip(typeName(types, k.id) + (k.inspected ? '' : ' *'), { title: endings(k.extensions, 12) }))))), h('p', { class: 'muted small' }, t('filetypes.known.star'))) })));
    if (ctx.params.id) { const wanted = items.find(x => x.id === ctx.params.id); if (wanted && manage) open(wanted); }
  },
};
