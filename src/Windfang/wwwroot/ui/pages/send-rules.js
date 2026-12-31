// SPDX-License-Identifier: MIT
// Was auf einer Strecke gilt, in Sätzen und bevor jemand etwas abgibt. Dazu ein erster Blick auf Name und Größe: Er ersetzt die Prüfung nicht, erspart aber einen vergeblichen Weg.

import { fmt, t } from '../i18n.js';
import { typeName } from './shipments-words.js';

/** Endungen von Programmen und Skripten und von Office-Dateien mit Makros. */
const PROGRAMS = new Set(['exe', 'dll', 'sys', 'scr', 'com', 'msi', 'bat', 'cmd', 'ps1', 'vbs', 'js', 'sh', 'py', 'jar', 'lnk']);
const MACROS = new Set(['docm', 'xlsm', 'pptm', 'xlsb', 'vsdm']);

const extension = (name) => /\.([^.]+)$/.exec(name)?.[1].toLowerCase() || '';

/** Regeln der Strecke als Liste { icon, text }. */
export function rulesOf(route) {
  const types = route.allowedTypes;
  return [
    { icon: 'file', text: types.length ? t('send.rule.types', { types: fmt.list(types.map(x => x.name || typeName(x.id))) }) : t('send.rule.anyType') },
    route.maxBytes ? { icon: 'package', text: t('send.rule.size', { size: fmt.bytes(route.maxBytes) }) } : null,
    route.allowExecutables ? { icon: 'power', text: t('send.rule.programs') } : { icon: 'block', text: t('send.rule.noPrograms') },
    { icon: 'lock', text: t(route.allowUnchecked ? 'send.rule.encryptedException' : 'send.rule.encrypted') },
    { icon: 'stamp', text: t(route.approval === 'whenNotice' ? 'send.rule.approvalNotice' : route.ownAllowed ? 'send.rule.approvalOwn' : 'send.rule.approval') },
    { icon: 'clock', text: t(route.to === 'office' ? 'send.rule.days.toOffice' : 'send.rule.days.toPlant', { count: route.availableDays }) },
  ].filter(Boolean);
}

/**
 * Was an einer gewählten Datei schon jetzt auffällt, als Satz, oder leer.
 * @param {{name: string, size: number}} file
 */
export function hintOf(file, route) {
  if (!route) return '';
  const ext = extension(file.name);
  const types = route.allowedTypes;
  if (!file.size) return t('send.hint.empty');
  if (!route.allowExecutables && PROGRAMS.has(ext)) return t('send.hint.program');
  if (types.length && !types.some(x => x.extensions.includes(ext))) return t('send.hint.type', { extension: ext ? '.' + ext : '–' });
  if (!route.allowActiveContent && MACROS.has(ext)) return t('send.hint.macros');
  return '';
}

/** Prüfsumme aus der Zwischenablage oder einer Herstellerseite: ohne Leerzeichen, klein; null, wenn es keine SHA-256 ist. */
export function readChecksum(text) {
  const s = String(text).replace(/^sha-?256[:=\s]+/i, '').replace(/[\s:-]/g, '').toLowerCase();
  return /^[0-9a-f]{64}$/.test(s) ? s : null;
}
