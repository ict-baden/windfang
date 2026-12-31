// SPDX-License-Identifier: MIT
// Sendungen, Strecken und Abholung vom Server. Die eine Stelle, an der die Wege der API stehen; die Formen der Antworten beschreiben ShipmentViews.cs und RouteModels.cs auf dem Server.

import { api } from '../api.js';
import { live } from '../live.js';
import { debounce, seg } from '../util.js';

/** Pfad einer Sendung in der API. */
export const shipmentPath = (id) => '/shipments/' + seg(id);

/** Pfad des Inhalts einer Datei: GET nennt den Stand, PATCH hängt ein Stück an. */
export const contentPath = (id, position) => `${shipmentPath(id)}/files/${seg(position)}/content`;

/** Adresse zum Abholen einer Datei; der Browser lädt sie selbst, ohne Umweg über den Speicher der Seite. */
export const downloadPath = (id, position) => `${shipmentPath(id)}/files/${seg(position)}/download`;

/** Adresse des signierten Pakets. */
export const packagePath = (id) => shipmentPath(id) + '/package';

/** Eine Seite der Liste, für dataList(). */
export const listShipments = (query, signal, opts) => api.get('/shipments', { ...opts, query, signal });

/** Eine Sendung mit Dateien, Befunden, Entscheidungen und Zeitleiste. */
export const loadShipment = (id, opts) => api.get(shipmentPath(id), opts);

/** Was auf dieser Seite bereitliegt, auch schon Abgeholtes, solange die Frist läuft. */
export const loadPickup = async (opts) => (await api.get('/pickup', opts)).items;

/**
 * Fragt, ob die Sendung gerade herausgegeben wird, ohne etwas abzuholen: Der Server prüft alles wie beim Abholen und antwortet auf „nur wenn neu“ mit 304. Eine Absage kommt als Fehler
 * mit Grund; der Browser könnte ihn beim Herunterladen selbst nicht zeigen.
 */
export async function askRelease(id, position, signal) {
  try { await api.blob(downloadPath(id, position), { signal, headers: { 'If-None-Match': '*' } }); } catch (e) { if (e?.status !== 304) throw e; }
}

/** Strecken, an denen die Person hier etwas darf, mit ihren Rechten (rights) und dem, was dort gilt. */
export const loadRoutes = async (opts) => (await api.get('/routes/mine', opts)).items;

/** Hat die Person dieses Recht an der Strecke? */
export const rightOn = (routes, routeId, right) => !!routes.find(r => r.id === routeId)?.rights.includes(right);

/** Ruft fn, wenn sich an Sendungen etwas geändert haben kann; Rückgabe meldet ab. */
export function onShipments(fn, wait = 200) {
  const again = debounce(fn, wait);
  const offs = [live.on('shipments', again), live.onResync(again)];
  return () => { again.cancel(); for (const off of offs) off(); };
}
