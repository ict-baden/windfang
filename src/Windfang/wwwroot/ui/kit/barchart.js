// SPDX-License-Identifier: MIT
// Balkendiagramm (SVG) für Mengen je Zeitraum oder Gruppe: eine Reihe oder mehrere gestapelt, Hinweis bei Maus und Tastatur,
// Legende ab zwei Reihen, dieselben Zahlen als Tabelle für Screenreader. Beschreibung: ui/KIT.md.

import { t, fmt } from '../i18n.js';
import { clamp, niceTicks } from '../util.js';
import { h, replace, svg } from './dom.js';

const RADIUS = 4;

/** Balken von y bis bottom, nur am Datenende abgerundet. */
function barPath(x, y, w, bottom, round) {
  const r = round ? Math.min(RADIUS, w / 2, bottom - y) : 0;
  return `M${x} ${bottom}V${y + r}${r ? `Q${x} ${y} ${x + r} ${y}` : ''}H${x + w - r}${r ? `Q${x + w} ${y} ${x + w} ${y + r}` : ''}V${bottom}Z`;
}

/**
 * Balkendiagramm.
 * @param {{labels?: string[], series?: Array<{id: string, label: string, values: number[], slot?: number}>, height?: number, label: string,
 *   integer?: boolean, format?: (v: number) => string, onPick?: (index: number) => void}} o labels, label: fertige Texte; slot 0…7: Farbplatz, folgt der Reihe;
 *   integer: Stückzahlen, die Achse bekommt nur ganze Zahlen; onPick: Klick oder Enter auf einer Säule
 * @returns {HTMLElement & {update: (labels: string[], series: object[]) => void}}
 */
export function barChart(o) {
  let labels = o.labels || [];
  let series = o.series || [];
  let active = -1;
  let layout = null;
  const text = o.format || ((v) => fmt.number(v));
  const legend = h('div', { class: 'chart-legend' });
  const plot = h('div', { class: 'chart-plot', tabindex: '0', role: 'group', 'aria-label': o.label });
  const tip = h('div', { class: 'chart-tip', hidden: true, 'aria-hidden': 'true' });
  const table = h('div', { class: 'sr-only' });
  const live = h('div', { class: 'sr-only', 'aria-live': 'polite' });
  const root = /** @type {any} */ (h('div', { class: 'chart' }, legend, plot, tip, table, live));
  const cls = (s, i) => 's' + ((s.slot ?? i) % 8 + 1);

  function draw() {
    legend.hidden = series.length < 2;
    replace(legend, series.map((s, i) => h('span', { class: ['chart-name', cls(s, i)] }, h('span', { class: 'key key-bar' }), s.label)));
    replace(table, h('table', {}, h('caption', {}, o.label), h('thead', {}, h('tr', {}, h('td'), series.map(s => h('th', { scope: 'col' }, s.label)))),
      h('tbody', {}, labels.map((l, i) => h('tr', {}, h('th', { scope: 'row' }, l), series.map(s => h('td', {}, text(s.values[i] || 0))))))));
    const width = plot.clientWidth || 600;
    const height = o.height || 220;
    plot.style.height = height + 'px';
    hide();
    const totals = labels.map((_, i) => series.reduce((a, s) => a + Math.max(0, s.values[i] || 0), 0));
    const top = Math.max(0, ...totals);
    layout = null;
    if (!top) { replace(plot, h('div', { class: 'chart-empty' }, t('ui.chart.empty'))); return; }
    const { ticks } = niceTicks(0, top, 4, o.integer);
    const max = Math.max(top, ticks[ticks.length - 1] || top);
    const names = ticks.map(v => fmt.compact(v));
    const left = clamp(Math.max(...names.map(n => n.length)) * 7 + 12, 28, 90);
    const bottom = height - 24;
    const step = (width - left - 4) / labels.length;
    const w = clamp(Math.floor(step * 0.7), 2, 44);
    const yOf = (v) => bottom - (v / max) * (bottom - 8);
    const el = svg('svg', { width, height, viewBox: `0 0 ${width} ${height}`, class: 'chart-svg', 'aria-hidden': 'true' });
    ticks.forEach((v, i) => el.append(svg('line', { x1: left, x2: width - 4, y1: yOf(v), y2: yOf(v), class: v ? 'grid' : 'axis' }), svg('text', { x: left - 6, y: yOf(v) + 3.5, class: 'axis-label', 'text-anchor': 'end' }, names[i])));
    // nur so viele Beschriftungen, wie nebeneinander passen
    const every = Math.max(1, Math.ceil((Math.max(...labels.map(l => l.length)) * 6.5 + 10) / step));
    labels.forEach((l, i) => {
      const x = left + step * i + (step - w) / 2;
      const g = svg('g', { class: 'bar' });
      let y = bottom;
      series.forEach((s, k) => {
        const v = Math.max(0, s.values[i] || 0);
        if (!v) return;
        const last = !series.slice(k + 1).some(z => (z.values[i] || 0) > 0);
        const next = y - (v / max) * (bottom - 8);
        // zwei Pixel Abstand zwischen gestapelten Teilen
        g.append(svg('path', { d: barPath(x, next, w, Math.max(next, y - (y < bottom ? 2 : 0)), last), class: 'fill ' + cls(s, k) }));
        y = next;
      });
      el.append(g);
      if (i % every === 0) el.append(svg('text', { x: x + w / 2, y: height - 7, class: 'axis-label', 'text-anchor': 'middle' }, l));
    });
    replace(plot, el);
    layout = { left, step, yOf, totals, bars: [...el.querySelectorAll('.bar')] };
  }
  function show(i) {
    if (!layout) return;
    active = clamp(i, 0, labels.length - 1);
    layout.bars.forEach((b, k) => b.classList.toggle('is-dim', k !== active));
    replace(tip, h('div', { class: 'chart-tip-time' }, labels[active]), series.map((s, k) => h('div', { class: ['chart-tip-row', cls(s, k)] }, h('span', { class: 'key key-bar' }), h('strong', {}, text(s.values[active] || 0)), h('span', { class: 'chart-tip-label' }, s.label))));
    tip.hidden = false;
    const x = layout.left + layout.step * (active + 0.5);
    tip.style.left = clamp(x - tip.offsetWidth / 2, 0, Math.max(0, plot.clientWidth - tip.offsetWidth)) + 'px';
    tip.style.top = Math.max(0, plot.offsetTop + layout.yOf(layout.totals[active]) - tip.offsetHeight - 8) + 'px';
  }
  function hide() {
    active = -1;
    tip.hidden = true;
    layout?.bars.forEach(b => b.classList.remove('is-dim'));
  }
  const at = (e) => Math.floor((e.clientX - plot.getBoundingClientRect().left - layout.left) / layout.step);
  plot.addEventListener('pointermove', (e) => { if (layout) { const i = at(e); if (i < 0 || i >= labels.length) hide(); else if (i !== active) show(i); } });
  plot.addEventListener('pointerleave', hide);
  plot.addEventListener('blur', hide);
  plot.addEventListener('click', () => { if (active >= 0) o.onPick?.(active); });
  plot.addEventListener('keydown', (e) => {
    if (e.key === 'Escape' && active >= 0) { e.preventDefault(); hide(); return; }
    if (e.key === 'Enter' && active >= 0) { o.onPick?.(active); return; }
    const to = { ArrowRight: active + 1, ArrowLeft: active < 0 ? labels.length - 1 : active - 1, Home: 0, End: labels.length - 1 }[e.key];
    if (to === undefined || !layout) return;
    e.preventDefault();
    show(to);
    live.textContent = [labels[active], ...series.map(s => s.label + ' ' + text(s.values[active] || 0))].join(', ');
  });
  let lastWidth = 0;
  const ro = new ResizeObserver(() => {
    if (!root.isConnected) { if (lastWidth) ro.disconnect(); return; }
    if (plot.clientWidth === lastWidth) return;
    lastWidth = plot.clientWidth;
    draw();
  });
  ro.observe(plot);
  root.update = (l, s) => { labels = l || []; series = s || []; draw(); };
  return root;
}
