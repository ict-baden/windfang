// SPDX-License-Identifier: MIT
// Eigene Symbole als SVG (24 × 24, Strich 1,8 wie die App-Icons, runde Enden). Keine fremden Logos.
// Schreibweise je Teil: „M…“ Pfad mit Strich, „f:M…“ gefüllter Pfad, „c:cx,cy,r“ Kreis, „r:x,y,b,h,rx“ Rechteck.

const NS = 'http://www.w3.org/2000/svg';

/** Alle Symbole. Neue Symbole hier eintragen. */
export const ICONS = {
  home: ['M4 11.2 12 4.5l8 6.7', 'M6 9.8V19.5h12V9.8', 'M10 19.5v-5h4v5'],
  layers: ['M12 3.2 20.8 7.6 12 12 3.2 7.6Z', 'M3.2 12 12 16.4 20.8 12', 'M3.2 16.4 12 20.8 20.8 16.4'],
  users: ['c:9,8.5,3.5', 'M2.8 19.5a6.2 6.2 0 0 1 12.4 0', 'M15.5 5.3a3.5 3.5 0 0 1 0 6.4', 'M17.6 14.2a6.2 6.2 0 0 1 3.6 5.3'],
  group: ['c:12,7.5,3', 'c:5.5,10,2.2', 'c:18.5,10,2.2', 'M6.8 19.5a5.2 5.2 0 0 1 10.4 0', 'M2.5 18a3.6 3.6 0 0 1 3.2-3.6', 'M21.5 18a3.6 3.6 0 0 0-3.2-3.6'],
  role: ['r:4,4.5,16,15,2.2', 'c:9.3,10,1.9', 'M6.6 16a2.8 2.8 0 0 1 5.4 0', 'M14.8 9.5h2.6', 'M14.8 13h2.6'],
  building: ['r:5,3.5,14,17,1.5', 'M9 8h.01', 'M12 8h.01', 'M15 8h.01', 'M9 12h.01', 'M12 12h.01', 'M15 12h.01', 'M10 20.5v-4.5h4v4.5'],
  factory: ['M3.5 20.5V10l5 3v-3l5 3V4.5h4l3 16Z', 'M7 16.8h.01', 'M11 16.8h.01', 'M15 16.8h.01'],
  send: ['M4 15v3.5A1.5 1.5 0 0 0 5.5 20h13a1.5 1.5 0 0 0 1.5-1.5V15', 'M12 15V4', 'M7.5 8.5 12 4l4.5 4.5'],
  pickup: ['M4 11V6.5A1.5 1.5 0 0 1 5.5 5H9', 'M20 11V6.5A1.5 1.5 0 0 0 18.5 5H15', 'M12 3.5V13', 'M8 9.5l4 4 4-4', 'M4 16.5h16', 'M6 20.5h12'],
  stamp: ['M9.5 13.5V10a3.5 3.5 0 1 1 5 0v3.5', 'r:5,13.5,14,4,1', 'M5 20.5h14'],
  route: ['c:5.5,17.5,2.2', 'c:18.5,6.5,2.2', 'M7.7 17.5H15a3 3 0 0 0 0-6H9a3 3 0 0 1 0-6h7.3'],
  slip: ['M6 3.5h12v17l-3-1.8-3 1.8-3-1.8-3 1.8Z', 'M9 8h6', 'M9 12h6'],
  report: ['M4 20h16', 'M7 20v-6.5', 'M12 20V6', 'M17 20v-9.5'],
  settings: ['M4 7h9', 'M18 7h2', 'c:15.5,7,2.3', 'M4 17h3', 'M12 17h8', 'c:9.5,17,2.3'],
  folder: ['M3.5 7.5a2 2 0 0 1 2-2h4l2 2.5h7a2 2 0 0 1 2 2v7.5a2 2 0 0 1-2 2h-13a2 2 0 0 1-2-2Z'],
  folderOpen: ['M3.5 18V7.5a2 2 0 0 1 2-2h4l2 2.5h6.5a2 2 0 0 1 2 2V11', 'M3.5 18.5 6.3 11h15.2l-2.6 7.5a1.5 1.5 0 0 1-1.4 1H4.6'],
  font: ['M3.5 18.5 8.7 5.5l5.2 13', 'M5.4 14h6.6', 'c:17.6,15.4,3', 'M20.6 12.2v6.3'],
  swap: ['M4 8.5h15', 'M15.5 5l3.5 3.5-3.5 3.5', 'M20 15.5H5', 'M8.5 12 5 15.5 8.5 19'],
  tiles: ['r:4,4,6.5,6.5,1.5', 'r:13.5,4,6.5,6.5,1.5', 'r:4,13.5,6.5,6.5,1.5', 'r:13.5,13.5,6.5,6.5,1.5'],
  image: ['r:3.5,4.5,17,15,2', 'c:9,9.7,1.7', 'M4 17l4.8-4.3 3.4 3 3.3-3.2L20.3 17'],
  calendar: ['r:3.5,5,17,15,2', 'M3.5 9.8h17', 'M8 3v4', 'M16 3v4'],
  logout: ['M10 4.5H6.5a2 2 0 0 0-2 2v11a2 2 0 0 0 2 2H10', 'M10 12h10', 'M16 8l4 4-4 4'],
  login: ['M14 4.5h3.5a2 2 0 0 1 2 2v11a2 2 0 0 1-2 2H14', 'M4 12h10.5', 'M10.5 8l4 4-4 4'],
  mail: ['r:3.5,5.5,17,13,2', 'M4 7.5l8 6 8-6'],
  help: ['c:12,12,9', 'M9.4 9.6a2.7 2.7 0 1 1 4 2.4c-.9.5-1.4 1-1.4 2', 'M12 16.8h.01'],
  star: ['M12 4l2.5 5 5.5.8-4 3.9.9 5.5L12 16.6l-4.9 2.6.9-5.5-4-3.9 5.5-.8Z'],
  tiles: ['r:4,4,6.8,6.8,1.6', 'r:13.2,4,6.8,6.8,1.6', 'r:4,13.2,6.8,6.8,1.6', 'r:13.2,13.2,6.8,6.8,1.6'],
  columns: ['r:3.5,4.5,17,15,2', 'M9.2 4.5v15', 'M14.8 4.5v15'],
  grip: ['M9 6h.01', 'M15 6h.01', 'M9 12h.01', 'M15 12h.01', 'M9 18h.01', 'M15 18h.01'],
  zoomIn: ['c:10.8,10.8,6.3', 'M15.5 15.5 20.5 20.5', 'M8 10.8h5.6', 'M10.8 8v5.6'],
  fit: ['M4 9V5.5A1.5 1.5 0 0 1 5.5 4H9', 'M15 4h3.5A1.5 1.5 0 0 1 20 5.5V9', 'M20 15v3.5a1.5 1.5 0 0 1-1.5 1.5H15', 'M9 20H5.5A1.5 1.5 0 0 1 4 18.5V15'],
  block: ['c:12,12,8.5', 'M6 6l12 12'],
  unlock: ['r:5,10.5,14,10,2', 'M8 10.5V8a4 4 0 0 1 7.6-1.7'],
  chain: ['r:3.5,8.5,9,7,3.5', 'r:11.5,8.5,9,7,3.5'],
  monitor: ['r:3.5,4.5,17,11.5,2', 'M9 20h6', 'M12 16v4'],
  save: ['M5 4h11l3.5 3.5V19a1 1 0 0 1-1 1h-13a1 1 0 0 1-1-1V5a1 1 0 0 1 1-1Z', 'M8 4v5h7V4', 'r:7.5,13,9,7,0.5'],
  undo: ['M8 5 4 9l4 4', 'M4 9h9.5a5.5 5.5 0 0 1 0 11H9'],
  search: ['c:10.8,10.8,6.3', 'M15.5 15.5 20.5 20.5'],
  plus: ['M12 5v14', 'M5 12h14'],
  minus: ['M5 12h14'],
  bell: ['M6.2 16.5V11a5.8 5.8 0 0 1 11.6 0v5.5l1.6 2H4.6Z', 'M10 20.6a2.1 2.1 0 0 0 4 0'],
  key: ['c:8,15.5,4.3', 'M11.2 12.3 19.5 4', 'M16.5 7l2.5 2.5', 'M14 9.5l2 2'],
  info: ['c:12,12,9', 'M12 11v5.5', 'M12 7.6h.01'],
  sun: ['c:12,12,4', 'M12 2.8v2', 'M12 19.2v2', 'M2.8 12h2', 'M19.2 12h2', 'M5.5 5.5l1.4 1.4', 'M17.1 17.1l1.4 1.4', 'M5.5 18.5l1.4-1.4', 'M17.1 6.9l1.4-1.4'],
  moon: ['M19.5 14.6A7.8 7.8 0 1 1 9.4 4.5a6.2 6.2 0 0 0 10.1 10.1Z'],
  contrast: ['c:12,12,8.5', 'f:M12 3.5a8.5 8.5 0 0 1 0 17Z'],
  menu: ['M4 6.5h16', 'M4 12h16', 'M4 17.5h16'],
  sidebar: ['r:3.5,4.5,17,15,2', 'M9.5 4.5v15'],
  close: ['M6.5 6.5l11 11', 'M17.5 6.5l-11 11'],
  chevronRight: ['M9.5 6l6 6-6 6'],
  chevronLeft: ['M14.5 6l-6 6 6 6'],
  chevronDown: ['M6 9.5l6 6 6-6'],
  chevronUp: ['M6 14.5l6-6 6 6'],
  check: ['M5 12.5l4.5 4.5L19 7.5'],
  alert: ['M12 4.2 21 19.5H3Z', 'M12 10v4.3', 'M12 17h.01'],
  error: ['c:12,12,9', 'M12 7.5v5.5', 'M12 16.4h.01'],
  critical: ['M8.2 3h7.6L21 8.2v7.6L15.8 21H8.2L3 15.8V8.2Z', 'M9.2 9.2l5.6 5.6', 'M14.8 9.2l-5.6 5.6'],
  success: ['c:12,12,9', 'M8 12.3l2.8 2.8L16.2 9.5'],
  lock: ['r:5,10.5,14,10,2', 'M8 10.5V8a4 4 0 0 1 8 0v2.5'],
  copy: ['r:8.5,8.5,11.5,11.5,2', 'M15.5 8.5V6a2 2 0 0 0-2-2H6a2 2 0 0 0-2 2v7.5a2 2 0 0 0 2 2h2.5'],
  download: ['M12 4v11', 'M7 10.5l5 5 5-5', 'M5 19.5h14'],
  upload: ['M12 15.5v-11', 'M7 9l5-5 5 5', 'M5 19.5h14'],
  refresh: ['M19.5 12a7.5 7.5 0 1 1-2.2-5.3', 'M19.5 4.5v4.8h-4.8'],
  trash: ['M4.5 7h15', 'M9.5 7V4.5h5V7', 'M6.5 7l1 13h9l1-13', 'M10 11v5.5', 'M14 11v5.5'],
  edit: ['M4 20l1-4.5L15.8 4.7a2.1 2.1 0 0 1 3 3L8 18.5Z', 'M13.8 6.7l3 3'],
  filter: ['M4 5h16l-6 7.5V19l-4 1.5v-8Z'],
  list: ['M9 6.5h11', 'M9 12h11', 'M9 17.5h11', 'M4.5 6.5h.01', 'M4.5 12h.01', 'M4.5 17.5h.01'],
  network: ['r:9.5,3,5,4,1', 'r:3,17,5,4,1', 'r:16,17,5,4,1', 'M12 7v5', 'M5.5 17v-2.5a1 1 0 0 1 1-1h11a1 1 0 0 1 1 1V17', 'M12 12v1.5'],
  select: ['r:4,4,16,16,3', 'M8 12l3 3 5-6'],
  more: ['M5.5 12h.01', 'M12 12h.01', 'M18.5 12h.01'],
  play: ['M7.5 4.8v14.4L19 12Z'],
  stop: ['r:6,6,12,12,2'],
  pause: ['M8.5 5.5v13', 'M15.5 5.5v13'],
  external: ['M14 4h6v6', 'M20 4l-8.5 8.5', 'M18 13.5v5a1.5 1.5 0 0 1-1.5 1.5h-11A1.5 1.5 0 0 1 4 18.5v-11A1.5 1.5 0 0 1 5.5 6h5'],
  chart: ['M4 4v16h16', 'M7.5 15l3.8-5 3 3 4.7-6'],
  clock: ['c:12,12,9', 'M12 7.5V12l3 2'],
  shield: ['M12 3 19.5 6v5.5c0 4.5-3.2 8-7.5 9.5-4.3-1.5-7.5-5-7.5-9.5V6Z', 'M9 12l2.2 2.2 4.3-4.4'],
  user: ['c:12,8,4', 'M4.5 20.5a7.5 7.5 0 0 1 15 0'],
  globe: ['c:12,12,9', 'M3 12h18', 'M12 3a14 14 0 0 1 0 18', 'M12 3a14 14 0 0 0 0 18'],
  record: ['c:12,12,8.5', 'f:M12 8.3a3.7 3.7 0 1 1 0 7.4 3.7 3.7 0 0 1 0-7.4Z'],
  zoomOut: ['c:10.8,10.8,6.3', 'M15.5 15.5 20.5 20.5', 'M8 10.8h5.6'],
  note: ['M5 4h14v11.5L14.5 20H5Z', 'M14.5 20v-4.5H19', 'M8.5 9h7', 'M8.5 12.5h4'],
  arrowRight: ['M5 12h14', 'M13 6l6 6-6 6'],
  arrowLeft: ['M19 12H5', 'M11 6l-6 6 6 6'],
  file: ['M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8Z', 'M14 3v5h5'],
  package: ['M3.5 7.5 12 3l8.5 4.5v9L12 21l-8.5-4.5Z', 'M3.5 7.5 12 12l8.5-4.5', 'M12 12v9'],
  power: ['M12 3.5v8', 'M7.2 6.6a7.5 7.5 0 1 0 9.6 0'],
  scan: ['M4 7.5V5.5A1.5 1.5 0 0 1 5.5 4h2', 'M16.5 4h2A1.5 1.5 0 0 1 20 5.5v2', 'M20 16.5v2a1.5 1.5 0 0 1-1.5 1.5h-2', 'M7.5 20h-2A1.5 1.5 0 0 1 4 18.5v-2', 'M8 8.5v7', 'M11 8.5v7', 'M13.5 8.5v7', 'M16 8.5v7'],
  keyboard: ['r:3,6,18,12,2', 'M7 10h.01', 'M10.3 10h.01', 'M13.7 10h.01', 'M17 10h.01', 'M8 14h8'],
  link: ['M10 14a4 4 0 0 0 5.7 0l3.1-3.1a4 4 0 0 0-5.7-5.7L11.6 6.7', 'M14 10a4 4 0 0 0-5.7 0l-3.1 3.1a4 4 0 0 0 5.7 5.7l1.5-1.5'],
  tree: ['r:3,3.5,6,5,1.2', 'r:12,10,9,4.5,1.2', 'r:12,16.5,9,4.5,1.2', 'M6 8.5v10.2h6', 'M6 12.2h6'],
  table: ['r:3.5,4.5,17,15,2', 'M3.5 9.5h17', 'M3.5 14.5h17', 'M9.5 9.5v10'],
  history: ['M3.5 12a8.5 8.5 0 1 0 2.5-6', 'M3.5 4.5V9H8', 'M12 7.5V12l3 2'],
  eye: ['M2.5 12c2-3.9 5.4-6.5 9.5-6.5s7.5 2.6 9.5 6.5c-2 3.9-5.4 6.5-9.5 6.5S4.5 15.9 2.5 12Z', 'c:12,12,3'],
  eyeOff: ['M2.5 12c2-3.9 5.4-6.5 9.5-6.5s7.5 2.6 9.5 6.5c-2 3.9-5.4 6.5-9.5 6.5S4.5 15.9 2.5 12Z', 'c:12,12,3', 'M4 4l16 16'],
};

let uid = 0;

/**
 * Ein Symbol als SVG-Element (aria-hidden; Bedeutung trägt immer ein Text daneben oder title).
 * @param {string} name Schlüssel aus ICONS
 * @param {{size?: number, title?: string, className?: string}} [opts]
 * @returns {SVGSVGElement}
 */
export function icon(name, opts = {}) {
  const size = opts.size || 16;
  const svg = document.createElementNS(NS, 'svg');
  svg.setAttribute('viewBox', '0 0 24 24');
  svg.setAttribute('width', String(size));
  svg.setAttribute('height', String(size));
  svg.setAttribute('fill', 'none');
  svg.setAttribute('stroke', 'currentColor');
  svg.setAttribute('stroke-width', '1.8');
  svg.setAttribute('stroke-linecap', 'round');
  svg.setAttribute('stroke-linejoin', 'round');
  svg.setAttribute('class', 'ic' + (opts.className ? ' ' + opts.className : ''));
  svg.setAttribute('focusable', 'false');
  if (opts.title) {
    svg.setAttribute('role', 'img');
    const t = document.createElementNS(NS, 'title');
    t.textContent = opts.title;
    svg.append(t);
  } else {
    svg.setAttribute('aria-hidden', 'true');
  }
  for (const part of ICONS[name] || ICONS.info) svg.append(shape(part));
  return svg;
}

function shape(part) {
  if (part.startsWith('c:')) {
    const [cx, cy, r] = part.slice(2).split(',');
    return el('circle', { cx, cy, r });
  }
  if (part.startsWith('r:')) {
    const [x, y, width, height, rx] = part.slice(2).split(',');
    return el('rect', { x, y, width, height, rx });
  }
  if (part.startsWith('f:')) return el('path', { d: part.slice(2), fill: 'currentColor', stroke: 'none' });
  return el('path', { d: part });
}

function el(tag, attrs) {
  const n = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) n.setAttribute(k, String(v));
  return n;
}

/**
 * App-Symbol, gleich wie favicon.svg und docs/assets/logo.svg.
 * @param {number} [size]
 * @returns {SVGSVGElement}
 */
export function appIcon(size = 28) {
  const id = 'app-grad-' + (++uid);
  const svg = document.createElementNS(NS, 'svg');
  svg.setAttribute('viewBox', '2 2 28 28');
  svg.setAttribute('width', String(size));
  svg.setAttribute('height', String(size));
  svg.setAttribute('aria-hidden', 'true');
  svg.setAttribute('class', 'app-icon');
  const defs = el('defs', {});
  const g = el('linearGradient', { id, x1: '0', y1: '0', x2: '0', y2: '1' });
  g.append(el('stop', { offset: '0', 'stop-color': '#7BB32E' }), el('stop', { offset: '1', 'stop-color': '#2F7D4F' }));
  defs.append(g);
  const box = el('g', { fill: '#fff' });
  box.append(
    el('path', { d: 'M6.9 7.4 10.9 10v12L6.9 24.6ZM25.1 7.4 21.1 10v12l4 2.6Z', 'fill-opacity': '0.35', stroke: '#fff', 'stroke-width': '2.2', 'stroke-linecap': 'round', 'stroke-linejoin': 'round' }),
    el('path', { d: 'M14 11.4h2.8l1.7 1.7v6.7a.8.8 0 0 1-.8.8H14a.8.8 0 0 1-.8-.8v-7.6a.8.8 0 0 1 .8-.8Z' }));
  svg.append(defs, el('rect', { x: '2', y: '2', width: '28', height: '28', rx: '7', fill: 'url(#' + id + ')' }), box);
  return svg;
}
