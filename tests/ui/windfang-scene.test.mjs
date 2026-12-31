// SPDX-License-Identifier: MIT
// Das Bild vom Windfang: Nie sind beide Türen offen – in keinem Zustand, in keinem Augenblick eines Übergangs, auch nicht,
// wenn mitten in der Bewegung der nächste Zustand kommt. Geprüft werden die Haltungen und das, was wirklich gezeichnet wird.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

// ---------- gerade so viel DOM, wie die Zeichnung braucht ----------
class Node {}
class Text extends Node { constructor(t) { super(); this.textContent = t; } }
class Element extends Node {
  constructor(tag) { super(); this.tag = tag; this.attrs = new Map(); this.children = []; this.parentNode = null; this.isConnected = true; this.own = ''; }
  get classList() { const set = () => new Set((this.attrs.get('class') || '').split(' ').filter(Boolean)); return { toggle: (c, on) => { const s = set(); if (on) s.add(c); else s.delete(c); this.attrs.set('class', [...s].join(' ')); }, contains: c => set().has(c) }; }
  setAttribute(k, v) { assert.ok(!/NaN|undefined|Infinity/.test(String(v)), `${this.tag} ${k}="${v}"`); this.attrs.set(k, String(v)); }
  getAttribute(k) { return this.attrs.has(k) ? this.attrs.get(k) : null; }
  removeAttribute(k) { this.attrs.delete(k); }
  append(...kids) { for (const c of kids) { if (c instanceof Node) c.parentNode = this; this.children.push(c); } }
  replaceChildren(...kids) { this.children = []; this.append(...kids); }
  get textContent() { return this.own + this.children.map(c => c.textContent).join(''); }
  set textContent(v) { this.children = []; this.own = String(v); }
  all(pred, out = []) { if (pred(this)) out.push(this); for (const c of this.children) if (c instanceof Element) c.all(pred, out); return out; }
  byClass(c) { return this.all(e => e.classList.contains(c)); }
}
let clock = 0, frames = [], calm = false;
Object.assign(globalThis, {
  Node, document: { createElement: t => new Element(t), createElementNS: (_, t) => new Element(t), createTextNode: t => new Text(t) },
  requestAnimationFrame: (fn) => frames.push(fn), matchMedia: () => ({ matches: calm }),
});
Object.defineProperty(globalThis, 'performance', { value: { now: () => clock }, configurable: true });

const { SCENE_STATES, SCENE_DIRECTIONS, doorsOf, duration, fit, plan, poseAt, poseOf, windfangScene, windfangStrip } = await import('../../src/Windfang/wwwroot/ui/pages/windfang-scene.js');

const STEP = 20;
const both = [...SCENE_DIRECTIONS].flatMap(d => SCENE_STATES.map(s => [s, d]));
const progressOf = (s) => (s === 'draft' ? [0, 0.4, 1] : [0]);

/** Regeln, die in jedem Augenblick gelten. */
function check(pose, where) {
  const { left, right } = doorsOf(pose);
  assert.ok(left === 0 || right === 0, where + ': beide Türen offen');
  assert.ok(left >= 0 && left <= 1 && right >= 0 && right <= 1, where + ': Tür außerhalb ihres Bereichs');
  // Wer oder was in einer Tür steht, geht durch eine ganz offene Tür.
  for (const [name, x, half, seen] of [['Büro', pose.ox, 12, true], ['Halle', pose.hx, 12, true], ['Paket', pose.bx, 28, pose.bo > 0]]) {
    if (!seen) continue;
    if (x + half > -202 && x - half < -190) assert.ok(left > 0.999, `${where}: ${name} in der geschlossenen linken Tür (${x.toFixed(0)}, ${left.toFixed(2)})`);
    if (x + half > 190 && x - half < 202) assert.ok(right > 0.999, `${where}: ${name} in der geschlossenen rechten Tür (${x.toFixed(0)}, ${right.toFixed(2)})`);
  }
  assert.ok(pose.ox < 100, where + ': die Person aus dem Büro geht nicht in die Halle');
  assert.ok(pose.hx > -100, where + ': die Person aus der Halle geht nicht ins Büro');
}

function run(from, goal, direction, where, step = STEP) {
  const steps = plan(from, goal, direction), end = duration(steps);
  let last = from;
  if (steps.length) for (let ms = 0; ms < end + step; ms += step) {
    const pose = poseAt(steps, ms);
    check(pose, `${where} nach ${ms} ms`);
    // Nichts springt, außer das Paket ist gerade unsichtbar.
    for (const [k, most] of [['door', 0.12], ['ox', 22], ['hx', 22], ...(pose.bo > 0.15 && last.bo > 0.15 ? [['bx', 22], ['by', 9]] : [])])
      assert.ok(Math.abs(pose[k] - last[k]) <= most * step / STEP, `${where} nach ${ms} ms: ${k} springt von ${last[k]} auf ${pose[k]}`);
    last = pose;
  }
  for (const k of Object.keys(goal)) assert.ok(Math.abs((steps.length ? poseAt(steps, Infinity) : from)[k] - goal[k]) < 1e-6, `${where}: endet nicht im Ziel (${k})`);
  // Der längste Weg (hereintragen, stempeln, abholen) bleibt überschaubar.
  assert.ok(end < 10000, `${where}: dauert ${end} ms`);
  return steps;
}

test('jeder Zustand zeigt die Türen aus dem Bauplan', () => {
  const doors = (s, d) => { const o = doorsOf(poseOf(s, d, 0.5)); return (o.left ? 'offen' : 'zu') + '/' + (o.right ? 'offen' : 'zu'); };
  for (const [s, d] of both) {
    const open = s === 'draft' ? 0 : s === 'available' ? 1 : -1, want = ['zu', 'zu'];
    if (open >= 0) want[d === 'toPlant' ? open : 1 - open] = 'offen';
    assert.equal(doors(s, d), want.join('/'), s + ' ' + d);
    for (const p of progressOf(s)) check(poseOf(s, d, p), s + ' ' + d);
  }
  assert.ok(poseOf('collected', 'toPlant').bx > 202 && poseOf('collected', 'toOffice').bx < -202, 'Abgeholtes steht auf der anderen Seite');
  assert.ok(poseOf('held').tape && poseOf('rejected').cage && poseOf('declined').cage && poseOf('available').seal && poseOf('collected').slip);
});

test('kein Übergang öffnet beide Türen oder geht durch eine geschlossene', () => {
  for (const [a, da] of both) for (const pa of progressOf(a)) for (const [b, db] of both) for (const pb of progressOf(b))
    run(poseOf(a, da, pa), poseOf(b, db, pb), db, `${a} ${da} ${pa} → ${b} ${db} ${pb}`);
});

test('auch nicht, wenn mitten in der Bewegung der nächste Zustand kommt', () => {
  for (const d of SCENE_DIRECTIONS) for (const a of SCENE_STATES) for (const b of SCENE_STATES) {
    if (a === b || (a === 'rejected' && b === 'declined') || (a === 'declined' && b === 'rejected')) continue; // hier bewegt sich nichts
    const first = plan(poseOf(a, d, 0.5), poseOf(b, d, 0.5), d), end = duration(first);
    for (let i = 1; i < 12; i++) for (const c of SCENE_STATES) {
      const { og, hg, ...middle } = poseAt(first, (end * i) / 12);
      assert.ok(og >= 0 && hg >= 0);
      run(middle, poseOf(c, d, 1), d, `${a} → ${b} (${i}/12) → ${c} ${d}`, 60);
    }
  }
});

/** Lässt die Bilder laufen und ruft each() nach jedem. */
function play(each) {
  for (let i = 0; frames.length && i < 2000; i++) { clock += STEP; const now = frames; frames = []; now.forEach(fn => fn(clock)); each?.(); }
  assert.equal(frames.length, 0, 'kommt zur Ruhe');
}

test('gezeichnet: Die Szene läuft durch alle Zustände, und nie stehen beide Türblätter offen', () => {
  const steps = [{ label: 'Name', state: 'done' }, { label: 'Virenscanner', state: 'active' }];
  for (const direction of SCENE_DIRECTIONS) {
    const el = windfangScene({ state: 'draft', direction, steps, labels: { sentence: 'Satz', picture: 'Bild' } });
    const leaf = (side) => Number(el.byClass('wf-door-' + side)[0].getAttribute('data-open'));
    const seen = new Set();
    const look = () => { const now = [leaf('left'), leaf('right')]; assert.ok(now[0] === 0 || now[1] === 0, 'beide Türblätter offen: ' + now); now.forEach((v, i) => v === 1 && seen.add(i)); };
    look();
    for (const state of ['draft', 'checking', 'held', 'checking', 'awaitingApproval', 'available', 'collected', 'draft', 'rejected', 'expired', 'recalled', 'declined', 'available']) {
      el.update({ state, progress: 1, labels: { sentence: state } });
      play(look);
      assert.ok(el.classList.contains('is-' + state));
    }
    assert.equal(seen.size, 2, 'jede Tür war einmal offen');
  }
});

test('Streifen: dieselben Regeln, Text nur auf Wunsch', () => {
  const el = windfangStrip({ state: 'draft', progress: 0.5 });
  assert.equal(el.getAttribute('aria-hidden'), 'true');
  el.update({ state: 'available', label: 'Bereit' });
  play();
  assert.equal(el.getAttribute('aria-label'), 'Bereit');
  assert.equal(el.getAttribute('aria-hidden'), null);
});

test('weniger Bewegung: Das Bild springt sofort in den neuen Zustand', () => {
  calm = true;
  const el = windfangScene({ state: 'draft', labels: {} });
  el.update({ state: 'available' });
  calm = false;
  assert.equal(frames.length, 0);
  assert.equal(el.byClass('wf-door-right')[0].getAttribute('data-open'), '1');
});

test('Vorleseprogramme: Beschreibung am Bild, Satz und Schritte als Text, Neues wird nur beim Zustandswechsel gemeldet', () => {
  const el = windfangScene({ state: 'checking', steps: [{ label: 'Dateiname', state: 'done', text: 'erledigt' }], labels: { sentence: 'Wird geprüft.', picture: 'Beide Türen sind zu.', office: 'Büro' } });
  const drawing = el.byClass('wf-svg')[0], live = el.all(e => e.getAttribute('role') === 'status')[0];
  assert.equal(drawing.getAttribute('role'), 'img');
  assert.equal(drawing.getAttribute('aria-label'), 'Beide Türen sind zu.');
  assert.match(el.byClass('wf-steps')[0].textContent, /Dateiname – erledigt/);
  assert.equal(live.textContent, '');
  el.update({ labels: { sentence: 'Wird noch geprüft.' } });
  assert.equal(live.textContent, '');
  assert.equal(el.byClass('wf-sentence')[0].textContent, 'Wird noch geprüft.');
  assert.equal(drawing.getAttribute('aria-label'), 'Beide Türen sind zu.', 'update nimmt nur, was sich ändert');
  el.update({ state: 'awaitingApproval', labels: { sentence: 'Wartet.' } });
  assert.equal(live.textContent, 'Wartet.');
  play();
});

test('Schilder: zu lange Texte werden gekürzt, chinesische Zeichen zählen doppelt', () => {
  assert.equal(fit('Schicht Halle 2', 17), 'Schicht Halle 2');
  assert.equal(fit('Sicherheitsbeauftragte Halle 2', 17), 'Sicherheitsbeauft…');
  assert.equal(fit('二号车间的值班人员负责审批', 17), '二号车间的值班人员…');
  assert.equal(fit(null, 5), '');
});

test('Farben: Jede Klasse der Zeichnung ist in windfang.css beschrieben, jede Variable gesetzt', () => {
  const ui = join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'src', 'Windfang', 'wwwroot', 'ui');
  const css = readFileSync(join(ui, 'windfang.css'), 'utf8'), used = new Set();
  for (const el of [windfangScene({ state: 'held', labels: { reason: 'x', name: 'y' }, steps: [{ label: 'a', state: 'open' }] }), windfangStrip({ state: 'held' })])
    for (const e of el.all(() => true)) for (const c of (e.getAttribute('class') || '').split(' ')) if (/^([fsg]-|w\d)/.test(c)) used.add(c);
  assert.ok(used.size > 150);
  assert.deepEqual([...used].filter(c => !css.includes('.' + c + ' ')), []);
  const set = new Set([...css.matchAll(/(--wf-[\w-]+):/g)].map(m => m[1]));
  assert.deepEqual([...new Set([...css.matchAll(/var\((--wf-[\w-]+)/g)].map(m => m[1]))].filter(v => !set.has(v)), []);
});
