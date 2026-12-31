// SPDX-License-Identifier: MIT
// Aus einem Nachweis (GET /approval/{id}, /shipments/{id}/slip, /reports/shipments) werden ganze Sätze: was geprüft wurde und was nicht. Ohne DOM, damit andere Seiten und Tests sie benutzen können.

import { fmt, has, t } from '../i18n.js';

const TYPE = 'findings.type.';
const NUMBERS = new Set(['bytes', 'count', 'limit']);
/** Gründe, aus denen ein Scanner genau diese Datei nicht prüfen kann. Alles andere heißt: Er war gerade nicht brauchbar. */
const LASTING = { 'scanner.too-large': 'tooLarge', 'scanner.limit-exceeded': 'limitExceeded', 'scanner.encrypted': 'encrypted', 'scanner.entry-too-large': 'entryTooLarge', 'scanner.archive-unreadable': 'archiveUnreadable', 'scanner.file-damaged': 'fileDamaged' };

/** Werte eines Befunds für seinen Text: Dateitypen sind selbst Texte, Zahlen kommen als Text. */
function values(finding) {
  return Object.fromEntries(Object.entries(finding.values || {}).map(([k, v]) => [k, String(v).startsWith(TYPE) && has(v) ? t(v) : NUMBERS.has(k) && /^-?\d+$/.test(v) ? Number(v) : v]));
}

/** Satz zu einem Befund, mit dem Ort im Archiv davor. */
export function findingText(finding) {
  const key = 'findings.' + finding.id + '.text';
  return (finding.path ? finding.path + ': ' : '') + (has(key) ? t(key, values(finding)) : finding.id);
}

/** Rat zu einem Befund oder leer. */
export function findingAdvice(finding) {
  const key = 'findings.' + finding.id + '.advice';
  return has(key) ? t(key, values(finding)) : '';
}

/** Name des Dateityps einer Datei. Einen eigenen Typ des Betreibers nennt der Befund beim Namen. */
export function typeName(file) {
  const id = file.typeId;
  if (!id) return t('findings.type.unknown');
  return has(TYPE + id) ? t(TYPE + id) : file.check?.findings.find(x => x.id === 'type.custom' && !x.path)?.values?.name || t('approval.file.ownType');
}

/** Warum ein Scanner eine Datei nicht geprüft hat. */
export function scanReason(reason) {
  return t('approval.scanReason.' + (LASTING[reason] || 'notReady'));
}

/** Vergleich mit der Prüfsumme des Herstellers: 'match', 'mismatch' oder 'none'. */
export function vendorState(file) {
  if (!file.vendorSha256) return 'none';
  return file.sha256 && file.vendorSha256.toLowerCase() === file.sha256 ? 'match' : 'mismatch';
}

/**
 * Vergleicht eine eingefügte Prüfsumme mit der einer Datei. Leerzeichen, Doppelpunkte und ein mitkopierter Dateiname stören nicht.
 * @returns {'empty'|'invalid'|'match'|'mismatch'}
 */
export function compareChecksum(text, sha256) {
  const clean = String(text || '').trim().toLowerCase();
  if (!clean) return 'empty';
  const found = /(?:^|[^0-9a-f])([0-9a-f]{64})(?![0-9a-f])/.exec(clean)?.[1] ?? (/^[0-9a-f]{64}$/.exec(clean.replace(/[\s:-]/g, '')) || [])[0];
  if (!found) return 'invalid';
  return found === sha256 ? 'match' : 'mismatch';
}

/** Der Server hat ohne Menschen weitergegeben. */
const byServer = (decision) => decision.kind === 'approved' && decision.person.kind === 'system';

/** Art einer Entscheidung für Texte: automatic heißt, die Strecke verlangte keine Freigabe. */
export const decisionKind = (decision) => (byServer(decision) ? 'automatic' : decision.kind);

/** Letzte Notfreigabe, die noch niemand zur Kenntnis genommen hat, oder null. */
export function openEmergency(evidence) {
  const at = evidence.decisions.map(d => d.kind).lastIndexOf('emergency');
  return at >= 0 && !evidence.decisions.slice(at).some(d => d.kind === 'acknowledged') ? evidence.decisions[at] : null;
}

/** Schlechtestes Urteil über alle Dateien; null, solange eines fehlt. */
export function worstVerdict(files) {
  const order = ['allowed', 'notice', 'unchecked', 'blocked'];
  return files.length && files.every(f => f.verdict) ? order[Math.max(...files.map(f => order.indexOf(f.verdict)))] : null;
}

/**
 * Was geprüft wurde und was nicht, in ganzen Sätzen. Was offen bleibt, steht immer da, auch wenn alles unauffällig ist: Niemand soll aus einer langen Liste von Haken mehr lesen, als sie sagt.
 * @param {object} evidence Nachweis einer Sendung
 * @param {{current?: boolean}} [o] current: false, wenn es seit der Prüfung neue Signaturen gibt
 * @returns {{checked: Array<{tone: 'good'|'warning', text: string}>, open: Array<{tone: 'warning'|'critical'|'info', text: string}>}}
 */
export function statements(evidence, o = {}) {
  const { files } = evidence;
  const checked = [];
  const open = [];
  const total = files.length;
  const done = files.filter(f => f.check?.state === 'done');

  const clean = new Map();
  for (const f of done) {
    for (const s of f.check.scans) {
      if (s.outcome !== 'clean') continue;
      const c = clean.get(s.scannerName) || { count: 0, at: null, undated: false };
      c.count++;
      if (!s.signaturesAt) c.undated = true; else if (!c.at || s.signaturesAt < c.at) c.at = s.signaturesAt;
      clean.set(s.scannerName, c);
    }
  }
  for (const [scanner, c] of clean) {
    const text = t(c.count === total ? 'approval.checked.scannerAll' : 'approval.checked.scannerSome', { scanner, count: c.count, total });
    checked.push({ tone: 'good', text: c.at && !c.undated ? text + ' ' + t('approval.checked.signatures', { date: fmt.dateTimeShort(c.at) }) : text });
  }

  const complete = done.filter(f => f.check.complete && f.check.findings.every(x => x.verdict !== 'unchecked' && x.verdict !== 'blocked'));
  if (complete.length) {
    const notices = complete.flatMap(f => f.check.findings).filter(x => x.verdict === 'notice').length;
    checked.push({ tone: notices ? 'warning' : 'good', text: t(complete.length === total ? 'approval.checked.rulesAll' : 'approval.checked.rulesSome', { count: complete.length, total }) + (notices ? ' ' + t('approval.checked.notices', { count: notices }) : '') });
  }
  const match = files.filter(f => vendorState(f) === 'match').length;
  if (match) checked.push({ tone: 'good', text: t('approval.checked.vendor', { count: match }) });

  for (const f of files) {
    if (!f.check || f.check.state === 'queued' || f.check.state === 'running') { open.push({ tone: 'warning', text: t('approval.open.running', { name: f.name }) }); continue; }
    for (const x of f.check.findings) if (x.verdict === 'unchecked' || x.verdict === 'blocked') open.push({ tone: x.verdict === 'blocked' ? 'critical' : 'warning', text: t('approval.open.finding', { name: f.name, text: findingText(x) }) });
    for (const s of f.check.scans) {
      if (s.outcome === 'infected') open.push({ tone: 'critical', text: t('approval.open.infected', { name: f.name, scanner: s.scannerName, threat: s.threat || '?' }) });
      else if (s.outcome !== 'clean') open.push({ tone: 'warning', text: t('approval.open.scanner', { name: f.name, scanner: s.scannerName, reason: scanReason(s.reason) }) });
    }
    if (!f.check.scans.length) open.push({ tone: 'warning', text: t('approval.open.noScanner', { name: f.name }) });
  }
  for (const f of files) if (vendorState(f) === 'mismatch') open.push({ tone: 'critical', text: t('approval.open.vendorMismatch', { name: f.name }) });
  if (o.current === false && done.length) open.push({ tone: 'warning', text: t('approval.open.outdated') });
  const without = files.filter(f => vendorState(f) === 'none').length;
  if (without) open.push({ tone: 'info', text: t('approval.open.vendor', { count: without, total }) });
  open.push({ tone: 'info', text: t('approval.open.meaning') });
  return { checked, open };
}

/** Eine Entscheidung als Satz ohne Zeitpunkt: wer, in wessen Vertretung, ob über Eigenes. */
export function decisionText(decision) {
  return [t('approval.decision.' + decisionKind(decision), { person: decision.person.name }), decision.onBehalfOf && t('approval.decision.onBehalfOf', { person: decision.onBehalfOf.name }), decision.own && t('approval.decision.own')].filter(Boolean).join(' ');
}
