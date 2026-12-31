// SPDX-License-Identifier: MIT
// Nachweis: Zeitraum und Strecke, zum Ansehen, Drucken und Abzeichnen, als CSV und XLSX.

import { t, api, button, chip, download, emptyState, errorNotice, fmt, h, isAbort, loading, notice, pageHeader, periodPicker, replace, resolvePeriod, setBusy, sideName, stat, store, toast } from '../kit.js';
import { decisionKind, decisionText, openEmergency, worstVerdict } from './approval-statements.js';

/** So viele Sendungen stehen höchstens auf der Seite. Mehr druckt niemand; dafür gibt es die Tabelle. */
const MAX_SHOWN = 1000;
const TONE = { allowed: 'good', notice: 'warning', unchecked: 'warning', blocked: 'critical' };
const STATE_TONE = { rejected: 'critical', declined: 'critical', held: 'warning', collected: 'good', available: 'good' };
const PERIODS = ['last7d', 'last30d', 'thisMonth', 'lastMonth', 'thisYear'];

/** Grenzen für den Server: ein offenes Ende heißt „bis jetzt“, ein offener Anfang ein Jahr davor. */
export function limits(value, now = new Date()) {
  const p = resolvePeriod(value, now) || { from: null, to: null };
  const until = p.to || now;
  const from = p.from || new Date(until.getFullYear() - 1, until.getMonth(), until.getDate());
  return { from: from.toISOString(), until: until.toISOString() };
}

function shipmentRow(e) {
  const verdict = worstVerdict(e.files);
  const emergency = openEmergency(e);
  return h('tr', {},
    h('th', { scope: 'row' }, h('span', { class: 'rp-number' }, e.number), h('span', { class: 'cell-under' }, fmt.dateTimeShort(e.submittedAt))),
    h('td', {}, h('span', { class: 'rp-subject' }, e.subject), h('span', { class: 'cell-under' }, e.route.name + ' · ' + e.sender.name)),
    h('td', {}, e.files.slice(0, 5).map(f => h('div', { class: 'rp-file' }, f.name)), e.files.length > 5 ? h('div', { class: 'cell-under' }, t('reports.moreFiles', { count: e.files.length - 5 })) : null),
    h('td', {}, chip(t('reports.verdict.' + (verdict || 'none')), { tone: TONE[verdict] })),
    h('td', {}, e.decisions.map(d => h('div', { class: ['rp-decision', decisionKind(d) === 'emergency' && 'text-critical'] }, decisionText(d), h('span', { class: 'cell-under' }, fmt.dateTimeShort(d.at) + (d.reason ? ' · ' + d.reason : '')))), emergency ? h('div', { class: 'text-critical' }, t('reports.unacknowledged')) : null),
    h('td', {}, chip(t('reports.state.' + e.state), { tone: STATE_TONE[e.state] }), e.pickups.map(p => h('span', { class: 'cell-under' }, p.actor.name + ', ' + fmt.dateTimeShort(p.at)))));
}

/** Seite für Seite, damit ein langer Zeitraum schon beim Laden etwas zeigt. */
async function readAll(query, signal, onPart) {
  const items = [];
  let cursor;
  do {
    const page = await api.get('/reports/shipments', { query: { ...query, cursor }, signal });
    items.push(...page.items);
    cursor = page.next;
    onPart(items, !!cursor);
  } while (cursor && items.length < MAX_SHOWN);
  return { items, more: !!cursor };
}

export default {
  id: 'reports', route: '/nachweis', sides: ['management'],
  nav: { section: 'reports', label: 'ui.nav.reports', icon: 'report', order: 10, permission: 'reports.view' },
  async render(el, ctx) {
    const { items: routes } = await api.get('/reports/routes', { signal: ctx.signal });
    let period = ctx.query.zeitraum || 'last30d';
    let route = routes.some(r => r.id === ctx.query.strecke) ? ctx.query.strecke : '';
    let run = 0;
    const query = () => ({ ...limits(period), route: route || undefined });
    const change = () => { ctx.setQuery({ zeitraum: period, strecke: route || undefined }); load(); };

    const picker = periodPicker({ value: period, optional: false, periods: PERIODS, onChange: (v) => { period = v; change(); } });
    const select = h('select', { class: 'input', 'aria-label': t('reports.column.route'), onchange: () => { route = select.value; change(); } },
      h('option', { value: '' }, t('reports.allRoutes')), routes.map(r => h('option', { value: r.id, selected: r.id === route }, r.name + ' (' + sideName(r.from) + ' → ' + sideName(r.to) + ')')));
    const save = (format) => async (e) => {
      const b = e.currentTarget;
      setBusy(b, true);
      try { await download('/reports/export', { query: { ...query(), format }, signal: ctx.signal }); } catch (x) { if (!isAbort(x)) toast(x); } finally { setBusy(b, false); }
    };
    const figures = h('div', { class: 'stats' });
    const body = h('div', { class: 'rp-body' });

    async function load() {
      const mine = ++run;
      const q = query();
      replace(figures);
      replace(body, loading());
      try {
        const s = await api.get('/reports/summary', { query: q, signal: ctx.signal });
        if (mine !== run) return;
        replace(figures,
          stat({ label: t('reports.stat.shipments'), value: fmt.integer(s.shipments), sub: t('reports.stat.files', { count: s.files, size: fmt.bytes(s.bytes) }) }),
          stat({ label: t('reports.stat.collected'), value: fmt.integer(s.states.collected || 0) }),
          stat({ label: t('reports.stat.stopped'), value: fmt.integer((s.states.rejected || 0) + (s.states.declined || 0)), sub: t('reports.stat.threats', { count: s.threats }), tone: s.threats ? 'critical' : undefined }),
          stat({ label: t('reports.stat.exceptions'), value: fmt.integer(s.exceptions), tone: s.exceptions ? 'warning' : undefined }),
          stat({ label: t('reports.stat.emergencies'), value: fmt.integer(s.emergencies), sub: s.unacknowledged ? t('reports.stat.unacknowledged', { count: s.unacknowledged }) : undefined, tone: s.unacknowledged ? 'critical' : s.emergencies ? 'warning' : undefined }));
        if (!s.shipments) { replace(body, emptyState({ icon: 'report', title: t('reports.empty'), text: t('reports.emptyText') })); return; }
        const rows = h('tbody');
        const state = h('div');
        replace(body, h('div', { class: 'card rp-card' }, h('div', { class: 'tbl-scroll' }, h('table', { class: 'tbl-table rp-table' },
          h('thead', {}, h('tr', {}, ['number', 'subject', 'files', 'verdict', 'decisions', 'state'].map(c => h('th', { scope: 'col' }, t('reports.column.' + c))))), rows)), state),
          h('div', { class: 'rp-sign' }, h('p', {}, t('reports.sign.checked')), h('p', {}, t('reports.sign.seen'))));
        let drawn = 0;
        const { more } = await readAll(q, ctx.signal, (items, open) => {
          if (mine !== run) return;
          rows.append(...items.slice(drawn).map(shipmentRow));
          drawn = items.length;
          replace(state, open ? loading(t('reports.loading', { count: drawn, total: s.shipments })) : null);
        });
        if (mine === run) replace(state, more ? notice('warning', t('reports.truncated', { count: drawn, total: s.shipments })) : null);
      } catch (e) { if (!isAbort(e) && mine === run) replace(body, errorNotice(e, load)); }
    }

    ctx.onQuery((q) => { period = q.zeitraum || 'last30d'; route = q.strecke || ''; picker.setValue(period); select.value = route; load(); });
    const until = () => { const l = limits(period); return t('reports.printed', { server: store.info?.instanceName || 'Windfang', from: fmt.dateTimeShort(l.from), until: fmt.dateTimeShort(l.until), route: routes.find(r => r.id === route)?.name || t('reports.allRoutes'), time: fmt.dateTimeShort(new Date()) }); };
    const printed = h('p', { class: 'rp-printed' });
    // auch wer mit Strg+P druckt, braucht Zeitraum und Strecke auf dem Blatt
    const heading = () => { printed.textContent = until(); };
    window.addEventListener('beforeprint', heading);
    ctx.onDispose(() => window.removeEventListener('beforeprint', heading));
    el.append(pageHeader({ title: t('ui.nav.reports'), subtitle: t('reports.intro'), actions: [{ label: 'reports.print', icon: 'slip', onClick: () => window.print() }] }), printed,
      h('div', { class: 'rp-bar' }, picker, select, h('span', { class: 'grow' }), button({ text: 'CSV', icon: 'download', onClick: save('csv') }), button({ text: 'XLSX', icon: 'download', onClick: save('xlsx') })), figures, body);
    load();
  },
};
