// SPDX-License-Identifier: MIT
// Übersicht: die große Szene zeigt die jüngste eigene Sendung und bewegt sich mit ihr. Darunter, was auf die Person wartet und was zuletzt ankam.

import { ago, card, h, icon, isAbort, keepFocus, pageHeader, replace, seg, store, t } from '../kit.js';
import { canOnRoute } from '../store.js';
import { listShipments, loadRoutes, loadShipment, onShipments, rightOn } from './shipments-data.js';
import { directionOf, sceneOf, sentenceOf, signOf, stateName } from './shipments-words.js';
import { windfangScene, windfangStrip } from './windfang-scene.js';

/** So viele Sendungen stehen unter der Szene zur Wahl. */
const PICKS = 4;
const WEEK = 7 * 86_400_000;

const greeting = (hour) => (hour < 5 ? 'evening' : hour < 11 ? 'morning' : hour < 18 ? 'day' : 'evening');
const byTime = (a, b) => Date.parse(b.stateSince) - Date.parse(a.stateSince);

export default {
  id: 'overview', route: '/uebersicht', sides: ['office', 'plant'],
  nav: { section: 'overview', label: 'ui.nav.overview', icon: 'home', order: 10 },
  async render(el, ctx) {
    let routes = [];
    let shown = null; // Sendung in der Szene, mit Einzelheiten
    let chosen = null; // von Hand gewählt; sonst folgt die Szene der jüngsten
    let recent = [];
    const scene = windfangScene(emptyScene());
    const head = h('div', { class: 'ov-head' });
    const picks = h('div', { class: 'ov-picks', role: 'group', 'aria-label': t('overview.picks') });
    const waiting = h('div');
    const arrived = h('div');

    async function load() {
      const options = { signal: ctx.signal, background: true };
      const [mine, latest, open] = await Promise.all([
        loadRoutes(options),
        listShipments({ sort: '-stateSince', limit: 60 }, ctx.signal, options),
        listShipments({ 'filter.state': 'draft,awaitingApproval,available,held', sort: '-stateSince', limit: 100 }, ctx.signal, options),
      ]);
      routes = mine;
      const all = [...new Map([...latest.items, ...open.items].map(s => [s.id, s])).values()].sort(byTime);
      const own = all.filter(s => s.own);
      recent = (own.length ? own : all).slice(0, PICKS);
      const wanted = all.find(s => s.id === chosen) || recent[0];
      shown = wanted ? await loadShipment(wanted.id, options) : null;
      draw(all, own.length > 0);
    }

    function draw(all, own) {
      keepFocus(el, () => {
        drawHead(own);
        replace(picks, recent.length > 1 ? recent.map(s => h('button', { type: 'button', class: 'ov-pick', 'aria-pressed': String(s.id === shown?.id), 'data-focus': 'pick:' + s.id, onclick: () => pick(s) },
          windfangStrip({ state: s.state, direction: directionOf(s), progress: s.state === 'draft' ? 0.4 : 1 }), h('span', { class: 'ov-pick-text' }, h('strong', {}, s.subject), h('span', {}, stateName(s.state))))) : null);
        const todo = todoOf(all, routes);
        replace(waiting, card({ title: t('overview.waiting'), className: 'ov-list', body: todo.length ? h('ul', {}, todo.slice(0, 6).map(row)) : h('p', { class: 'ov-calm' }, icon('check', { size: 22 }), t('overview.waiting.none')) }));
        const here = all.filter(s => (s.state === 'collected' && (s.own || s.to === store.info.side)) || (s.state === 'available' && s.to === store.info.side && !todo.some(x => x.s === s)));
        replace(arrived, card({ title: t('overview.arrived'), className: 'ov-list', body: here.length ? h('ul', {}, here.slice(0, 5).map(s => row({ s, icon: s.state === 'collected' ? 'check' : 'pickup', tone: 'good', text: stateName(s.state), href: '#/sendungen/' + seg(s.id) }))) : h('p', { class: 'ov-calm' }, icon('package', { size: 22 }), t('overview.arrived.none')) }));
      });
      scene.update(shown ? sceneOf(shown) : emptyScene());
    }

    function drawHead(own) {
      replace(head, shown ? [
        h('div', { class: 'ov-title' }, h('p', { class: 'ov-kicker' }, t(!own ? 'overview.latest' : shown.id === recent[0].id ? 'overview.latest.own' : 'overview.own')), h('h2', {}, h('a', { href: '#/sendungen/' + seg(shown.id) }, shown.subject)), h('p', { class: 'muted' }, shown.number + ' · ' + shown.routeName)),
        h('a', { class: 'btn', href: '#/sendungen/' + seg(shown.id) }, h('span', { class: 'btn-label' }, t('overview.open')), icon('arrowRight')),
      ] : h('div', { class: 'ov-title' }, h('h2', {}, t('overview.first')), h('p', { class: 'muted' }, t(canOnRoute('send') ? 'overview.first.send' : 'overview.first.text'))));
    }

    async function pick(s) {
      chosen = s.id;
      for (const b of picks.children) b.setAttribute('aria-pressed', String(b.dataset.focus === 'pick:' + s.id));
      try {
        const full = await loadShipment(s.id, { signal: ctx.signal });
        if (chosen !== s.id) return;
        shown = full;
        drawHead(full.own);
        scene.update(sceneOf(full));
      } catch (e) { if (!isAbort(e)) console.warn(e); }
    }

    await load();
    ctx.onDispose(onShipments(() => load().catch((e) => { if (!isAbort(e)) console.warn(e); })));
    const clock = setInterval(() => { if (shown) scene.update({ labels: sceneOf(shown).labels }); }, 30_000);
    ctx.onDispose(() => clearInterval(clock));
    el.append(pageHeader({
      title: t('overview.hello.' + greeting(new Date().getHours()), { name: store.me.displayName }),
      actions: [
        canOnRoute('collect') ? h('a', { class: 'btn btn-large', href: '#/abholen' }, icon('pickup'), h('span', { class: 'btn-label' }, t('ui.nav.pickup'))) : null,
        canOnRoute('send') ? h('a', { class: 'btn btn-primary btn-large', href: '#/abgeben' }, icon('send'), h('span', { class: 'btn-label' }, t('overview.send'))) : null,
      ],
    }), h('section', { class: 'card wf-card ov-hero' }, head, scene, picks), h('div', { class: 'grid-2 ov-below' }, waiting, arrived));
  },
};

/** Noch keine Sendung: die Tür der eigenen Seite steht offen. */
function emptyScene() {
  const from = store.info.side;
  const base = sceneOf({ state: 'draft', from, to: from === 'plant' ? 'office' : 'plant', files: [] }, { steps: false });
  return { ...base, labels: { ...base.labels, sentence: t('overview.first.scene') } };
}

/** Was auf die Person wartet, das Dringendste zuerst: Entscheidungen, Abholen, Angefangenes, eigene Sendungen mit Ärger. */
export function todoOf(all, routes, now = Date.now()) {
  const out = [];
  for (const s of all) {
    const right = (r) => rightOn(routes, s.routeId, r);
    if (s.state === 'awaitingApproval' && right('approve') && !s.own) out.push({ rank: 0, s, icon: 'stamp', tone: 'accent', text: t('overview.todo.approve'), href: '#/freigeben/' + seg(s.id) });
    else if (s.state === 'held' && right('inspect') && s.stateReason?.hold === 'content') out.push({ rank: 0, s, icon: 'stamp', tone: 'warning', text: t('overview.todo.inspect'), href: '#/freigeben/' + seg(s.id) });
    else if (s.state === 'available' && right('collect')) out.push({ rank: 1, s, icon: 'pickup', tone: 'good', text: t('overview.todo.collect'), href: '#/abholen/' + seg(s.id) });
    else if (s.state === 'draft' && s.own) out.push({ rank: 2, s, icon: 'edit', tone: 'none', text: t('overview.todo.draft'), href: '#/abgeben?entwurf=' + seg(s.id) });
    else if (s.own && ['held', 'rejected', 'declined'].includes(s.state) && now - Date.parse(s.stateSince) < WEEK) out.push({ rank: 3, s, icon: 'alert', tone: s.state === 'held' ? 'warning' : 'critical', text: s.files ? signOf(s) : stateName(s.state), href: '#/sendungen/' + seg(s.id) });
  }
  return out.sort((a, b) => a.rank - b.rank || byTime(a.s, b.s));
}

function row(x) {
  return h('li', {}, h('a', { class: 'ov-row tone-' + x.tone, href: x.href }, h('span', { class: 'ov-row-icon' }, icon(x.icon, { size: 20 })),
    h('span', { class: 'ov-row-text' }, h('strong', {}, x.s.subject), h('span', { class: 'muted small' }, x.s.number + ' · ' + x.s.routeName)),
    h('span', { class: 'ov-row-side' }, h('span', { class: 'ov-row-do' }, x.text), h('span', { class: 'muted small', title: sentenceOf(x.s) }, ago(x.s.stateSince)))));
}
