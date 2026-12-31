// SPDX-License-Identifier: MIT
// Mein Konto: Angaben, Sprache und Design, Kennwort, eigene Sitzungen, eigene Rechte.

import { t, h, replace, fmt, api, store, live, LANGUAGES, form, card, kv, pageHeader, saveBar, table, button, confirm, toast, roleChips, sourceName, ago, chip, errorNotice, chipList, notice, isAbort, sideName } from '../kit.js';
import { setMe } from '../store.js';
import { applyAccountLanguage, passwordForm } from '../session.js';
import { timeZoneOptions } from './operations-settings.js';
import { rightName } from './security-route-rights.js';

export const sessionColumns = () => [
  { key: 'client', label: 'security.session.client', minWidth: 200, render: (s) => h('span', { class: 'row' }, s.client || t('security.session.unknownClient'), s.current ? chip(t('security.session.current'), { tone: 'good' }) : null) },
  { key: 'side', label: 'security.side', width: 130, render: (s) => sideName(s.side) },
  { key: 'address', label: 'security.session.address', mono: true, width: 150 },
  { key: 'createdAt', label: 'security.session.created', width: 150, format: 'dateTime', hideBelow: 700 },
  { key: 'lastSeenAt', label: 'security.session.lastSeen', width: 150, render: (s) => ago(s.lastSeenAt) },
  { key: 'expiresAt', label: 'security.session.expires', width: 150, value: (s) => (s.idleExpiresAt < s.expiresAt ? s.idleExpiresAt : s.expiresAt), format: 'dateTime', hideBelow: 900 },
];

export default {
  id: 'security.account', route: '/konto', narrow: true,
  async render(el, ctx) {
    ctx.title(t('ui.nav.account'));
    const { me } = store;
    const [policy, sessions] = await Promise.all([api.get('/password-policy', { signal: ctx.signal }), api.get('/me/sessions', { signal: ctx.signal })]);
    const foreign = me.source !== 'local';
    const saved = (m) => ({ displayName: m.displayName, email: m.email, language: m.language, theme: m.theme, timeZone: m.timeZone });
    const profile = form({
      columns: 2, values: saved(me), onChange: () => bar.update(),
      fields: [
        { name: 'displayName', type: 'text', label: 'security.field.displayName', maxLength: 200, locked: foreign, lockedHint: 'security.externalHint' },
        { name: 'email', type: 'email', label: 'security.field.email', optional: true, maxLength: 254, locked: foreign, lockedHint: 'security.externalHint' },
        { name: 'language', type: 'select', label: 'ui.common.language', optional: true, hideOptional: true, emptyLabel: 'ui.account.browserLanguage', options: LANGUAGES.map(l => ({ value: l, text: fmt.languageName(l) })) },
        { name: 'theme', type: 'select', label: 'ui.common.theme', options: ['system', 'light', 'dark'].map(x => ({ value: x, label: 'ui.theme.' + x })) },
        { name: 'timeZone', type: 'select', label: 'security.field.timeZone', help: 'ui.account.timeZoneHelp', optional: true, hideOptional: true, emptyLabel: 'ui.account.serverTimeZone', options: timeZoneOptions() },
      ],
    });
    let newPassword = null;
    const typing = () => !!newPassword?.isDirty();
    const bar = saveBar({
      ctx, isDirty: profile.isDirty, onReset: profile.reset,
      onSave: async () => {
        const v = profile.getValues();
        if (!v.ok) return;
        try {
          const changes = profile.changes();
          // die neue Sprache zeichnet die Seite neu; ein halb getipptes Kennwort ginge dabei verloren
          if ('language' in changes && typing() && !await confirm({ title: t('ui.common.unsaved'), text: t('ui.common.leaveText'), confirmLabel: 'ui.common.discard', danger: true })) return;
          const sent = profile.raw();
          const next = await api.patch('/me', changes);
          profile.settle(sent);
          profile.rebase(saved(next));
          setMe(next);
          toast(t('ui.common.saved'), 'success');
          if ('language' in changes) await applyAccountLanguage(next);
        } catch (e) { const rest = profile.setErrors(e); if (!e.fields || rest.length) throw rest.length ? rest.join(' ') : e; }
      },
    });
    ctx.guard(() => profile.isDirty() || typing());

    const list = table({ columns: sessionColumns(), rows: sessions.items, filter: false, label: t('ui.account.sessions'), rowActions: [{ id: 'end', label: 'security.session.end', icon: 'logout', hidden: (s) => s.current, onClick: (s) => end(s) }] });
    const reload = async () => { try { list.update((await api.get('/me/sessions', { signal: ctx.signal, background: true })).items); } catch (e) { if (!isAbort(e)) toast(e); } };
    async function end(s) {
      try { await api.del('/me/sessions/' + encodeURIComponent(s.id)); toast(t('security.session.ended', { count: 1 }), 'success'); reload(); } catch (e) { toast(e); }
    }
    async function endOthers() {
      if (!await confirm({ title: t('ui.account.endOthers'), text: t('ui.account.endOthersText'), confirmLabel: 'security.session.end' })) return;
      try { const r = await api.del('/me/sessions'); toast(t('security.session.ended', { count: r.ended }), 'success'); reload(); } catch (e) { toast(e); }
    }
    ctx.onDispose(live.on('me', (d) => { if (d?.change === 'sessions') reload(); }));

    if (me.canChangePassword) newPassword = passwordForm({ policy, onDone: (m) => { setMe(m); toast(t('ui.password.changed'), 'success'); reload(); } });
    const password = h('div', {}, newPassword
      ? [me.passwordExpiresAt ? notice('info', t('ui.password.expires', { date: fmt.date(me.passwordExpiresAt) })) : null, newPassword]
      : h('p', { class: 'muted' }, t('ui.password.external', { name: sourceName(me.source) })));
    el.append(pageHeader({ title: t('ui.nav.account'), subtitle: me.userName }),
      card({ title: t('ui.account.profile'), body: [profile, bar] }),
      card({ title: t('ui.password.title'), body: password }),
      card({ title: t('ui.account.sessions'), actions: [button({ label: 'ui.account.endOthers', icon: 'logout', size: 'small', onClick: endOthers })], body: list }),
      card({ title: t('ui.account.rights'), body: rights(me) }));
  },
};

function rights(me) {
  const box = h('div');
  // Allgemeine Rechte gibt es nur in der Verwaltung; auf Büro- und Anlagenseite zählt, was man an den Strecken darf.
  if (me.side !== 'management') {
    return kv([[t('security.roles'), me.roles.length ? roleChips(me.roles, 10) : null], [t('security.groups'), me.groups.length ? chipList(me.groups.map(g => g.name), { max: 10 }) : null], [t('security.field.source'), sourceName(me.source)],
      [t('security.routeRight.mine'), me.routeRights.length ? me.routeRights.map(rightName).join(', ') : t('security.routeRight.none')]], { skipEmpty: true });
  }
  const draw = async () => {
    try {
      const catalog = await api.get('/permissions');
      const have = new Set(me.permissions);
      replace(box, kv([
        [t('security.roles'), me.roles.length ? roleChips(me.roles, 10) : null], [t('security.groups'), me.groups.length ? chipList(me.groups.map(g => g.name), { max: 10 }) : null], [t('security.field.source'), sourceName(me.source)],
        ...(me.administrator ? [[t('ui.rights.title'), t('ui.rights.isAdministrator')]]
          : catalog.areas.map(a => [t(a.labelKey), catalog.permissions.filter(p => p.area === a.id && have.has(p.key)).map(p => t(p.labelKey)).join(', ')])),
      ], { skipEmpty: true }));
    } catch (e) { replace(box, errorNotice(e, draw)); }
  };
  draw();
  return box;
}
