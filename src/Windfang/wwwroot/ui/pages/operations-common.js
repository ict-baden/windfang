// SPDX-License-Identifier: MIT
// Was Ereignisse, Alarme und Mails gemeinsam haben: Zustände, Texte, Filter.

import { t, has, seg, statusDot } from '../kit.js';

const SEVERITY_TONE = { info: 'unknown', warning: 'warning', error: 'critical', critical: 'critical' };
const DELIVERY_TONE = { pending: 'busy', sent: 'good', partial: 'warning', failed: 'critical', notDelivered: 'critical' };

/** Schweregrade, der schwerste zuerst. */
export const SEVERITIES = ['critical', 'error', 'warning', 'info'];

/** Text zu einem Schlüssel oder der Wert selbst, wenn es keinen gibt. */
export const named = (prefix, value) => (has(prefix + value) ? t(prefix + value) : String(value ?? ''));

/** Auswahl für Filter aus einer Liste fester Werte. */
export const choices = (list, prefix) => list.map(value => ({ value, text: named(prefix, value) }));

/** Schweregrad eines Ereignisses oder Alarms. */
export const severity = (e) => statusDot(SEVERITY_TONE[e.severity] || 'unknown', named('events.severity.', e.severity));

/** Bearbeitung eines Ereignisses. */
export const eventStatus = (e) => statusDot({ open: 'warning', resolved: 'good' }[e.status] || 'off', named('events.status.', e.status));

/** Text aus Schlüssel und Angaben, wie ihn der Server liefert. */
export const textOf = (ref) => (has(ref.key) ? t(ref.key, ref.args) : ref.key);

/** Kurzer Name einer Ereignisart, z. B. „Aufgabe gescheitert“. */
export const typeName = (type) => named('events.type.', type);

/** Adresse eines Ereignisses. */
export const eventPath = (id) => '#/verwaltung/ereignisse/' + seg(id);

/** Zeichen für den Stand einer Zustellung oder aller Zustellungen eines Alarms. */
export const deliveryDot = (status, text) => statusDot(DELIVERY_TONE[status], text);

/** Stand einer einzelnen Zustellung (E-Mail oder Webhook). */
export const deliveryStatus = (d) => deliveryDot(d.status, t('mail.status.' + d.status));
