// SPDX-License-Identifier: MIT
// Anmeldestellen für Module: Abschnitte der Einstellungen, Suchquellen und Befehle.
// Ein Modul ruft sie beim Laden seiner Seitendatei auf (ui/pages/<modul>.js). Beispiele: ui/KIT.md.

const settingsViews = new Map();
const searches = new Map();
const commands = new Map();

function put(map, item) {
  if (!item?.id) throw new Error('registry: id fehlt');
  if (map.has(item.id)) console.warn('Windfang: doppelt angemeldet: ' + item.id);
  map.set(item.id, item);
}

const byOrder = (a, b) => (a.order ?? 100) - (b.order ?? 100);

/**
 * Eigene Ansicht für einen Abschnitt der Einstellungen (id = Schlüssel wie „operations.mail“) oder eine zusätzliche Seite
 * dort. Ohne Anmeldung zeichnet der Rahmen ein Formular aus der Beschreibung des Servers.
 * @param {{id: string, module?: string, label?: string, permission?: string|string[],
 *   extra?: (el: HTMLElement, ctx: object, setting: object, form: object) => void, render?: (el: HTMLElement, ctx: object, setting: object|null) => void|Promise<void>,
 *   fields?: Record<string, object>}} view label: Sprachschlüssel (nur für Seiten ohne eigenen Schlüssel auf dem Server);
 *   die Reihenfolge der Abschnitte steht in ui/pages/operations-settings.js; render ersetzt das Formular, extra ergänzt es darunter (form: das Formular mit den Eingaben, auch ungespeicherten), fields überschreibt einzelne Feldbeschreibungen
 */
export function registerSettings(view) { put(settingsViews, view); }

/** Ansicht zu einem Abschnitt der Einstellungen oder undefined. */
export function getSettingsView(id) { return settingsViews.get(id); }

/** Alle angemeldeten Ansichten der Einstellungen. */
export function getSettingsViews() { return [...settingsViews.values()]; }

/**
 * Quelle der globalen Suche.
 * @param {{id: string, order?: number, label: string, icon?: string, permission?: string|string[],
 *   search: (q: string, signal: AbortSignal) => Promise<Array<{title: string, sub?: string, icon?: string, href: string}>>}} source
 *   label: Sprachschlüssel der Überschrift
 */
export function registerSearch(source) { put(searches, source); }

/** Alle Suchquellen. */
export function getSearches() { return [...searches.values()].sort(byOrder); }

/**
 * Befehl der Suche, z. B. „Benutzer anlegen“.
 * @param {{id: string, order?: number, label: string, words?: string, icon?: string, permission?: string|string[], href?: string, run?: () => void}} command words: Sprachschlüssel mit weiteren Suchwörtern
 */
export function registerCommand(command) { put(commands, command); }

/** Alle Befehle. */
export function getCommands() { return [...commands.values()].sort(byOrder); }
