// SPDX-License-Identifier: MIT
// Karte der Strecken: links das Büro, rechts die Halle, dazwischen Wiese mit einem Weg je Strecke. Jeder Weg führt durch sein eigenes kleines Torhaus mit zwei Türen; das Haus ist der Verweis auf
// die Strecke. Gezeichnet in der Bildsprache von windfang-scene.js, mit denselben Farben (windfang.css, dort über die Klasse wf-strip).

import { t, h, svg, icon, replace, seg, uniqueId } from '../kit.js';

const p = (cls, d, more) => svg('path', { class: cls, d, ...more });
const box = (cls, x, y, width, height, rx, more) => svg('rect', { class: cls, x, y, width, height, rx, ...more });
const dot = (cls, cx, cy, radius, more) => svg('circle', { class: cls, cx, cy, r: radius, ...more });
const oval = (cls, cx, cy, rx, ry, more) => svg('ellipse', { class: cls, cx, cy, rx, ry, ...more });
const g = (attrs, ...kids) => svg('g', attrs, ...kids);
const r = (n) => Math.round(n * 10) / 10;
const range = (n) => Array.from({ length: n }, (_, i) => i);

/** Ab dieser Breite stehen die Torhäuser zwischen den Gebäuden, darunter unter ihnen. */
const WIDE = 900;
const HORIZON = 96;

/** Maße der Karte für eine Breite und eine Zahl von Strecken. low: niedriger, für die Ansicht einer einzelnen. */
export function layout(width, count, low = false) {
  const wide = width >= WIDE;
  const rows = Math.max(1, count);
  const step = wide ? 104 : 112;
  const first = wide ? 176 : 262;
  const base = wide ? 214 : 176;
  const scale = wide ? Math.min(1.12, width / 1000 + 0.16) : Math.max(0.6, Math.min(0.82, width / 520));
  const gate = wide ? Math.min(380, width - 560) : Math.min(560, width - 76);
  return {
    wide, width, base, scale, gate, height: Math.max(wide ? (low ? 286 : 344) : 0, first + (rows - 1) * step + (wide ? 84 : 66)),
    office: wide ? 118 * scale + 14 : 86 * scale + 8, plant: width - (wide ? 126 * scale + 14 : 96 * scale + 8),
    rows: range(rows).map(i => first + i * step),
  };
}

/**
 * Weg einer Strecke als Kurve, immer vom Büro zur Anlage: aus der Tür, hinüber zum Torhaus und wieder zusammen. Liefert Stücke [[x, y] × 4].
 * @param {ReturnType<typeof layout>} m
 * @param {number} y Höhe des Torhauses
 */
export function trail(m, y) {
  const a = [m.wide ? m.office + 62 * m.scale : 19, m.base + 2], b = [m.wide ? m.plant - 58 * m.scale : m.width - 19, m.base + 2];
  if (!m.wide) {
    const turn = 34; // am Rand hinunter, um die Ecke, durch das Haus und auf der anderen Seite wieder hinauf
    const line = (from, to) => [from, from, to, to];
    return [line(a, [a[0], y - turn]), [[a[0], y - turn], [a[0], y - 8], [a[0] + 8, y], [a[0] + turn, y]], line([a[0] + turn, y], [b[0] - turn, y]), [[b[0] - turn, y], [b[0] - 8, y], [b[0], y - 8], [b[0], y - turn]], line([b[0], y - turn], b)];
  }
  const left = m.width / 2 - m.gate / 2, right = m.width / 2 + m.gate / 2, pull = Math.max(50, (left - a[0]) * 0.62);
  return [[a, [a[0] + 8, a[1] + (y - a[1]) * 0.55 + 14], [left - pull, y], [left, y]], [[left, y], [left, y], [right, y], [right, y]], [[right, y], [right + pull, y], [b[0] - 8, b[1] + (y - b[1]) * 0.55 + 14], b]];
}

const pathOf = (pieces) => `M${pieces[0][0].map(r).join(' ')}` + pieces.map(c => 'C' + c.slice(1).map(q => q.map(r).join(' ')).join(' ')).join('');
/** Derselbe Weg in Gegenrichtung. */
const backwards = (pieces) => [...pieces].reverse().map(c => [...c].reverse());

/** Punkt und Richtung auf einem Stück. */
function spot([a, b, c, d], u) {
  const v = 1 - u, mix = (i) => v ** 3 * a[i] + 3 * v * v * u * b[i] + 3 * v * u * u * c[i] + u ** 3 * d[i];
  const slope = (i) => 3 * v * v * (b[i] - a[i]) + 6 * v * u * (c[i] - b[i]) + 3 * u * u * (d[i] - c[i]);
  return { x: mix(0), y: mix(1), turn: Math.atan2(slope(1), slope(0)) * 180 / Math.PI };
}

// ---------- Landschaft ----------

function defs(id) {
  const grad = (name, a, b, more = { x1: 0, y1: 0, x2: 0, y2: 1 }) => svg('linearGradient', { id: id + name, ...more }, svg('stop', { offset: 0, class: 'rt-stop-' + a }), svg('stop', { offset: 1, class: 'rt-stop-' + b }));
  return svg('defs', {}, grad('sky', 'sky1', 'sky2'), grad('land', 'land1', 'land2'),
    svg('radialGradient', { id: id + 'glow' }, svg('stop', { offset: 0, class: 'rt-stop-glow' }), svg('stop', { offset: 1, class: 'rt-stop-none' })));
}

const cloud = (x, y, k) => g({ transform: `translate(${r(x)} ${y}) scale(${k})` }, g({ class: 'wf-drift' }, p('f-cloud', 'M-34 8a11 11 0 0 1 4-21 17 17 0 0 1 31-6 13 13 0 0 1 21 11 9 9 0 0 1 2 16Z')));
const fir = (x, y, k) => g({ transform: `translate(${r(x)} ${r(y)}) scale(${k})` }, box('f-bark', -2, -8, 4, 10, 1), p('f-fir', 'M0-58 13-34H8L18-17H11L22-4H-22L-11-17H-18L-8-34H-13Z'), p('f-fir2', 'M0-58 13-34H8L18-17H11L22-4H0Z', { opacity: 0.5 }));
const tree = (x, y, k) => g({ transform: `translate(${r(x)} ${r(y)}) scale(${k})` }, oval('rt-shade', 0, 1, 20, 4), p('f-bark', 'M-3 0q1.5-12 .5-24h5q-1 12 .5 24Z'), g({ class: 'wf-sway' }, dot('f-leaf2', -10, -32, 13), dot('f-leaf2', 11, -31, 12), dot('f-leaf', 0, -42, 16), dot('f-leaf3', -5, -47, 6)));
const bush = (x, y, k) => g({ transform: `translate(${r(x)} ${r(y)}) scale(${k})` }, dot('f-leaf2', -9, -6, 8), dot('f-leaf2', 9, -6, 8), dot('f-leaf', 0, -9, 10), dot('f-bloom1', -5, -11, 1.8), dot('f-bloom2', 4, -13, 1.8), dot('f-bloom1', 9, -7, 1.6));
const flowers = (x, y, bloom) => g({ transform: `translate(${r(x)} ${r(y)})` }, p('rt-stem', 'M0 0v-6M5 1v-4M-5 1v-5'), dot(bloom, 0, -7, 2.1), dot(bloom, 5, -4, 1.8), dot(bloom, -5, -5, 1.8));
const tuft = (x, y) => p('rt-stem', `M${r(x)} ${r(y)}l-3-6M${r(x)} ${r(y)}v-8M${r(x)} ${r(y)}l3-6`);

function scenery(m, id) {
  const { width: w, height: ht } = m;
  const hills = (cls, y, high, wave, shift) => p(cls, `M-60 ${HORIZON + 40}V${y}` + range(Math.ceil(w / wave) + 3).map(i => { const x = i * wave - shift - 60; return `Q${r(x + wave / 2)} ${r(y - high * (i % 2 ? 1 : 0.55))} ${r(x + wave)} ${y}`; }).join('') + `V${HORIZON + 40}Z`);
  // Bäume und Blumen stehen, wo nie ein Weg oder ein Haus ist: am Horizont, am unteren Rand und zwischen den Reihen
  const low = ht - 14;
  const gaps = m.rows.slice(1).map((y, i) => (m.rows[i] + y) / 2);
  return [
    box('', -2, 0, w + 4, HORIZON + 30, 0, { fill: `url(#${id}sky)` }),
    g({ class: 'rt-day' }, dot('', w * 0.5, 46, 58, { fill: `url(#${id}glow)` }), dot('f-sun', w * 0.5, 46, 15)),
    g({ class: 'rt-night' }, dot('', w * 0.5, 44, 60, { fill: `url(#${id}glow)` }), p('f-moon', `M${r(w * 0.5 + 6)} 30a15 15 0 1 0 8 22 12 12 0 0 1-8-22Z`),
      range(Math.round(w / 34)).map(i => dot(i % 4 ? 'f-star' : 'f-star wf-twinkle', r((i * 137.5) % w), r(8 + (i * 53) % 58), i % 3 ? 0.9 : 1.5, { opacity: 0.8 }))),
    cloud(w * 0.33, 34, 0.7), cloud(w * 0.68, 26, 0.9), w > 1000 ? cloud(w * 0.14, 24, 0.6) : null,
    hills('f-hill1', HORIZON - 10, 46, Math.max(150, w / 5), 40), hills('f-hill2', HORIZON + 2, 30, Math.max(120, w / 6), 90),
    range(Math.round(w / 90)).map(i => fir(((i * 97 + 30) % w), HORIZON + 8 - (i % 3) * 3, 0.42 + (i % 3) * 0.08)),
    box('', -2, HORIZON, w + 4, ht - HORIZON + 2, 0, { fill: `url(#${id}land)` }),
    range(Math.ceil(ht / 70)).map(i => oval('rt-patch', (i * 311 + 90) % w, HORIZON + 40 + i * 66, w * 0.24, 14)),
    m.wide ? [tree(m.office + 118 * m.scale, m.base - 62, 0.7), tree(m.plant - 132 * m.scale, m.base - 60, 0.62)] : null,
    gaps.map((y, i) => (m.wide ? [flowers(w / 2 - m.gate * 0.3 + (i % 3) * 40, y + 5, i % 2 ? 'f-bloom1' : 'f-bloom2'), tuft(w / 2 + m.gate * 0.28 - (i % 2) * 50, y + 6)] : [flowers(w * 0.3 + (i % 3) * 30, y + 6, 'f-bloom2')])),
    m.wide && ht > 320 ? [bush(26, low - 8, 1), tree(w * 0.13, low, 0.95), flowers(w * 0.24, low - 4, 'f-bloom1'), tuft(w * 0.3, low), flowers(w * 0.72, low - 2, 'f-bloom2'), bush(w * 0.9, low, 1.1), fir(w * 0.96, low + 2, 0.8)] : [tuft(w * 0.42, ht - 8), flowers(w * 0.6, ht - 8, 'f-bloom1')],
  ];
}

// ---------- Gebäude ----------

/** Holzhaus mit Ziegeldach, wie die Büroseite im Schnittbild. Nullpunkt: Mitte unten. */
function office(x, y, k) {
  const pane = (px) => g({}, box('f-wood3', px - 15, -62, 30, 30, 2), box('rt-window', px - 12, -59, 24, 24, 1), p('s-wood3 w2', `M${px} -59v24M${px - 12} -47h24`), p('f-curtain', `M${px - 12} -59h8q-1 9-8 14ZM${px + 12} -59h-8q1 9 8 14Z`), box('f-wood2', px - 17, -32, 34, 4, 1), range(4).map(i => dot(i % 2 ? 'f-bloom1' : 'f-book1', px - 11 + i * 7.4, -34, 2.6)), p('rt-leaves', `M${px - 14} -32h28`));
  const rows = range(6);
  return g({ transform: `translate(${r(x)} ${y}) scale(${r(k * 100) / 100})` },
    oval('rt-shade', 4, 2, 112, 9),
    box('f-brick', 38, -152, 17, 34, 1), box('f-brick2', 35, -155, 23, 6, 1), g({ class: 'wf-smoke', transform: 'translate(46 -164)' }, dot('f-smoke', 0, 0, 5), dot('f-smoke', 3, -8, 6), dot('f-smoke', 6, -16, 7)),
    box('rt-owall', -84, -80, 168, 80, 0), p('rt-owall', 'M-84-79 0-134 84-79Z'), box('f-concrete', -86, -7, 172, 8, 1), box('f-panel', -84, -24, 168, 17, 0),
    p('rt-beams w4', 'M-82-80V-8M82-80V-8M-84-80H84M-18-80V-24'),
    p('f-roof2', 'M-104-72 0-142 104-72 98-62 0-128-98-62Z'), rows.map(i => [-1, 1].map(s => oval(i % 2 ? 'f-roof1' : 'f-roof2', s * (10 + i * 17), -132 + i * 11.4, 10, 5.4, { transform: `rotate(${s * 34} ${s * (10 + i * 17)} ${-132 + i * 11.4})` }))),
    dot('f-wood3', 0, -98, 11), dot('rt-window', 0, -98, 8.5), p('s-wood3 w2', 'M0-106v16M-8-98H8'),
    pane(-52), pane(14),
    box('f-wood3', 46, -58, 30, 58, 2), box('f-door1', 49, -55, 24, 55, 1), box('rt-window', 53, -51, 16, 16, 1), p('f-door2', 'M53-30h16v22H53Z'), dot('f-brass', 69, -26, 1.8), box('f-concrete2', 42, -3, 38, 5, 1),
    p('f-lamp', 'M55-66h12l4 6H51Z'), oval('f-bulb', 61, -59, 4, 2), bush(-76, 2, 0.9), bush(28, 2, 0.7));
}

/** Halle mit Sheddach, Schornstein und Kessel, wie die Anlagenseite im Schnittbild. */
function plant(x, y, k) {
  const glass = (px) => g({}, box('f-steel3', px - 14, -66, 28, 24, 1), box('rt-window', px - 12, -64, 24, 20, 0), p('s-steel3 w1', `M${px - 4} -64v20M${px + 4} -64v20M${px - 12} -54h24`));
  return g({ transform: `translate(${r(x)} ${y}) scale(${r(k * 100) / 100})` },
    oval('rt-shade', 6, 2, 122, 9),
    p('f-brick', 'M58-80 61-172H77L80-80Z'), p('f-brick2', 'M59-160h20v7H59ZM59-140h21v6H59Z'), box('f-brick2', 58, -176, 22, 6, 1), g({ class: 'wf-smoke', transform: 'translate(69 -186)' }, dot('f-smoke', 0, 0, 6), dot('f-smoke', 4, -9, 7), dot('f-smoke', 8, -18, 8)),
    box('rt-hwall', -92, -82, 178, 82, 0), range(4).map(row => range(9).map(i => box('rt-bricks', -88 + i * 20 + (row % 2) * 9, -78 + row * 13, 13, 6, 1))),
    range(3).map(i => g({ transform: `translate(${-92 + i * 59.4} -82)` }, p('rt-hwall', 'M0 0V-34L59.4 0Z'), p('rt-window', 'M4-4V-26L42-4Z'), p('s-steel3 w1', 'M14-20V-4M24-14V-4M34-8.500V-4'), p('rt-ridge w5', 'M-3-37 62 1'))),
    box('f-hsockel', -92, -16, 178, 17, 0), box('f-hsockel2', -92, -16, 178, 3, 0), p('s-copper w4', 'M-44-76H28q8 0 8 8v10'), p('s-pipe w4', 'M-44-70H18q8 0 8 8v6'),
    box('f-steel3', -80, -62, 36, 62, 2), box('f-door1', -77, -59, 30, 59, 1), box('rt-window', -72, -54, 20, 16, 1), p('f-door2', 'M-72-32h20v24h-20Z'), dot('f-brass', -73.500, -28, 1.8), box('f-concrete2', -84, -3, 44, 5, 1), p('f-lamp', 'M-68-70h12l4 6h-20Z'), oval('f-bulb', -62, -63, 4, 2),
    glass(-16), glass(20),
    box('f-boiler3', 88, -8, 28, 9, 1), box('f-boiler2', 86, -66, 32, 60, 14), box('f-boiler1', 91, -60, 7, 46, 3.500), dot('f-steel1', 105, -44, 6), p('s-valve w2', 'M105-44l3-3'), dot('f-fire', 104, -20, 5), p('f-flame wf-flame', 'M104-16q-4-3 0-8 4 5 0 8Z'), p('s-pipe w4', 'M102-66v-12H86'),
    bush(-96, 2, 0.8));
}

// ---------- Wege ----------

function road(m, item, y) {
  const pieces = trail(m, y);
  const way = item.from === 'office' ? pieces : backwards(pieces);
  const d = pathOf(way);
  const parts = [p('rt-way rt-way-edge', d), p('rt-way rt-way-bed', d)];
  if (item.state === 'active') {
    // Pfeile im Kies: wohin es geht
    const marks = m.wide ? [[0, 0.42], [0, 0.72], [2, 0.28], [2, 0.58]] : [[0, 0.55], [4, 0.45]];
    parts.push(marks.map(([n, u]) => { const s = spot(way[n], u); return p('rt-chevron', 'M-3-4 2 0-3 4', { transform: `translate(${r(s.x)} ${r(s.y)}) rotate(${r(s.turn)})` }); }));
    const parcel = /** @type {any} */ (g({ class: 'rt-parcel' }, box('f-kraft2', -8, -7, 16, 13, 1.5), box('f-kraft1', -8, -7, 16, 5, 1.5), box('f-tape', -1.5, -7, 3, 13, 0)));
    parcel.style.offsetPath = `path("${d}")`;
    parcel.style.animationDelay = `${-(item.seat * 3.7) % 15}s`;
    parts.push(parcel);
  } else if (item.state === 'paused') {
    // Schranke vor und hinter dem Haus
    const gate = m.gate / 2;
    parts.push([-1, 1].map(s => g({ transform: `translate(${r(m.width / 2 + s * (gate + (m.wide ? 26 : 9)))} ${y})` }, box('f-post2', -2.5, -13, 5, 26, 1), box('f-white', -5, -11, 10, 5, 1), box('f-cage', -5, -6, 10, 5, 1), box('f-white', -5, -1, 10, 5, 1), box('f-cage', -5, 4, 10, 5, 1))));
  }
  return g({ class: ['rt-road', 'is-' + item.state] }, parts);
}

// ---------- Das Ganze ----------

const STATE_ICON = { active: 'check', paused: 'pause', draft: 'edit', archived: 'lock' };

/** Name einer Richtung: „Büro → Anlage“. */
export const directionText = (from) => t(from === 'office' ? 'routes.direction.toPlant' : 'routes.direction.toOffice');

function gateHouse(item, single) {
  const missing = item.missing?.length && item.state !== 'archived' ? t('routes.map.missing') : null;
  const sub = [directionText(item.from), item.openShipments ? t('routes.map.open', { count: item.openShipments }) : null].filter(Boolean).join(' · ');
  return h('li', { class: ['rt-gate', 'is-' + item.state, missing && 'is-missing'] }, h(single ? 'div' : 'a', { class: 'rt-house', href: single ? undefined : '#/strecken/' + seg(item.id) },
    h('span', { class: 'rt-roof', 'aria-hidden': 'true' }), h('span', { class: 'rt-door rt-door-left', 'aria-hidden': 'true' }), h('span', { class: 'rt-door rt-door-right', 'aria-hidden': 'true' }),
    h('span', { class: 'rt-room' }, h('strong', { class: 'rt-name' }, item.name), h('span', { class: 'rt-sub' }, sub),
      h('span', { class: 'rt-state' }, icon(missing ? 'alert' : STATE_ICON[item.state], { size: 13 }), missing || t('routes.state.' + item.state)))));
}

/**
 * Karte der Strecken.
 * @param {{routes?: object[], empty?: Node, single?: boolean}} o routes: wie von GET /routes; empty: was im leeren Torhaus steht; single: nur diese eine, niedriger und ohne Verweis
 * @returns {HTMLElement & {update: (routes: object[]) => void}}
 */
export function routesMap(o) {
  const id = uniqueId('rtm');
  let items = [];
  let width = 0;
  const picture = svg('svg', { class: 'wf-svg rt-picture', 'aria-hidden': 'true', focusable: 'false' });
  const list = h('ul', { class: 'rt-gates', 'aria-label': t('ui.nav.routes') });
  const names = ['office', 'plant'].map(side => h('span', { class: 'rt-place rt-place-' + side }, icon(side === 'office' ? 'building' : 'factory', { size: 15 }), t('ui.side.' + side)));
  const root = /** @type {any} */ (h('div', { class: ['rt-map', 'wf-strip'] }, picture, names, list));

  function draw() {
    if (!width) return;
    const m = layout(width, items.length, o.single);
    root.style.setProperty('--rt-height', m.height + 'px');
    root.style.setProperty('--rt-gate', m.gate + 'px');
    root.classList.toggle('is-wide', m.wide);
    picture.setAttribute('viewBox', `0 0 ${width} ${m.height}`);
    picture.setAttribute('preserveAspectRatio', 'none'); // Bruchteile eines Pixels sollen keinen Rand lassen
    const roads = items.length ? items.map((item, i) => road(m, { ...item, seat: i }, m.rows[i])) : [road(m, { from: 'office', state: 'draft' }, m.rows[0])];
    // Laufende Wege liegen über denen, die noch keine sind
    const order = { draft: 0, archived: 0, paused: 1, active: 2 };
    replace(/** @type {any} */ (picture), defs(id), scenery(m, id), roads.map((el, i) => ({ el, rank: order[items[i]?.state] ?? 0 })).sort((a, b) => a.rank - b.rank).map(x => x.el), office(m.office, m.base, m.scale), plant(m.plant, m.base, m.scale));
    [...list.children].forEach((li, i) => { /** @type {any} */ (li).style.setProperty('--rt-y', m.rows[i] + 'px'); });
    names.forEach((n, i) => { n.style.setProperty('--rt-x', (i ? m.plant + 32 : m.office - 14) + 'px'); n.style.setProperty('--rt-y', m.base + 10 + 'px'); });
  }
  root.update = (routes) => {
    items = routes;
    replace(list, items.length ? items.map(x => gateHouse(x, o.single)) : h('li', { class: 'rt-gate is-draft is-empty' }, h('div', { class: 'rt-house' }, h('span', { class: 'rt-roof', 'aria-hidden': 'true' }), h('div', { class: 'rt-room' }, o.empty))));
    draw();
  };
  root.update(o.routes || []);
  new ResizeObserver(([entry]) => {
    const now = Math.round(entry.contentRect.width);
    if (now && now !== width) { width = now; draw(); }
  }).observe(root);
  return root;
}
