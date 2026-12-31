// SPDX-License-Identifier: MIT
// Eine Sendung in Worten und als Bild: Zustand, Satz unter der Szene, Schritte der Prüfung, Befunde, Vorgänge der Zeitleiste. Übersicht, Abgeben, Sendungen und Abholen sagen damit überall
// dasselbe. Diese Datei rechnet nur und greift nicht auf DOM oder Netz zu (Tests: tests/ui/shipments-words.test.mjs).

import { fmt, has, t, tx } from '../i18n.js';

/** Zustände in der Reihenfolge einer Reise. */
export const STATES = ['draft', 'checking', 'awaitingApproval', 'available', 'collected', 'held', 'rejected', 'declined', 'recalled', 'expired'];

/** Farbe und Symbol je Zustand; der Text steht immer dabei. */
const LOOK = {
  draft: ['', 'edit'], checking: ['accent', 'scan'], awaitingApproval: ['accent', 'stamp'], available: ['good', 'pickup'], collected: ['good', 'check'],
  held: ['warning', 'pause'], rejected: ['critical', 'block'], declined: ['critical', 'block'], recalled: ['', 'undo'], expired: ['', 'clock'],
};

/** Farbplatz und Symbol eines Zustands für chip(). */
export const stateLook = (state) => ({ tone: LOOK[state]?.[0] || undefined, icon: LOOK[state]?.[1] || 'info' });

/** Name eines Zustands. */
export const stateName = (state) => t('shipmentlist.state.' + state);

/** Farbplatz und Symbol je Urteil. */
export const VERDICT_LOOK = { allowed: { tone: 'good', icon: 'check' }, notice: { tone: 'warning', icon: 'info' }, unchecked: { tone: 'warning', icon: 'help' }, blocked: { tone: 'critical', icon: 'block' } };

/**
 * Wie etwas Bereitliegendes oder Abgeholtes durchgekommen ist (ReleaseForm auf dem Server). „Geprüft und freigegeben“ steht nur dort, wo beides stimmt; Mail, Begleitzettel und „windfang verify“
 * benutzen dieselben Sätze.
 */
const RELEASE_LOOK = { approved: ['good', 'check'], automatic: ['good', 'check'], emergency: ['warning', 'stamp'], exception: ['warning', 'info'], emergencyException: ['warning', 'info'], outdated: ['warning', 'info'] };

/** Der Satz dazu mit Farbplatz und Symbol; null, solange nichts herausgegeben ist. */
export const releaseOf = (s) => (RELEASE_LOOK[s.release] ? { text: t('approval.release.' + s.release), tone: RELEASE_LOOK[s.release][0], icon: RELEASE_LOOK[s.release][1] } : null);

/** Dasselbe in zwei, drei Wörtern. */
const releaseName = (s) => (RELEASE_LOOK[s.release] ? t(`approval.release.${s.release}.short`) : stateName(s.state));

/** Dateien, die sich nicht vollständig prüfen ließen, als Aufzählung; leer, wenn es keine gibt. */
export function uncheckedNames(s, max = 3) {
  const names = (s.files || []).filter(f => f.verdict === 'unchecked').map(f => f.name);
  const shown = names.slice(0, max).join(', ');
  return names.length > max ? t('pickup.unchecked.more', { names: shown, count: names.length - max }) : shown;
}

const RANK = ['allowed', 'notice', 'unchecked', 'blocked'];
const worse = (a, b) => (RANK.indexOf(b) > RANK.indexOf(a) ? b : a);

/** Richtung für Szene und Streifen. */
export const directionOf = (s) => (s?.to === 'office' ? 'toOffice' : 'toPlant');

/** Zeitspanne seit einem Zeitpunkt in Worten, die hinter „seit“ passen: „20 Minuten“. */
export function sinceText(value, now = Date.now()) {
  const minutes = Math.max(0, Math.floor((now - Date.parse(value)) / 60_000));
  if (minutes < 1) return t('scene.since.moment');
  if (minutes < 60) return t('scene.since.minutes', { count: minutes });
  if (minutes < 48 * 60) return t('scene.since.hours', { count: Math.round(minutes / 60) });
  return t('scene.since.days', { count: Math.round(minutes / 1440) });
}

/** Der neueste Lauf der Prüfung je Datei: Kennung der Datei → Lauf. Der Server liefert sie je Datei neueste zuerst. */
export function latestRuns(shipment) {
  const out = new Map();
  for (const run of shipment.inspections || []) {
    const known = out.get(run.fileId);
    if (!known || run.run > known.run) out.set(run.fileId, run);
  }
  return out;
}

// ---------- Schritte ----------

/** Schritte in der Reihenfolge der Prüfung und die Anfänge der Befunde, die zu ihnen gehören. */
const STEPS = [['name', ['name']], ['type', ['type', 'program']], ['archive', ['archive', 'limit']], ['content', ['office', 'pdf', 'xml', 'markup', 'json', 'text', 'csv', 'firmware', 'inspection']], ['signature', ['signature']]];
/** Eine gültige Signatur und ein eingebettetes Dokument sind Auskünfte, keine Mängel. */
const STEP_STATE = { allowed: 'done', notice: 'notice', unchecked: 'notice', blocked: 'failed' };

const step = (id, state, verdict) => ({ label: t('scene.step.' + id), state, text: t('scene.stepState.' + (verdict || state)) });

/**
 * Tafel an der Wand. Der Server nennt den Stand je Datei, nicht je Schritt: Solange die Prüf-Engine arbeitet, laufen deshalb ihre fünf Schritte zusammen, danach der Virenscanner. Was ein
 * vorzeitiges Ende übersprungen hat, bleibt offen.
 */
export function checkSteps(shipment) {
  const files = shipment.files || [];
  const runs = latestRuns(shipment);
  const ids = [...STEPS.map(s => s[0]), 'scanner'];
  const list = files.map(f => runs.get(f.id));
  if (shipment.state === 'draft') return ids.map(id => step(id, 'open'));
  if (!files.length || list.some(r => !r)) return ids.map(id => step(id, shipment.state === 'checking' && id !== 'scanner' ? 'active' : 'open'));
  const reports = list.map(r => r.report);
  const checking = shipment.state === 'checking' || list.some(r => r.state === 'queued' || r.state === 'running');
  const engine = STEPS.map(([id, prefixes], i) => {
    if (reports.some(r => !r)) return step(id, checking ? 'active' : 'open');
    let verdict = 'allowed';
    let reached = true;
    for (const r of reports) {
      const at = r.findings.map(f => STEPS.findIndex(s => s[1].includes(f.id.split('.')[0])));
      for (const [n, f] of r.findings.entries()) if (at[n] === i) verdict = worse(verdict, f.verdict);
      if (!r.complete && at.length && Math.max(...at) < i) reached = false;
    }
    if (!reached && verdict === 'allowed') return step(id, 'open');
    return step(id, STEP_STATE[verdict], verdict);
  });
  const scans = list.flatMap(r => r.scans || []);
  const scanned = list.every(r => r.scans?.length);
  let scanner;
  if (scans.some(s => s.outcome === 'infected')) scanner = step('scanner', 'failed', 'infected');
  else if (scans.some(s => s.outcome === 'unchecked')) scanner = step('scanner', 'notice', 'unchecked');
  else if (scanned) scanner = step('scanner', 'done', 'allowed');
  else scanner = step('scanner', checking && reports.every(Boolean) ? 'active' : 'open');
  return [...engine, scanner];
}

// ---------- Befunde ----------

/** Werte eines Befunds für t(): Kennungen von Typen werden zu Namen. */
const findingArgs = (values) => Object.fromEntries(Object.entries(values || {}).map(([k, v]) => [k, typeof v === 'string' && v.startsWith('findings.') && has(v) ? { key: v } : v]));

/** Ein Befund als Satz mit Rat. */
export function findingText(f) {
  const key = 'findings.' + f.id;
  if (!has(key + '.text')) return { text: t('shipmentlist.finding.unknown', { id: f.id }), advice: '' };
  return { text: t(key + '.text', findingArgs(f.values)), advice: has(key + '.advice') ? t(key + '.advice', findingArgs(f.values)) : '' };
}

/** Name eines Dateityps; eigene Typen des Betreibers heißen nach ihrer Kennung. */
export function typeName(id) {
  if (!id) return t('findings.type.unknown');
  return has('findings.type.' + id) ? t('findings.type.' + id) : id.replace(/^custom\./, '');
}

/** Warum ein Scanner nichts sagen konnte: Der Server nennt einen Textschlüssel. */
export const scannerReason = (key) => (has(key) ? t(key) : t('shipmentlist.scan.uncheckedReason', { reason: key || '–' }));

/** Alles, was an einer Datei auffiel, das Schlimmste zuerst: Befunde der Engine und Antworten der Scanner. */
export function noticesOf(run) {
  if (!run) return [];
  const list = (run.report?.findings || []).map(f => ({ id: f.id, verdict: f.verdict, path: f.path, ...findingText(f) }));
  for (const s of run.scans || []) {
    if (s.outcome === 'infected') list.push({ id: 'scan.infected', verdict: 'blocked', path: '', text: s.threat ? t('shipmentlist.scan.threat', { scanner: s.scannerName, threat: s.threat }) : t('shipmentlist.scan.changed', { scanner: s.scannerName }), advice: t('shipmentlist.scan.threat.advice') });
    else if (s.outcome === 'unchecked') list.push({ id: 'scan.unchecked', verdict: 'unchecked', path: '', text: t('shipmentlist.scan.unchecked', { scanner: s.scannerName }) + ' ' + scannerReason(s.reason), advice: '' });
  }
  return list.sort((a, b) => RANK.indexOf(b.verdict) - RANK.indexOf(a.verdict));
}

/** Schlechtestes Urteil über alle Dateien oder null, solange eines fehlt. */
export function verdictOf(shipment) {
  const files = shipment.files || [];
  if (!files.length || files.some(f => !f.verdict)) return files.map(f => f.verdict).find(v => v === 'blocked') || null;
  return files.map(f => f.verdict).reduce(worse, 'allowed');
}

// ---------- Schild und Satz ----------

/** Kurze Schilder am Tisch zu den Kennungen der Befunde. Stehen mehrere zur Wahl, gilt das obere: Es erklärt am meisten. */
const SIGNS = [
  [/^scan\.infected$/, 'infected'], [/\.encrypted$/, 'encrypted'], [/^type\.(mismatch|notAsNamed|extension)$/, 'wrongType'], [/^type\.notAllowed$/, 'notAllowed'], [/^type\./, 'unknownType'], [/^program\./, 'program'],
  [/^office\.(macros|macrosHidden|excel4|pptMacros)$/, 'macros'], [/^name\./, 'name'], [/^archive\./, 'archive'], [/^limit\./, 'limit'], [/^signature\.changed$/, 'changed'], [/^scan\.unchecked$/, 'scanner'],
];

/** Grund in zwei, drei Wörtern für das Schild am Tisch; leer, wenn der Zustand keinen hat. */
export function signOf(shipment) {
  if (shipment.state === 'declined') return t('scene.sign.declined');
  if (shipment.state !== 'held' && shipment.state !== 'rejected') return '';
  if (shipment.state === 'held' && shipment.stateReason?.hold !== 'content') return t('scene.sign.technical');
  const wanted = shipment.state === 'held' ? 'unchecked' : 'blocked';
  const found = [...latestRuns(shipment).values()].flatMap(noticesOf).filter(n => n.verdict === wanted);
  const sign = SIGNS.find(([pattern]) => found.some(n => pattern.test(n.id)))?.[1];
  return t('scene.sign.' + (sign || shipment.state));
}

/** Grund eines Zustands als Satz, wenn der Server einen nennt; ohne die Begründung eines Menschen. */
export function reasonText(shipment) {
  const r = shipment.stateReason;
  return r?.key && has(r.key) ? tx(r) : '';
}

/** Name am Pult: wer zuletzt freigegeben, abgelehnt oder weitergegeben hat; leer, wenn die Strecke es von selbst tat. */
export function deciderOf(shipment) {
  const last = [...(shipment.decisions || [])].filter(d => d.kind !== 'acknowledged').sort((a, b) => Date.parse(b.at) - Date.parse(a.at))[0];
  return last && last.person.kind !== 'system' ? last.person.name : '';
}

/** Name der Seite in einem Satz: „auf der Anlagenseite“ steht in den Texten selbst, je Richtung. */
const way = (s) => (directionOf(s) === 'toOffice' ? 'toOffice' : 'toPlant');

/**
 * Der eine Satz unter dem Bild.
 * @param {object} s Sendung
 * @param {{progress?: number, now?: number, uploading?: boolean}} [o] progress: Anteil 0 bis 1, solange hochgeladen wird
 */
export function sentenceOf(s, o = {}) {
  const now = o.now ?? Date.now();
  const base = 'scene.sentence.';
  const by = deciderOf(s);
  switch (s.state) {
    case 'draft': return o.uploading ? t(`${base}uploading.${way(s)}`, { percent: fmt.percent(o.progress || 0) }) : t(base + 'draft');
    case 'checking': return t(base + 'checking');
    case 'awaitingApproval': return t(base + 'awaitingApproval' + ((s.verdict ?? verdictOf(s)) === 'unchecked' ? '.excepted' : ''), { since: sinceText(s.stateSince, now) });
    case 'available': return s.expiresAt ? t(`${base}available.${way(s)}`, { release: releaseName(s), until: fmt.date(s.expiresAt) }) : t(`${base}availableNow.${way(s)}`, { release: releaseName(s) });
    case 'collected': return t(`${base}collected.${way(s)}`, { when: fmt.dateTimeShort(s.stateSince) });
    case 'held': return s.stateReason?.hold === 'content' ? t(base + 'held.content') : t(base + 'held.technical');
    case 'rejected': return t(base + 'rejected');
    case 'declined': return by ? t(base + 'declinedBy', { name: by }) : t(base + 'declined');
    case 'recalled': return t(base + 'recalled');
    case 'expired': return t(base + 'expired');
    default: return stateName(s.state);
  }
}

/** Alles für windfangScene() oder update(). */
export function sceneOf(s, o = {}) {
  const state = STATES.includes(s.state) ? s.state : 'draft';
  return {
    state, direction: directionOf(s), progress: state === 'draft' ? o.progress ?? 0 : 1, steps: o.steps === false ? [] : checkSteps(s),
    labels: {
      sentence: sentenceOf(s, o), picture: t(`scene.picture.${state}.${way(s)}`), office: t('scene.place.office'), room: t('scene.place.room'), plant: t('scene.place.plant'),
      name: state === 'awaitingApproval' ? t('scene.desk.waiting') : ['available', 'collected', 'declined'].includes(state) ? deciderOf(s) : '', reason: signOf(s),
    },
  };
}

// ---------- Zeitleiste, Größe, Frist ----------

/** Ein Vorgang der Zeitleiste als Satz. */
export function eventText(e) {
  const key = ['shipments', 'event', e.kind].join('.');
  return has(key) ? t(key, e.args || {}) : STATES.includes(e.kind) ? stateName(e.kind) : e.kind;
}

/** Anzahl und Größe: „3 Dateien, 1,2 MB“. */
export const amountText = (count, bytes) => t('shipmentlist.amount', { count, size: fmt.bytes(bytes) });

/** Wie lange etwas noch bereitliegt; tone „warning“ in den letzten zwei Tagen. */
export function deadline(value, now = Date.now()) {
  if (!value) return null;
  const hours = (Date.parse(value) - now) / 3_600_000;
  if (hours <= 0) return { text: t('pickup.left.over'), tone: 'critical' };
  if (hours < 24) return { text: t('pickup.left.hours', { count: Math.max(1, Math.floor(hours)) }), tone: 'warning' };
  const days = Math.floor(hours / 24);
  return { text: t('pickup.left.days', { count: days }), tone: days < 3 ? 'warning' : undefined };
}

/** Prüfsumme in Achtergruppen, damit man sie Stück für Stück vergleichen kann. */
export const groupHash = (hash) => String(hash || '').replace(/(.{8})(?=.)/g, '$1 ');
