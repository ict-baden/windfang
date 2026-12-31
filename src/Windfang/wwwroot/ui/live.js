// SPDX-License-Identifier: MIT
// Live-Ereignisse des Servers (SSE, GET /api/v1/events?topics=…). Eine Verbindung je Fenster für alle Themen.
//
//   const off = live.on('users', data => list.refresh());
//
// Bricht die Verbindung ab, wird sie mit wachsendem Abstand neu aufgebaut; danach meldet live.onResync(), dass
// Ereignisse fehlen können (Seiten laden dann neu). Verdeckte Fenster geben ihre Verbindung nach einer Minute frei,
// denn Browser erlauben über HTTP/1.1 nur sechs Verbindungen je Server.

import { apiUrl, pendingDeletes } from './api.js';

const MIN_WAIT = 1000;
const MAX_WAIT = 30_000;
const HIDDEN_AFTER = 60_000;
/** So lange hat eine Seite nach einer eigenen Löschung Zeit, zur Liste zu wechseln. */
const AFTER_DELETE = 100;

/** Abstand bis zum nächsten Versuch: 1 s, 2 s, 4 s … höchstens 30 s, plus bis zu 30 % Zufall. */
export function backoff(attempt, random = Math.random()) {
  return Math.round(Math.min(MAX_WAIT, MIN_WAIT * 2 ** attempt) * (1 + 0.3 * random));
}

/** Themen → Empfänger. */
const handlers = new Map();
const resync = new Set();
const stateListeners = new Set();
const endListeners = new Set();
let source = null;
let topicsOpen = '';
let attempt = 0;
let timer = null;
let hiddenTimer = null;
let started = false;
let wasOpen = false;
let state = 'idle';

function setState(next) {
  if (state === next) return;
  state = next;
  for (const fn of [...stateListeners]) fn(state);
}

function wanted() {
  return [...handlers.keys()].sort().join(',');
}

function close() {
  clearTimeout(timer);
  timer = null;
  source?.close();
  source = null;
  topicsOpen = '';
}

function open() {
  clearTimeout(timer);
  timer = null;
  if (!started || document.hidden && hiddenTimer === 'released') return;
  const topics = wanted();
  if (!topics) { close(); setState('idle'); return; }
  if (source && topics === topicsOpen) return;
  close();
  topicsOpen = topics;
  const es = new EventSource(apiUrl('/events', { topics }), { withCredentials: false });
  source = es;
  es.onopen = () => {
    if (source !== es) return;
    attempt = 0;
    setState('open');
    if (wasOpen) for (const fn of [...resync]) fn();
    wasOpen = true;
  };
  es.onerror = () => {
    if (source !== es) return;
    // immer selbst neu verbinden: der Browser gibt bei HTTP-Fehlern (Neustart, 503) sonst endgültig auf
    close();
    setState('waiting');
    timer = setTimeout(open, backoff(attempt++));
  };
  es.addEventListener('end', (e) => {
    if (source !== es) return;
    let reason = 'shutdown';
    try { reason = JSON.parse(e.data).reason; } catch { /* unbekannter Grund: später neu verbinden */ }
    close();
    // Sitzung vorbei: erst die Anmeldung, dann verbindet die Oberfläche neu. Rechte geändert: gleich neu verbinden.
    if (reason === 'session') { setState('idle'); started = false; for (const fn of [...endListeners]) fn(); return; }
    if (reason === 'rights') { open(); return; }
    setState('waiting');
    timer = setTimeout(open, backoff(attempt++));
  });
  for (const topic of topics.split(',')) {
    es.addEventListener(topic, (e) => {
      let data = null;
      try { data = JSON.parse(e.data); } catch { return; }
      const deliver = () => {
        for (const fn of [...(handlers.get(topic) || [])]) {
          try { fn(data); } catch (err) { console.error(err); }
        }
      };
      const deletes = pendingDeletes();
      if (deletes) deletes.then(() => setTimeout(deliver, AFTER_DELETE)); else deliver();
    });
  }
}

let scheduled = false;
function changed() {
  if (scheduled) return;
  scheduled = true;
  // mehrere An- und Abmeldungen beim Seitenwechsel ergeben nur eine neue Verbindung
  setTimeout(() => { scheduled = false; if (started) open(); }, 50);
}

/** Zugang zu den Live-Ereignissen. */
export const live = {
  /**
   * Hört auf ein Thema. Der Rückgabewert meldet ab (in Seiten: ctx.onDispose(live.on(…))).
   * @param {string} topic
   * @param {(data: any) => void} fn
   * @returns {() => void}
   */
  on(topic, fn) {
    if (!handlers.has(topic)) handlers.set(topic, new Set());
    handlers.get(topic).add(fn);
    changed();
    return () => {
      const set = handlers.get(topic);
      set?.delete(fn);
      if (set && !set.size) handlers.delete(topic);
      changed();
    };
  },
  /** Meldet sich nach einer Unterbrechung: Ereignisse können fehlen, Daten neu laden. */
  onResync(fn) { resync.add(fn); return () => resync.delete(fn); },
  /** Zustand der Verbindung: 'idle' | 'open' | 'waiting'. */
  onState(fn) { stateListeners.add(fn); fn(state); return () => stateListeners.delete(fn); },
  /** Meldet sich, wenn der Server die Sitzung beendet hat (abgemeldet, abgelaufen, gesperrt). */
  onSessionEnd(fn) { endListeners.add(fn); return () => endListeners.delete(fn); },
  /** Ab der Anmeldung verbinden. Nach einer Neuanmeldung melden sich die Hörer von onResync: In der Lücke können Ereignisse fehlen. */
  start() {
    if (started) return;
    started = true;
    attempt = 0;
    open();
  },
  /** Beim Abmelden trennen. */
  stop() {
    started = false;
    close();
    setState('idle');
  },
};

if (typeof document !== 'undefined') {
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      hiddenTimer = setTimeout(() => { hiddenTimer = 'released'; close(); }, HIDDEN_AFTER);
    } else {
      if (hiddenTimer !== 'released') clearTimeout(hiddenTimer);
      hiddenTimer = null;
      attempt = 0;
      if (started && !source) open();
    }
  });
}
