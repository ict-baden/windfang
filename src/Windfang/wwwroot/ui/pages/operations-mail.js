// SPDX-License-Identifier: MIT
// E-Mail: Verlauf des Versands, Testmail, Knopf „Testmail“ unter den Einstellungen des Mailservers.

import { t, h, api, seg, fmt, store, dataList, pageHeader, form, dialog, card, button, errorText, isAbort, notice, toast, registerSettings } from '../kit.js';
import { choices, deliveryStatus, named } from './operations-common.js';
import { throwRest } from './security-users.js';

/** Alles, was der Server verschickt. */
export const MAIL_KINDS = ['alert', 'shipment', 'lateThreat', 'shipmentWaiting', 'shipmentHeld', 'shipmentReady', 'shipmentDeclined', 'emergencyRelease', 'deputy', 'test'];

/** Fragt nach der Adresse und schickt sofort eine Testmail. setting(): Werte der Einstellungen, auch ungespeicherte. */
async function testMail(setting) {
  const f = form({ values: { to: store.me.email }, fields: [{ name: 'to', type: 'email', label: 'mail.test.to', maxLength: 254 }] });
  const to = await dialog({
    title: t('mail.test'), icon: 'mail', size: 'small', body: h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('mail.test.intro')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'mail.test.send', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { await api.post('/mails/test', { ...setting(), ...v.values }); return v.values.to; } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (to) toast(t('mail.test.sent', { address: to }), 'success');
}

/** Einstellungen für die Testmail. Ohne neues Kennwort gilt das gespeicherte. */
function settingsOf(value, input = {}) {
  const v = { ...value, ...input };
  return { host: v.host, port: v.port, security: v.security, userName: v.userName, password: typeof v.password === 'string' && v.password ? v.password : null, senderAddress: v.senderAddress, senderName: v.senderName };
}

registerSettings({
  id: 'operations.mail',
  extra(el, ctx, setting, f) {
    el.append(card({ title: t('mail.test'), body: [h('p', { class: 'muted' }, t('mail.test.settingsText')), h('div', { class: 'row' },
      button({ label: 'mail.test', icon: 'mail', onClick: () => { const v = f.getValues(); if (v.ok) testMail(() => settingsOf(setting.value, v.values)); } }),
      button({ label: 'mail.log', icon: 'list', kind: 'ghost', onClick: () => ctx.navigate('#/verwaltung/mail') }))] }));
  },
});

export default {
  id: 'operations.mail', route: '/verwaltung/mail', nav: { section: 'operations', label: 'mail.nav', icon: 'mail', order: 26, permission: 'operations.mail' },
  render(el, ctx) {
    const setup = () => ctx.navigate('#/verwaltung/einstellungen/operations.mail');
    const list = dataList({
      id: 'operations.mail', ctx, path: '/mails', live: 'mails', sort: '-at', label: t('mail.log'), name: (m) => m.subject,
      columns: [
        { key: 'subject', label: 'mail.column.subject', primary: true, minWidth: 220, wrap: true, render: (m) => h('span', {}, m.subject, m.error ? h('span', { class: 'cell-under' }, errorText(m.error)) : null) },
        { key: 'recipient', label: 'mail.column.recipient', width: 230, hideBelow: 700, render: (m) => h('span', { title: m.address }, m.recipient || m.address), under: (m) => m.recipient || m.address },
        { key: 'status', label: 'mail.column.status', width: 170, hideBelow: 560, render: deliveryStatus, under: deliveryStatus },
        { key: 'at', label: 'events.column.at', width: 150, sort: true, sortDesc: true, format: 'dateTime', hideBelow: 500, under: (m) => fmt.dateTimeShort(m.at) },
        { key: 'nextAt', label: 'mail.column.next', width: 150, format: 'dateTime', hideBelow: 1100 },
        { key: 'attempts', label: 'mail.column.attempts', width: 100, align: 'end', format: 'integer', hideBelow: 1300 },
        { key: 'kind', label: 'mail.column.kind', width: 130, hidden: true, render: (m) => named('mail.kind.', m.kind) }, { key: 'address', label: 'mail.column.address', width: 220, hidden: true },
        { key: 'finishedAt', label: 'mail.column.finished', width: 150, format: 'dateTime', hidden: true },
      ],
      filters: [
        { name: 'at', type: 'period', label: 'events.column.at', pinned: true }, { name: 'status', type: 'multi', label: 'mail.column.status', pinned: true, options: choices(['pending', 'sent', 'failed', 'notDelivered'], 'mail.status.') },
        { name: 'kind', type: 'multi', label: 'mail.column.kind', options: choices(MAIL_KINDS, 'mail.kind.') },
      ],
      rowActions: (m) => (m.status === 'failed' || m.status === 'notDelivered' ? [{ label: 'mail.retry', icon: 'refresh', onClick: async () => { try { await api.post('/mails/' + seg(m.id) + '/retry'); toast(t('mail.retried'), 'success'); list.reload(); } catch (e) { toast(e); } } }] : []),
      empty: { icon: 'mail', title: t('mail.empty'), text: t('mail.emptyText') }, views: [{ id: 'failed', label: 'alerts.view.failed', query: { status: 'failed,notDelivered' } }],
    });
    const hint = h('div');
    ctx.onQuery(list.applyQuery);
    el.append(pageHeader({ title: t('mail.nav'), subtitle: t('mail.intro'), actions: [{ label: 'mail.test', icon: 'mail', onClick: async () => { try { const s = await api.get('/settings/operations.mail'); await testMail(() => settingsOf(s.value)); } catch (e) { toast(e); } } }, { label: 'mail.setup', icon: 'settings', onClick: setup }] }), hint, list);
    api.get('/settings/operations.mail', { signal: ctx.signal, background: true }).then(s => { if (!s.value.host) hint.append(notice('warning', t('mail.notConfigured'))); }).catch(e => { if (!isAbort(e)) console.warn(e); });
  },
};
