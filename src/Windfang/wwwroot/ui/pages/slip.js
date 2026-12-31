// SPDX-License-Identifier: MIT
// Begleitzettel: ein Blatt je Sendung zum Drucken und Abzeichnen.

import { t, api, button, errorNotice, fmt, h, icon, isAbort, loading, notice, replace, seg, sideName, store } from '../kit.js';
import { decisionText, findingText, statements, typeName, vendorState } from './approval-statements.js';
import { releaseOf } from './shipments-words.js';

/** Eine Zeile aus Beschriftung und Wert; leere entfallen. */
const row = (label, value) => (value ? [h('dt', {}, t(label)), h('dd', {}, value)] : null);

function fileRow(f) {
  const findings = f.check?.findings || [];
  return h('li', {},
    h('p', { class: 'slip-name' }, f.name),
    h('p', {}, typeName(f) + ', ' + fmt.bytes(f.size) + '. ' + t('slip.verdict.' + (f.verdict || 'none'))),
    f.sha256 ? h('p', { class: 'slip-hash' }, 'SHA-256 ' + f.sha256) : null,
    h('p', {}, t('slip.vendor.' + vendorState(f))),
    findings.length ? h('ul', { class: 'slip-findings' }, findings.map(x => h('li', {}, findingText(x)))) : null);
}

function pickupText(p) {
  return t(p.form === 'package' ? 'slip.pickup.package' : 'slip.pickup.files', { person: p.actor.name, complete: p.complete, files: p.files }) + (p.confirmed ? ' ' + t('slip.pickup.confirmed', { count: p.confirmed }) : '');
}

/** Das Blatt selbst. */
export function slipSheet(e, identity) {
  const facts = statements(e);
  const release = releaseOf(e);
  const timed = (at, text, reason) => h('li', {}, h('time', { datetime: at }, fmt.dateTimeShort(at)), h('div', {}, text, reason ? h('p', { class: 'slip-reason' }, t('slip.reason', { reason })) : null));
  return h('article', { class: 'slip' },
    h('header', { class: 'slip-head' }, h('div', {}, h('p', { class: 'slip-kind' }, t('slip.title')), h('h1', {}, e.number), h('p', { class: 'slip-subject' }, e.subject)),
      h('p', { class: 'slip-way' }, h('span', {}, sideName(e.from)), icon('arrowRight', { size: 18 }), h('span', {}, sideName(e.to)))),
    h('p', { class: ['slip-state', 'slip-state-' + e.state] }, t('slip.state.' + e.state)),
    release ? h('p', { class: 'slip-release' }, release.text) : null,
    h('dl', { class: 'slip-data' }, row('slip.field.route', e.route.name), row('slip.field.sender', e.sender.name), row('slip.field.purpose', e.purpose), row('slip.field.submitted', e.submittedAt && fmt.dateTimeShort(e.submittedAt)),
      row('slip.field.expires', e.state === 'available' && e.expiresAt && fmt.dateTimeShort(e.expiresAt))),
    h('h2', {}, t('slip.files', { count: e.files.length })), h('ol', { class: 'slip-files' }, e.files.map(fileRow)),
    h('h2', {}, t('approval.checked')), facts.checked.length ? h('ul', { class: 'slip-facts' }, facts.checked.map(f => h('li', {}, f.text))) : h('p', {}, t('approval.checked.none')),
    h('h2', {}, t('approval.open')), h('ul', { class: 'slip-facts' }, facts.open.map(f => h('li', {}, f.text))),
    h('h2', {}, t('slip.decisions')), e.decisions.length ? h('ul', { class: 'slip-times' }, e.decisions.map(d => timed(d.at, decisionText(d), d.reason))) : h('p', {}, t('slip.noDecisions')),
    e.pickups.length ? [h('h2', {}, t('slip.pickups')), h('ul', { class: 'slip-times' }, e.pickups.map(p => timed(p.at, pickupText(p))))] : null,
    h('div', { class: 'slip-sign' }, h('p', {}, t('slip.sign.given')), h('p', {}, t('slip.sign.taken'))),
    h('footer', { class: 'slip-foot' }, h('p', {}, t('slip.limits')),
      h('p', {}, t('slip.printed', { server: identity?.name || store.info?.instanceName || 'Windfang', time: fmt.dateTimeShort(new Date()) })),
      identity ? h('p', {}, t('slip.fingerprint'), ' ', h('span', { class: 'slip-hash' }, identity.fingerprint)) : null));
}

export default {
  id: 'slip', route: '/begleitzettel/:id', sides: ['office', 'plant', 'management'], right: ['send', 'approve', 'inspect', 'collect', 'view', 'emergency'], parent: 'shipments',
  render(el, ctx) {
    ctx.title(t('slip.title'));
    const sheet = h('div', {}, loading());
    async function load() {
      try {
        // Ohne Fingerabdruck ist der Zettel immer noch einer; ihn braucht nur, wer ein Paket prüft.
        const [e, identity] = await Promise.all([api.get('/shipments/' + seg(ctx.params.id) + '/slip', { signal: ctx.signal }), api.get('/package/identity', { signal: ctx.signal }).catch((x) => { if (isAbort(x)) throw x; return null; })]);
        ctx.title(t('slip.heading', { number: e.number }));
        replace(sheet, e.submittedAt ? slipSheet(e, identity) : notice('info', t('slip.draft')));
      } catch (e) {
        if (isAbort(e)) return;
        if (e.key === 'common.notFound') ctx.missing(); else replace(sheet, errorNotice(e, load));
      }
    }
    el.append(h('div', { class: 'slip-bar' }, button({ icon: 'arrowLeft', label: 'ui.common.back', kind: 'ghost', onClick: () => history.back() }), button({ icon: 'slip', label: 'slip.print', kind: 'primary', onClick: () => window.print() })), sheet);
    return load();
  },
};
