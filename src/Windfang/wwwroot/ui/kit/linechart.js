// SPDX-License-Identifier: MIT
// Liniendiagramm (SVG) der Oberfläche (Beschreibung: ui/KIT.md): mehrere Reihen, gemeinsame Zeitachse, Fadenkreuz mit Tooltip,
// Zoom auf einen Zeitraum (Ziehen), Legende zum Ein- und Ausblenden.
// Nie zwei Skalen in einer Fläche: Reihen mit verschiedenen Einheiten bekommen je eine eigene Bahn (gleiche Zeitachse).
// Farben über Klassen s1…s8 (CSS-Variablen --series-1…8 je Design), Texte immer in Schriftfarbe.

import { t, fmt, getLanguage } from '../i18n.js';
import { niceTicks, timeStep, clamp } from '../util.js';

const NS = 'http://www.w3.org/2000/svg';
/** Zahl der Farbplätze. Mehr Reihen gleichzeitig zeigt das Diagramm nicht (Farbe folgt der Reihe, nicht dem Rang). */
export const SERIES_COUNT = 8;

function s(tag, attrs, ...kids) {
  const el = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs || {})) if (v != null) el.setAttribute(k, String(v));
  for (const k of kids) if (k != null) el.append(k);
  return el;
}

function d(tag, cls, ...kids) {
  const el = document.createElement(tag);
  if (cls) el.className = cls;
  for (const k of kids) if (k != null) el.append(k);
  return el;
}

/** Erster Index mit Zeit ≥ x (binäre Suche). */
function lowerBound(points, x) {
  let lo = 0; let hi = points.length;
  while (lo < hi) {
    const m = (lo + hi) >> 1;
    if (points[m][0] < x) lo = m + 1; else hi = m;
  }
  return lo;
}

/** Nächster Punkt zu Zeit x mit Wert (oder -1). */
function nearest(points, x) {
  if (!points.length) return -1;
  const i = lowerBound(points, x);
  let best = -1; let bestD = Infinity;
  for (const j of [i - 1, i, i + 1]) {
    if (j < 0 || j >= points.length) continue;
    const dd = Math.abs(points[j][0] - x);
    if (dd < bestD) { bestD = dd; best = j; }
  }
  return best;
}

function compactNumber(v, step) {
  const a = Math.abs(v);
  if (a >= 10000) return new Intl.NumberFormat(getLanguage(), { notation: 'compact', maximumFractionDigits: 1 }).format(v);
  const digits = step >= 1 || step === 0 ? 0 : clamp(Math.ceil(-Math.log10(step)), 0, 6);
  return new Intl.NumberFormat(getLanguage(), { maximumFractionDigits: digits, minimumFractionDigits: digits }).format(v);
}

function timeLabel(ms, step, span) {
  const lang = getLanguage();
  if (span > 86_400_000) return new Intl.DateTimeFormat(lang, { day: '2-digit', month: '2-digit', hour: '2-digit', minute: '2-digit' }).format(ms);
  if (step >= 60_000) return new Intl.DateTimeFormat(lang, { hour: '2-digit', minute: '2-digit' }).format(ms);
  return new Intl.DateTimeFormat(lang, { hour: '2-digit', minute: '2-digit', second: '2-digit' }).format(ms);
}

/** Verdichtet Punkte auf höchstens etwa 4 je Pixel (erster, kleinster, größter, letzter), Lücken bleiben. */
function decimate(points, x0, x1, px) {
  if (points.length <= px * 3) return points;
  const out = [];
  const w = (x1 - x0) / px || 1;
  let bucket = null;
  const flush = () => {
    if (!bucket) return;
    const pts = [bucket.first, bucket.min, bucket.max, bucket.last].filter(Boolean).sort((a, b) => a[0] - b[0]);
    let prev = null;
    for (const p of pts) { if (p !== prev) out.push(p); prev = p; }
    bucket = null;
  };
  for (const p of points) {
    if (p[1] == null) { flush(); out.push(p); continue; }
    const b = Math.floor((p[0] - x0) / w);
    if (!bucket || bucket.b !== b) { flush(); bucket = { b, first: p, min: p, max: p, last: p }; }
    else {
      if (p[1] < bucket.min[1]) bucket.min = p;
      if (p[1] > bucket.max[1]) bucket.max = p;
      bucket.last = p;
    }
  }
  flush();
  return out;
}

/**
 * Liniendiagramm.
 * Reihe: { id, label (fertiger Text, Daten), unit, slot (0…7, Farbplatz; folgt der Reihe), kind ('Number'|'Counter'|'Bool'),
 *   points: [[zeitMs, wert|null], …] aufsteigend, visible }
 * @param {{series?: object[], height?: number, label?: string, emptyText?: string, onZoom?: (range: {from: number, to: number}|null) => void,
 *   onToggle?: (id: string, visible: boolean) => void, windowMs?: number}} o windowMs: ohne Zoom nur die letzten ms zeigen
 * @returns {HTMLElement & {update: (series: object[]) => void, resetZoom: () => void, getRange: () => object|null}}
 */
export function lineChart(o = {}) {
  let series = o.series || [];
  let range = null;
  let cross = null; // Zeit des Fadenkreuzes
  let width = 0;
  let layout = null;
  const root = /** @type {any} */ (d('div', 'chart'));
  const legend = d('div', 'chart-legend');
  const resetBtn = d('button', 'btn btn-small btn-quiet chart-reset');
  resetBtn.type = 'button';
  resetBtn.hidden = true;
  resetBtn.addEventListener('click', () => root.resetZoom());
  const head = d('div', 'chart-head', legend, resetBtn);
  const plot = d('div', 'chart-plot');
  plot.tabIndex = 0;
  const tip = d('div', 'chart-tip');
  tip.hidden = true;
  tip.setAttribute('aria-hidden', 'true');
  const live = d('div', 'sr-only');
  live.setAttribute('aria-live', 'polite');
  root.append(head, plot, tip, live);

  const visible = () => series.filter(x => x.visible !== false);

  function domainX() {
    if (range) return [range.from, range.to];
    let lo = Infinity; let hi = -Infinity;
    for (const x of visible()) {
      if (!x.points?.length) continue;
      lo = Math.min(lo, x.points[0][0]);
      hi = Math.max(hi, x.points[x.points.length - 1][0]);
    }
    if (!Number.isFinite(lo)) return null;
    if (o.windowMs && hi - lo > o.windowMs) lo = hi - o.windowMs;
    if (hi - lo < 10_000) lo = hi - 10_000;
    return [lo, hi];
  }

  function lanesOf(vis) {
    const map = new Map();
    for (const x of vis) {
      const k = x.kind === 'Bool' ? '\u0000bool' : 'u:' + (x.unit || '');
      if (!map.has(k)) map.set(k, { key: k, bool: x.kind === 'Bool', unit: x.kind === 'Bool' ? '' : x.unit || '', series: [] });
      map.get(k).series.push(x);
    }
    return [...map.values()];
  }

  function renderLegend() {
    legend.replaceChildren();
    resetBtn.textContent = t('ui.chart.resetZoom');
    resetBtn.hidden = !range;
    if (series.length < 2) return;
    for (const x of series) {
      const b = d('button', 'chart-key s' + ((x.slot ?? 0) % SERIES_COUNT + 1), d('span', 'key'), d('span', 'chart-key-label', x.label));
      b.type = 'button';
      if (x.unit) b.append(d('span', 'chart-key-unit', x.unit));
      b.setAttribute('aria-pressed', String(x.visible !== false));
      b.title = t(x.visible !== false ? 'ui.chart.hide' : 'ui.chart.show', { name: x.label });
      b.addEventListener('click', () => {
        x.visible = x.visible === false;
        o.onToggle?.(x.id, x.visible);
        render();
      });
      legend.append(b);
    }
  }

  function render() {
    renderLegend();
    width = plot.clientWidth || width || 600;
    const vis = visible();
    const dom = domainX();
    plot.replaceChildren();
    layout = null;
    if (!vis.length || !dom) {
      plot.append(d('div', 'chart-empty', o.emptyText || t('ui.chart.empty')));
      plot.style.height = (o.height || 280) + 'px';
      tip.hidden = true;
      return;
    }
    const lanes = lanesOf(vis);
    const axisH = 24;
    const laneGap = 14;
    const baseH = o.height || 280;
    const laneH = lanes.length === 1 ? baseH - axisH : Math.max(lanes.length > 2 ? 96 : 120, (baseH - axisH - laneGap * (lanes.length - 1)) / lanes.length);
    const totalH = Math.round(lanes.length * laneH + (lanes.length - 1) * laneGap + axisH);
    plot.style.height = totalH + 'px';

    // y-Bereiche und Beschriftungen je Bahn
    let labelW = 0;
    for (const lane of lanes) {
      if (lane.bool) {
        lane.min = 0; lane.max = 1;
        lane.ticks = [0, 1];
        lane.labels = [t('ui.chart.off'), t('ui.chart.on')];
      } else {
        let lo = Infinity; let hi = -Infinity;
        for (const x of lane.series) {
          const a = lowerBound(x.points, dom[0]);
          const b = lowerBound(x.points, dom[1] + 1);
          for (let i = Math.max(0, a - 1); i < Math.min(x.points.length, b + 1); i++) {
            const v = x.points[i][1];
            if (v == null || !Number.isFinite(v)) continue;
            if (v < lo) lo = v;
            if (v > hi) hi = v;
          }
        }
        if (!Number.isFinite(lo)) { lo = 0; hi = 1; }
        const pad = (hi - lo) * 0.08 || Math.abs(hi) * 0.1 || 1;
        const nt = niceTicks(lo - pad, hi + pad, Math.max(3, Math.round(laneH / 34)));
        lane.min = Math.min(lo - pad, nt.ticks[0] ?? lo);
        lane.max = Math.max(hi + pad, nt.ticks[nt.ticks.length - 1] ?? hi);
        lane.ticks = nt.ticks.filter(v => v >= lane.min && v <= lane.max);
        lane.labels = lane.ticks.map(v => compactNumber(v, nt.step));
      }
      for (const l of lane.labels) labelW = Math.max(labelW, l.length);
    }
    const left = Math.round(Math.min(90, Math.max(34, labelW * 7 + 12)));
    const right = 14;
    const plotW = Math.max(40, width - left - right);
    const xOf = (ms) => left + ((ms - dom[0]) / (dom[1] - dom[0] || 1)) * plotW;
    const svg = s('svg', { width, height: totalH, viewBox: `0 0 ${width} ${totalH}`, class: 'chart-svg', role: 'img', 'aria-label': o.label || t('ui.chart.label', { count: vis.length }) });

    // Zeitachse
    const span = dom[1] - dom[0];
    const step = timeStep(span, Math.max(2, Math.floor(plotW / 110)));
    const xTicks = [];
    for (let v = Math.ceil(dom[0] / step) * step; v <= dom[1]; v += step) xTicks.push(v);
    const gridTop = 0;
    const gridBottom = totalH - axisH;
    for (const v of xTicks) {
      const x = xOf(v);
      svg.append(s('line', { x1: x, x2: x, y1: gridTop, y2: gridBottom, class: 'grid' }));
      svg.append(s('text', { x, y: totalH - 7, class: 'axis-label', 'text-anchor': 'middle' }, document.createTextNode(timeLabel(v, step, span))));
    }

    let y0 = 0;
    for (const lane of lanes) {
      const top = y0 + 6;
      const bottom = y0 + laneH;
      const yOf = (v) => bottom - ((v - lane.min) / (lane.max - lane.min || 1)) * (bottom - top);
      lane.top = top; lane.bottom = bottom; lane.yOf = yOf;
      lane.ticks.forEach((v, i) => {
        const y = yOf(v);
        svg.append(s('line', { x1: left, x2: left + plotW, y1: y, y2: y, class: 'grid' }));
        svg.append(s('text', { x: left - 6, y: y + 3.5, class: 'axis-label', 'text-anchor': 'end' }, document.createTextNode(lane.labels[i])));
      });
      svg.append(s('line', { x1: left, x2: left + plotW, y1: bottom, y2: bottom, class: 'axis' }));
      if (lanes.length > 1 || lane.unit) {
        svg.append(s('text', { x: left + 6, y: top + 10, class: 'lane-label' }, document.createTextNode(lane.bool ? t('ui.chart.onOff') : lane.unit || t('ui.chart.noUnit'))));
      }
      const clipId = 'clip-' + Math.random().toString(36).slice(2, 8);
      svg.append(s('clipPath', { id: clipId }, s('rect', { x: left, y: top - 3, width: plotW, height: bottom - top + 6 })));
      const g = s('g', { 'clip-path': `url(#${clipId})` });
      for (const x of lane.series) {
        const a = Math.max(0, lowerBound(x.points, dom[0]) - 1);
        const b = Math.min(x.points.length, lowerBound(x.points, dom[1] + 1) + 1);
        const pts = decimate(x.points.slice(a, b), dom[0], dom[1], plotW);
        let path = '';
        let pen = false;
        for (const p of pts) {
          if (p[1] == null || !Number.isFinite(p[1])) { pen = false; continue; }
          const px = xOf(p[0]).toFixed(1);
          const py = yOf(p[1]).toFixed(1);
          if (!pen) path += `M${px} ${py}`;
          else if (lane.bool) path += `H${px}V${py}`;
          else path += `L${px} ${py}`;
          pen = true;
        }
        g.append(s('path', { d: path, class: 'line s' + ((x.slot ?? 0) % SERIES_COUNT + 1) }));
      }
      svg.append(g);
      y0 = bottom + laneGap;
    }
    const crossLine = s('line', { y1: 0, y2: gridBottom, class: 'cross', visibility: 'hidden' });
    const dots = s('g', { class: 'cross-dots' });
    const selRect = s('rect', { y: 0, height: gridBottom, class: 'zoom-sel', visibility: 'hidden' });
    const hit = s('rect', { x: left, y: 0, width: plotW, height: gridBottom, class: 'hit' });
    svg.append(crossLine, dots, selRect, hit);
    plot.append(svg);
    layout = { left, plotW, dom, lanes, xOf, crossLine, dots, selRect, gridBottom, vis };
    if (cross != null) showCross(cross);
  }

  function timeAt(clientX) {
    const r = plot.getBoundingClientRect();
    const x = clamp(clientX - r.left, layout.left, layout.left + layout.plotW);
    return layout.dom[0] + ((x - layout.left) / layout.plotW) * (layout.dom[1] - layout.dom[0]);
  }

  function showCross(ms) {
    if (!layout) return;
    cross = clamp(ms, layout.dom[0], layout.dom[1]);
    // auf den nächsten Messpunkt der ersten sichtbaren Reihe einrasten
    const ref = layout.vis.find(x => x.points?.length);
    if (ref) {
      const i = nearest(ref.points, cross);
      if (i >= 0) cross = ref.points[i][0];
    }
    const x = layout.xOf(cross);
    layout.crossLine.setAttribute('x1', String(x));
    layout.crossLine.setAttribute('x2', String(x));
    layout.crossLine.setAttribute('visibility', 'visible');
    layout.dots.replaceChildren();
    const rows = [];
    for (const lane of layout.lanes) {
      for (const sr of lane.series) {
        const i = nearest(sr.points, cross);
        const p = i >= 0 ? sr.points[i] : null;
        const near = p && Math.abs(p[0] - cross) <= Math.max(2000, (layout.dom[1] - layout.dom[0]) / 50);
        const val = near ? p[1] : null;
        if (val != null && Number.isFinite(val)) {
          layout.dots.append(s('circle', { cx: layout.xOf(p[0]), cy: lane.yOf(val), r: 4, class: 'pt s' + ((sr.slot ?? 0) % SERIES_COUNT + 1) }));
        }
        rows.push({ sr, val });
      }
    }
    tip.replaceChildren(d('div', 'chart-tip-time', fmt.dateTime(cross)));
    for (const { sr, val } of rows) {
      const text = val == null ? '–' : sr.kind === 'Bool' ? t(val ? 'ui.chart.on' : 'ui.chart.off') : fmt.number(val) + (sr.unit ? ' ' + sr.unit : '');
      tip.append(d('div', 'chart-tip-row s' + ((sr.slot ?? 0) % SERIES_COUNT + 1), d('span', 'key'), d('strong', '', text), d('span', 'chart-tip-label', sr.label)));
    }
    tip.hidden = false;
    const pw = plot.clientWidth;
    const tw = tip.offsetWidth;
    const tx = x + 14 + tw > pw ? x - 14 - tw : x + 14;
    tip.style.left = Math.max(0, tx) + 'px';
    tip.style.top = (head.offsetHeight + 8) + 'px';
  }

  function hideCross() {
    cross = null;
    tip.hidden = true;
    if (layout) {
      layout.crossLine.setAttribute('visibility', 'hidden');
      layout.dots.replaceChildren();
    }
  }

  let drag = null;
  plot.addEventListener('pointermove', (e) => {
    if (!layout) return;
    const ms = timeAt(e.clientX);
    if (drag) {
      const a = layout.xOf(Math.min(drag, ms));
      const b = layout.xOf(Math.max(drag, ms));
      layout.selRect.setAttribute('x', String(a));
      layout.selRect.setAttribute('width', String(Math.max(0, b - a)));
      layout.selRect.setAttribute('visibility', 'visible');
    }
    showCross(ms);
  });
  plot.addEventListener('pointerleave', () => { if (!drag) hideCross(); });
  plot.addEventListener('pointerdown', (e) => {
    if (!layout || e.button !== 0) return;
    drag = timeAt(e.clientX);
    plot.setPointerCapture(e.pointerId);
  });
  plot.addEventListener('pointerup', (e) => {
    if (drag == null || !layout) return;
    const end = timeAt(e.clientX);
    const a = Math.min(drag, end);
    const b = Math.max(drag, end);
    drag = null;
    layout.selRect.setAttribute('visibility', 'hidden');
    const px = Math.abs(layout.xOf(b) - layout.xOf(a));
    if (px > 8 && b - a >= 1000) {
      range = { from: a, to: b };
      o.onZoom?.(range);
      render();
      live.textContent = t('ui.chart.zoomed', { from: fmt.time(a), to: fmt.time(b) });
    }
  });
  plot.addEventListener('dblclick', () => root.resetZoom());
  plot.addEventListener('keydown', (e) => {
    if (!layout) return;
    const ref = layout.vis.find(x => x.points?.length);
    if (!ref) return;
    let i = cross == null ? ref.points.length - 1 : nearest(ref.points, cross);
    if (e.key === 'ArrowLeft') i -= e.shiftKey ? 10 : 1;
    else if (e.key === 'ArrowRight') i += e.shiftKey ? 10 : 1;
    else if (e.key === 'Home') i = lowerBound(ref.points, layout.dom[0]);
    else if (e.key === 'End') i = ref.points.length - 1;
    else if (e.key === 'Escape') { if (range) root.resetZoom(); else hideCross(); return; }
    else return;
    e.preventDefault();
    i = clamp(i, 0, ref.points.length - 1);
    showCross(ref.points[i][0]);
    live.textContent = [...tip.querySelectorAll('.chart-tip-row')].map(r => r.textContent).join('; ');
  });
  plot.addEventListener('focus', () => { if (layout && cross == null) { const ref = layout.vis.find(x => x.points?.length); if (ref) showCross(ref.points[ref.points.length - 1][0]); } });
  plot.addEventListener('blur', hideCross);

  if (typeof ResizeObserver === 'function') {
    let last = 0;
    let seen = false;
    const ro = new ResizeObserver((entries) => {
      if (!root.isConnected) { if (seen) ro.disconnect(); return; }
      seen = true;
      const w = Math.round(entries[0]?.contentRect.width || 0);
      if (w && w !== last) { last = w; render(); }
    });
    ro.observe(plot);
  }

  root.update = (next) => {
    const vis = new Map(series.map(x => [x.id, x.visible]));
    series = (next || []).map(x => ({ ...x, visible: x.visible ?? vis.get(x.id) ?? true }));
    const c = cross;
    render();
    if (c != null && !drag && plot.matches(':hover, :focus')) showCross(c); else if (c == null) hideCross();
  };
  root.resetZoom = () => { range = null; o.onZoom?.(null); render(); };
  root.getRange = () => range;
  queueMicrotask(render);
  return root;
}

/**
 * Kleiner Verlauf (Sparkline) ohne Achsen, z. B. in Tabellen.
 * @param {Array<[number, number|null]>} points
 * @param {{width?: number, height?: number, slot?: number|null, kind?: string, label?: string}} [o]
 * @returns {SVGSVGElement}
 */
export function sparkline(points, o = {}) {
  const w = o.width || 96;
  const hgt = o.height || 24;
  const cls = 'spark' + (o.slot != null ? ' s' + ((o.slot % SERIES_COUNT) + 1) : ' spark-neutral');
  const svg = s('svg', { width: w, height: hgt, viewBox: `0 0 ${w} ${hgt}`, class: cls, 'aria-hidden': o.label ? undefined : 'true', role: o.label ? 'img' : undefined, 'aria-label': o.label });
  const vals = (points || []).filter(p => p[1] != null && Number.isFinite(p[1]));
  if (vals.length < 2) return svg;
  const x0 = vals[0][0];
  const x1 = vals[vals.length - 1][0];
  let lo = Infinity; let hi = -Infinity;
  for (const p of vals) { if (p[1] < lo) lo = p[1]; if (p[1] > hi) hi = p[1]; }
  if (hi === lo) { hi += 1; lo -= 1; }
  const xOf = (v) => 1 + ((v - x0) / (x1 - x0 || 1)) * (w - 5);
  const yOf = (v) => hgt - 3 - ((v - lo) / (hi - lo)) * (hgt - 6);
  const pts = decimate(points.filter(p => p[0] >= x0), x0, x1, w);
  let path = '';
  let pen = false;
  for (const p of pts) {
    if (p[1] == null || !Number.isFinite(p[1])) { pen = false; continue; }
    const cmd = pen ? (o.kind === 'Bool' ? 'H' + xOf(p[0]).toFixed(1) + 'V' : 'L' + xOf(p[0]).toFixed(1) + ' ') : 'M' + xOf(p[0]).toFixed(1) + ' ';
    path += cmd + yOf(p[1]).toFixed(1);
    pen = true;
  }
  const last = vals[vals.length - 1];
  svg.append(s('path', { d: path, class: 'line' }), s('circle', { cx: xOf(last[0]), cy: yOf(last[1]), r: 2.2, class: 'pt' }));
  return svg;
}
