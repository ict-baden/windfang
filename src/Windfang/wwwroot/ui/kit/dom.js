// SPDX-License-Identifier: MIT
// Elemente bauen (ohne innerHTML, CSP-sicher). Beschreibung: ui/KIT.md.

import { icon } from '../icons.js';
import { safeUrl } from '../util.js';

const SVG_NS = 'http://www.w3.org/2000/svg';
let uid = 0;
/** Eindeutige ID für Elemente (Präfix + Zähler). */
export function uniqueId(prefix = 'k') {
  return prefix + '-' + (++uid);
}

// ---------- Elemente ----------

/**
 * Baut ein Element. Attribute: class (Text oder Liste), text, style (Objekt, CSSOM), dataset, on<Ereignis> (Funktion),
 * href/src (nur http/https, #… oder /…), boolesche Attribute (true/false), alles andere als Text. innerHTML ist verboten.
 * Kinder: Text, Zahl, Node, Listen davon; null/false/undefined werden übersprungen.
 * @param {string} tag
 * @param {Record<string, any>|Node|string|null} [attrs]
 * @param {...any} children
 * @returns {HTMLElement}
 * @example h('button', { class: 'btn', onClick: save }, t('ui.common.save'))
 */
export function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  if (attrs != null && (typeof attrs !== 'object' || attrs instanceof Node || Array.isArray(attrs))) {
    children.unshift(attrs);
    attrs = null;
  }
  if (attrs) setAttrs(el, attrs, false);
  appendChildren(el, children);
  return el;
}

/**
 * Wie h(), aber im SVG-Namensraum (für eigene Grafiken).
 * @param {string} tag
 * @param {Record<string, any>} [attrs]
 * @param {...any} children
 * @returns {SVGElement}
 */
export function svg(tag, attrs, ...children) {
  const el = document.createElementNS(SVG_NS, tag);
  if (attrs) setAttrs(el, attrs, true);
  appendChildren(el, children);
  return el;
}

function setAttrs(el, attrs, isSvg) {
  for (const [k, v] of Object.entries(attrs)) {
    if (v == null || v === false) continue;
    if (k === 'innerHTML' || k === 'outerHTML' || k === 'srcdoc' || k === 'insertAdjacentHTML') throw new Error('kit.h: ' + k + ' ist nicht erlaubt');
    if (k === 'class' || k === 'className') {
      const c = Array.isArray(v) ? v.filter(Boolean).join(' ') : String(v);
      if (c) el.setAttribute('class', c);
    } else if (k === 'text') el.textContent = String(v);
    else if (k === 'style') {
      if (typeof v !== 'object') throw new Error('kit.h: style nur als Objekt (CSP)');
      for (const [p, val] of Object.entries(v)) {
        if (val == null) continue;
        if (p.startsWith('--') || p.includes('-')) el.style.setProperty(p, String(val)); else el.style[p] = val;
      }
    } else if (k === 'dataset') Object.assign(el.dataset, v);
    else if (k.startsWith('on') && typeof v === 'function') el.addEventListener(k.slice(2).toLowerCase(), v);
    else if (k === 'href' || k === 'src' || k === 'xlink:href') {
      const u = safeHref(v);
      if (u) el.setAttribute(k, u);
    } else if (!isSvg && k === 'value' && 'value' in el) el.value = v;
    else if (!isSvg && (k === 'checked' || k === 'selected' || k === 'indeterminate')) el[k] = !!v;
    else if (v === true) el.setAttribute(k, '');
    else el.setAttribute(k, String(v));
  }
}

function safeHref(v) {
  const s = String(v);
  if (s.startsWith('#') || (s.startsWith('/') && !s.startsWith('//'))) return s;
  if (s.startsWith('blob:')) return s;
  return safeUrl(s);
}

function appendChildren(el, children) {
  for (const c of children) {
    if (c == null || c === false || c === true) continue;
    if (Array.isArray(c)) appendChildren(el, c);
    else if (c instanceof Node) el.append(c);
    else el.append(document.createTextNode(String(c)));
  }
}

/**
 * Hängt Kinder an ein Element an. Wie el.append(), aber null/false/undefined werden übersprungen (el.append(null) würde
 * den Text „null“ zeigen) und Listen flachgeklopft.
 * @param {Element} el
 * @param {...any} children
 */
export function add(el, ...children) {
  appendChildren(el, children);
  return el;
}

/** Leert ein Element und füllt es neu (überspringt null/false wie add()). */
export function replace(el, ...children) {
  el.replaceChildren();
  appendChildren(el, children);
  return el;
}

/**
 * Link nach außen: nur http/https, neues Fenster, rel="noopener noreferrer". Andere Adressen werden reiner Text.
 * @param {string} href
 * @param {string|Node} text
 */
export function link(href, text) {
  const u = safeUrl(href);
  if (!u) return h('span', {}, text);
  return h('a', { href: u, target: '_blank', rel: 'noopener noreferrer', class: 'ext' }, text, icon('external', { size: 13 }));
}
