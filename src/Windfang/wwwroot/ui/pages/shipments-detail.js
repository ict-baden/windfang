// SPDX-License-Identifier: MIT
// Eine Sendung: die Szene, was die Prüfung sagt, jede Datei mit ihrer Prüfsumme, wer entschieden hat und was wann geschah.

import {
  ago, api, breadcrumb, button, card, chip, copyButton, dialog, fmt, h, icon, isAbort, keepFocus, kv, pageHeader, person, replace, seg, t, toast, uniqueId,
} from '../kit.js';
import { loadShipment, onShipments, shipmentPath } from './shipments-data.js';
import {
  VERDICT_LOOK, amountText, eventText, groupHash, latestRuns, noticesOf, reasonText, releaseOf, scannerReason, sceneOf, stateLook, stateName, typeName, verdictOf,
} from './shipments-words.js';
import { windfangScene } from './windfang-scene.js';

export default {
  id: 'shipments.detail', route: '/sendungen/:id', sides: ['office', 'plant', 'management'], right: ['send', 'approve', 'inspect', 'collect', 'view', 'emergency'], parent: 'shipments',
  async render(el, ctx) {
    const { id } = ctx.params;
    let s = await loadShipment(id, { signal: ctx.signal });
    const head = h('div');
    const scene = windfangScene(sceneOf(s));
    const body = h('div');
    const reason = h('div');

    function draw() {
      ctx.title(`${s.number} · ${s.subject}`);
      scene.update(sceneOf(s));
      replace(reason, reasonLine(s));
      keepFocus(el, () => {
        replace(head, breadcrumb([{ text: t('ui.nav.shipments'), href: ctx.listHref('/sendungen') }, { text: s.number }]),
          pageHeader({ title: s.subject, subtitle: h('span', { class: 'shp-sub' }, h('strong', { class: 'shp-number' }, s.number), chip(stateName(s.state), stateLook(s.state)), h('span', {}, s.routeName), h('span', {}, amountText(s.fileCount, s.size))), actions: actionsOf(s, recall) }));
        replace(body, h('div', { class: 'with-aside aside-wide shp-body' }, h('div', { class: 'aside-cards' }, resultCard(s), filesCard(s)), h('div', { class: 'aside-cards' }, aboutCard(s), decisionsCard(s), timelineCard(s))));
      });
    }
    async function reload() {
      try { s = await loadShipment(id, { signal: ctx.signal, background: true }); draw(); } catch (e) { if (e?.key === 'common.notFound') ctx.missing(); else if (!isAbort(e)) toast(e); }
    }
    function recall() {
      const field = uniqueId('recall');
      const comment = h('textarea', { id: field, class: 'input', rows: 2, maxlength: 1000 });
      dialog({
        title: t('shipmentlist.recall.title', { number: s.number }), icon: 'undo', isDirty: () => !!comment.value.trim(),
        body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('shipmentlist.recall.text')), h('div', { class: 'field' }, h('label', { class: 'field-label', for: field }, t('shipmentlist.recall.reason'), h('span', { class: 'field-opt' }, t('ui.form.optional'))), comment)),
        actions: [{ label: 'ui.common.cancel', value: null }, { label: 'shipmentlist.recall', kind: 'primary', submit: true, onClick: async () => { await api.post(shipmentPath(s.id) + '/recall', { comment: comment.value.trim() || null }); await reload(); } }],
      });
    }

    ctx.onDispose(onShipments(reload));
    // „seit 20 Minuten“ altert auch ohne Ereignis
    const clock = setInterval(() => scene.update({ labels: sceneOf(s).labels }), 30_000);
    ctx.onDispose(() => clearInterval(clock));
    draw();
    el.append(head, h('div', { class: 'card wf-card' }, scene, reason), body);
  },
};

/** Knöpfe: der nächste sinnvolle Schritt zuerst. */
function actionsOf(s, recall) {
  const go = (label, name, hash, kind) => h('a', { class: ['btn', kind && 'btn-' + kind], href: hash }, icon(name), h('span', { class: 'btn-label' }, t(label)));
  const o = s.options || {};
  const decide = o.approve || o.decline || o.exception || o.emergency || o.acknowledge;
  return [
    s.state === 'draft' && s.own ? go('shipmentlist.go.continue', 'send', '#/abgeben?entwurf=' + seg(s.id), 'primary') : null,
    s.canCollect && s.state === 'available' ? go('shipmentlist.go.collect', 'pickup', '#/abholen/' + seg(s.id), 'primary') : null,
    decide ? go('shipmentlist.go.decide', 'stamp', '#/freigeben/' + seg(s.id), 'primary') : null,
    s.state !== 'draft' ? go('shipmentlist.go.slip', 'slip', '#/begleitzettel/' + seg(s.id)) : null,
    s.canRecall ? button({ label: 'shipmentlist.recall', icon: 'undo', focus: 'recall', onClick: recall }) : null,
  ];
}

/** Genaueres zum Halt oder zur Sperre, warum etwas Bereitliegendes doch noch wartet, wie etwas durchgekommen ist, und was jemand dazu geschrieben hat. */
function reasonLine(s) {
  // Was nicht geprüft ist, erklärt der Befund darunter; „freigegeben und bereit“ steht schon im Satz.
  const said = verdictOf(s) === 'unchecked' || (s.release === 'approved' && s.state === 'available');
  const text = releaseOf(s) ? (said ? '' : releaseOf(s).text) : ['held', 'rejected'].includes(s.state) || s.stateReason?.key === 'approval.state.noticed' ? reasonText(s) : '';
  const comment = s.stateReason?.comment;
  return text || comment ? h('div', { class: 'shp-reason' }, text ? h('p', {}, text) : null, comment ? h('blockquote', { class: 'quote' }, comment) : null) : null;
}

// ---------- Befund ----------

const chipOf = (verdict) => chip(t('shipmentlist.verdict.' + verdict), VERDICT_LOOK[verdict]);

function resultCard(s) {
  const runs = latestRuns(s);
  const verdict = verdictOf(s);
  const groups = s.files.map(f => ({ file: f, notices: noticesOf(runs.get(f.id)) })).filter(g => g.notices.length);
  const technical = s.state === 'held' && s.stateReason?.hold !== 'content';
  const tone = verdict ? VERDICT_LOOK[verdict].tone : technical ? 'warning' : 'none';
  const answer = s.state === 'draft' ? 'draft' : !verdict ? (technical ? 'technical' : 'running') : verdict;
  const last = [...runs.values()].filter(r => r.finishedAt).sort((a, b) => Date.parse(b.finishedAt) - Date.parse(a.finishedAt))[0];
  const scanners = [...new Map([...runs.values()].flatMap(r => r.scans || []).map(x => [x.scannerId, x])).values()];
  const earlier = (s.inspections || []).filter(r => runs.get(r.fileId) !== r).length;
  return card({
    title: t('shipmentlist.result'), className: 'shp-result',
    body: [
      h('div', { class: 'shp-answer tone-' + tone }, icon(verdict ? VERDICT_LOOK[verdict].icon : answer === 'running' ? 'scan' : technical ? 'pause' : 'info', { size: 26 }),
        h('div', {}, h('p', { class: 'answer-title' }, t('shipmentlist.answer.' + answer)), h('p', { class: 'answer-text' }, answer === 'unchecked' && s.release ? t('approval.release.' + s.release) : t('shipmentlist.answer.' + answer + '.text')))),
      groups.map(g => h('section', { class: 'shp-findings' }, h('h3', {}, icon('file', { size: 16 }), g.file.name), h('ul', {}, g.notices.map(n => h('li', { class: 'tone-' + (VERDICT_LOOK[n.verdict].tone) },
        icon(VERDICT_LOOK[n.verdict].icon, { size: 17 }), h('div', {}, n.path ? h('p', { class: 'shp-inside' }, t('shipmentlist.inside', { path: n.path })) : null,
          h('p', { class: 'shp-finding' }, h('span', { class: 'sr-only' }, t('shipmentlist.verdict.' + n.verdict) + ': '), n.text), n.advice ? h('p', { class: 'shp-advice' }, n.advice) : null)))))),
      scanners.length ? h('ul', { class: 'wf-facts shp-scans' }, scanners.map(x => h('li', {}, icon(x.outcome === 'clean' ? 'check' : x.outcome === 'infected' ? 'block' : 'help', { size: 17 }), h('span', {}, h('strong', {}, x.scannerName + ': '), scanText(x))))) : null,
      last ? h('p', { class: 'muted small shp-checked' }, t('shipmentlist.checked', { when: fmt.dateTime(last.finishedAt), rules: last.report?.rulesVersion || '–', cause: { key: 'shipmentlist.cause.' + last.cause } }), earlier ? ' ' + t('shipmentlist.earlier', { count: earlier }) : '') : null,
    ],
  });
}

function scanText(x) {
  const text = x.outcome === 'clean' ? t('shipmentlist.scan.clean') : x.outcome === 'infected' ? (x.threat ? t('shipmentlist.scan.found', { threat: x.threat }) : t('shipmentlist.scan.foundPlain')) : scannerReason(x.reason);
  return text + (x.signaturesAt ? ' ' + t('shipmentlist.scan.signatures', { when: fmt.dateTimeShort(x.signaturesAt) }) : '');
}

// ---------- Dateien ----------

function filesCard(s) {
  return card({ title: t('shipmentlist.files', { count: s.files.length }), className: 'shp-files', body: h('ul', { class: 'shp-filelist' }, s.files.map(f => h('li', {},
    icon('file', { size: 22 }),
    h('div', { class: 'shp-file' },
      h('div', { class: 'shp-file-head' }, h('strong', {}, f.name), f.verdict ? chipOf(f.verdict) : null),
      h('p', { class: 'muted small' }, [f.typeId && typeName(f.typeId), fmt.bytes(f.size)].filter(Boolean).join(' · ')),
      f.sha256 ? hashLine(f.sha256, f.name) : null,
      f.vendorMatches != null ? h('p', { class: ['shp-vendor', f.vendorMatches ? 'is-good' : 'is-bad'] }, icon(f.vendorMatches ? 'check' : 'alert', { size: 16 }), t(f.vendorMatches ? 'shipmentlist.vendor.same' : 'shipmentlist.vendor.different')) : null,
      f.content === 'erased' ? h('p', { class: 'muted small' }, t('shipmentlist.erased')) : null)))) });
}

/** Prüfsumme in Gruppen, mit Knopf zum Kopieren. */
export function hashLine(hash, name) {
  return h('div', { class: 'shp-hash' }, h('span', { class: 'shp-hash-label' }, 'SHA-256'), h('code', { 'aria-label': t('shipmentlist.hash.of', { name }) }, groupHash(hash)), copyButton(hash, { title: 'shipmentlist.hash.copy' }));
}

// ---------- Randspalte ----------

function aboutCard(s) {
  return card({ title: t('shipmentlist.about.title'), body: [
    h('p', { class: 'shp-purpose' }, s.purpose),
    kv([
      [t('shipmentlist.field.sender'), person(s.sender)], [t('shipmentlist.field.route'), s.routeName], [t('shipmentlist.field.submitted'), s.submittedAt ? fmt.dateTime(s.submittedAt) : null],
      s.state === 'available' ? [t('shipmentlist.field.until'), s.expiresAt ? fmt.date(s.expiresAt) : null] : null,
    ].filter(Boolean), { skipEmpty: true }),
  ] });
}

function decisionsCard(s) {
  if (!s.decisions?.length) return null;
  return card({ title: t('shipmentlist.decisions'), body: h('ul', { class: 'shp-decisions' }, s.decisions.map(d => h('li', {},
    h('p', {}, chip(t('shipmentlist.decision.' + d.kind), { tone: { approved: 'good', declined: 'critical', exception: 'warning', emergency: 'warning' }[d.kind], icon: d.kind === 'declined' ? 'block' : d.kind === 'emergency' ? 'alert' : 'stamp' }), d.own ? chip(t('shipmentlist.decision.own'), { tone: 'warning', icon: 'user' }) : null),
    person(d.person.kind === 'system' ? { ...d.person, name: t('shipmentlist.decision.automatic') } : d.person, d.onBehalfOf ? t('shipmentlist.decision.for', { name: d.onBehalfOf.name }) : fmt.dateTimeShort(d.at)),
    d.onBehalfOf ? h('p', { class: 'muted small' }, fmt.dateTimeShort(d.at)) : null, d.reason ? h('blockquote', { class: 'quote' }, d.reason) : null))) });
}

function timelineCard(s) {
  if (!s.events?.length) return null;
  return card({ title: t('shipmentlist.timeline'), body: h('ol', { class: 'timeline shp-timeline' }, [...s.events].reverse().map(e => h('li', {},
    h('span', { class: 'dot dot-' + ({ good: 'good', warning: 'warning', critical: 'critical' }[stateLook(e.kind).tone] || 'off'), 'aria-hidden': 'true' }),
    h('div', {}, h('p', {}, eventText(e)), e.actor?.name && e.actor.kind !== 'system' ? h('p', { class: 'muted small' }, e.actor.name) : null), h('span', { class: 'timeline-when muted small' }, ago(e.at))))) });
}
