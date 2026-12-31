// SPDX-License-Identifier: MIT
// Gemeinsamer Zustand der Oberfläche: Angaben zum Server, der angemeldete Benutzer, seine Rechte und Vorlieben.
// Die Datei greift beim Laden nicht auf DOM oder Netz zu.

import { api } from './api.js';

/** info: Antwort von GET /info (info.side: die Seite dieses Anschlusses); me: Antwort von GET /me oder null (nicht angemeldet) */
export const store = { info: null, me: null };

const listeners = new Set();

/** Setzt den angemeldeten Benutzer und meldet es allen, die zuhören. */
export function setMe(me) {
  store.me = me;
  for (const fn of [...listeners]) {
    try { fn(me); } catch (e) { console.error(e); }
  }
}

/**
 * Hört auf Änderungen am eigenen Konto (Anmeldung, Rechte, Name).
 * @param {(me: object|null) => void} fn
 * @returns {() => void} Abmelden
 */
export function onMe(fn) {
  listeners.add(fn);
  return () => listeners.delete(fn);
}

/** Lädt das eigene Konto neu, z. B. nach geänderten Rechten. */
export async function reloadMe() {
  setMe(await api.get('/me', { background: true }));
  return store.me;
}

/**
 * Hat der Benutzer das Recht? Bei einer Liste genügt eines davon; ohne Angabe immer true. Nur für die Darstellung: der
 * Server prüft jedes Recht selbst.
 * @param {string|string[]|null|undefined} permission
 */
export function can(permission) {
  if (!permission) return true;
  const own = store.me?.permissions || [];
  return Array.isArray(permission) ? permission.some(p => own.includes(p)) : own.includes(permission);
}

/**
 * Hat der Benutzer auf dieser Seite eines dieser Rechte an irgendeiner Strecke (send, approve, inspect, collect, view, emergency)? Ohne Angabe immer true. An welcher Strecke, weiß nur der
 * Server.
 * @param {string|string[]|null|undefined} right
 */
export function canOnRoute(right) {
  if (!right) return true;
  const own = store.me?.routeRights || [];
  return [right].flat().some(r => own.includes(r));
}

/** Vorlieben des Benutzers auf dem Server (gespeicherte Ansichten, Spalten, ausgeblendete Hinweise). */
export const prefs = {
  /** Wert zu einem Schlüssel oder undefined. */
  get(key) {
    const v = store.me?.preferences?.[key];
    return v === null ? undefined : v;
  },
  /** Setzt einen Wert (null entfernt ihn). Gilt sofort; scheitert das Speichern, kommt ein Fehler und der alte Wert zurück. */
  async set(key, value) {
    if (!store.me) return;
    const before = store.me.preferences || {};
    const next = { ...before };
    if (value == null) delete next[key]; else next[key] = value;
    store.me.preferences = next;
    try {
      const me = await api.patch('/me', { preferences: { [key]: value ?? null } }, { keepalive: true });
      if (store.me) store.me.version = me.version;
    } catch (e) {
      if (store.me) store.me.preferences = before;
      throw e;
    }
  },
};
