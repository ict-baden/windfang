// SPDX-License-Identifier: MIT
// Vertretung beim Freigeben: eigene eintragen und beenden, sehen, wen man selbst vertritt.

import { t, api, button, dialog, errorNotice, field, fmt, form, h, isAbort, loading, notice, personPicker, person, replace, seg, store, toast } from '../kit.js';

/** Vertretungen der angemeldeten Person in einem Dialog. */
export function deputiesDialog() {
  const list = h('div', { class: 'stack' }, loading());
  let chosen = [];
  const f = form({
    fields: [
      { name: 'startsAt', type: 'datetime', label: 'approval.deputy.from', help: 'approval.deputy.fromHelp', optional: true },
      { name: 'endsAt', type: 'datetime', label: 'approval.deputy.until', required: true },
    ],
  });
  const picker = personPicker({
    kind: 'user', single: true, onChange: (v) => { chosen = v; problem.hidden = true; },
    search: async (q, signal) => ({ items: q.length < 2 ? [] : (await api.get('/approval/deputies/candidates', { query: { q }, signal })).items.map(p => ({ id: p.id, name: p.name, detail: p.userName, kind: 'user' })), more: false }),
  });
  const problem = h('p', { class: 'field-error', hidden: true, 'aria-live': 'polite' });
  const show = (text) => { problem.textContent = text; problem.hidden = false; };

  async function load() {
    try {
      const { items } = await api.get('/approval/deputies');
      const row = (d, mine) => h('li', {}, person(mine ? d.deputy : d.person, t(d.active ? 'approval.deputy.active' : 'approval.deputy.planned', { from: fmt.dateTimeShort(d.startsAt), until: fmt.dateTimeShort(d.endsAt) })),
        button({ label: 'approval.deputy.end', size: 'small', onClick: async () => { try { await api.del('/approval/deputies/' + seg(d.id)); toast(t('approval.deputy.ended'), 'success'); load(); } catch (e) { toast(e); } } }));
      const mine = items.filter(d => d.person.id === store.me.id);
      const others = items.filter(d => d.person.id !== store.me.id);
      replace(list,
        mine.length ? h('div', {}, h('h3', { class: 'section-label' }, t('approval.deputy.mine')), h('ul', { class: 'ap-deputies' }, mine.map(d => row(d, true)))) : null,
        others.length ? h('div', {}, h('h3', { class: 'section-label' }, t('approval.deputy.others')), h('ul', { class: 'ap-deputies' }, others.map(d => row(d, false)))) : null,
        items.length ? null : notice('info', t('approval.deputy.none')));
    } catch (e) { if (!isAbort(e)) replace(list, errorNotice(e, load)); }
  }
  load();
  return dialog({
    title: t('approval.deputies'), icon: 'users', isDirty: () => chosen.length > 0 || f.isDirty(),
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('approval.deputy.text')), list, h('h3', { class: 'section-label' }, t('approval.deputy.new')), h('div', {}, field(t('approval.deputy.person'), picker), problem), f),
    actions: [{ label: 'ui.common.close', value: null }, {
      label: 'approval.deputy.add', kind: 'primary', submit: true, onClick: async () => {
        const v = f.getValues();
        if (!chosen.length) show(t('common.required'));
        if (!v.ok || !chosen.length) return false;
        try {
          await api.post('/approval/deputies', { deputyId: chosen[0].id, startsAt: v.values.startsAt || null, endsAt: v.values.endsAt });
        } catch (e) {
          const rest = f.setErrors(e);
          if (e.fields?.deputyId) show(rest.join(' '));
          if (e.fields) return false;
          throw e;
        }
        toast(t('approval.deputy.added', { person: chosen[0].name }), 'success');
        chosen = [];
        picker.setValues([]);
        f.markSaved({ startsAt: null, endsAt: null });
        load();
        return false;
      },
    }],
  }).closed;
}
