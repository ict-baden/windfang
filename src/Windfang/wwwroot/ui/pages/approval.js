// SPDX-License-Identifier: MIT
// Freigeben: links, was wartet; rechts alles für die Entscheidung. Was jemand darf, sagt der Server (options), hier entstehen daraus nur Knöpfe.

import { t, ago, api, button, card, chip, confirmationInput, copyButton, dialog, emptyState, errorNotice, fmt, form, h, icon, isAbort, keepFocus, live, loading, notice, pageHeader, replace, seg, sideName, store, toast } from '../kit.js';
import { canOnRoute } from '../store.js';
import { deputiesDialog } from './approval-deputies.js';
import { compareChecksum, decisionText, findingAdvice, findingText, openEmergency, statements, typeName, vendorState, worstVerdict } from './approval-statements.js';
import { windfangStrip } from './windfang-scene.js';

/** Farbe und Symbol eines Urteils; der Text steht immer daneben. */
const VERDICT = { allowed: ['good', 'check'], notice: ['warning', 'info'], unchecked: ['warning', 'alert'], blocked: ['critical', 'error'] };
const FACT_ICON = { good: 'check', warning: 'alert', critical: 'error', info: 'info' };

/** Die Liste vom letzten Mal: Sie steht beim Wechsel zwischen zwei Sendungen sofort wieder da. */
let known = null;

const direction = (from) => (from === 'plant' ? 'toOffice' : 'toPlant');

/** Urteil als Marke mit Symbol. */
export function verdictChip(verdict) {
  const [tone, name] = VERDICT[verdict] || [undefined, 'clock'];
  return chip(t('approval.verdict.' + (verdict || 'none')), { tone, icon: name });
}

/** Liste ganzer Sätze mit Symbol; Farbe und Symbol sagen dasselbe. */
export function factList(facts) {
  return h('ul', { class: 'ap-facts' }, facts.map(f => h('li', { class: 'tone-' + f.tone }, icon(FACT_ICON[f.tone], { size: 17 }), h('span', {}, f.text))));
}

function listItem(item, active) {
  return h('li', {}, h('a', { href: '#/freigeben/' + seg(item.id), class: 'ap-item', 'aria-current': active ? 'true' : undefined, dataset: { focus: 'item:' + item.id } },
    h('span', { class: 'ap-item-head' }, h('strong', {}, item.number), h('span', { class: 'ap-item-when' }, ago(item.since))),
    h('span', { class: 'ap-item-subject' }, item.subject),
    h('span', { class: 'ap-item-meta' }, item.route.name + ' · ' + item.sender.name),
    h('span', { class: 'ap-item-foot' }, windfangStrip({ state: item.state, direction: direction(item.from) }), h('span', { class: 'ap-item-task' }, t('approval.task.' + (item.task === 'watch' ? item.hold === 'technical' ? 'technical' : item.hold ? 'held' : 'watch' : item.task))))));
}

function drawList(host, items, selected) {
  const mine = items.filter(i => i.task !== 'watch');
  const others = items.filter(i => i.task === 'watch');
  replace(host,
    mine.length ? h('ul', { class: 'ap-list' }, mine.map(i => listItem(i, i.id === selected))) : h('p', { class: 'ap-none' }, icon('check', { size: 16 }), t('approval.list.nothing')),
    others.length ? [h('h2', { class: 'section-label' }, t('approval.list.others')), h('ul', { class: 'ap-list' }, others.map(i => listItem(i, i.id === selected)))] : null);
}

// ---------- Einzelansicht ----------

/** Zurück zur Liste; nur schmal zu sehen. */
const backLink = () => h('a', { class: 'ap-back', href: '#/freigeben' }, icon('arrowLeft', { size: 16 }), t('approval.back'));

/** Feld zum Vergleichen mit der Prüfsumme von der Seite des Herstellers. Es bleibt im Browser. */
function checksumInput(file) {
  const result = h('span', { class: 'ap-compare-result', 'aria-live': 'polite' });
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input mono', placeholder: t('approval.file.compareHint'), 'aria-label': t('approval.file.compare'), autocomplete: 'off', spellcheck: 'false' }));
  input.addEventListener('input', () => {
    const state = compareChecksum(input.value, file.sha256);
    result.className = 'ap-compare-result ' + ({ match: 'tone-good', mismatch: 'tone-critical', invalid: 'tone-warning' }[state] || '');
    replace(result, state === 'empty' ? null : [icon({ match: 'check', mismatch: 'error', invalid: 'info' }[state], { size: 16 }), t('approval.file.compare.' + state)]);
  });
  return h('details', { class: 'ap-compare' }, h('summary', {}, t('approval.file.compare')), h('p', { class: 'muted small' }, t('approval.file.compareText')), input, result);
}

function fileView(file) {
  const vendor = vendorState(file);
  const findings = file.check?.findings || [];
  return h('li', { class: 'ap-file' },
    h('div', { class: 'ap-file-head' }, icon('file', { size: 18 }), h('span', { class: 'ap-file-name' }, file.name), verdictChip(file.verdict)),
    h('p', { class: 'muted small' }, typeName(file) + ' · ' + fmt.bytes(file.size)),
    findings.length ? h('ul', { class: 'ap-findings' }, findings.map(x => h('li', { class: 'tone-' + (VERDICT[x.verdict]?.[0] || 'warning') }, h('p', {}, findingText(x)), findingAdvice(x) ? h('p', { class: 'muted small' }, findingAdvice(x)) : null))) : null,
    file.sha256 ? h('div', { class: 'ap-hash' }, h('span', { class: 'muted small' }, 'SHA-256'), h('code', { class: 'hash' }, file.sha256), copyButton(file.sha256, { title: 'approval.file.copy' })) : null,
    vendor === 'none' ? file.sha256 ? checksumInput(file) : null
      : h('p', { class: ['ap-vendor', vendor === 'match' ? 'tone-good' : 'tone-critical'] }, icon(vendor === 'match' ? 'check' : 'error', { size: 16 }), h('span', {}, t('approval.file.vendor.' + vendor))),
    vendor === 'mismatch' ? h('p', { class: 'hash' }, t('approval.file.vendorValue', { sha256: file.vendorSha256 })) : null);
}

/** Entscheidungen nach Zeit. */
export function decisionList(decisions) {
  return h('ol', { class: 'timeline' }, decisions.map(d => h('li', {}, h('span', { class: ['dot', d.kind === 'declined' ? 'dot-critical' : d.kind === 'emergency' || d.kind === 'exception' ? 'dot-warning' : 'dot-good'], 'aria-hidden': 'true' }),
    h('div', {}, decisionText(d), d.reason ? h('p', { class: 'ap-quote' }, d.reason) : null), h('time', { class: 'timeline-when muted small', datetime: d.at }, fmt.dateTimeShort(d.at)))));
}

/** Satz über dem Ganzen: worauf die Sendung wartet. */
function headline(view) {
  const e = view.evidence;
  if (openEmergency(e) && view.options.acknowledge) return t('approval.headline.acknowledge');
  if (e.state === 'awaitingApproval') return t(view.options.approve ? 'approval.headline.approve' : 'approval.headline.waiting');
  if (e.state === 'held') return t(e.stateReason?.hold === 'content' ? 'approval.headline.held' : 'approval.headline.technical');
  return t('approval.headline.' + (openEmergency(e) ? 'emergency' : 'done'));
}

/** Hinweise, die jemand vor der Entscheidung lesen soll. */
function hints(view) {
  const { evidence: e, options, rules } = view;
  const own = e.sender.id === store.me.id;
  const emergency = openEmergency(e);
  return [
    options.reason === 'approval.ownShipment' ? notice('info', t('approval.ownShipment')) : null,
    options.reason === 'approval.exceptionNotAllowed' ? notice('info', t('approval.hint.noException')) : null,
    options.reason === 'approval.technicalHold' ? notice('info', t('approval.technicalHold')) : null,
    options.reason === 'approval.ownEmergency' ? notice('info', t('approval.ownEmergency')) : null,
    own && rules.ownAllowed && (options.approve || options.exception) ? notice('warning', t('approval.hint.own')) : null,
    view.deputyFor.length && (options.approve || options.acknowledge) ? notice('info', t('approval.hint.deputy', { person: fmt.list(view.deputyFor.map(p => p.name)) })) : null,
    emergency ? notice('warning', t('approval.hint.emergency', { person: emergency.person.name, time: fmt.dateTimeShort(emergency.at) }) + ' ' + t('approval.decision.reason', { reason: emergency.reason || '–' })) : null,
  ];
}

function detailView(view, act) {
  const { evidence: e, options } = view;
  const facts = statements(e, { current: view.current });
  const actions = [
    options.approve ? button({ label: 'approval.action.approve', icon: 'stamp', kind: 'primary', onClick: () => act('approve') }) : null,
    options.exception ? button({ label: view.releasesToo ? 'approval.action.exceptionRelease' : 'approval.action.exception', icon: 'stamp', kind: 'primary', onClick: () => act('exception') }) : null,
    options.acknowledge ? button({ label: 'approval.action.acknowledge', icon: 'check', kind: 'primary', onClick: () => act('acknowledge') }) : null,
    options.emergency && !options.approve ? button({ label: 'approval.action.emergency', icon: 'alert', kind: 'danger', onClick: () => act('emergency') }) : null,
    options.decline ? button({ label: 'approval.action.decline', icon: 'close', onClick: () => act('decline') }) : null,
    options.recheck ? button({ label: 'approval.action.recheck', icon: 'refresh', kind: 'ghost', onClick: () => act('recheck') }) : null,
  ].filter(Boolean);
  return h('div', { class: 'stack ap-detail' },
    backLink(),
    card({
      body: h('div', { class: 'stack' },
        h('div', { class: 'ap-title' }, h('div', {}, h('p', { class: 'ap-eyebrow' }, e.number + ' · ' + headline(view)), h('h2', { class: 'answer-title' }, e.subject)), windfangStrip({ state: e.state, direction: direction(e.from) })),
        h('p', { class: 'answer-text' }, t('approval.from', { person: e.sender.name, route: e.route.name, from: sideName(e.from), to: sideName(e.to), time: fmt.dateTimeShort(e.submittedAt) })),
        h('div', {}, h('p', { class: 'section-label' }, t('approval.purpose')), h('p', { class: 'ap-quote' }, e.purpose)),
        hints(view),
        h('a', { class: 'ap-slip', href: '#/begleitzettel/' + seg(e.id) }, icon('slip', { size: 16 }), t('slip.title'))),
    }),
    h('div', { class: 'ap-pair' },
      card({ title: [icon('check', { size: 18, className: 'text-good' }), t('approval.checked')], body: facts.checked.length ? factList(facts.checked) : h('p', { class: 'muted' }, t('approval.checked.none')) }),
      card({ title: [icon('eyeOff', { size: 18 }), t('approval.open')], body: factList(facts.open) })),
    card({ title: t('approval.files', { count: e.files.length }), body: h('ul', { class: 'ap-files' }, e.files.map(fileView)) }),
    e.decisions.length ? card({ title: t('approval.decisions'), body: decisionList(e.decisions) }) : null,
    h('div', { class: 'ap-actions' }, actions.length ? actions : h('p', { class: 'muted' }, t('approval.noAction'))));
}

// ---------- Entscheiden ----------

const NEEDS_REASON = { decline: true, exception: true, emergency: true };

/** Dialog zu einer Entscheidung. Er sagt, was danach geschieht, und nimmt die Begründung auf. Liefert true, wenn sie gespeichert ist. */
async function decide(kind, view) {
  const e = view.evidence;
  const url = '/shipments/' + seg(e.id) + '/' + kind;
  const release = kind === 'approve' || kind === 'emergency' || kind === 'exception';
  const worst = worstVerdict(e.files);
  const f = kind === 'recheck' ? null : form({ fields: [{ name: 'reason', type: 'textarea', rows: 3, wide: true, maxLength: 1000, label: NEEDS_REASON[kind] ? 'approval.field.reason' : 'approval.field.comment', help: kind === 'decline' ? 'approval.field.declineHelp' : kind === 'exception' || kind === 'emergency' ? 'approval.field.evidenceHelp' : undefined, required: NEEDS_REASON[kind], optional: !NEEDS_REASON[kind] }] });
  const confirmation = kind === 'emergency' ? await confirmationInput() : null;
  const name = kind === 'exception' && view.releasesToo ? 'exceptionRelease' : kind;
  const done = await dialog({
    title: t('approval.dialog.' + name, { number: e.number }), icon: kind === 'emergency' ? 'alert' : undefined, onClose: () => confirmation?.dispose(),
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('approval.dialog.' + name + 'Text', { to: e.to, person: e.sender.name })),
      release && worst === 'notice' ? notice('warning', t('approval.dialog.notices')) : null, f, confirmation?.el),
    actions: [{ label: 'ui.common.cancel', value: null }, {
      label: 'approval.action.' + name, kind: kind === 'decline' || kind === 'emergency' ? 'danger' : 'primary', submit: true, onClick: async () => {
        const v = f ? f.getValues() : { ok: true, values: {} };
        const proof = confirmation?.proof();
        if (!v.ok || (confirmation && !proof)) return false;
        try {
          await api.post(url, kind === 'recheck' ? {} : { reason: v.values.reason || null, ...(kind === 'acknowledge' ? {} : { version: e.version }), ...proof }, { reLogin: !confirmation }); // 401 heißt hier: falsches Kennwort, nicht abgemeldet
          return true;
        } catch (err) {
          confirmation?.failed();
          const rest = f?.setErrors(err) || [];
          if (err.fields && !rest.length) return false;
          if (err.key === 'security.invalidCredentials' && confirmation?.method === 'password') throw t('approval.passwordWrong');
          throw err;
        }
      },
    }],
  }).closed;
  if (done) toast(t('approval.done.' + name, { number: e.number }), 'success');
  return done === true;
}

export default {
  id: 'approval', route: '/freigeben/:id?', sides: ['office', 'plant'], right: ['approve', 'inspect', 'emergency'],
  nav: { section: 'approval', label: 'ui.nav.approval', icon: 'stamp', order: 10 },
  render(el, ctx) {
    const wide = matchMedia('(min-width: 1000px)');
    const list = h('div', { class: 'ap-side' });
    const detail = h('div', { class: 'ap-main' });
    const items = () => (known?.user === store.me.id ? known.items : null);
    let shown = ctx.params.id || null;
    let seen = '';
    let busy = false;

    async function loadDetail() {
      const id = shown;
      if (!id) { replace(detail, items()?.length ? null : emptyState({ icon: 'stamp', title: t('approval.empty'), text: t('approval.emptyText') })); return; }
      try {
        const view = await api.get('/approval/' + seg(id), { signal: ctx.signal, background: seen !== '' });
        const now = JSON.stringify(view);
        if (id !== shown || now === seen) return; // nichts Neues: Aufgeklapptes und Eingetipptes bleibt stehen
        seen = now;
        ctx.title(view.evidence.number);
        keepFocus(detail, () => replace(detail, detailView(view, async (kind) => {
          if (busy) return;
          busy = true;
          let done = false;
          try { done = await decide(kind, view); } catch (e) { if (!isAbort(e)) toast(e); }
          busy = false;
          if (done) next(); else loadDetail(); // „inzwischen geändert“: den neuen Stand gleich zeigen
        })));
      } catch (e) { if (!isAbort(e) && id === shown) { seen = ''; replace(detail, h('div', { class: 'stack' }, backLink(), errorNotice(e, loadDetail))); } }
    }
    async function loadList() {
      try {
        known = { user: store.me.id, items: (await api.get('/approval', { signal: ctx.signal, background: true })).items };
        // Breit genug: gleich zeigen, was am längsten wartet. Schmal steht zuerst die Liste.
        const first = known.items[0];
        if (!shown && first && first.task !== 'watch' && wide.matches) { shown = first.id; replace(detail, loading()); }
        keepFocus(list, () => drawList(list, known.items, shown));
        if (!seen) loadDetail();
      } catch (e) { if (!isAbort(e)) replace(list, errorNotice(e, loadList)); }
    }
    /** Nach einer Entscheidung weiter mit dem Nächsten. */
    function next() {
      if (items()) known.items = known.items.filter(i => i.id !== shown);
      if (ctx.params.id) { location.hash = '#/freigeben'; return; }
      shown = null;
      seen = '';
      loadList();
    }

    ctx.onDispose(live.on('shipments', (data) => {
      loadList();
      if (!busy && shown && (data.refresh || data.id === shown)) loadDetail();
    }));
    el.append(pageHeader({ title: t('ui.nav.approval'), subtitle: t('approval.intro'), actions: canOnRoute('approve') ? [{ label: 'approval.deputies', icon: 'users', focus: 'deputies', onClick: () => deputiesDialog() }] : [] }),
      h('div', { class: ['ap-desk', shown && 'has-one'] }, list, detail));
    if (items()) drawList(list, items(), shown); else replace(list, loading());
    if (shown) replace(detail, loading());
    loadList();
  },
};
