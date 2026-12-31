// SPDX-License-Identifier: MIT
// Abholen: was hier bereitliegt, als große Karten mit einem Knopf. Gemacht für ein Touchpanel an der Anlage und Hände in Handschuhen: große Flächen, viel Abstand, nichts, das man erst
// durch Darüberfahren sieht.

import { announce, apiUrl, button, chip, emptyState, errorNotice, h, icon, isAbort, keepFocus, notice, pageHeader, replace, seg, setBusy, t } from '../kit.js';
import { askRelease, downloadPath, loadPickup, loadShipment, onShipments, packagePath } from './shipments-data.js';
import { amountText, deadline, directionOf, releaseOf, stateName, typeName, uncheckedNames } from './shipments-words.js';
import { fmt } from '../i18n.js';
import { hashLine } from './shipments-detail.js';
import { windfangStrip } from './windfang-scene.js';

/** Abstand zwischen zwei Dateien: Startet alles im selben Augenblick, lässt der Browser nur die erste durch. */
const GAP = 700;

export default {
  id: 'pickup', route: '/abholen/:id?', sides: ['office', 'plant'], right: 'collect',
  nav: { section: 'pickup', label: 'ui.nav.pickup', icon: 'pickup', order: 10 },
  async render(el, ctx) {
    const wanted = ctx.params.id;
    /** Eben Abgeholtes bleibt stehen, bis jemand die Seite verlässt: Sonst verschwände die Karte unter dem Finger. */
    const taken = new Map();
    const open = new Set(wanted ? [wanted] : []);
    const cards = h('div', { class: 'pick-cards' });
    const earlier = h('div');

    async function load() {
      const options = { signal: ctx.signal, background: true };
      const all = await loadPickup(options);
      const ready = all.filter(s => s.state === 'available');
      const here = all.filter(s => s.state === 'collected');
      if (wanted && !ready.some(s => s.id === wanted) && !taken.has(wanted)) {
        // Der Verweis führt zu etwas, das schon weg ist oder hier nicht liegt: Dann zeigt es die Seite trotzdem, mit seinem Zustand
        taken.set(wanted, await loadShipment(wanted, options));
      }
      for (const [id, s] of taken) { const now = here.find(x => x.id === id); if (now) taken.set(id, { ...s, ...now, files: s.files }); }
      const list = [...ready, ...[...taken.values()].filter(s => !ready.some(r => r.id === s.id))];
      if (wanted) list.sort((a, b) => Number(b.id === wanted) - Number(a.id === wanted));
      keepFocus(cards, () => replace(cards, list.length ? list.map(s => pickCard(s)) : h('div', { class: 'card' }, emptyState({ icon: 'pickup', title: t('pickup.none'), text: t('pickup.none.text') }))));
      const old = here.filter(s => !taken.has(s.id)).slice(0, 5);
      replace(earlier, old.length ? h('section', { class: 'card' }, h('h2', { class: 'card-title' }, t('pickup.earlier')), h('ul', { class: 'pick-earlier' }, old.map(s => h('li', {}, h('a', { href: '#/sendungen/' + seg(s.id) }, icon('check', { size: 20 }), h('span', {}, h('strong', {}, s.subject), h('span', { class: 'muted' }, s.number + ' · ' + s.routeName)), h('span', { class: 'muted small' }, fmt.relative(s.stateSince))))))) : null);
    }

    function pickCard(s) {
      // Deckt die Freigabe den heutigen Befund nicht mehr, gibt der Server nichts mehr heraus; warum, steht im Kasten darüber
      const outdated = s.release === 'outdated';
      const ready = (s.state === 'available' || s.state === 'collected') && !outdated;
      const got = s.state === 'collected';
      const left = got ? null : deadline(s.expiresAt);
      const message = h('div', { class: 'pick-message' });
      const label = got ? 'pickup.again' : s.files.length > 1 ? 'pickup.all' : 'pickup.one';
      const get = button({ text: t(label, { count: s.files.length }), icon: 'pickup', kind: got ? undefined : 'primary', className: 'pick-button', focus: 'get:' + s.id, onClick: () => fetchAll(s, get, message) });
      const pack = button({ label: 'pickup.package', icon: 'package', className: 'pick-second', focus: 'pack:' + s.id, onClick: () => start(s, [packagePath(s.id)], pack, message) });
      const more = h('details', { class: 'pick-more', open: open.has(s.id), ontoggle: (e) => { if (e.target.open) open.add(s.id); else open.delete(s.id); } },
        h('summary', { 'data-focus': 'more:' + s.id }, icon('chevronDown', { size: 22 }), t('pickup.files', { count: s.files.length })),
        h('ul', { class: 'pick-files' }, s.files.map(f => h('li', {}, h('div', { class: 'pick-file' }, h('strong', {}, f.name), h('span', { class: 'muted' }, [f.typeId && typeName(f.typeId), fmt.bytes(f.size)].filter(Boolean).join(' · ')), f.sha256 ? hashLine(f.sha256, f.name) : null),
          ready && s.files.length > 1 ? button({ icon: 'download', className: 'pick-file-get', attrs: { 'aria-label': t('pickup.file', { name: f.name }), title: t('pickup.file', { name: f.name }) }, focus: `file:${s.id}:${f.position}`, onClick: (e) => start(s, [downloadPath(s.id, f.position)], e.currentTarget, message) }) : null))),
        h('p', { class: 'muted' }, t('pickup.package.help')));
      return h('article', { class: ['card pick-card', got && 'is-got', !ready && 'is-gone'], 'aria-labelledby': 'pick-' + s.id },
        h('div', { class: 'pick-top' }, windfangStrip({ state: s.state, direction: directionOf(s) }), h('span', { class: 'pick-number' }, s.number), got ? chip(stateName('collected'), { tone: 'good', icon: 'check' }) : left ? chip(left.text, { tone: left.tone, icon: 'clock' }) : null),
        h('h2', { id: 'pick-' + s.id, class: 'pick-title' }, s.subject),
        h('p', { class: 'pick-purpose' }, s.purpose),
        h('p', { class: 'muted pick-meta' }, t('pickup.from', { name: s.sender.name, amount: amountText(s.files.length, s.size) })),
        releaseLine(s),
        ready ? h('div', { class: 'pick-actions' }, get, pack) : outdated ? null : notice('info', t('pickup.gone', { state: stateName(s.state) })), message, more);
    }

    const fetchAll = (s, b, message) => start(s, s.files.map(f => downloadPath(s.id, f.position)), b, message);

    /** Fragt erst, ob es herausgegeben wird, dann lädt der Browser selbst: So geht auch eine große Datei nicht durch den Speicher der Seite. */
    async function start(s, paths, b, message) {
      replace(message);
      setBusy(b, true);
      try {
        await askRelease(s.id, s.files[0].position, ctx.signal);
        taken.set(s.id, s);
        for (const [i, path] of paths.entries()) {
          if (i) await new Promise(r => setTimeout(r, GAP));
          if (ctx.signal.aborted) return;
          save(apiUrl(path));
        }
        const text = t(paths.length > 1 ? 'pickup.started.many' : 'pickup.started');
        replace(message, notice('success', text));
        announce(text);
      } catch (e) { if (!isAbort(e)) replace(message, errorNotice(e)); } finally { setBusy(b, false); }
    }

    await load();
    ctx.onDispose(onShipments(() => load().catch((e) => { if (!isAbort(e)) console.warn(e); }), 600));
    el.append(pageHeader({ title: t('ui.nav.pickup'), subtitle: t('pickup.about') }), cards, earlier);
  },
};

/** Wie die Sendung durchgekommen ist: beim gewöhnlichen Weg eine ruhige Zeile, sonst ein Kasten, den man nicht übersieht, mit den Dateien, die niemand prüfen konnte. */
export function releaseLine(s) {
  const release = releaseOf(s);
  if (!release) return null;
  const names = uncheckedNames(s);
  return h('div', { class: ['pick-release', 'tone-' + release.tone] }, icon(release.icon, { size: 22 }), h('div', {}, h('p', {}, release.text), names ? h('p', { class: 'pick-release-files' }, t('pickup.unchecked', { names })) : null));
}

/** Lässt den Browser eine Adresse herunterladen. */
function save(url) {
  const a = h('a', { href: url, download: '', class: 'sr-only' });
  document.body.append(a);
  a.click();
  a.remove();
}
