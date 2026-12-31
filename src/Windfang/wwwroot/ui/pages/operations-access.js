// SPDX-License-Identifier: MIT
// Zugänge: Adressen und Zertifikate von Büro- und Anlagenseite. Ein ausgestelltes Zertifikat gilt sofort, ohne Neustart.

import { t, api, can, card, copyButton, dialog, download, fmt, form, h, isAbort, kv, live, notice, pageHeader, replace, sideName, statusDot, toast } from '../kit.js';
import { throwRest } from './security-users.js';

const FIELD = { office: 'officeUrl', plant: 'plantUrl' };

/** Port, auf dem eine Seite hört; an ihn hängt der Vorschlag für ihre Adresse. */
const portOf = (side) => /:(\d+)$/.exec(side.addresses[0] || '')?.[1];

/** Name aus einer Adresse, ohne eckige Klammern; null, wenn sie keine ist. */
export function hostOf(url) {
  try { return new URL(url).hostname.replace(/^\[|\]$/g, '') || null; } catch { return null; }
}

/** Vorschlag für die Adresse einer Seite aus dem Namen des Servers. */
export function suggestUrl(side, names) {
  const port = portOf(side);
  const plain = side.addresses[0]?.startsWith('http:');
  if (plain) return side.addresses[0];
  return names[0] && port ? 'https://' + names[0] + (port === '443' ? '' : ':' + port) : null;
}

/** Fragt nach den Adressen beider Seiten und den Namen im Zertifikat und speichert beides. true, wenn gespeichert ist. */
async function edit(a) {
  const settings = await api.get('/settings/operations.general');
  const own = a.sides.filter(s => s.ownAuthority);
  const issues = a.editable && own.length > 0;
  const known = own.flatMap(s => s.certificate?.names || []);
  /** Namen aus den Adressen der Seiten, deren Zertifikat der Server ausstellt. */
  const fromUrls = (v) => own.map(s => hostOf(v[FIELD[s.side]])).filter(Boolean);
  const values = Object.fromEntries(a.sides.map(s => [FIELD[s.side], s.publicUrl || suggestUrl(s, a.suggestedNames)]));
  let touched = false;
  const f = form({
    values: { ...values, names: [...new Set([...known, ...fromUrls(values)])] },
    onChange: (name, v) => {
      if (name === 'names') touched = true;
      else if (!touched && issues) f.setValues({ names: [...new Set([...known, ...fromUrls(v)])] });
    },
    fields: [
      ...a.sides.map(s => ({ name: FIELD[s.side], type: 'url', label: 'operations.access.url.' + s.side, help: 'operations.access.urlHelp', maxLength: 500, optional: !s.addresses.length })),
      issues ? { name: 'names', type: 'chips', label: 'operations.access.names', help: 'operations.access.namesHelp', max: 50 } : null,
    ],
  });
  return dialog({
    title: t('operations.access.edit'), icon: 'shield', size: 'wide', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t(issues ? 'operations.access.editText' : 'operations.access.editTextConfigured')), f),
    actions: [{ label: 'ui.common.cancel', value: false }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try {
        // Erst das Zertifikat: Passt ein Name nicht zur Zertifizierungsstelle, bleibt alles, wie es war.
        const names = v.values.names || [];
        if (issues && [...names].sort().join() !== [...new Set(known)].sort().join()) await api.post('/operations/access/certificate', { names });
        await api.put('/settings/operations.general', { value: { officeUrl: v.values.officeUrl || null, plantUrl: v.values.plantUrl || null } }, { version: settings.version });
        return true;
      } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

/** Zustand einer Seite in einem Wort. */
function state(s) {
  if (!s.addresses.length) return statusDot('neutral', t('operations.access.state.closed'));
  if (s.certificate) return new Date(s.certificate.notAfter) < new Date() ? statusDot('critical', t('operations.access.state.expired')) : statusDot('good', t('operations.access.state.open'));
  return s.addresses.every(x => x.startsWith('http:')) ? statusDot('good', t('operations.access.state.local')) : statusDot('warning', t('operations.access.state.noCertificate'));
}

const sideCard = (s) => card({
  title: sideName(s.side), body: h('div', { class: 'stack' }, state(s), kv([
    [t('operations.access.url'), s.publicUrl ? h('span', { class: 'row' }, h('a', { href: s.publicUrl, target: '_blank', rel: 'noopener' }, s.publicUrl), copyButton(s.publicUrl)) : null],
    [t('operations.access.listening'), s.addresses.join(', ')],
    s.certificate ? [t('operations.access.certificate'), h('span', {}, s.certificate.names.join(', ') || s.certificate.subject, h('span', { class: 'cell-under' }, t(s.ownAuthority ? 'operations.access.untilRenewed' : 'operations.access.until', { date: fmt.date(s.certificate.notAfter) })))] : null,
  ], { skipEmpty: true })),
});

export default {
  id: 'operations.access', route: '/verwaltung/zugaenge', nav: { section: 'operations', label: 'ui.nav.access', icon: 'network', order: 45, permission: 'operations.system' }, sides: ['management'],
  async render(el, ctx) {
    const box = h('div', { class: 'stack' });
    async function draw() {
      const a = await api.get('/operations/access', { signal: ctx.signal, background: true });
      const manage = can('operations.settings');
      const missing = a.sides.some(s => s.addresses.length && s.ownAuthority && !s.certificate);
      replace(box,
        pageHeader({ title: t('ui.nav.access'), subtitle: t('operations.access.intro'), actions: [manage && { label: 'operations.access.edit', icon: 'edit', kind: missing ? 'primary' : undefined, onClick: change }] }),
        missing ? notice('warning', t('operations.access.missing')) : null,
        h('div', { class: 'grid-2' }, a.sides.map(sideCard)),
        a.authority ? card({ title: t('operations.access.authority'), actions: [{ label: 'operations.access.download', icon: 'download', onClick: () => download('/operations/access/authority').catch(toast) }], body: h('div', { class: 'stack' },
          h('p', { class: 'muted' }, t('operations.access.authorityText')), kv([
            [t('operations.access.authorityFor'), a.authority.names.join(', ')], [t('operations.access.validUntil'), fmt.date(a.authority.notAfter)], [t('operations.access.fingerprint'), h('span', { class: 'mono hash' }, a.authority.sha256)],
          ], { skipEmpty: true })) }) : null);
      async function change() {
        try { if (await edit(a)) { toast(t('ui.common.saved'), 'success'); await draw(); } } catch (e) { toast(e); }
      }
    }
    const again = () => draw().catch((e) => { if (!isAbort(e)) console.warn(e); });
    ctx.onDispose(live.on('settings', again));
    ctx.onDispose(live.onResync(again));
    await draw();
    el.append(box);
  },
};
