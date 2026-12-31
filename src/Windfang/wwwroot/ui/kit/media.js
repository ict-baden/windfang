// SPDX-License-Identifier: MIT
// Dateiablage (Ziehen, Auswählen, Einfügen) und Vorschau mit Zoom. Beschreibung: ui/KIT.md.

import { t, fmt } from '../i18n.js';
import { icon } from '../icons.js';
import { ApiError } from '../api.js';
import { clamp } from '../util.js';
import { h, replace } from './dom.js';
import { button, loading } from './controls.js';
import { toast } from './dialog.js';

/** Prüft Endung und Größe; wirft ApiError (fileType, fileSize). */
export function checkFile(file, o = {}) {
  const name = file.name.toLowerCase();
  if (o.accept?.length && !o.accept.some(x => name.endsWith(x.toLowerCase()))) throw ApiError.ui('fileType', { name: file.name, types: o.accept.join(', ') });
  if (o.maxBytes && file.size > o.maxBytes) throw ApiError.ui('fileSize', { name: file.name, max: fmt.bytes(o.maxBytes) });
}

/**
 * Ablagefläche für Dateien, auch per Klick, Tastatur und Einfügen aus der Zwischenablage.
 * @param {{accept?: string[], maxBytes?: number, multiple?: boolean, onFiles: (files: File[]) => void, onDropped?: (files: Array<{file: File, path: string}>) => void,
 *   text?: string, compact?: boolean}} o accept: Endungen wie „.windfang“; text: fertiger Text; onDropped: nimmt Abgelegtes samt dem Inhalt ganzer
 *   Ordner und prüft selbst
 * @returns {HTMLElement & {setDisabled: (b: boolean) => void}}
 */
export function fileDrop(o) {
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'file', class: 'sr-only', tabindex: '-1', accept: o.accept?.join(','), multiple: !!o.multiple, 'aria-hidden': 'true' }));
  const pick = button({ label: o.multiple ? 'ui.file.chooseMany' : 'ui.file.choose', icon: 'folderOpen', onClick: () => input.click() });
  const root = /** @type {any} */ (h('div', { class: ['drop', o.compact && 'drop-compact'] }, icon('upload', { size: 22 }),
    h('p', { class: 'drop-text' }, o.text || t(o.multiple ? 'ui.file.dropMany' : 'ui.file.drop')), pick, input,
    o.accept || o.maxBytes ? h('p', { class: 'muted small' }, [o.accept?.join(', '), o.maxBytes && t('ui.file.max', { size: fmt.bytes(o.maxBytes) })].filter(Boolean).join(' · ')) : null));
  let depth = 0;
  let disabled = false;
  function take(list) {
    const files = [...list].slice(0, o.multiple ? undefined : 1);
    if (disabled || !files.length) return;
    const good = files.filter((f) => { try { checkFile(f, o); return true; } catch (e) { toast(e); return false; } });
    if (good.length) o.onFiles(good);
  }
  const mark = () => root.classList.toggle('is-over', depth > 0);
  input.addEventListener('change', () => { take(input.files); input.value = ''; });
  root.addEventListener('dragenter', (e) => { e.preventDefault(); depth++; mark(); });
  root.addEventListener('dragleave', () => { depth = Math.max(0, depth - 1); mark(); });
  root.addEventListener('dragover', (e) => { e.preventDefault(); if (e.dataTransfer) e.dataTransfer.dropEffect = disabled ? 'none' : 'copy'; });
  root.addEventListener('drop', (e) => { e.preventDefault(); depth = 0; mark(); if (o.onDropped && e.dataTransfer && !disabled) droppedFiles(e.dataTransfer).then(o.onDropped, toast); else take(e.dataTransfer?.files || []); });
  root.addEventListener('paste', (e) => { if (e.clipboardData?.files.length) { e.preventDefault(); take(e.clipboardData.files); } });
  root.setDisabled = (b) => { disabled = b; pick.disabled = b; root.classList.toggle('is-disabled', b); };
  return root;
}

/**
 * Dateien aus einem Ablegen samt Inhalt gezogener Ordner. Muss noch im Ereignis aufgerufen werden, danach sind die Daten weg.
 * @param {DataTransfer} data
 * @returns {Promise<Array<{file: File, path: string}>>} path: Unterordner, aus dem die Datei kommt, z. B. „Versand/Export“, sonst leer
 */
export function droppedFiles(data) {
  const entries = [...(data.items || [])].map(x => (x.kind === 'file' ? /** @type {any} */ (x).webkitGetAsEntry?.() : null)).filter(Boolean);
  if (!entries.some(e => e.isDirectory)) return Promise.resolve([...data.files].map(file => ({ file, path: '' })));
  const out = [];
  const read = async (entry, path) => {
    if (entry.isFile) { out.push({ file: await new Promise((ok, no) => entry.file(ok, no)), path }); return; }
    const reader = entry.createReader();
    const inside = path ? path + '/' + entry.name : entry.name;
    for (;;) {
      const some = await new Promise((ok, no) => reader.readEntries(ok, no));
      if (!some.length) return;
      for (const x of some) await read(x, inside);
    }
  };
  return (async () => { for (const e of entries) await read(e, ''); return out; })();
}

const STEPS = [0.1, 0.25, 0.5, 0.75, 1, 1.5, 2, 3, 4, 6, 8];

/**
 * Vorschau eines Bildes mit Zoom: einpassen, 100 %, stufenweise, Strg+Mausrad, Ziehen zum Verschieben.
 * @param {{alt: string, src?: string|Blob, height?: string, tools?: Node[]}} o alt: fertiger Text; src: Adresse oder Blob
 * @returns {HTMLElement & {setSource: (src: string|Blob|null) => void, setMessage: (n: Node|null) => void, dispose: () => void}}
 *   dispose() gibt einen Blob frei (in Seiten: ctx.onDispose(view.dispose))
 */
export function preview(o) {
  let zoom = 0; // 0 = einpassen
  let url = null;
  const img = /** @type {HTMLImageElement} */ (h('img', { class: 'pv-img', alt: o.alt, draggable: 'false' }));
  const message = h('div', { class: 'pv-message' });
  const stage = h('div', { class: 'pv-stage', tabindex: '0', role: 'group', 'aria-label': o.alt }, img, message);
  if (o.height) stage.style.height = o.height;
  const value = h('span', { class: 'pv-zoom', role: 'status' });
  const fit = button({ icon: 'fit', title: 'ui.preview.fit', kind: 'ghost', size: 'small', pressed: true, onClick: () => set(0) });
  const root = /** @type {any} */ (h('div', { class: 'pv' }, h('div', { class: 'pv-bar' },
    button({ icon: 'zoomOut', title: 'ui.preview.zoomOut', kind: 'ghost', size: 'small', onClick: () => step(-1) }), value,
    button({ icon: 'zoomIn', title: 'ui.preview.zoomIn', kind: 'ghost', size: 'small', onClick: () => step(1) }), fit,
    button({ text: fmt.percent(1), title: 'ui.preview.actual', kind: 'ghost', size: 'small', onClick: () => set(1) }),
    h('span', { class: 'grow' }), o.tools || []), stage));

  const fitScale = () => Math.min(1, (stage.clientWidth - 24) / (img.naturalWidth || 1), (stage.clientHeight - 24) / (img.naturalHeight || 1));
  const scale = () => zoom || fitScale();
  /** Setzt den Zoom; der Punkt unter der Maus (oder die Mitte) bleibt stehen. */
  function set(z, at) {
    if (!img.naturalWidth) return;
    const r = stage.getBoundingClientRect();
    const px = at ? at.x - r.left : r.width / 2;
    const py = at ? at.y - r.top : r.height / 2;
    const fx = (stage.scrollLeft + px) / Math.max(1, stage.scrollWidth);
    const fy = (stage.scrollTop + py) / Math.max(1, stage.scrollHeight);
    zoom = z;
    const s = scale();
    img.style.width = Math.max(1, Math.round(img.naturalWidth * s)) + 'px';
    stage.classList.toggle('is-large', zoom > 0 && s > fitScale());
    stage.scrollLeft = fx * stage.scrollWidth - px;
    stage.scrollTop = fy * stage.scrollHeight - py;
    value.textContent = fmt.percent(s);
    fit.setAttribute('aria-pressed', String(!zoom));
  }
  function step(d, at) {
    const s = scale();
    const next = d > 0 ? STEPS.find(x => x > s * 1.01) : STEPS.findLast(x => x < s * 0.99);
    if (next) set(next, at);
  }
  root.setMessage = (n) => { replace(message, n); message.hidden = !n; img.hidden = !!n; };
  root.dispose = () => { if (url) URL.revokeObjectURL(url); url = null; };
  root.setSource = (src) => {
    root.dispose();
    if (!src) { img.removeAttribute('src'); root.setMessage(h('span', { class: 'muted' }, t('ui.preview.none'))); return; }
    if (src instanceof Blob) url = URL.createObjectURL(src);
    root.setMessage(loading());
    img.src = url || String(src);
  };
  img.addEventListener('load', () => { root.setMessage(null); set(zoom); });
  img.addEventListener('error', () => { if (img.hasAttribute('src')) root.setMessage(h('span', { class: 'muted' }, t('ui.preview.failed'))); });
  stage.addEventListener('wheel', (e) => { if (e.ctrlKey || e.metaKey) { e.preventDefault(); step(e.deltaY < 0 ? 1 : -1, { x: e.clientX, y: e.clientY }); } }, { passive: false });
  stage.addEventListener('keydown', (e) => {
    if (e.key === '+' || e.key === '=') step(1);
    else if (e.key === '-') step(-1);
    else if (e.key === '0') set(0);
    else if (e.key === '1') set(1);
    else return;
    e.preventDefault();
  });
  let drag = null;
  stage.addEventListener('pointerdown', (e) => {
    if (e.button !== 0 || e.pointerType === 'touch' || !stage.classList.contains('is-large')) return;
    drag = { x: e.clientX + stage.scrollLeft, y: e.clientY + stage.scrollTop };
    stage.setPointerCapture(e.pointerId);
    stage.classList.add('is-dragging');
  });
  stage.addEventListener('pointermove', (e) => { if (drag) { stage.scrollLeft = clamp(drag.x - e.clientX, 0, stage.scrollWidth); stage.scrollTop = clamp(drag.y - e.clientY, 0, stage.scrollHeight); } });
  for (const type of ['pointerup', 'pointercancel']) stage.addEventListener(type, () => { drag = null; stage.classList.remove('is-dragging'); });
  const ro = new ResizeObserver(() => { if (!zoom) set(0); });
  ro.observe(stage);
  root.setSource(o.src || null);
  return root;
}
