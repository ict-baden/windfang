// SPDX-License-Identifier: MIT
// Das Bild: der Windfang im Schnitt. Links das Büro, rechts die Halle, dazwischen ein Raum mit zwei Türen, von denen nie
// beide offen sind. Diese Datei rechnet die Bewegung (Haltung, Fahrplan) und zeichnet; Farben stehen in windfang.css.
//
// Eine Haltung (Pose) ist ein flacher Satz Zahlen. Beide Türen teilen sich EINE Zahl: door < 0 öffnet die linke, door > 0
// die rechte. Zwei offene Türen lassen sich damit nicht einmal aufschreiben. plan() legt zwischen zwei Haltungen die
// Schritte fest (Tür auf, gehen, abstellen, zurück, Tür zu), poseAt() liest die Haltung zu einem Zeitpunkt ab.

import { h, svg, uniqueId } from '../kit/dom.js';

/** Zustände einer Sendung (ARCHITEKTUR.md, Abschnitt 4). */
export const SCENE_STATES = ['draft', 'checking', 'awaitingApproval', 'available', 'collected', 'held', 'rejected', 'declined', 'recalled', 'expired'];
/** Richtungen einer Strecke. */
export const SCENE_DIRECTIONS = ['toPlant', 'toOffice'];

// ---------- Haltung ----------

const HOME = 304; // hier wartet eine Person in ihrem Raum
const REACH = 48; // Abstand zwischen Person und Paket
const TABLE = 62, CARRY = 70, CART = 34; // Höhe des Pakets auf dem Tisch, im Arm, auf dem Wagen
const CART_X = 376;
const CLEAR = 286; // ab hier steht niemand mehr im Bereich der Tür

const senderOf = (direction) => (direction === 'toOffice' ? 1 : -1);
const clamp01 = (n) => Math.min(1, Math.max(0, Number(n) || 0));
const who = (side) => (side < 0 ? { x: 'ox', f: 'of', a: 'oa' } : { x: 'hx', f: 'hf', a: 'ha' });

const REST = {
  door: 0, // -1 linke Tür offen, +1 rechte Tür offen
  ox: -HOME, of: 1, oa: 0, // Person im Büro: Ort, Blickrichtung, Arme am Paket
  hx: HOME, hf: -1, ha: 0, // Person in der Halle
  bx: 0, by: TABLE, bo: 1, fill: 1, holder: 0, // Paket: Ort, Höhe, sichtbar, gefüllt, wer es trägt (-1 Büro, 1 Halle)
  seal: 0, tape: 0, cage: 0, tag: 0, ghost: 0, slip: 0, tool: 0, // Stempel, Band, roter Kasten, Rückgabezettel, Umriss, Lieferschein, Stempel in Bewegung
  scan: 0, warm: 0.6, amber: 0, red: 0, // Licht
};

/**
 * Haltung, in der die Szene zur Ruhe kommt.
 * @param {string} state
 * @param {string} [direction]
 * @param {number} [progress] 0 bis 1, nur bei „draft“
 */
export function poseOf(state, direction = 'toPlant', progress = 0) {
  const s = senderOf(direction), pose = { ...REST };
  if (state === 'draft') {
    const p = clamp01(progress), me = who(s);
    Object.assign(pose, { door: s, holder: s, by: CARRY, fill: p, bx: s * (HOME - REACH) * (1 - p), warm: 0.45 });
    pose[me.x] = pose.bx + s * REACH;
    pose[me.a] = 1;
  } else if (state === 'checking') Object.assign(pose, { scan: 1, warm: 0.8 });
  else if (state === 'awaitingApproval') pose.warm = 0.9;
  else if (state === 'available') Object.assign(pose, { seal: 1, door: -s, warm: 0.9 });
  else if (state === 'collected') {
    const me = who(-s);
    Object.assign(pose, { seal: 1, slip: 1, bx: -s * CART_X, by: CART, warm: 0.35 });
    pose[me.x] = -s * (CART_X - REACH);
    pose[me.f] = -s;
  } else if (state === 'held') Object.assign(pose, { tape: 1, amber: 1, warm: 0.2 });
  else if (state === 'rejected' || state === 'declined') Object.assign(pose, { cage: 1, red: 1, warm: 0.1 });
  else if (state === 'recalled') Object.assign(pose, { tag: 1, warm: 0.3 });
  else if (state === 'expired') Object.assign(pose, { bo: 0, ghost: 1, warm: 0.15 });
  return pose;
}

/**
 * Fahrplan von einer beliebigen Haltung (auch mitten in einer Bewegung) zu einem Zustand.
 * @param {object} from Haltung
 * @param {object} goal Haltung aus poseOf()
 * @param {string} direction
 * @returns {Array<{ms: number, a: object, b: object, soft?: boolean}>}
 */
export function plan(from, goal, direction = 'toPlant') {
  const s = senderOf(direction), sender = who(s), receiver = who(-s);
  const steps = [];
  let p = { ...from };
  const go = (ms, change, soft) => {
    const next = { ...p, ...change };
    if (Object.keys(next).some(k => k !== 'holder' && Math.abs(next[k] - p[k]) > 1e-6)) steps.push({ ms: Math.max(60, ms), a: { ...p, holder: next.holder }, b: next, soft });
    p = next;
  };
  const wait = (ms) => steps.push({ ms, a: { ...p }, b: { ...p } });
  const door = (d) => {
    if (p.door * d < 0) { go(520 * Math.abs(p.door), { door: 0 }); wait(140); }
    go(620 * Math.abs(d - p.door), { door: d });
  };
  const walk = (key, x, more) => go(Math.abs(x - p[key]) * 3.5, { [key]: x, ...more });
  const leave = (side) => {
    const me = who(side);
    if (Math.abs(p[me.x]) >= CLEAR) return;
    door(side);
    go(240, { [me.f]: side, [me.a]: 0 });
    walk(me.x, side * HOME);
    go(240, { [me.f]: -side });
  };

  const place = goal.holder ? 'carry' : Math.abs(goal.bx) > 1 ? 'out' : 'table';
  const onTable = !p.holder && Math.abs(p.bx) < 1;
  let isOut = !p.holder && Math.abs(p.bx - goal.bx) < 1 && place === 'out';

  // Was zum neuen Zustand nicht gehört, verschwindet zuerst.
  const off = {};
  for (const k of ['scan', 'tape', 'cage', 'tag', 'ghost', 'slip', 'tool', 'amber', 'red']) off[k] = Math.min(p[k], k === 'tool' ? 0 : goal[k]);
  if (goal.seal < p.seal) off.seal = 0;
  go(300, off);

  // Von hier führt kein Weg weiter (andere Richtung, neue Sendung): ausblenden, neu beginnen.
  const reachable = place === 'carry' ? p.holder === s : place === 'table' ? p.holder === s || onTable : p.holder === s || onTable || isOut || (p.holder === -s && p.seal >= 1);
  if (!reachable || p.bo < 1) {
    isOut = false;
    go(240, { bo: 0 });
    p = { ...p, holder: 0 };
    go(160, { oa: 0, ha: 0 });
    leave(-s);
    leave(s);
    if (place === 'carry') {
      door(s);
      go(Math.abs(p[sender.x] - s * HOME) * 4, { [sender.x]: s * HOME, [sender.f]: -s });
      p = { ...p, holder: s, bx: s * (HOME - REACH), by: CARRY, fill: 0, seal: 0 };
      go(320, { bo: 1, [sender.a]: 1 });
    } else {
      p = { ...p, bx: 0, by: TABLE, fill: 1, seal: goal.bo && place === 'table' ? p.seal * goal.seal : 0 };
      if (goal.bo) go(300, { bo: 1 });
    }
  }

  if (place === 'carry') {
    leave(-s);
    door(s);
    const far = Math.abs(goal[sender.x] - p[sender.x]);
    go(Math.min(1400, Math.max(320, far * 6)), goal, true);
    return steps;
  }

  if (p.holder === s) { // hereintragen, abstellen
    if (Math.abs(p[sender.x]) > REACH + 0.01) {
      door(s);
      go(160, { [sender.f]: -s, by: CARRY, bx: p[sender.x] - s * REACH });
      walk(sender.x, s * REACH, { bx: 0, fill: 1 });
    }
    go(240, { by: TABLE, bx: 0, fill: 1 });
    p = { ...p, holder: 0 };
    go(180, { [sender.a]: 0 });
  }
  leave(s);

  if (goal.seal && !p.seal) { // stempeln, nur bei geschlossenen Türen
    if (p.holder !== -s) leave(-s);
    door(0);
    go(620, { tool: 1, warm: goal.warm });
    p = { ...p, seal: 1 };
    wait(130);
    go(480, { tool: 0 });
  }

  if (place === 'out' && !isOut) { // hereinkommen, nehmen, umdrehen, hinaustragen
    door(-s);
    if (p.holder !== -s) {
      go(160, { [receiver.f]: s });
      walk(receiver.x, -s * REACH);
      go(200, { [receiver.a]: 1 });
      p = { ...p, holder: -s };
    }
    go(180, { by: CARRY, [receiver.a]: 1 });
    go(360, { [receiver.f]: -s, bx: p[receiver.x] - s * REACH });
    walk(receiver.x, -s * (CART_X - REACH), { bx: -s * CART_X });
    go(260, { by: CART });
    p = { ...p, holder: 0 };
    go(200, { [receiver.a]: 0 });
  } else if (place === 'table') leave(-s);

  door(goal.door);
  go(460, goal);
  return steps;
}

const smooth = (t) => t * t * (3 - 2 * t);
const settle = (t) => 1 - (1 - t) ** 3;

/** Dauer eines Fahrplans in Millisekunden. */
export const duration = (steps) => steps.reduce((n, s) => n + s.ms, 0);

/**
 * Haltung zum Zeitpunkt ms. og und hg sagen, wie weit die Personen gerade ausschreiten.
 * @param {Array<object>} steps
 * @param {number} ms
 */
export function poseAt(steps, ms) {
  let rest = Math.max(0, ms);
  for (const step of steps) {
    if (rest < step.ms) {
      const t = rest / step.ms, e = step.soft ? settle(t) : smooth(t), pose = { holder: step.a.holder };
      for (const k of Object.keys(REST)) if (k !== 'holder') pose[k] = step.a[k] + (step.b[k] - step.a[k]) * e;
      const stride = (k) => (Math.abs(step.b[k] - step.a[k]) > 4 ? Math.sqrt(Math.sin(Math.PI * t)) : 0);
      return { ...pose, og: stride('ox'), hg: stride('hx') };
    }
    rest -= step.ms;
  }
  return steps.length ? { ...steps[steps.length - 1].b, og: 0, hg: 0 } : null;
}

/** Wie weit die beiden Türen offen sind, je 0 bis 1. */
export const doorsOf = (pose) => ({ left: Math.max(0, -pose.door), right: Math.max(0, pose.door) });

// ---------- Perspektive ----------
// Ein Puppenhaus mit einem Fluchtpunkt in der Mitte des Windfangs: x nach rechts, y nach oben (Boden 0), z nach hinten.

const FOCAL = 440, EYE = 140, GROUND = 330, DEPTH = 110, CEIL = 215, W = 190, WALL = 12;
const scale = (z) => FOCAL / (FOCAL + z);
const r = (n) => Math.round(n * 10) / 10;
const X = (x, z) => r(x * scale(z));
const Y = (y, z) => r(GROUND - EYE - (y - EYE) * scale(z));
const face = (...pts) => 'M' + pts.map(([x, y, z]) => X(x, z) + ' ' + Y(y, z)).join('L') + 'Z';
const line3 = (a, b) => 'M' + X(a[0], a[2]) + ' ' + Y(a[1], a[2]) + 'L' + X(b[0], b[2]) + ' ' + Y(b[1], b[2]);

const p = (cls, d, more) => svg('path', { class: cls, d, ...more });
const box = (cls, x, y, width, height, rx, more) => svg('rect', { class: cls, x, y, width, height, rx, ...more });
const dot = (cls, cx, cy, radius, more) => svg('circle', { class: cls, cx, cy, r: radius, ...more });
const oval = (cls, cx, cy, rx, ry, more) => svg('ellipse', { class: cls, cx, cy, rx, ry, ...more });
const g = (cls, ...kids) => svg('g', { class: cls }, ...kids);
const at = (x, y, k, ...kids) => svg('g', { transform: `translate(${x} ${y})` + (k === 1 ? '' : ` scale(${k})`) }, ...kids);
const range = (n) => Array.from({ length: n }, (_, i) => i);

// ---------- Umgebung ----------

function outdoors(id) {
  const tree = (x, k, kind) => at(x, 331, k, oval('f-shade', 0, 0, 40, 5), p('f-bark', 'M-4 0C-3-20-4-40-3-62h7C4-40 3-20 6 0Z'),
    g('wf-sway', ...(kind === 'fir'
      ? [p('f-fir', 'M0-150 34-92H20L44-52H26L52-14H-52L-26-52H-44L-20-92H-34Z'), p('f-fir2', 'M0-150 34-92H20L44-52H26L52-14H6Z')]
      : [p('f-leaf', 'M-46-72c-14-26 4-50 24-50 6-24 46-26 54-2 24-2 36 26 22 46 6 20-14 34-32 28-14 14-40 12-48-2-12 2-22-8-20-20Z'), p('f-leaf2', 'M10-140c12 0 20 6 22 16 24-2 36 26 22 46 6 20-14 34-32 28-10 10-24 12-34 8 26-10 40-54 22-98Z'),
        dot('f-leaf3', -18, -96, 7), dot('f-leaf3', 4, -112, 5), dot('f-leaf3', -30, -76, 5)])));
  const cloud = (x, y, k) => at(x, y, k, p('f-cloud', 'M-44 10a13 13 0 0 1 4-25 22 22 0 0 1 40-9 17 17 0 0 1 27 10 12 12 0 0 1 11 24Z'));
  return [
    box('', -3000, -400, 6000, 740, 0, { fill: `url(#${id}-sky)` }),
    g('wf-night', ...[[-1010, 40], [-900, 20], [-760, 70], [-690, 24], [-560, 6], [-300, 14], [-150, 40], [-90, 66], [60, 18], [130, 60], [190, 22], [330, 10], [480, 22], [690, 50], [860, 12], [960, 74], [1120, 30], [-60, 6], [0, 48], [-240, 34]]
      .map(([x, y], i) => dot('f-star' + (i % 3 ? '' : ' wf-twinkle'), x, y, i % 3 ? 1 : 1.6))),
    dot('', -96, 38, 74, { fill: `url(#${id}-sun)` }),
    g('wf-day', dot('f-sun', -96, 38, 17)),
    g('wf-night', p('f-moon', 'M-92 20a19 19 0 1 0 15 27 16 16 0 0 1-15-27Z')),
    g('wf-drift', cloud(62, 34, 0.8), cloud(-720, 60, 1.2), cloud(-1080, 30, 0.9), cloud(880, 52, 1.15), cloud(1200, 24, 0.8)),
    p('f-hill1', 'M-3000 340V210C-2600 150-2300 230-1900 190S-1300 120-1000 176-640 220-420 150-120 120 40 96 300 170 520 150 900 90 1160 160 1700 210 2100 150 2700 180 3000 170V340Z'),
    p('f-hill2', 'M-3000 340V270C-2500 220-2100 280-1700 236S-1080 230-840 250-380 214-120 190 120 170 320 214 760 250 980 220 1500 260 1900 226 2700 250 3000 236V340Z'),
    p('f-hill3', 'M-3000 340V300C-2400 280-1800 310-1300 290S-760 296-560 304 600 300 820 290 1500 306 2000 290 2700 304 3000 296V340Z'),
    // Tannen auf den Hügeln
    g('f-hill3', ...[-1180, -1150, -1126, -930, -905, -700, -676, 800, 828, 1010, 1040, 1064, 1230].map((x, i) => p('', `M${x} ${268 + (i % 3) * 5}l9 30h-18Z`))),
    tree(-800, 1.1, 'fir'), tree(-702, 1, 'leaf'), tree(-1010, 1.25, 'leaf'), tree(-1120, 0.9, 'fir'), tree(1090, 1.15, 'fir'), tree(1180, 0.95, 'leaf'), tree(-1300, 1.1, 'leaf'), tree(1330, 1.2, 'fir'),
    bench(-880), postbox(-655), tanks(), pallets(960),
  ];
}

const bench = (x) => at(x, 331, 1, oval('f-shade', 0, 0, 34, 4), p('s-iron w3', 'M-22 0v-14M22 0v-14M-22-14l-3-20M22-14l3-20'), box('f-wood2', -28, -17, 56, 5, 2), box('f-wood2', -30, -27, 60, 4, 2), box('f-wood2', -30, -35, 60, 4, 2));
const postbox = (x) => at(x, 331, 1, oval('f-shade', 0, 0, 12, 3), box('f-wood3', -2, -34, 4, 34), box('f-post', -13, -52, 26, 20, 5), box('f-paper', -7, -44, 14, 2.5, 1), p('f-post2', 'M-13-38h26v1a5 5 0 0 1-5 5H-8a5 5 0 0 1-5-5Z'));

function tanks() {
  const tank = (x, w, top) => g('', box('f-steel2', x, top, w, 330 - top, 6), box('f-steel1', x, top, w * 0.35, 330 - top, 6), box('f-steel3', x + w * 0.78, top, w * 0.22, 330 - top, 5),
    p('f-steel2', `M${x} ${top + 5}q${w / 2}-22 ${w} 0Z`), p('s-steel3 w1', `M${x} ${top + 50}h${w}M${x} ${top + 110}h${w}`));
  return g('', oval('f-shade', 850, 331, 84, 5), tank(800, 44, 150), tank(852, 44, 176), p('s-steel3 w2', 'M796 330V146M788 330V146M788 310h8M788 294h8M788 278h8M788 262h8M788 246h8M788 230h8M788 214h8M788 198h8M788 182h8M788 166h8'),
    p('s-pipe w5', 'M772 292h28'), p('s-steel1 w1', 'M772 290.5h28'));
}
const pallets = (x) => at(x, 331, 1, oval('f-shade', 0, 0, 40, 4), ...range(4).map(i => g('', box('f-wood1', -34, -7 - i * 9, 68, 3), box('f-wood3', -34, -4 - i * 9, 8, 4), box('f-wood3', -4, -4 - i * 9, 8, 4), box('f-wood3', 26, -4 - i * 9, 8, 4))));

function soil(id) {
  return [
    box('', -3000, 330, 6000, 400, 0, { fill: `url(#${id}-soil)` }),
    p('f-soil2', 'M-3000 372C-2400 362-1900 380-1300 370S-500 380 0 374 900 366 1400 376 2500 366 3000 374V800H-3000Z'),
    ...[[-1010, 356, 9], [-860, 381, 6], [-742, 360, 7], [-560, 384, 8], [-150, 382, 5], [160, 356, 6], [205, 384, 7], [530, 358, 8], [700, 383, 6], [860, 362, 10], [1040, 380, 7]].map(([x, y, k]) => oval('f-stone', x, y, k, k * 0.62)),
    // Schneckenhaus eines Ammoniten und eine alte Scherbe, für alle, die genau hinsehen
    at(-690, 378, 1, dot('f-stone2', 0, 0, 8), p('s-soil w1', 'M0 0c2-3 5-1 4 2s-7 3-8-1 3-8 7-6 6 9 1 12')),
    p('f-brick', 'M622 380l12-6 6 5-4 7h-11Z'),
    p('f-grass', 'M-3000 330H-606V338C-900 335-1500 341-3000 336ZM3000 330H764V338C1000 335 1700 341 3000 336Z'),
    ...[-1090, -960, -830, -742, -640, 790, 930, 1010, 1130].map(x => p('s-grass w2', `M${x} 331q-2-6-5-9M${x} 331q0-7 1-12M${x} 331q2-5 6-8`)),
    ...[[-930, 'f-bloom1'], [-780, 'f-bloom2'], [-664, 'f-bloom1'], [1045, 'f-bloom2']].map(([x, c]) => g('', p('s-grass w1', `M${x} 331v-10`), dot(c, x, 319, 3), dot('f-sun', x, 319, 1.1))),
  ];
}

// ---------- Büro ----------

const OL = -602, OR = -(W + WALL); // links und rechts innen

function office(id) {
  const bl = X(OL, DEPTH), br = X(OR, DEPTH);
  return [
    box('', bl, 130, br - bl, 172, 0, { fill: `url(#${id}-owall)` }),
    ...range(17).map(i => p('s-owall2 w1', `M${bl + 12 + i * 19} 130V258`)),
    box('f-panel', bl, 258, br - bl, 44), box('f-panel2', bl, 256, br - bl, 3), box('f-panel2', bl, 297, br - bl, 5),
    ...range(12).map(i => box('s-panel2 w1', bl + 6 + i * 26.5, 264, 20, 28, 1)),
    p('f-ofloor', face([OL, 0, 0], [OR, 0, 0], [OR, 0, DEPTH], [OL, 0, DEPTH])),
    ...range(16).map(i => p('s-ofloor2 w1', line3([OL + 25 * i, 0, 0], [OL + 25 * i, 0, DEPTH]))),
    ...range(9).map(i => p('s-ofloor2 w1', line3([OL + 25 + 50 * i, 0, 30 + (i % 3) * 25], [OL + 50 + 50 * i, 0, 30 + (i % 3) * 25]))),
    p('f-ceiling', face([OL, CEIL, 0], [OR, CEIL, 0], [OR, CEIL, DEPTH], [OL, CEIL, DEPTH])),
    ...range(7).map(i => p('f-beam', face([OL + 30 + 58 * i, CEIL, 0], [OL + 40 + 58 * i, CEIL, 0], [OL + 40 + 58 * i, CEIL, DEPTH], [OL + 30 + 58 * i, CEIL, DEPTH]))),
    // Seitenwand mit hohem Fenster, Licht fällt auf die Dielen
    p('f-oside', face([OL, 0, 0], [OL, 0, DEPTH], [OL, CEIL, DEPTH], [OL, CEIL, 0])),
    p('f-white', face([OL, 48, 18], [OL, 48, 88], [OL, 178, 88], [OL, 178, 18])),
    p('', face([OL, 54, 23], [OL, 54, 83], [OL, 172, 83], [OL, 172, 23]), { fill: `url(#${id}-pane)` }),
    p('s-white w3', line3([OL, 54, 50], [OL, 172, 50]) + line3([OL, 120, 23], [OL, 120, 83])),
    p('f-ray', face([OL + 8, 0, 22], [OL + 90, 0, 14], [OL + 130, 0, 70], [OL + 30, 0, 84])),
    shelf(bl + 6), deskWindow(id), picture(), clock(-252, 154), sideboard(), coats(),
    p('f-rug', face([-440, 0, 10], [-300, 0, 10], [-300, 0, 62], [-440, 0, 62])), p('s-rug2 w2', face([-432, 0, 15], [-308, 0, 15], [-308, 0, 57], [-432, 0, 57])),
    desk(id), pendant(-352, 146, id), sidetable(),
  ];
}

function shelf(x) {
  const colours = ['f-book1', 'f-book2', 'f-book3', 'f-book4', 'f-paper', 'f-book5'];
  return g('', box('f-wood3', x, 160, 54, 142, 2), box('f-wood4', x + 3, 163, 48, 136), ...range(4).map(row => g('', box('f-wood2', x + 3, 194 + row * 34, 48, 3),
    ...range(row === 1 ? 4 : 7).map(i => { const hgt = 20 + ((i * 7 + row * 5) % 7); return box(colours[(i + row * 2) % 6], x + 5 + i * 6.4, 194 + row * 34 - hgt, 5.4, hgt, 0.8); }))),
  at(x + 40, 228, 1, p('f-book3', 'M-7 0h14l-2-9H-5Z'), p('s-leaf w2', 'M0-9c-1-5-5-7-8-7M0-9c0-6 2-9 5-11M0-9c2-3 6-4 8-3')));
}

function deskWindow(id) {
  return g('', box('f-white', -398, 154, 90, 76, 2), box('', -394, 158, 82, 66, 0, { fill: `url(#${id}-pane)` }),
    svg('g', { 'clip-path': `url(#${id}-win)` }, p('f-hill2', 'M-394 206c16-14 30-8 42-4s26-10 42-2v26h-84Z'), p('f-hill3', 'M-394 216c20-8 50 2 84-6v16h-84Z'), p('f-fir', 'M-330 190l10 26h-20ZM-342 200l8 18h-16Z')),
    p('s-white w3', 'M-353 158v66M-394 188h82'),
    p('f-curtain', 'M-404 150h20c0 30-4 54-14 78h-8c4-26 2-50 2-78ZM-302 150h-20c0 30 4 54 14 78h8c-4-26-2-50-2-78Z'), p('s-curtain2 w1', 'M-398 152c0 28-1 50-4 74M-391 152c0 26-3 48-9 70M-308 152c0 28 1 50 4 74M-315 152c0 26 3 48 9 70'),
    box('f-wood3', -408, 148, 110, 3, 1.5), box('f-white', -402, 226, 98, 5, 1.5),
    // Katze auf dem Fensterbrett
    at(-316, 226, 1, p('f-cat', 'M-14 0c-3-10 4-17 12-16 1-6 3-8 4-11l4 4h4l4-4c2 7 2 13-3 16 3 4 3 8 2 11Z'), p('s-cat w3 wf-tail', 'M-13-2c-8 1-9 8-5 11'), dot('f-ink', 5, -19, 0.8), dot('f-ink', 10, -19, 0.8), p('s-cat2 w1', 'M-6-13l2 5M-1-14l1 5')));
}

const picture = () => g('', box('f-wood3', -300, 164, 36, 28, 1.5), box('f-paper', -297, 167, 30, 22), p('f-hill2', 'M-297 183l9-8 7 5 8-9 6 7v11h-30Z'), dot('f-sun', -275, 172, 2.4));
const clock = (x, y) => g('', dot('f-wood3', x, y, 10), dot('f-paper', x, y, 8), p('s-ink w1', `M${x} ${y}v-5.5M${x} ${y}l3.6 2.4`), dot('f-ink', x, y, 0.9));
const sideboard = () => g('', oval('f-shade', -276, 303, 32, 3), box('f-wood2', -304, 264, 56, 38, 2), box('f-wood1', -306, 261, 60, 4, 1.5), box('f-wood3', -301, 268, 24, 28, 1), box('f-wood3', -275, 268, 24, 28, 1), dot('f-brass', -280, 282, 1.4), dot('f-brass', -272, 282, 1.4),
  p('f-pot', 'M-270 261h18l-3-14h-12Z'), g('wf-sway', p('s-leaf w2', 'M-261 247c0-14-8-20-14-24M-261 247c0-16 2-24 6-30M-261 247c2-10 8-14 14-16M-261 247c-4-8-10-8-16-8'),
    p('f-leaf', 'M-275 223c-8-2-12 4-11 10 8 1 12-4 11-10ZM-255 217c-1-8 6-12 11-10 1 8-4 13-11 10ZM-247 231c2-7 10-8 14-4-2 7-9 9-14 4ZM-277 239c-6-5-13-2-14 4 5 4 12 2 14-4Z'), p('f-leaf2', 'M-262 224c-6-5-5-13 0-16 5 4 5 12 0 16Z')));
const coats = () => g('', box('f-wood2', -230, 182, 60, 5, 2), ...[-222, -204, -186].map(x => p('s-brass w2', `M${x} 186v5q0 3 3 3`)),
  p('f-coat', 'M-222 193c-8 3-10 8-11 20l-2 36h27l-2-36c-1-12-4-17-12-20Z'), p('s-coat2 w1', 'M-221 195v53M-229 226h5'), p('f-hat', 'M-196 200c1-9 3-11 9-11s8 2 9 11c5 0 6 3 4 4h-26c-3-1-1-4 4-4Z'), p('f-book2', 'M-196 197h18l.5 3h-19Z'));

function desk(id) {
  const front = Y(60, 58), foot = Y(0, 58);
  return g('', oval('f-shade', -366, foot, 62, 4), box('f-wood3', -316, front, 5, foot - front), p('f-wood3', `M-420 ${front}h36v${r(foot - front)}h-36Z`), ...range(3).map(i => g('', box('f-wood2', -418, front + 7 + i * 15, 32, 13, 1), box('f-brass', -406, front + 12 + i * 15, 8, 1.8, 0.9))),
    p('f-wood1', face([-480, 60, 58], [-350, 60, 58], [-350, 60, 104], [-480, 60, 104])), box('f-wood2', X(-480, 58), front, 115, 5, 1),
    // Bildschirm, Tasse, Papier, Lampe
    p('f-iron', 'M-352 257h20l-3-3h-5v-8h-5v8h-5Z'), box('f-iron', -366, 217, 48, 31, 3), box('f-screen', -363, 220, 42, 25, 1), p('s-screen2 w2', 'M-358 226h18M-358 231h28M-358 236h22'), p('s-good w2', 'M-335 226l3 3 5-6'),
    p('f-paper', 'M-398 259l3-4h20l-2 4Z'), p('f-paper', 'M-394 257l4-4h18l-3 4Z'),
    p('f-mug', 'M-314 249h9v7q0 2-2 2h-5q-2 0-2-2Z'), p('s-mug w1', 'M-305 251q4 0 3 3t-4 2'), p('s-steam w1 wf-steam', 'M-311 246q-2-3 0-6t0-6M-307 246q2-3 0-6t0-6'),
    p('', 'M-392 226-424 262H-352Z', { fill: `url(#${id}-desklight)` }),
    p('s-brass w2', 'M-410 257v-20l12-14'), oval('f-brass', -410, 258, 8, 2), p('f-shade1', 'M-402 219l12-5 6 14h-22Z'), dot('f-bulb', -395, 228, 3),
    // Stuhl
    at(-36, -6, 1, oval('f-shade', -352, 324, 20, 3), p('s-iron w2', 'M-352 296v20M-366 322l14-7 14 7M-352 315v9'), box('f-chair2', -370, 290, 36, 8, 4), box('f-chair', -368, 252, 32, 36, 8), p('s-chair2 w1', 'M-361 258v24M-352 257v26M-343 258v24')));
}

function pendant(x, y, id) {
  return g('', p('s-ink w1', `M${x} 116V${y - 12}`), p('', `M${x - 9} ${y}L${x - 74} 312H${x + 74}L${x + 9} ${y}Z`, { fill: `url(#${id}-cone)`, opacity: 0.4 }), p('f-shade1', `M${x - 5} ${y - 13}h10l9 13h-28Z`), oval('f-bulb', x, y, 11, 2.5));
}

// ---------- Halle ----------

const HL = W + WALL, HR = 760;

function hall(id) {
  const bl = X(HL, DEPTH), br = X(HR, DEPTH);
  const teeth = range(4).map(i => HL - 2 + i * 142.5);
  return [
    p('', 'M' + teeth.map(x => `${x} 116V50L${x + 142.5} 106`).join('L') + 'V116Z', { fill: `url(#${id}-attic2)` }),
    box('', bl, 118, br - bl, 184, 0, { fill: `url(#${id}-hwall)` }),
    ...range(22).map(row => p('s-hwall2 w1', `M${bl} ${126 + row * 8}H${br}` + range(27).map(i => `M${bl + 8 + i * 17 + (row % 2) * 8.5} ${126 + row * 8}v-8`).join(''))),
    box('f-hsockel', bl, 262, br - bl, 40), box('f-hsockel2', bl, 260, br - bl, 3),
    p('f-hfloor', face([HL, 0, 0], [HR, 0, 0], [HR, 0, DEPTH], [HL, 0, DEPTH])),
    p('s-hfloor2 w1', line3([HL, 0, 40], [HR, 0, 40]) + line3([HL, 0, 80], [HR, 0, 80]) + range(5).map(i => line3([300 + i * 110, 0, 0], [300 + i * 110, 0, DEPTH])).join('')),
    p('f-mark', face([HL + 6, 0, 8], [470, 0, 8], [470, 0, 13], [HL + 6, 0, 13])), p('f-mark', face([HL + 6, 0, 92], [470, 0, 92], [470, 0, 97], [HL + 6, 0, 97])),
    p('f-hside', face([HR, 0, 0], [HR, 0, DEPTH], [HR, 222, DEPTH], [HR, CEIL, 0])),
    p('f-steel3', face([HR, 0, 12], [HR, 0, 96], [HR, 150, 96], [HR, 150, 12])), ...range(9).map(i => p('s-steel2 w1', line3([HR, 16 + i * 16, 12], [HR, 16 + i * 16, 96]))),
    ...[300, 420, 520].map(x => g('', box('f-steel3', x - 1, 128, 66, 28, 1), box('', x + 1, 130, 62, 24, 0, { fill: `url(#${id}-pane)` }), p('s-steel3 w1', `M${x + 21} 130v24M${x + 42} 130v24`))),
    pipes(), cabinet(248), extinguisher(), helmets(), boiler(id), bottling(), gauges(),
    // Kranbahn und Hallenleuchten
    p('s-steel3 w2', 'M190 116H772M190 124H772' + range(29).map(i => `M${192 + i * 20} 124l10-8 10 8`).join('')),
    g('', box('f-mark', 556, 120, 26, 11, 2), p('s-iron w1', 'M569 131v26'), p('s-iron w2', 'M569 157q-5 3-3 7t6 0')),
    ...[330, 480].map(x => g('', p('s-ink w1', `M${x} 124v14`), p('', `M${x - 10} 150L${x - 78} 316H${x + 78}L${x + 10} 150Z`, { fill: `url(#${id}-cone)`, opacity: 0.4 }), p('f-steel3', `M${x - 5} 138h10l10 12h-30Z`), oval('f-bulb', x, 150, 12, 2.5))),
    cart(),
  ];
}

const pipes = () => g('', p('s-pipe w8', 'M166 170H330q8 0 8 8v14M400 170H600'), p('s-steel1 w1', 'M166 168H330M400 168H600'), p('s-copper w6', 'M166 184H312q8 0 8 8v34q0 8 8 8h6M396 240h40q8 0 8-8v-46q0-8 8-8h148'), p('s-copper1 w1', 'M166 182.5H312M452 176.5h148'),
  ...[206, 296, 466, 540].map(x => box('f-steel3', x, 164, 5, 12, 1)), ...[230, 500].map(x => box('f-copper2', x, x === 230 ? 179.5 : 173.5, 5, 9, 1)),
  // Handrad
  g('', p('s-iron w2', 'M424 240v-8'), oval('s-valve w3', 424, 229, 10, 4), p('s-valve w2', 'M414 229h20')));

const cabinet = (x) => g('', oval('f-shade', x + 22, 304, 28, 3), box('f-cab2', x, 192, 44, 112, 2), box('f-cab', x + 2, 194, 40, 106, 1.5), p('s-cab2 w1', `M${x + 22} 194v106`), box('f-ink', x + 5, 200, 14, 9, 1), p('s-good w1', `M${x + 7} 206l3-3 2 2 4-4`),
  dot('f-good wf-led', x + 27, 203, 1.8), dot('f-good', x + 33, 203, 1.8), dot('f-amber wf-led2', x + 39, 203, 1.8), box('f-valve', x + 27, 211, 6, 6, 1), p('f-amber', `M${x + 12} 236l7 12h-14Z`), p('s-ink w1', `M${x + 12} 240l-1.5 3h3l-1.5 3`), box('f-iron', x + 24, 244, 2, 12, 1),
  ...range(4).map(i => p('s-cab2 w1', `M${x + 6} ${274 + i * 4}h12M${x + 26} ${274 + i * 4}h12`)));

const extinguisher = () => g('', box('f-paper', 170, 212, 13, 13, 1.5), p('f-valve', 'M172 214h9v9h-9Z'), p('f-valve', 'M171 240q0-6 5.5-6t5.5 6v28q0 2-2 2h-7q-2 0-2-2Z'), box('f-iron', 174, 229, 5, 5, 1), p('s-iron w2', 'M179 231q7 0 6 10v12'), box('f-paper', 172.5, 246, 8, 9, 1));
const helmets = () => g('', box('f-wood2', 194, 196, 42, 4, 1.5), ...[[204, 'f-mark'], [225, 'f-paper']].map(([x, c]) => g('', p(c, `M${x - 9} 212q0-11 9-11t9 11Z`), box(c, x - 11, 211, 22, 3, 1.5), p('s-shade w1', `M${x - 3} 202v9M${x + 3} 202v9`))),
  p('f-vest', 'M198 222h7l3 8 3-8h7l3 38h-26Z'), p('s-paper w2', 'M196 246h24'), p('s-ink w1', 'M208 230v30'));

function boiler(id) {
  return g('', oval('f-shade', 372, 306, 46, 4), p('s-iron w4', 'M344 290v15M400 290v15'), box('', 334, 196, 76, 98, 16, { fill: `url(#${id}-boiler)` }), box('f-boiler3', 334, 218, 76, 3), box('f-boiler3', 334, 270, 76, 3),
    ...range(8).map(i => dot('f-boiler1', 339 + i * 9.5, 219.5, 1)), ...range(8).map(i => dot('f-boiler1', 339 + i * 9.5, 271.5, 1)),
    dot('f-iron', 372, 247, 15), dot('f-brass', 372, 247, 12), dot('f-fire', 372, 247, 9.5), p('f-flame wf-flame', 'M366 254c-2-6 3-7 3-13 5 3 5 6 5 8 1-1 2-2 2-4 4 4 3 9 0 11-3 1-8 1-10-2Z'),
    box('f-steel2', 364, 178, 16, 20, 3), p('s-steam w2 wf-steam', 'M370 174q-4-5 0-10t0-9M377 175q4-5 0-10t0-9'));
}
const gauges = () => g('', p('s-copper w3', 'M400 214h14'), dot('f-iron', 420, 208, 11), dot('f-paper', 420, 208, 9), p('s-good w2', 'M413.5 211a7 7 0 0 1 3-9'), p('s-amber w2', 'M419 201a7 7 0 0 1 7 4'), svg('g', { transform: 'translate(420 208)' }, p('s-valve w1 wf-needle', 'M0 0L-1-6.5')), dot('f-ink', 420, 208, 1.3));

function bottling() { // Abfüllband
  const bottle = (x) => g('', p('f-bottle', `M${x} 254v-14q0-3 2-4v-6h5v6q2 1 2 4v14Z`), box('f-paper', x, 243, 9, 6), box('f-brass', x + 2, 227, 5, 3, 1));
  return g('', oval('f-shade', 530, 306, 74, 4), p('s-iron w3', 'M470 262v43M588 262v43M530 262v43'), box('f-steel3', 458, 254, 142, 9, 4), ...range(11).map(i => dot('f-steel1', 465 + i * 12.8, 258.5, 2.6)), ...[466, 484, 502, 556, 574].map(bottle),
    box('f-boiler2', 516, 196, 34, 38, 4), box('f-boiler1', 516, 196, 10, 38, 4), box('f-screen', 524, 202, 20, 11, 1), p('f-steel3', 'M522 234h22l-4 8h-14Z'), p('s-steel3 w3', 'M533 242v8'), dot('f-good wf-led', 527, 221, 2), dot('f-mark', 534, 221, 2), dot('f-valve', 541, 221, 2));
}

/** Niedriger Tisch im Büro: Hier kommt an, was aus der Halle geholt wird. */
const sidetable = () => g('', oval('f-shade', X(-CART_X, 40), Y(0, 40) + 1, 44, 4), ...[[-36, 60], [36, 60], [-36, 20], [36, 20]].map(([x, z]) => p('f-wood3', face([x - CART_X - 2.5, 0, z], [x - CART_X + 2.5, 0, z], [x - CART_X + 2.5, 32, z], [x - CART_X - 2.5, 32, z]))),
  p('f-wood1', face([-CART_X - 43, CART, 14], [-CART_X + 43, CART, 14], [-CART_X + 43, CART, 66], [-CART_X - 43, CART, 66])), box('f-wood2', X(-CART_X - 43, 14), Y(CART, 14), X(86, 14), 6, 1.5));

const cart = () => g('', oval('f-shade', X(CART_X, 40), Y(0, 40) + 1, 46, 4), p('s-steel3 w4', `M${X(CART_X + 46, 40)} ${Y(3, 40)}V${Y(76, 40)}q0-6 6-6`), p('f-mark', face([CART_X - 44, 33, 14], [CART_X + 46, 33, 14], [CART_X + 46, 33, 66], [CART_X - 44, 33, 66])),
  box('f-mark2', X(CART_X - 44, 14), Y(33, 14), X(90, 14), 7, 1.5), ...[-32, 32].map(dx => g('', dot('f-iron', X(CART_X + dx, 14), Y(8, 14), 9), dot('f-steel1', X(CART_X + dx, 14), Y(8, 14), 3.5))));

// ---------- Windfang ----------

function vestibule(id) {
  const b = X(W, DEPTH);
  const cols = 10, rows = 4;
  return [
    box('', -b, 130, 2 * b, 172, 0, { fill: `url(#${id}-rwall)` }),
    box('f-rpanel', -b, 246, 2 * b, 56), box('f-rpanel3', -b, 243, 2 * b, 4, 1), box('f-rpanel3', -b, 296, 2 * b, 6), ...range(25).map(i => p('s-rpanel2 w1', `M${-b + 6 + i * 12.2} 247v49`)),
    p('f-tile1', face([-W, 0, 0], [W, 0, 0], [W, 0, DEPTH], [-W, 0, DEPTH])),
    ...range(cols * rows).filter(i => (i + Math.floor(i / cols)) % 2).map(i => { const c = i % cols, z = Math.floor(i / cols), w = 2 * W / cols, d = DEPTH / rows; return p('f-tile2', face([-W + c * w, 0, z * d], [-W + (c + 1) * w, 0, z * d], [-W + (c + 1) * w, 0, (z + 1) * d], [-W + c * w, 0, (z + 1) * d])); }),
    p('f-ceiling', face([-W, CEIL, 0], [W, CEIL, 0], [W, CEIL, DEPTH], [-W, CEIL, DEPTH])),
    p('f-white', face([-74, CEIL, 14], [74, CEIL, 14], [74, CEIL, 96], [-74, CEIL, 96])), p('', face([-70, CEIL, 18], [70, CEIL, 18], [70, CEIL, 92], [-70, CEIL, 92]), { fill: `url(#${id}-pane)` }), p('s-white w2', line3([0, CEIL, 14], [0, CEIL, 96])),
    ...[-1, 1].map(s => g('', p('f-mat', face([s * 178, 0, 18], [s * 122, 0, 18], [s * 122, 0, 74], [s * 178, 0, 74])), p('s-mat2 w1', face([s * 173, 0, 23], [s * 127, 0, 23], [s * 127, 0, 69], [s * 173, 0, 69])))),
    // Bank und Schirmständer
    oval('f-shade', -84, 303, 38, 3), box('f-wood3', -112, 280, 4, 22), box('f-wood3', -58, 280, 4, 22), box('f-wood1', -118, 275, 70, 5, 2), box('f-cushion', -112, 270, 34, 6, 3),
    p('s-book3 w3', 'M-134 292l5-38'), p('f-book3', 'M-129 254l-5 4-2 26 5 2Z'), p('s-wood3 w2', 'M-129 254q1-6 6-4'), p('f-steel3', 'M-143 276h18l-2 27h-14Z'), p('s-steel1 w1', 'M-142 281h16'),
  ];
}

/** Wand mit Türöffnung; side -1 links, 1 rechts. */
function sideWall(side) {
  const x = side * W, o = side * (W + WALL);
  return g('',
    p('f-threshold', face([x, 0, 0], [o, 0, 0], [o, 0, 86], [x, 0, 86])), p('f-jamb', face([x, 0, 86], [o, 0, 86], [o, 168, 86], [x, 168, 86])), p('f-jamb2', face([x, 168, 0], [o, 168, 0], [o, 168, 86], [x, 168, 86])),
    p('f-rside', face([x, 168, 0], [x, 168, 86], [x, 0, 86], [x, 0, DEPTH], [x, CEIL, DEPTH], [x, CEIL, 0])),
    p('f-jamb', face([x, 168, 0], [x, 168, 86], [x, 0, 86], [x, 0, 91], [x, 173, 91], [x, 173, 0])));
}

/** Türblatt an der hinteren Laibung; schwingt in den Nachbarraum. */
function door(side, id) {
  const parts = { back: p('f-door3', ''), edge: p('f-door4', ''), face: p('f-door1', ''), panel: p('f-door2', ''), frame: p('f-door2', ''), glass: p('', '', { fill: `url(#${id}-doorglass)` }), shine: p('f-shine', ''), kick: p('f-brass2', ''), handle: p('s-brass w4', '') };
  // Verbotsscheibe auf der Schnittkante: nur solange die Tür ganz zu ist
  const shut = g('', dot('f-white', 0, 0, 9.5), dot('f-valve', 0, 0, 8.2), box('f-white', -5.2, -1.6, 10.4, 3.2, 1));
  shut.setAttribute('transform', `translate(${side * (W + WALL / 2)} 240)`);
  const el = svg('g', { class: 'wf-door wf-door-' + (side < 0 ? 'left' : 'right') }, Object.values(parts), shut);
  const hx = side * W, hz = 85, L = 85, H = 168, T = WALL;
  let last = null;
  return {
    el,
    /** @param {number} open 0 zu, 1 offen */
    set(open) {
      if (open === last) return;
      last = open;
      const a = open * 1.47, sin = Math.sin(a), cos = Math.cos(a);
      const q = (u, v, t = 0) => [hx + side * (u * sin + t * cos), v, hz - u * cos + t * sin];
      const quad = (u0, v0, u1, v1) => face(q(u0, v0), q(u1, v0), q(u1, v1), q(u0, v1));
      parts.back.setAttribute('d', face(q(0, 0, T), q(L, 0, T), q(L, H, T), q(0, H, T)));
      parts.edge.setAttribute('d', face(q(L, 0, 0), q(L, 0, T), q(L, H, T), q(L, H, 0)));
      parts.face.setAttribute('d', quad(0, 0, L, H));
      parts.panel.setAttribute('d', quad(12, 24, L - 12, 66) );
      parts.frame.setAttribute('d', quad(14, 80, L - 14, 146));
      parts.glass.setAttribute('d', quad(18, 85, L - 18, 141));
      parts.shine.setAttribute('d', face(q(24, 85), q(34, 85), q(52, 141), q(42, 141)));
      parts.kick.setAttribute('d', quad(4, 4, L - 4, 15));
      parts.handle.setAttribute('d', line3(q(L - 7, 66), q(L - 7, 84)));
      shut.setAttribute('opacity', r(clamp01(1 - open * 6) * 100) / 100);
      el.setAttribute('data-open', String(r(open * 100) / 100));
    },
  };
}

const CHAR = /[\u1100-\u11ff\u2e80-\u9fff\uac00-\ud7af\uff00-\uff60]/;
/** Kürzt für ein Schild; der ganze Text steht unter dem Bild. */
export function fit(text, room) {
  let used = 0, out = '';
  for (const c of String(text ?? '')) {
    used += CHAR.test(c) ? 1.8 : 1;
    if (used > room) return out.trimEnd() + '…';
    out += c;
  }
  return out;
}

const TICKS = { done: 'M-3.6.2-1 2.8 3.8-3', failed: 'M-3-3 3 3M3-3-3 3', notice: 'M0-3.6V.8M0 3.4v.01', active: 'M-2.5 0h.01M0 0h.01M2.5 0h.01', open: '' };

function board() {
  const rows = g('');
  const el = g('', box('f-wood3', -148, 142, 106, 96, 3), box('f-board', -144, 146, 98, 88, 1.5), rows, box('f-wood1', -126, 236, 62, 4, 1.5), box('f-paper', -118, 234.5, 10, 2, 1), box('f-bloom1', -104, 234.5, 7, 2, 1));
  let known = [];
  return {
    el,
    set(steps) {
      const list = steps.slice(0, 6), gap = list.length > 5 ? 13.6 : 15.6;
      if (list.length !== known.length) {
        rows.replaceChildren();
        known = list.map((_, i) => {
          const y = r(190 + (i - (list.length - 1) / 2) * gap), tick = p('wf-tick', '', { pathLength: 1 });
          const label = svg('text', { class: 'wf-chalk wf-words', x: -124, y: y + 3.2 });
          const row = svg('g', { class: 'wf-row' }, box('s-chalk w1', -139, y - 5, 10, 10, 2), svg('g', { transform: `translate(-134 ${y})` }, tick), label, p('s-chalk w2 wf-scribble', `M-122 ${y}h${46 + (i * 17) % 22}`));
          rows.append(row);
          return { row, tick, label };
        });
      }
      list.forEach((s, i) => {
        const kind = TICKS[s.state] == null ? 'open' : s.state, { row, tick, label } = known[i];
        row.setAttribute('class', 'wf-row is-' + kind);
        if (TICKS[kind]) tick.setAttribute('d', TICKS[kind]);
        label.textContent = fit(s.label, 16);
      });
    },
  };
}

function desk2() { // Pult mit Namensschild, Haken und Lieferschein
  const name = svg('text', { class: 'wf-name wf-words', x: 96, y: 163.5, 'text-anchor': 'middle' });
  const plate = g('wf-plate', p('s-brass w1', 'M64 140v8M128 140v8'), box('f-wood3', 44, 147, 104, 25, 3), box('f-paper', 47, 150, 98, 19, 1.5), name, p('s-ink2 w2 wf-scribble', 'M62 157h68M74 163h44'));
  const slip = svg('g', { class: 'wf-slip' }, g('wf-swing', p('f-paper', 'M-14 3h28v35l-3.5-2.5-3.5 2.5-3.5-2.5-3.5 2.5-3.5-2.5-3.5 2.5-3.5-2.5-3.5 2.5Z'), p('s-ink2 w1', 'M-9 11h12M-9 16h18M-9 21h15'), p('s-good w2', 'M-1 28l3 3 6-7'), dot('f-iron', 0, 5, 1)));
  return {
    el: g('', plate, p('s-brass w2', 'M66 182v5q0 4 4 3'), dot('f-brass', 66, 182, 2.5), svg('g', { transform: 'translate(68 186)' }, slip),
      g('', oval('f-shade', 118, 312, 28, 3), p('f-wood2', 'M101 232h34l3 79h-40Z'), p('f-wood3', 'M106 242h24l1.5 56h-27Z'), p('f-wood3', 'M96 311h44v3h-44Z'), p('f-wood1', 'M92 233h52l-6-12h-40Z'), box('f-wood3', 92, 232, 52, 4, 1), p('f-paper', 'M101 230l2-6h11l-1 6Z'), box('f-ink', 119, 226, 20, 4, 1), box('f-good', 121, 225.5, 16, 2, 1))),
    name(text) { name.textContent = fit(text, 17); plate.setAttribute('class', 'wf-plate' + (text ? ' has-name' : '')); },
    slip(v) { slip.setAttribute('opacity', r(v * 100) / 100); slip.setAttribute('transform', `translate(0 ${r((1 - v) * -10)})`); },
  };
}

const table = () => g('', oval('f-shade', 0, Y(0, 40), 46, 5), ...[[-34, 58], [34, 58], [-34, 20], [34, 20]].map(([x, z]) => p('f-wood3', face([x - 3, 0, z], [x + 3, 0, z], [x + 4, 58, z], [x - 4, 58, z]))),
  p('f-wood2', face([-32, 16, 20], [32, 16, 20], [32, 16, 58], [-32, 16, 58])), box('f-wood3', X(-32, 20), Y(16, 20), X(64, 20), 3), p('f-wood1', face([-41, 62, 14], [41, 62, 14], [41, 62, 66], [-41, 62, 66])), box('f-wood2', X(-41, 14), Y(62, 14), X(82, 14), 7, 1.5), box('f-brass', -4, Y(62, 14) + 3, 8, 1.8, 0.9));

// ---------- Paket ----------

const HALF = 31, TALL = 42, NEAR = 24, FAR = 58;

function parcel(id) {
  const side = p('f-kraft3', ''), top = p('f-kraft1', ''), topTape = p('f-tape', ''), inner = p('f-kraft4', ''), papers = g('', box('f-paper', -20, 0, 17, 24, 1), box('f-paper2', -6, -4, 16, 26, 1), box('f-paper', 6, 1, 15, 22, 1)), flaps = p('f-kraft2', ''), level = box('f-kraft2', -HALF, 0, 2 * HALF, 0);
  const bandTop = p('', '', { fill: `url(#${id}-tape)` }), beam = g('wf-beam', box('', -9, -TALL - 8, 18, TALL + 10, 0, { fill: `url(#${id}-beam)` }));
  const label = g('', box('f-tape', -4, -TALL, 8, 11), box('f-paper', -26, -21, 24, 15, 1), p('s-ink2 w1', 'M-23-17h12M-23-13.5h16M-23-10h9'));
  const seal = g('wf-seal', dot('f-seal', 0, 0, 11.5), dot('s-sealink w1', 0, 0, 9), p('s-sealink w3', 'M-4.5.5-1.2 3.8 5-3.5'));
  const band = g('', box('', -HALF - 0.5, -25, 2 * HALF + 1, 10, 0, { fill: `url(#${id}-tape)` }), box('', 9, -TALL, 10, TALL, 0, { fill: `url(#${id}-tape)` }), dot('f-ink', 14, -20, 8.5), dot('f-amber', 14, -20, 7), p('s-ink w2', 'M14-24v4.5M14-16.5v.01'));
  const tag = g('', p('s-ink2 w1', 'M-8-42q-2 8 2 12'), p('f-paper', 'M-22-32l6-5h26v20h-26l-6-5Z'), dot('f-ink2', -16, -27, 1.5), p('s-accent w2', 'M4-23h-9q-4 0-4-4M4-23M-1-31h-4q-4 0-4 4M-12-28.5l3 3.5 3-3.5'));
  const front = g('', box('f-kraft0', -HALF, -TALL, 2 * HALF, TALL), level, box('s-kraft4 w1', -HALF, -TALL, 2 * HALF, TALL, 0), label, seal, tag);
  const shadow = oval('f-shade', 0, 0, 34, 4);
  const el = g('wf-parcel', shadow, side, inner, papers, flaps, top, topTape, front, bandTop, band, svg('g', { 'clip-path': `url(#${id}-front)` }, beam));
  const move = (node, x, y, k) => node.setAttribute('transform', `translate(${x} ${y}) scale(${r(k * 1000) / 1000})`);
  return {
    el,
    set(o) {
      el.setAttribute('opacity', r(o.bo * 100) / 100);
      if (o.bo <= 0) return;
      const x = o.bx, y = o.by, k = scale(NEAR), closed = clamp01((o.fill - 0.94) / 0.06), fx = X(x, NEAR), fy = Y(y, NEAR);
      const s = x > 0 ? -1 : 1, e = x + s * HALF;
      side.setAttribute('d', face([e, y, NEAR], [e, y, FAR], [e, y + TALL, FAR], [e, y + TALL, NEAR]));
      const lid = face([x - HALF, y + TALL, NEAR], [x + HALF, y + TALL, NEAR], [x + HALF, y + TALL, FAR], [x - HALF, y + TALL, FAR]);
      top.setAttribute('d', lid);
      top.setAttribute('opacity', closed);
      inner.setAttribute('d', lid);
      topTape.setAttribute('d', face([x - 4, y + TALL, NEAR], [x + 4, y + TALL, NEAR], [x + 4, y + TALL, FAR], [x - 4, y + TALL, FAR]));
      topTape.setAttribute('opacity', closed);
      const up = 12 * (1 - closed), out = 11 * (1 - closed);
      flaps.setAttribute('d', closed < 1 ? [-1, 1].map(d => face([x + d * HALF, y + TALL, NEAR], [x + d * HALF, y + TALL, FAR], [x + d * (HALF + out), y + TALL + up, FAR], [x + d * (HALF + out), y + TALL + up, NEAR])).join('') : '');
      papers.setAttribute('opacity', closed < 1 && o.fill > 0.02 ? 1 : 0);
      papers.setAttribute('transform', `translate(${X(x, 40)} ${r(Y(y + TALL, 40) + 4 - 16 * o.fill * (1 - closed))})`);
      move(front, fx, fy, k);
      level.setAttribute('height', r(TALL * o.fill));
      level.setAttribute('y', r(-TALL * o.fill));
      label.setAttribute('opacity', closed);
      seal.setAttribute('opacity', o.seal);
      seal.setAttribute('transform', 'translate(15 -21) rotate(-12)');
      tag.setAttribute('opacity', r(o.tag * 100) / 100);
      move(band, fx, fy, k);
      band.setAttribute('opacity', r(o.tape * 100) / 100);
      bandTop.setAttribute('opacity', r(o.tape * 100) / 100);
      bandTop.setAttribute('d', face([x + 9, y + TALL, NEAR], [x + 19, y + TALL, NEAR], [x + 19, y + TALL, FAR], [x + 9, y + TALL, FAR]));
      move(beam.parentNode, fx, fy, k);
      beam.parentNode.setAttribute('opacity', r(o.scan * 100) / 100);
      const under = Math.abs(x) < 40 ? TABLE : Math.abs(x) > CART_X - 40 ? CART : 0;
      shadow.setAttribute('cx', X(x, 40));
      shadow.setAttribute('cy', Y(under, 40));
      shadow.setAttribute('opacity', under ? 1 : 0.5);
    },
  };
}

/** Roter Kasten mit Schloss, senkt sich über das Paket. */
function strongbox() {
  const x = 40, lo = TABLE, hi = TABLE + 56, n = 16, f = 64;
  const el = g('', p('f-cage2', face([-x, hi, n], [x, hi, n], [x, hi, f], [-x, hi, f])), p('f-cage', face([-x, lo, n], [x, lo, n], [x, hi, n], [-x, hi, n])),
    p('s-cage w4', face([-x, lo + 1, n], [x, lo + 1, n], [x, hi, n], [-x, hi, n])), p('s-cage w2', face([-x, hi, n], [x, hi, n], [x, hi, f], [-x, hi, f])), ...[-24, -8, 8, 24].map(u => p('s-cage w2', line3([u, lo, n], [u, hi, n]))),
    at(0, Y(lo + 24, n), 1, p('s-steel1 w4', 'M-6-5v-5a6 6 0 0 1 12 0v5'), box('f-ink', -11, -6, 22, 18, 3), box('f-brass', -10, -5, 20, 16, 2.5), dot('f-ink', 0, 2, 2.4), p('s-ink w2', 'M0 2v5')));
  return { el, set(v) { el.setAttribute('opacity', r(clamp01(v * 1.5) * 100) / 100); el.setAttribute('transform', `translate(0 ${r((1 - v) * -46)})`); } };
}

/** Schild am Tisch: der Grund, gelb oder rot. */
function notice() {
  const text = svg('text', { class: 'wf-reason-text wf-words', x: 0, y: 17.5, 'text-anchor': 'middle' });
  const plate = box('wf-reason-plate', -72, 4, 144, 21, 3);
  const el = svg('g', {}, p('s-ink2 w1', 'M-30-6l-14 11M30-6l14 11'), plate, text, p('s-ink w2 wf-scribble', 'M-46 14.5h92'));
  let has = false;
  return {
    el,
    text(value) { has = !!value; text.textContent = fit(value, 25); },
    set(o) { const v = Math.max(o.tape, o.cage); el.setAttribute('opacity', has ? r(v * 100) / 100 : 0); el.setAttribute('transform', `translate(0 ${r(Y(50, 12) + 8 + (1 - v) * 8)})`); el.setAttribute('class', o.cage > o.tape ? 'is-red' : 'is-amber'); },
  };
}

function stampTool() {
  const shape = (cls) => g(cls, box('f-stamp2', -10, -5, 20, 6, 1.5), p('f-stamp', 'M-6-5q2-6 1-10h10q-1 4 1 10Z'), dot('f-stamp', 0, -20, 7), dot('f-shine', -2, -22, 2));
  const el = svg('g', {}, shape('')), parked = svg('g', { transform: 'translate(129 226) scale(0.8)' }, shape('wf-tool')); // liegt auf dem Pult, hinter den Personen
  return {
    el, parked,
    set(v) {
      el.setAttribute('opacity', v > 0 ? 1 : 0);
      parked.setAttribute('opacity', v > 0 ? 0 : 1);
      // Bogen vom Pult über das Paket bis auf dessen Vorderseite
      const a = [129, 226], b = [70, 90], c = [14.5, Y(TABLE + 21, NEAR) + 5], u = 1 - v;
      const x = u * u * a[0] + 2 * u * v * b[0] + v * v * c[0], y = u * u * a[1] + 2 * u * v * b[1] + v * v * c[1];
      el.setAttribute('transform', `translate(${r(x)} ${r(y)}) scale(${r((0.8 + Math.sin(Math.PI * v) * 0.7 + v * 0.35) * 100) / 100})`);
    },
  };
}

// ---------- Personen ----------

function person(kind) {
  const legs = [p('s-leg2 w10', ''), p('s-leg w10', '')], shoes = [p('f-shoe', ''), p('f-shoe', '')], arms = [p('s-arm2 w8', ''), p('s-arm w8', '')], hands = [dot('f-skin2', 0, 0, 4.5), dot('f-skin', 0, 0, 4.5)];
  const head = kind === 'office'
    ? [dot('f-hair', -13, -120, 7), dot('f-skin', 1, -113, 13.5), p('f-hair', 'M-13-110c-3-14 5-22 15-21 8 0 12 5 12 10-8 1-14-2-17-5-1 7-5 10-7 16Z'), p('s-ink w1', 'M3-113a3.5 3.5 0 1 0 7 0 3.5 3.5 0 1 0-7 0')]
    : [dot('f-skin', 1, -113, 13.5), p('f-beard', 'M-9-112c0 14 8 17 14 15 6-1 9-5 9-11-5 3-10 2-14 1-3 0-5-2-9-5Z'), p('f-mark', 'M-14-117c0-12 7-17 15-17s14 6 14 16Z'), box('f-mark2', -15, -119, 34, 4, 2), p('s-shine w2', 'M-7-128q4-4 9-3')];
  const body = kind === 'office'
    ? [p('f-coat1', 'M-13-96q14-8 26 0c3 14 3 28 2 44h-30c-1-16-1-30 2-44Z'), p('f-paper', 'M1-100h9l1 10-5 6Z'), p('s-coat3 w1', 'M7-84v31M-10-62h8')]
    : [p('f-shirt', 'M-13-96q14-8 26 0c3 14 3 28 2 44h-30c-1-16-1-30 2-44Z'), p('f-overall', 'M-15-52c-1-10-1-18 0-26h30c1 8 1 16 0 26Z'), p('s-overall w4', 'M-8-78v-19M9-78v-19'), box('s-overall2 w1', -2, -74, 12, 10, 2), dot('f-brass', -8, -77, 1.6), dot('f-brass', 9, -77, 1.6)];
  const turn = g('', ...body, p('f-skin2', 'M-4-102h9v7q-4 4-9 0Z'), g('', ...head, dot('f-ink', 7, -113, 1.5), p('s-ink w1', 'M6-105.5q3 2 6 0'), dot('f-cheek', 3, -108, 2.5)));
  const shadow = oval('f-shade', 0, 0, 22, 4);
  const back = g('', shadow, arms[0], hands[0], legs[0], shoes[0], legs[1], shoes[1], turn), frontArm = g('', arms[1], hands[1]);
  const root = [back, frontArm].map(n => svg('g', { class: 'wf-person wf-' + kind }, n));
  return {
    back: root[0], front: root[1],
    set(x, f, a, gait, bx, by) {
      const k = r(scale(40) * 1000) / 1000, dir = f < 0 ? -1 : 1;
      for (const n of root) n.setAttribute('transform', `translate(${X(x, 40)} ${Y(0, 40)}) scale(${k})`);
      turn.setAttribute('transform', `scale(${r(dir * (0.45 + 0.55 * Math.abs(f)) * 100) / 100} 1) translate(0 ${r(-Math.abs(Math.sin(x / 17)) * 2 * gait)})`);
      [0, Math.PI].forEach((phase, i) => {
        const t = x / 17 * dir + phase, hip = (i ? 4 : -4) * Math.abs(f), foot = (i ? 5 : -5) * (1 - gait) + Math.sin(t) * 17 * gait * dir, lift = Math.max(0, Math.cos(t)) * 7 * gait;
        const knee = [(hip + foot) / 2 + dir * (2 + lift), -28 - lift / 2];
        legs[i].setAttribute('d', `M${r(hip)}-54Q${r(knee[0])} ${r(knee[1])} ${r(foot)} ${r(-5 - lift)}`);
        shoes[i].setAttribute('d', `M${r(foot - 5 * dir)} ${r(-lift)}q0-8 ${5 * dir}-8 ${9 * dir} 2 ${10 * dir} 8Z`);
      });
      [0, 1].forEach(i => {
        const shoulder = [(i ? -2 : 3) * dir, -89], swing = Math.sin(x / 17 + (i ? 0 : Math.PI)) * 12 * gait;
        const hang = [shoulder[0] + dir * 3 + swing, -50], hold = [bx - x - dir * (HALF - (i ? 9 : 2)), -by - (i ? 9 : 5)];
        const hand = hang.map((v, n) => v + (hold[n] - v) * a), elbow = [(shoulder[0] + hand[0]) / 2 - dir * (5 - a), (shoulder[1] + hand[1]) / 2 + 5 + a * 5];
        arms[i].setAttribute('d', `M${r(shoulder[0])} ${shoulder[1]}Q${r(elbow[0])} ${r(elbow[1])} ${r(hand[0])} ${r(hand[1])}`);
        hands[i].setAttribute('cx', r(hand[0]));
        hands[i].setAttribute('cy', r(hand[1]));
      });
    },
  };
}

// ---------- Schnittflächen ----------

function cut(id) {
  const brick = { fill: `url(#${id}-brick)` }, ridge = [-402, 6];
  const tiles = (dir) => range(21).map(i => { const t = (i + 0.4) / 20.5; return oval(i % 2 ? 'f-roof1' : 'f-roof2', r(ridge[0] + dir * t * 232), r(ridge[1] + t * 102 - 3), 7.5, 4.2, { transform: `rotate(${dir * 23.7} ${r(ridge[0] + dir * t * 232)} ${r(ridge[1] + t * 102 - 3)})` }); });
  const teeth = range(4).map(i => HL - 2 + i * 142.5);
  return [
    // Dachboden
    p('', 'M-402 12-606 103H-198Z', { fill: `url(#${id}-attic)` }), ...[-540, -471, -333, -264].map(x => p('s-beam w4', `M${x} 103V${r(12 + Math.abs(x + 402) * 0.446)}`)), p('s-beam w4', 'M-478 52H-326'),
    dot('f-white', -402, 70, 15), dot('', -402, 70, 12, { fill: `url(#${id}-pane)` }), p('s-white w2', 'M-402 58v24M-414 70h24'),
    box('f-kraft2', -458, 84, 26, 19, 1), p('s-kraft4 w1', 'M-445 84v19'), box('f-kraft1', -452, 71, 18, 13, 1), p('f-wood3', 'M-378 103V88q0-5 5-5h28q5 0 5 5v15Z'), p('s-brass w2', 'M-378 92h38M-359 90v5'), p('s-wood1 w2', 'M-300 103l10-34'), p('f-brass', 'M-304 103l4-12 6 2-2 10Z'),
    at(-512, 103, 1, dot('f-book3', 0, -7, 7), p('s-paper w1', 'M-6-9q6 4 12 0M-3-1q3-6 0-12')),
    // Kamin
    box('', -520, 6, 26, 56, 0, brick), box('f-cutline', -523, 2, 32, 6, 1), g('wf-smoke', dot('f-smoke', -506, -8, 6), dot('f-smoke', -501, -20, 8), dot('f-smoke', -494, -34, 10)),
    // Dachhaut
    p('f-wood2', 'M-402 4-634 107v9L-402 13-197 104 -190 98Z'), ...tiles(-1), ...tiles(1), box('f-roof2', -410, -1, 16, 8, 4), p('s-copper w4', 'M-638 113q-4 6 3 6'),
    // Decken
    box('f-wood2', -614, 103, 424, 12), ...range(18).map(i => box('f-wood3', -606 + i * 24, 105, 8, 8, 1)),
    box('f-concrete', -190, 103, 380, 12), p('f-grass', 'M-196 104c20-5 50-6 80-4s60-3 116-2 80 3 116 1 60 1 80 5Z'), ...[-164, -128, -92, 88, 120, 158].map((x, i) => g('', p('s-grass w1', `M${x} 101q-1-5-4-8M${x} 101q1-6 3-9`), i % 2 ? dot('f-bloom2', x + 3, 91, 1.8) : null)),
    p('f-white', 'M-60 103v-7h120v7Z'), p('', 'M-54 96q54-22 108 0Z', { fill: `url(#${id}-pane)` }), p('s-white w2', 'M-54 96q54-22 108 0M0 85v11'),
    at(134, 101, 1, p('f-bird', 'M-7-3c0-5 5-6 8-5 1-3 5-4 7-2l3 1-3 2c0 5-4 8-9 7l-7 2Z'), dot('f-ink', 6, -9, 0.7)),
    // Sheddach
    p('s-cutline w8', 'M' + teeth.map(x => `${x + 4} 52L${x + 138} 105`).join('M')), p('s-steel1 w2', 'M' + teeth.map(x => `${x + 4} 48L${x + 140} 101`).join('M')),
    ...teeth.map(x => g('', box('f-steel3', x - 3, 48, 8, 68, 1), box('', x - 1.5, 54, 5, 50, 0, { fill: `url(#${id}-pane)` }), p('s-steel3 w1', `M${x - 1.5} 71h5M${x - 1.5} 87h5`))),
    // Wände, Stürze, Bodenplatte
    ...[[-614, 103, 227], [760, 103, 227]].map(([x, y, hh]) => g('', box('', x, y, WALL, hh, 0, brick), box('s-cutline w1', x, y, WALL, hh))),
    ...[-W - WALL, W].map(x => g('', box('', x, 103, WALL, r(Y(168, 0) - 103), 0, brick), box('s-cutline w1', x, 103, WALL, r(Y(168, 0) - 103)), box('f-concrete', x - 1, Y(168, 0) - 7, WALL + 2, 7, 1))),
    box('f-concrete', -620, 330, 1398, 13), box('f-concrete2', -620, 340, 1398, 3), ...[-620, -206, 186, 754].map(x => box('f-concrete', x, 342, 24, 16, 1)), ...range(46).map(i => dot('f-stone', -610 + i * 30 + (i % 3) * 7, 334 + (i * 5) % 6, 1 + (i % 2) * 0.6)),
  ];
}

const lantern = (side) => {
  const glow = dot('f-go', side * (W + 6), 136, 13, { opacity: 0 }), on = dot('f-go2', side * (W + 6), 136, 4.2, { opacity: 0 });
  return { el: g('', glow, dot('f-ink', side * (W + 6), 136, 6), dot('f-stop', side * (W + 6), 136, 4.2), on), set(v) { on.setAttribute('opacity', v > 0 ? 1 : 0); glow.setAttribute('opacity', v > 0 ? 0.35 : 0); } };
};

// ---------- Verläufe ----------

function defs(id) {
  const linear = (name, stops, more) => svg('linearGradient', { id: id + '-' + name, x1: 0, y1: 0, x2: 0, y2: 1, ...more }, stops.map(([offset, cls]) => svg('stop', { offset, class: 'g-' + cls })));
  const radial = (name, stops, more) => svg('radialGradient', { id: id + '-' + name, ...more }, stops.map(([offset, cls]) => svg('stop', { offset, class: 'g-' + cls })));
  const user = { gradientUnits: 'userSpaceOnUse' };
  return svg('defs', {},
    linear('sky', [[0, 'sky1'], [1, 'sky2']], { ...user, y1: -60, y2: 300 }), radial('sun', [[0, 'glow'], [1, 'glow0']]), linear('soil', [[0, 'soil1'], [1, 'soil3']], { ...user, y1: 330, y2: 400 }),
    linear('owall', [[0, 'owall1'], [1, 'owall3']]), linear('hwall', [[0, 'hwall1'], [1, 'hwall3']]), linear('rwall', [[0, 'rwall1'], [1, 'rwall3']]), linear('pane', [[0, 'pane1'], [1, 'pane2']]), linear('doorglass', [[0, 'pane1'], [1, 'pane2']]),
    linear('attic', [[0, 'attic1'], [1, 'attic2']]), linear('attic2', [[0, 'hattic1'], [1, 'hwall1']]), linear('boiler', [[0, 'boiler1'], [0.35, 'boiler2'], [1, 'boiler3']], { x2: 1, y2: 0 }),
    linear('cone', [[0, 'warm'], [1, 'warm0']]), linear('desklight', [[0, 'warm'], [1, 'warm0']]), linear('conewarm', [[0, 'warm'], [1, 'warm1']]), linear('coneamber', [[0, 'amber'], [1, 'amber1']]), linear('conered', [[0, 'red'], [1, 'red1']]), linear('conescan', [[0, 'scan'], [1, 'scan1']]),
    linear('beam', [[0, 'scan0'], [0.5, 'scan'], [1, 'scan0']], { x2: 1, y2: 0 }), radial('dim', [[0, 'dim0'], [0.55, 'dim1'], [1, 'dim2']], { r: 0.75 }), radial('pool', [[0, 'warm'], [1, 'warm0']]),
    svg('pattern', { id: id + '-brick', width: 12, height: 10, patternUnits: 'userSpaceOnUse', y: 3, x: 2 }, box('f-mortar', 0, 0, 12, 10), box('f-brick', 0, 0.6, 12, 4), box('f-brick2', 0, 5.6, 5.5, 4), box('f-brick', 6.5, 5.6, 5.5, 4)),
    svg('pattern', { id: id + '-tape', width: 10, height: 10, patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(45)' }, box('f-amber', 0, 0, 10, 10), box('f-ink', 0, 0, 4.5, 10)),
    svg('clipPath', { id: id + '-win' }, box('', -394, 158, 82, 66)), svg('clipPath', { id: id + '-front' }, box('', -HALF, -TALL, 2 * HALF, TALL)));
}

// ---------- Bewegung ----------

const still = () => typeof matchMedia === 'function' && matchMedia('(prefers-reduced-motion: reduce)').matches;

/** Führt eine Zeichnung durch die Zustände. paint(pose) zeichnet eine Haltung. */
function animate(el, paint, o) {
  let pose = poseOf(o.state, o.direction, o.progress), direction = o.direction, steps = null, start = 0, frame = 0;
  const show = (q) => { pose = q; paint(q); };
  const tick = () => {
    frame = 0;
    if (!steps) return;
    const now = performance.now() - start;
    show(poseAt(steps, now));
    if (now >= duration(steps) || !el.isConnected) { show(poseAt(steps, Infinity)); steps = null; } else frame = requestAnimationFrame(tick);
  };
  show(pose);
  return (next) => {
    const goal = poseOf(next.state, next.direction, next.progress);
    // Bei anderer Richtung ist, was unterwegs war, eine andere Sendung.
    const from = { ...REST, ...(steps ? poseAt(steps, performance.now() - start) : pose) };
    if (next.direction !== direction && !(from.holder === 0 && Math.abs(from.bx) < 1 && !goal.holder)) from.bo = Math.min(from.bo, 0.999);
    direction = next.direction;
    delete from.og;
    delete from.hg;
    steps = plan(from, goal, next.direction);
    if (still() || !el.isConnected || !steps.length) { steps = null; show(goal); return; }
    start = performance.now();
    if (!frame) frame = requestAnimationFrame(tick);
  };
}

const known = (o) => ({ ...o, state: SCENE_STATES.includes(o.state) ? o.state : 'draft', direction: o.direction === 'toOffice' ? 'toOffice' : 'toPlant', progress: clamp01(o.progress), steps: o.steps || [], labels: o.labels || {} });

/**
 * Die große Szene. Alle Texte kommen fertig übersetzt herein.
 * @param {object} o
 * @param {'draft'|'checking'|'awaitingApproval'|'available'|'collected'|'held'|'rejected'|'declined'|'recalled'|'expired'} o.state
 * @param {'toPlant'|'toOffice'} [o.direction]
 * @param {number} [o.progress] 0 bis 1, Hochladen
 * @param {Array<{label: string, state: 'open'|'active'|'done'|'notice'|'failed', text?: string}>} [o.steps] Schritte der Prüfung, höchstens sechs auf der Tafel; text sagt den Stand in Worten
 * @param {{sentence?: string, picture?: string, office?: string, room?: string, plant?: string, name?: string, reason?: string}} [o.labels]
 *   sentence: der Satz darunter; picture: Beschreibung für Vorleseprogramme; office, room, plant: Namen der drei Räume; name: wer am Pult entscheidet; reason: Grund bei „angehalten“ und „abgelehnt“
 * @returns {HTMLElement & {update: (next: object) => void}} update() nimmt nur, was sich geändert hat
 */
export function windfangScene(o) {
  let now = known(o);
  const id = uniqueId('wf');
  const left = door(-1, id), right = door(1, id), lampL = lantern(-1), lampR = lantern(1), list = board(), pult = desk2(), pack = parcel(id), jail = strongbox(), sign = notice(), tool = stampTool(), clerk = person('office'), worker = person('hall');
  const cone = (name) => p('', 'M-13 160-60 268H60L13 160Z', { fill: `url(#${id}-cone${name})`, opacity: 0 });
  const lights = { warm: cone('warm'), amber: cone('amber'), red: cone('red') };
  const scan = g('wf-ray', p('', 'M-2 160-9 262H9L2 160Z', { fill: `url(#${id}-conescan)` }));
  const scanBox = g('', scan), bulb = { amber: oval('f-amber', 0, 161, 13, 3), red: oval('f-cagelight', 0, 161, 13, 3), scan: oval('f-scan', 0, 161, 13, 3) };
  const ghost = p('s-ghost w2', face([-HALF, TABLE, NEAR], [HALF, TABLE, NEAR], [HALF, TABLE + TALL, NEAR], [-HALF, TABLE + TALL, NEAR]) + face([-HALF, TABLE + TALL, NEAR], [HALF, TABLE + TALL, NEAR], [HALF, TABLE + TALL, FAR], [-HALF, TABLE + TALL, FAR]));
  const places = [[-300, 'office'], [0, 'room'], [300, 'plant']].map(([x, key]) => ({ key, el: svg('text', { class: 'wf-place', x, y: 377, 'text-anchor': 'middle' }) }));
  const dim = (x, w) => box('', x, 115, w, 215, 0, { fill: `url(#${id}-dim)` });

  const drawing = svg('svg', { class: 'wf-svg', viewBox: '-410 -6 820 396', preserveAspectRatio: 'xMidYMid meet', focusable: 'false' }, defs(id),
    outdoors(id), soil(id), office(id), hall(id), dim(OL, OR - OL), dim(HL, HR - HL), g('wf-pools', oval('', -372, 236, 90, 70, { fill: `url(#${id}-pool)` }), oval('', 330, 290, 90, 30, { fill: `url(#${id}-pool)` }), oval('', 480, 290, 90, 30, { fill: `url(#${id}-pool)` })),
    vestibule(id), dim(-X(W, 0), 2 * W), list.el, pult.el, tool.parked, sideWall(-1), sideWall(1), left.el, right.el,
    p('s-ink w1', `M0 ${Y(CEIL, 40)}V142`), lights.warm, lights.amber, lights.red, table(), clerk.back, worker.back, ghost, pack.el, scanBox, jail.el, clerk.front, worker.front, sign.el, tool.el,
    p('f-lamp', 'M-6 141h12l14 20h-40Z'), p('f-shine', 'M-4 143h3l-7 16h-5Z'), oval('f-bulb', 0, 161, 13, 3), bulb.amber, bulb.red, bulb.scan,
    cut(id), lampL.el, lampR.el, places.map(x => x.el));

  const whoText = h('span');
  const sentence = h('p', { class: 'wf-sentence' }), reason = h('p', { class: 'wf-reason' }), name = h('p', { class: 'wf-who' }, svg('svg', { viewBox: '-12 -30 24 32', 'aria-hidden': 'true', focusable: 'false' }, p('', 'M-10-5h20v5h-20ZM-5-7q2-5 0-8h10q-2 3 0 8Z'), dot('', 0, -20, 7)), whoText), steps = h('ol', { class: 'wf-steps' }), live = h('span', { class: 'sr-only', role: 'status' });
  const el = h('figure', { class: 'wf-scene' }, h('div', { class: 'wf-picture' }, drawing), h('figcaption', { class: 'wf-caption' }, sentence, reason, name, steps, live));

  const paint = (q) => {
    const open = doorsOf(q), light = (node, v) => node.setAttribute('opacity', r(v * 100) / 100);
    left.set(open.left); right.set(open.right); lampL.set(open.left); lampR.set(open.right);
    clerk.set(q.ox, q.of, q.oa, q.og || 0, q.bx, q.by); worker.set(q.hx, q.hf, q.ha, q.hg || 0, q.bx, q.by);
    pack.set(q); jail.set(q.cage); sign.set(q); tool.set(q.tool); pult.slip(q.slip);
    light(lights.warm, q.warm); light(lights.amber, q.amber); light(lights.red, q.red); light(ghost, q.ghost);
    light(scanBox, q.scan); light(bulb.amber, q.amber); light(bulb.red, q.red); light(bulb.scan, q.scan);
    drawing.classList.toggle('is-scanning', q.scan > 0);
  };
  const text = (node, value) => { node.textContent = value || ''; node.hidden = !value; };
  const words = () => {
    const l = now.labels;
    el.setAttribute('class', 'wf-scene is-' + now.state + (now.direction === 'toOffice' ? ' to-office' : ' to-plant'));
    text(sentence, l.sentence); text(reason, l.reason); whoText.textContent = l.name || ''; name.hidden = !l.name;
    if (l.picture) { drawing.setAttribute('role', 'img'); drawing.setAttribute('aria-label', l.picture); drawing.removeAttribute('aria-hidden'); } else { drawing.setAttribute('aria-hidden', 'true'); drawing.removeAttribute('role'); drawing.removeAttribute('aria-label'); }
    for (const x of places) x.el.textContent = fit(l[x.key], 18);
    pult.name(l.name); sign.text(l.reason); list.set(now.steps);
    steps.hidden = !now.steps.length;
    steps.replaceChildren(...now.steps.map(s => h('li', { class: 'is-' + (TICKS[s.state] == null ? 'open' : s.state) }, svg('svg', { viewBox: '-6 -6 12 12', 'aria-hidden': 'true', focusable: 'false' }, svg('circle', { r: 5.5 }), svg('path', { d: TICKS[s.state] || 'M0 0' })), h('span', {}, s.label), s.text ? h('span', { class: 'sr-only' }, ' – ' + s.text) : null)));
  };
  words();
  const move = animate(el, paint, now);

  el.update = (next) => {
    const before = now;
    now = known({ ...now, ...next, labels: { ...now.labels, ...next.labels } });
    words();
    if (before.state !== now.state) live.textContent = now.labels.sentence || '';
    if (before.state !== now.state || before.direction !== now.direction || before.progress !== now.progress) move(now);
  };
  return /** @type {any} */ (el);
}

/**
 * Der kleine Streifen für Listen: Tür, Paket, Tür.
 * @param {{state: string, direction?: string, progress?: number, label?: string}} o label: Text für Vorleseprogramme; ohne ihn ist der Streifen nur Zierde, dann steht der Zustand daneben
 * @returns {SVGElement & {update: (next: object) => void}}
 */
export function windfangStrip(o) {
  let now = known(o);
  const id = uniqueId('wfs');
  const leaf = (side) => { const edge = p('f-door3', ''), body = p('f-door1', ''), knob = dot('f-brass', 0, 0, 1); return { el: g('', edge, body, knob), set(v) { const x = 56 + side * 24, w = 2.4 + v * 9, slant = v * 2; body.setAttribute('d', `M${x} 9L${r(x + side * w)} ${r(9 + slant)}V${r(28 - slant)}L${x} 28Z`); edge.setAttribute('d', `M${x - side} 9h${side * 2.4}v19h${side * -2.4}Z`); knob.setAttribute('cx', r(x + side * (w - 1.6))); knob.setAttribute('cy', 19); knob.setAttribute('opacity', v); } }; };
  const left = leaf(-1), right = leaf(1), cover = box('f-kraft0', -7, -11, 14, 11, 1), level = box('f-kraft2', -7, 0, 14, 0, 1), edge = box('s-kraft4 w1', -7, -11, 14, 11, 1);
  const seal = g('', dot('f-seal', 0, -5.5, 4.2), p('s-sealink w1', 'M-1.9-5.5-.5-4 2-7')), tape = g('', box('', -7, -7.5, 14, 4, 0, { fill: `url(#${id}-tape)` })), tag = p('s-accent w1', 'M3-3.5h-4q-2.5 0-2.5-2t2.5-2h3M.8-9.5l1.5 2-1.5 2');
  const cage = g('', box('f-cage', -9.5, -14, 19, 14, 1.5), box('s-cage w2', -9.5, -14, 19, 14, 1.5), p('s-ink w1', 'M-2-7v-1.8a2 2 0 0 1 4 0V-7'), box('f-ink', -4, -7.4, 8, 6.2, 1.2), box('f-brass', -3.2, -6.6, 6.4, 4.6, 0.8));
  const stamp = g('wf-strip-stamp', box('f-stamp2', 68, 25.5, 9, 2.5, 0.6), p('f-stamp', 'M70 25.5q1.4-3 .6-5h3.8q-.8 2 .6 5Z'), dot('f-stamp', 72.5, 18.8, 2.8));
  const beam = g('wf-beam', box('f-scan', -1.5, -13, 3, 13, 1)), light = p('f-lamp', 'M54 6h4l3 4h-10Z'), glow = ['warm', 'amber', 'red'].map(n => p('', 'M52 10 43 28H69L60 10Z', { fill: `url(#${id}-cone${n})`, opacity: 0 }));
  const pack = g('', cover, level, edge, seal, tag, tape), wrap = g('', pack, cage, beam), ghost = box('s-ghost w1', 49, 17, 14, 11, 1);
  const linear = (name, a, b) => svg('linearGradient', { id: `${id}-cone${name}`, x1: 0, y1: 0, x2: 0, y2: 1 }, svg('stop', { offset: 0, class: 'g-' + a }), svg('stop', { offset: 1, class: 'g-' + b }));
  const el = svg('svg', { class: 'wf-svg wf-strip', viewBox: '0 0 112 34', width: 112, height: 34, focusable: 'false' },
    svg('defs', {}, linear('warm', 'warm', 'warm1'), linear('amber', 'amber', 'amber1'), linear('red', 'red', 'red1'), svg('pattern', { id: id + '-tape', width: 4, height: 4, patternUnits: 'userSpaceOnUse', patternTransform: 'rotate(45)' }, box('f-amber', 0, 0, 4, 4), box('f-ink', 0, 0, 1.8, 4))),
    p('f-stripo', 'M32 5V28H1.5V14L14 5Z'), p('f-striph', 'M80 5V28h30.5V10L100 5v5L90 5v5Z'), p('f-stripr', 'M32 5H80V28H32Z'), box('f-pane', 6, 15, 7, 6, 1), p('s-pipe w2', 'M84 14h12v5h10'), dot('f-boiler2', 104, 23, 3.5),
    p('f-cutline', 'M31 3H81V5.5H31ZM0 28H112V30.5H0ZM31 5h2v4h-2ZM79 5h2v4h-2Z'), glow, left.el, right.el, light, stamp, ghost, wrap);
  const paint = (q) => {
    const open = doorsOf(q), op = (node, v) => node.setAttribute('opacity', r(v * 100) / 100);
    left.set(open.left); right.set(open.right);
    wrap.setAttribute('transform', `translate(${r(56 + q.bx * 0.112)} 28)`);
    op(pack, q.bo); op(seal, q.seal); op(tape, q.tape); op(tag, q.tag); op(cage, q.cage); op(beam, q.scan); op(ghost, q.ghost);
    op(glow[0], q.warm); op(glow[1], q.amber); op(glow[2], q.red);
    op(stamp, now.state === 'awaitingApproval' && !q.scan && !q.holder ? 1 : 0);
    level.setAttribute('height', r(11 * q.fill)); level.setAttribute('y', r(-11 * q.fill));
    el.classList.toggle('is-scanning', q.scan > 0);
  };
  const words = () => { if (now.label) { el.setAttribute('role', 'img'); el.setAttribute('aria-label', now.label); el.removeAttribute('aria-hidden'); } else { el.setAttribute('aria-hidden', 'true'); el.removeAttribute('role'); el.removeAttribute('aria-label'); } };
  words();
  const move = animate(el, paint, now);
  /** @type {any} */ (el).update = (next) => {
    const before = now;
    now = known({ ...now, ...next });
    words();
    if (before.state !== now.state || before.direction !== now.direction || before.progress !== now.progress) move(now);
  };
  return /** @type {any} */ (el);
}
