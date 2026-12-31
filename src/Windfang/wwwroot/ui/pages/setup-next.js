// SPDX-License-Identifier: MIT
// Erste Schritte nach dem Verwalterkonto: Zugänge, Scanner, erste Strecke, Personen. Jeder Schritt hat seine eigene Seite; ob er erledigt ist, sagt der Server.

import { t, h, api, button, card, has, icon, live, notice, pageHeader, registerCommand, replace, isAbort } from '../kit.js';

const HREF = '#/erste-schritte';
const NUMBER = { done: 'check' };

registerCommand({ id: 'setup.next', order: 90, label: 'setup.page', icon: 'star', permission: 'operations.settings', href: HREF });

export default {
  id: 'setup.next', route: '/erste-schritte', nav: { section: 'operations', label: 'setup.page', icon: 'star', order: 95, permission: 'operations.settings' }, sides: ['management'], narrow: true,
  async render(el, ctx) {
    const box = h('div', { class: 'stack' });
    async function draw() {
      const { items } = await api.get('/setup/steps', { signal: ctx.signal, background: true });
      const next = items.find(s => s.state === 'open');
      const done = items.every(s => s.state === 'done');
      replace(box, done ? notice('success', t('setup.done')) : h('p', { class: 'muted' }, t('setup.open')),
        h('ol', { class: 'setup-steps' }, items.map((s, i) => h('li', { class: [s.state === 'done' && 'is-done', s === next && 'is-next'] },
          h('span', { class: 'step-n', 'aria-hidden': 'true' }, NUMBER[s.state] ? icon(NUMBER[s.state], { size: 16 }) : String(i + 1)),
          h('div', { class: 'step-body' }, h('strong', {}, t('setup.step.' + s.id)), h('span', { class: 'muted' }, t(s.state === 'waiting' && has('setup.step.' + s.id + '.waiting') ? 'setup.step.' + s.id + '.waiting' : 'setup.step.' + s.id + '.text')),
            h('span', { class: 'small' }, t('setup.state.' + s.state))),
          button({ label: s.state === 'done' ? 'ui.common.open' : 'setup.go', kind: s === next ? 'primary' : undefined, disabled: s.state === 'waiting', onClick: () => ctx.navigate(s.link) })))));
    }
    const again = () => draw().catch((e) => { if (!isAbort(e)) console.warn(e); });
    ctx.onDispose(live.on('settings', again));
    ctx.onDispose(live.on('users', again));
    ctx.onDispose(live.onResync(again));
    ctx.title(t('setup.page'));
    await draw();
    el.append(pageHeader({ title: t('setup.page'), subtitle: t('setup.page.text') }), card({ body: box }));
  },
};
