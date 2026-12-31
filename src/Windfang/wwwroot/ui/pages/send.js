// SPDX-License-Identifier: MIT
// Abgeben auf einer Seite: Strecke mit ihren Regeln, Dateien, Zweck. Danach trägt die Szene das Paket hinein und zeigt, wie es weitergeht. Bricht etwas ab, geht es an derselben Stelle weiter,
// auch nach Neuladen, wenn dieselben Dateien wieder gewählt werden.

import {
  ApiError, add, announce, api, button, card, confirm, droppedFiles, emptyState, errorNotice, errorText, fmt, form, h, icon, isAbort, keepFocus, notice, pageHeader, progress, registerCommand, replace, t, toast, uniqueId,
} from '../kit.js';
import { contentPath, listShipments, loadRoutes, loadShipment, onShipments, shipmentPath } from './shipments-data.js';
import { amountText, sceneOf } from './shipments-words.js';
import { apiTransport, forgetFiles, matchFiles, rememberFiles, rememberedFiles, uploadFile } from './send-upload.js';
import { hintOf, readChecksum, rulesOf } from './send-rules.js';
import { windfangScene, windfangStrip } from './windfang-scene.js';

registerCommand({ id: 'send', order: 5, label: 'send.command', icon: 'send', right: 'send', href: '#/abgeben' });

/** Zustände einer Datei auf dem Weg. */
const FILE_LOOK = { waiting: 'clock', running: 'upload', paused: 'pause', done: 'check', failed: 'alert' };

export default {
  id: 'send', route: '/abgeben', sides: ['office', 'plant'], right: 'send',
  nav: { section: 'send', label: 'ui.nav.send', icon: 'send', order: 10 },
  async render(el, ctx) {
    const [routes, drafts] = await Promise.all([
      loadRoutes({ signal: ctx.signal }).then(list => list.filter(r => r.rights.includes('send'))),
      listShipments({ 'filter.state': 'draft', 'filter.own': 'true', limit: 20 }, ctx.signal).then(page => page.items),
    ]);
    const box = h('div', { class: 'send' });
    el.append(box);
    if (!routes.length) {
      replace(box, pageHeader({ title: t('ui.nav.send') }), card({ body: emptyState({ icon: 'route', title: t('send.noRoute'), text: t('send.noRoute.text') }) }));
      return;
    }
    const wanted = ctx.query.entwurf && drafts.find(d => d.id === ctx.query.entwurf);
    editor(box, ctx, routes, wanted ? [wanted, ...drafts.filter(d => d !== wanted)] : drafts);
  },
};

// ---------- Eingeben ----------

function editor(box, ctx, routes, drafts, before = null) {
  /** @type {Array<{file: File, vendor: string, showVendor: boolean}>} */
  let files = before?.files || [];
  const active = routes.filter(r => r.state === 'active');
  const options = routes.map(r => ({ value: r.id, text: r.name, helpText: r.state === 'active' ? r.description : t('send.paused'), icon: r.to === 'plant' ? 'factory' : 'building', disabled: r.state !== 'active' }));
  const where = form({
    fields: [{ name: 'routeId', type: 'radio', cards: true, label: 'send.route', options }],
    values: { routeId: before?.values.routeId ?? (active.length === 1 ? active[0].id : active.find(r => r.id === ctx.query.strecke)?.id) }, onChange: () => { drawRules(); drawFiles(); },
  });
  const why = form({
    fields: [
      { name: 'subject', label: 'send.subject', placeholder: 'send.subject.example', maxLength: 200, wide: true },
      { name: 'purpose', type: 'textarea', rows: 2, label: 'send.purpose', help: 'send.purpose.help', maxLength: 2000, wide: true },
    ], values: before?.values,
  });
  const route = () => routes.find(r => r.id === where.raw().routeId) || null;

  // ----- Regeln -----
  const rules = h('div', { class: 'send-rules' });
  function drawRules() {
    const r = route();
    replace(rules, h('h3', { class: 'send-rules-title' }, r ? t('send.rules', { route: r.name }) : t('send.rules.none')),
      r ? h('ul', { class: 'wf-facts' }, rulesOf(r).map(x => h('li', {}, icon(x.icon, { size: 17 }), h('span', {}, x.text)))) : h('p', { class: 'muted' }, t('send.rules.pick')));
  }

  // ----- Dateien -----
  const input = h('input', { type: 'file', multiple: true, class: 'sr-only', tabindex: '-1', 'aria-hidden': 'true' });
  const list = h('ul', { class: 'send-files' });
  const total = h('p', { class: 'send-total', role: 'status' });
  const fileError = h('p', { class: 'field-error', id: uniqueId('files'), 'aria-live': 'polite', hidden: true });
  const pick = button({ label: 'ui.file.chooseMany', icon: 'folderOpen', kind: 'primary', size: 'large', onClick: () => input.click(), attrs: { 'aria-describedby': fileError.id } });
  const zone = h('div', { class: 'send-drop' },
    h('div', { class: 'send-drop-door', 'aria-hidden': 'true' }, icon('package', { size: 34 })),
    h('div', { class: 'send-drop-words' }, h('p', { class: 'send-drop-title' }, t('send.drop')), h('p', { class: 'muted' }, t('send.drop.text'))), pick, input);
  const showFileError = (text) => { fileError.textContent = text || ''; fileError.hidden = !text; };

  function take(incoming) {
    let added = 0;
    const twice = [];
    for (const file of incoming) {
      const same = files.find(f => f.file.name === file.name);
      if (same && same.file.size === file.size && same.file.lastModified === file.lastModified) continue;
      if (same) { twice.push(file.name); continue; }
      files.push({ file, vendor: '', showVendor: false });
      added++;
    }
    showFileError(twice.length ? t('send.sameName', { name: twice[0] }) : '');
    if (added) {
      announce(t('send.added', { count: added }));
      // Ein Vorschlag spart Tipparbeit; wer schon etwas geschrieben hat, behält es
      if (!why.raw().subject.trim() && files.length === 1) why.setValues({ subject: files[0].file.name.replace(/\.[^.]+$/, '').replace(/[_]+/g, ' ') });
    }
    drawFiles();
  }
  input.addEventListener('change', () => { take([...input.files]); input.value = ''; });

  // Ablegen gilt auf der ganzen Seite: Wer knapp daneben trifft, soll nicht die Datei im Browser öffnen
  let depth = 0;
  const mark = () => box.classList.toggle('is-over', depth > 0);
  const hasFiles = (e) => [...(e.dataTransfer?.types || [])].includes('Files');
  const on = { dragenter: (e) => { if (hasFiles(e)) { e.preventDefault(); depth++; mark(); } }, dragleave: (e) => { if (hasFiles(e)) { depth = Math.max(0, depth - 1); mark(); } }, dragover: (e) => { if (hasFiles(e)) { e.preventDefault(); e.dataTransfer.dropEffect = 'copy'; } },
    drop: (e) => { if (!hasFiles(e)) return; e.preventDefault(); depth = 0; mark(); droppedFiles(e.dataTransfer).then(x => take(x.map(y => y.file)), toast); },
    paste: (e) => { if (e.clipboardData?.files.length) { e.preventDefault(); take([...e.clipboardData.files]); } } };
  const listening = new AbortController();
  for (const [name, fn] of Object.entries(on)) document.addEventListener(name, fn, { signal: listening.signal });
  ctx.onDispose(() => listening.abort());

  function drawFiles() {
    const r = route();
    const size = files.reduce((sum, f) => sum + f.file.size, 0);
    zone.classList.toggle('has-files', files.length > 0);
    keepFocus(list, () => replace(list, files.map((f, i) => fileRow(f, i, r))), pick);
    const over = r?.maxBytes && size > r.maxBytes;
    total.hidden = !files.length;
    total.classList.toggle('text-critical', !!over);
    total.textContent = files.length ? amountText(files.length, size) + (over ? ' – ' + t('send.tooLarge', { max: fmt.bytes(r.maxBytes) }) : '') : '';
  }
  function fileRow(f, i, r) {
    const hint = hintOf(f.file, r);
    const name = f.file.name;
    const bad = h('span', { class: 'field-error', id: uniqueId('sum'), hidden: true });
    const sum = f.showVendor ? h('input', { class: 'input mono', name: 'vendor-' + i, value: f.vendor, placeholder: t('send.vendor.example'), 'aria-label': t('send.vendor.for', { name }), 'aria-describedby': bad.id, autocomplete: 'off', spellcheck: 'false' }) : null;
    const check = () => { const wrong = !!f.vendor.trim() && !readChecksum(f.vendor); bad.textContent = wrong ? t('send.vendor.invalid') : ''; bad.hidden = !wrong; sum.toggleAttribute('aria-invalid', wrong); return !wrong; };
    if (sum) { sum.addEventListener('input', () => { f.vendor = sum.value; if (!bad.hidden) check(); }); sum.addEventListener('change', check); }
    f.check = sum ? check : () => true;
    return h('li', { class: ['send-file', hint && 'has-hint'] }, icon('file', { size: 22, className: 'send-file-icon' }),
      h('div', { class: 'send-file-main' }, h('strong', { class: 'send-file-name' }, name), h('span', { class: 'muted small' }, fmt.bytes(f.file.size)), hint ? h('span', { class: 'send-hint' }, icon('alert', { size: 15 }), hint) : null,
        sum ? h('div', { class: 'send-vendor' }, sum, bad, h('span', { class: 'field-help' }, t('send.vendor.help'))) : null),
      h('div', { class: 'send-file-tools' },
        sum ? null : button({ label: 'send.vendor', icon: 'shield', kind: 'ghost', size: 'small', focus: 'vendor:' + name, onClick: () => { f.showVendor = true; drawFiles(); list.querySelector(`[name="vendor-${i}"]`)?.focus(); } }),
        button({ icon: 'close', kind: 'ghost', size: 'small', attrs: { 'aria-label': t('ui.common.removeNamed', { name }), title: t('ui.common.removeNamed', { name }) }, focus: 'remove:' + i, onClick: () => { files = files.filter(x => x !== f); showFileError(''); drawFiles(); announce(t('send.removed', { name })); } })));
  }

  // ----- Abschicken -----
  const go = button({ label: 'send.submit', icon: 'send', kind: 'primary', size: 'large', className: 'send-go', onClick: submit });
  function submit() {
    const a = where.getValues();
    const b = why.getValues({ focus: a.ok });
    const r = route();
    const sums = files.map(f => f.check());
    showFileError(files.length ? '' : t('send.needFile'));
    if (!files.length && a.ok) pick.focus();
    if (!a.ok || !files.length || !b.ok) return;
    if (sums.includes(false)) { list.querySelector('[aria-invalid]')?.focus(); return; }
    if (r.maxBytes && files.reduce((sum, f) => sum + f.file.size, 0) > r.maxBytes) { pick.focus(); showFileError(t('send.tooLarge', { max: fmt.bytes(r.maxBytes) })); return; }
    const values = { ...a.values, ...b.values };
    listening.abort();
    carry(box, ctx, {
      route: r, values, draft: null, files: files.map(f => ({ file: f.file, name: f.file.name, size: f.file.size, vendorSha256: f.vendor.trim() ? readChecksum(f.vendor) : null, received: 0, state: 'waiting' })),
      back: () => editor(box, ctx, routes, [], { files, values }), again: () => editor(box, ctx, routes, [], { files: [], values: { routeId: r.id } }),
    });
  }

  ctx.guard(() => files.length > 0 || why.isDirty());
  ctx.onSave(submit);
  drawRules();
  drawFiles();
  replace(box, pageHeader({ title: t('ui.nav.send'), subtitle: t('send.about') }),
    drafts.length ? h('div', { class: 'send-drafts' }, drafts.slice(0, 3).map(d => unfinished(box, ctx, routes, d, () => { listening.abort(); }))) : null,
    h('div', { class: 'send-grid' },
      card({ title: number(1, t('send.step.where')), className: 'send-where', body: where }), h('aside', { class: 'card send-aside' }, rules),
      card({ title: number(2, t('send.step.what')), className: 'send-what', body: [zone, fileError, list, total] }),
      card({ title: number(3, t('send.step.why')), className: 'send-why', body: [why, h('div', { class: 'send-foot' }, h('p', { class: 'muted' }, t('send.next')), go)] })));
}

const number = (n, text) => h('span', { class: 'send-step' }, h('span', { class: 'send-n', 'aria-hidden': 'true' }, String(n)), text);

// ---------- Angefangenes ----------

/** Karte eines Entwurfs, dessen Dateien noch nicht alle da sind. */
function unfinished(box, ctx, routes, draft, onStart) {
  const status = h('p', { class: 'muted' });
  const actions = h('div', { class: 'row' });
  const el = h('section', { class: 'card send-draft' }, windfangStrip({ state: 'draft', direction: draft.to === 'office' ? 'toOffice' : 'toPlant', progress: 0.4 }),
    h('div', { class: 'send-draft-main' }, h('h2', { class: 'card-title' }, t('send.unfinished', { subject: draft.subject })), status), actions);
  const route = routes.find(r => r.id === draft.routeId);
  const drop = button({ label: 'ui.common.discard', kind: 'ghost', onClick: async () => {
    if (!await confirm({ title: t('send.unfinished.discard', { subject: draft.subject }), text: t('send.unfinished.discard.text'), confirmLabel: 'ui.common.discard', danger: true })) return;
    try { await discard(draft.id); el.remove(); } catch (e) { toast(e); }
  } });
  (async () => {
    const full = await loadShipment(draft.id, { signal: ctx.signal });
    const { files } = full;
    const open = files.filter(f => !f.sha256);
    const start = (list) => { onStart(); carry(box, ctx, { route, values: full, draft: full, files: list, back: null, again: () => { location.hash = '#/abgeben'; } }); };
    if (files.length && !open.length) {
      status.textContent = t('send.unfinished.ready', { count: files.length });
      actions.append(button({ label: 'send.unfinished.submit', icon: 'send', onClick: () => start(files.map(f => ({ ...f, state: 'done' }))) }), drop);
      return;
    }
    status.textContent = files.length ? t('send.unfinished.text', { names: fmt.list(open.map(f => f.name)) }) : t('send.unfinished.none');
    const input = h('input', { type: 'file', multiple: true, class: 'sr-only', tabindex: '-1', 'aria-hidden': 'true' });
    input.addEventListener('change', () => {
      const chosen = [...input.files];
      input.value = '';
      const { matches, missing, different } = matchFiles(files, chosen, rememberedFiles(draft.id));
      if (different.length) { toast(t('send.unfinished.different', { name: different[0].name }), 'warning'); return; }
      if (missing.length) { toast(t('send.unfinished.missing', { name: missing[0].name }), 'warning'); return; }
      const extra = files.length ? [] : chosen;
      start([...files.map(f => ({ ...f, file: matches.get(f.position), state: f.sha256 ? 'done' : 'waiting' })), ...extra.map(file => ({ file, name: file.name, size: file.size, vendorSha256: null, received: 0, state: 'waiting' }))]);
    });
    actions.append(button({ label: 'send.unfinished.choose', icon: 'folderOpen', onClick: () => input.click() }), input, drop);
  })().catch((e) => { if (!isAbort(e)) el.remove(); });
  return el;
}

/** Verwirft einen Entwurf samt dem, was schon da ist. */
async function discard(id) {
  await api.del(shipmentPath(id));
  forgetFiles(id);
}

// ---------- Hineintragen ----------

/** Lädt hoch und zeigt danach die Reise der Sendung, bis jemand weitergeht. */
function carry(box, ctx, job) {
  const total = job.files.reduce((sum, f) => sum + f.size, 0) || 1;
  const uploaded = () => job.files.reduce((sum, f) => sum + (f.state === 'done' ? f.size : f.received), 0);
  const shipment = () => job.sent || { ...job.values, state: 'draft', from: job.route?.from ?? job.values.from, to: job.route?.to ?? job.values.to, files: [] };
  const scene = windfangScene(sceneOf(shipment(), { uploading: true, progress: uploaded() / total }));
  const bar = progress({ value: 0, max: 1, label: t('send.progress') });
  const left = h('p', { class: 'muted send-left' });
  const message = h('div', { class: 'stack' });
  const list = h('ul', { class: 'send-files' });
  const tools = h('div', { class: 'row send-tools' });
  const title = h('h1', { tabindex: '-1' });
  let ctrl = null;
  let mode = 'running'; // running | paused | failed | sent
  let rate = null; // { at, bytes, speed }
  let spoken = 0;

  const rows = job.files.map(f => {
    const state = h('span', { class: 'send-file-state' });
    const own = progress({ value: f.received, max: f.size || 1, label: f.name });
    const row = h('li', { class: 'send-file' }, h('span', { class: 'send-file-icon' }), h('div', { class: 'send-file-main' }, h('strong', { class: 'send-file-name' }, f.name), own), state);
    return { row, draw() {
      row.setAttribute('class', 'send-file is-' + f.state);
      row.firstChild.replaceChildren(icon(FILE_LOOK[f.state], { size: 20 }));
      own.set(f.state === 'done' ? f.size || 1 : f.received, f.size || 1);
      state.textContent = f.state === 'done' ? t('send.file.done') : f.state === 'running' && f.waiting ? t('send.file.offline') : f.state === 'running' ? t('send.file.part', { done: fmt.bytes(f.received), size: fmt.bytes(f.size) }) : fmt.bytes(f.size);
    } };
  });

  function draw() {
    const share = uploaded() / total;
    for (const r of rows) r.draw();
    bar.set(share, 1);
    if (mode !== 'sent') scene.update(sceneOf(shipment(), { uploading: true, progress: share }));
    left.textContent = mode === 'running' ? remaining() : mode === 'paused' ? t('send.paused.text') : '';
    const step = Math.floor(share * 4);
    if (mode === 'running' && step > spoken && step < 4) { spoken = step; announce(fmt.percent(step / 4)); }
  }
  /** Restzeit aus der Geschwindigkeit der letzten Sekunden. */
  function remaining() {
    if (job.files.some(f => f.waiting)) return t('send.offline');
    const now = performance.now();
    const bytes = uploaded();
    if (!rate) { rate = { at: now, bytes, speed: 0 }; return ''; }
    if (now - rate.at > 1000) {
      const speed = Math.max(0, bytes - rate.bytes) / (now - rate.at) * 1000;
      rate = { at: now, bytes, speed: rate.speed ? rate.speed * 0.7 + speed * 0.3 : speed };
    }
    if (!rate.speed || bytes >= total) return '';
    const seconds = (total - bytes) / rate.speed;
    return seconds < 60 ? t('send.left.soon') : t('send.left.minutes', { count: Math.ceil(seconds / 60) });
  }

  function buttons() {
    const main = {
      running: [button({ label: 'send.pause', icon: 'pause', focus: 'pause', onClick: () => { mode = 'paused'; ctrl.abort(); } })],
      paused: [button({ label: 'send.resume', icon: 'play', kind: 'primary', focus: 'pause', onClick: run })],
      failed: [button({ label: 'ui.common.retry', icon: 'refresh', kind: 'primary', focus: 'pause', onClick: run })],
      sent: [button({ label: 'send.open', icon: 'eye', kind: 'primary', onClick: () => ctx.navigate('#/sendungen/' + job.sent?.id) }), button({ label: 'send.another', icon: 'plus', onClick: job.again })],
    }[mode];
    const back = mode !== 'sent' && mode !== 'running' && job.back ? button({ label: 'send.back', icon: 'arrowLeft', kind: 'ghost', onClick: async () => {
      if (await confirm({ title: t('send.back.title'), text: t('send.back.text'), confirmLabel: 'send.back.confirm' })) { stop(); if (job.draft) discard(job.draft.id).catch(() => {}); job.back(); }
    } }) : null;
    keepFocus(tools, () => replace(tools, main, back));
  }

  async function run() {
    mode = 'running';
    rate = null;
    ctrl = new AbortController();
    const { signal } = ctrl;
    replace(message);
    for (const f of job.files) if (f.state === 'paused' || f.state === 'failed') f.state = 'waiting';
    buttons();
    draw();
    let current = null;
    try {
      job.key ??= crypto.randomUUID();
      job.draft ??= await api.post('/shipments', { routeId: job.values.routeId, subject: job.values.subject, purpose: job.values.purpose }, { signal, idempotencyKey: job.key });
      const path = shipmentPath(job.draft.id);
      for (const f of job.files) {
        if (f.position) continue;
        current = f;
        const known = await api.post(path + '/files', { name: f.name, size: f.size, vendorSha256: f.vendorSha256 }, { signal });
        f.position = known.position;
        if (known.sha256) f.state = 'done'; // eine leere Datei ist mit der Ankündigung schon da
      }
      rememberFiles(job.draft.id, job.files.filter(f => f.file).map(f => f.file));
      for (const f of job.files) {
        if (f.state === 'done') continue;
        current = f;
        f.state = 'running';
        const from = f.begun ? undefined : f.received;
        f.begun = true;
        await uploadFile({ file: f.file, transport: apiTransport(contentPath(job.draft.id, f.position)), from, signal, onProgress: (n) => { f.received = n; draw(); }, onWaiting: (w) => { f.waiting = w; if (w) announce(t('send.offline')); draw(); } });
        f.state = 'done';
        f.received = f.size;
        draw();
      }
      current = null;
      await api.post(path + '/submit', undefined, { signal });
      forgetFiles(job.draft.id);
      await sent();
    } catch (e) {
      if (current) { current.state = isAbort(e) ? 'paused' : 'failed'; current.waiting = false; }
      if (ctx.signal.aborted) return;
      if (!isAbort(e)) { mode = 'failed'; replace(message, e instanceof ApiError ? notice('error', [current && h('strong', {}, current.name + ': '), errorText(e)]) : errorNotice(e)); }
      buttons();
      draw();
    }
  }

  /** Ab hier zeigt die Seite die echte Sendung und folgt ihr. */
  async function sent() {
    mode = 'sent';
    ctx.guard(() => false);
    const show = async () => {
      job.sent = await loadShipment(job.draft.id, { signal: ctx.signal });
      scene.update(sceneOf(job.sent));
      title.textContent = t('send.done', { number: job.sent.number });
    };
    offs.push(onShipments(() => show().catch(() => {})));
    try { await show(); } catch (e) { if (!isAbort(e)) replace(message, errorNotice(e)); }
    replace(files, h('p', { class: 'answer-text' }, t(job.route?.approval === 'whenNotice' ? 'send.done.textNotice' : 'send.done.text')));
    buttons();
    title.focus({ preventScroll: true });
  }

  const offs = [];
  const stop = () => { ctrl?.abort(); for (const off of offs) off(); };
  ctx.onDispose(stop);
  ctx.guard(() => mode !== 'sent');
  ctx.onSave(null);

  title.textContent = t('send.carrying', { subject: job.values.subject });
  const files = h('div', { class: 'stack' }, h('div', {}, bar, left), list);
  add(list, rows.map(r => r.row));
  replace(box, h('header', { class: 'page-head' }, h('div', { class: 'page-title' }, h('div', {}, title, h('p', { class: 'page-sub' }, job.route?.name || job.values.routeName)))),
    h('div', { class: 'card wf-card' }, scene, message, files, tools));
  title.focus({ preventScroll: true });
  document.querySelector('.main')?.scrollTo?.({ top: 0 });
  run();
}
