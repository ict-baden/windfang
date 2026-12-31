// SPDX-License-Identifier: MIT
// Baum mit Nachladen, Tastatur und Ziehen und Ablegen. Beschreibung: ui/KIT.md.

import { t } from '../i18n.js';
import { icon } from '../icons.js';
import { isAbort } from '../api.js';
import { h, add as addTo } from './dom.js';
import { announce, button, errorText, spinner } from './controls.js';
import { droppedFiles } from './media.js';

/** Baut aus einer flachen Liste ({ id, parentId }) die Funktion load(node) für tree(). */
export function treeFromList(list) {
  const by = new Map();
  const ids = new Set(list.map(n => n.id));
  for (const n of list) {
    const p = n.parentId != null && ids.has(n.parentId) ? n.parentId : null;
    if (!by.has(p)) by.set(p, []);
    by.get(p).push(n);
  }
  return { load: async (n) => by.get(n ? n.id : null) || [], hasChildren: (n) => by.has(n.id) };
}

/**
 * Baum mit Nachladen und Tastatur nach dem WAI-ARIA-Muster (Pfeile, Pos1/Ende, Enter, F2, Kontextmenü).
 * Ziehen und Ablegen: canDrop(ziel, daten) prüft, onDrop(ziel, daten) führt aus. Für die Tastatur gibt es denselben Weg über
 * Strg+X (ausschneiden) und Strg+V (einfügen). Gezogene Zeilen anderer Bausteine kommen über das Feld dragType an.
 * @param {{load: (node: any|null) => Promise<any[]>, render?: (node: any, state: {open: boolean}) => any, onSelect?: (node: any) => void,
 *   hasChildren?: (node: any) => boolean, key?: (node: any) => string, name?: (node: any) => string, label?: string, maxHeight?: string,
 *   selected?: string, path?: string[], aside?: (node: any) => any, onRename?: (node: any) => void, onMenu?: (node: any, anchor: HTMLElement) => void,
 *   draggable?: (node: any) => boolean, dragType?: string, canDrop?: (target: any|null, data: any) => boolean,
 *   onDrop?: (target: any|null, data: any) => void|Promise<void>, frame?: boolean}} o
 *   load(null) liefert die Wurzeln; selected: Schlüssel des gewählten Knotens; path: Schlüssel der Eltern von oben (werden aufgeklappt);
 *   aside: Inhalt rechts in der Zeile
 * @returns {HTMLElement & {reload: (key?: string) => Promise<void>, selected: () => any, select: (key: string, path?: string[]) => Promise<boolean>, refresh: () => void}}
 */
export function tree(o) {
  const keyOf = o.key || ((n) => String(n.id));
  const nameOf = o.name || ((n) => String(n.name ?? n.label ?? keyOf(n)));
  const hasKids = o.hasChildren || ((n) => !!n.hasChildren);
  const dragType = o.dragType || 'application/x-windfang-node';
  const ul = h('ul', { class: 'tree', role: 'tree', 'aria-label': o.label });
  const wrap = /** @type {any} */ (h('div', { class: ['tree-wrap', o.frame === false && 'tree-plain'] }, ul));
  if (o.maxHeight) wrap.style.maxHeight = o.maxHeight;
  let selectedLi = null;
  let cut = null;
  /** Aufgeklappte Schlüssel, damit reload() den Zustand behält. */
  const openKeys = new Set(o.path || []);

  async function loadInto(list, node, level) {
    if (!list.childElementCount) list.replaceChildren(h('li', { role: 'none', class: 'tree-note' }, spinner({ small: true }), h('span', {}, t('ui.common.loading'))));
    try {
      const kids = await o.load(node);
      const focusedKey = list.contains(document.activeElement) ? document.activeElement.closest('[role=treeitem]')?.dataset.key : null;
      if (!kids?.length) list.replaceChildren(h('li', { role: 'none', class: 'tree-note muted' }, t('ui.tree.empty')));
      else list.replaceChildren(...kids.map(n => item(n, level)));
      await Promise.all([...list.children].filter(li => li._node && li.hasAttribute('aria-expanded') && openKeys.has(li.dataset.key)).map(li => toggle(li, true)));
      if (focusedKey) find(focusedKey)?.focus({ preventScroll: true });
    } catch (e) {
      if (isAbort(e)) return;
      list.replaceChildren(h('li', { role: 'none', class: 'tree-note tree-error' }, h('span', {}, errorText(e)),
        button({ label: 'ui.common.retry', size: 'small', onClick: () => loadInto(list, node, level) })));
    }
    if (list === ul) ensureTabStop();
  }

  function label(li) {
    const open = li.getAttribute('aria-expanded') === 'true';
    li._label.replaceChildren();
    addTo(li._label, o.render ? o.render(li._node, { open }) : [icon(open ? 'folderOpen' : 'folder', { size: 16 }), h('span', { class: 'tree-text' }, nameOf(li._node))]);
    if (li._aside) { li._aside.replaceChildren(); addTo(li._aside, o.aside(li._node)); }
  }

  function item(n, level) {
    const expandable = hasKids(n);
    const isSel = selectedKey === keyOf(n);
    const li = /** @type {any} */ (h('li', {
      role: 'treeitem', 'aria-level': String(level), 'aria-expanded': expandable ? 'false' : undefined, 'aria-label': nameOf(n),
      'aria-selected': String(isSel), tabindex: isSel ? '0' : '-1', dataset: { key: keyOf(n) },
    }));
    li._node = n;
    li._level = level;
    li._label = h('span', { class: 'tree-label' });
    li._aside = o.aside ? h('span', { class: 'tree-aside' }) : null;
    const tw = h('span', { class: 'tree-tw', 'aria-hidden': 'true' }, expandable ? icon('chevronRight', { size: 14 }) : null);
    const row = h('div', { class: 'tree-row' }, tw, li._label, li._aside);
    row.style.paddingInlineStart = (4 + (level - 1) * 16) + 'px';
    row.addEventListener('click', (e) => {
      if (e.target.closest('button, a, input, select')) return;
      if (expandable && tw.contains(/** @type {Node} */ (e.target))) toggle(li);
      else { select(li); if (expandable && li.getAttribute('aria-expanded') === 'false') toggle(li); }
      li.focus({ preventScroll: true });
    });
    row.addEventListener('contextmenu', (e) => { if (o.onMenu) { e.preventDefault(); select(li); o.onMenu(n, row); } });
    if (o.draggable?.(n)) {
      row.draggable = true;
      row.addEventListener('dragstart', (e) => {
        e.dataTransfer.setData(dragType, JSON.stringify({ kind: 'node', keys: [keyOf(n)] }));
        e.dataTransfer.effectAllowed = 'move';
        dragging = { kind: 'node', keys: [keyOf(n)], node: n, row };
      });
      row.addEventListener('dragend', () => { dragging = null; });
    }
    if (o.onDrop) dropTarget(row, () => n, li);
    if (isSel) selectedLi = li;
    li.append(row);
    label(li);
    return li;
  }

  // ----- Ziehen und Ablegen -----
  let dragging = null;

  function dropTarget(el, nodeOf, li) {
    let openTimer = null;
    let depth = 0;
    const leave = () => { depth = 0; clearTimeout(openTimer); el.classList.remove('is-drop'); };
    const accepts = (e) => {
      const types = e.dataTransfer?.types || [];
      if (!types.includes(dragType) && !types.includes('Files')) return false;
      // Neu gezeichnet: das Ende des Ziehens hat niemand mehr gemeldet
      if (dragging && !dragging.row.isConnected) dragging = null;
      // Während des Ziehens sind die Daten verborgen; eigene Knoten kennen wir trotzdem
      return !dragging || o.canDrop?.(nodeOf(), dragging) !== false;
    };
    el.addEventListener('dragenter', (e) => {
      if (!accepts(e)) return;
      e.preventDefault();
      if (depth++ === 0) {
        el.classList.add('is-drop');
        if (li?.getAttribute('aria-expanded') === 'false') openTimer = setTimeout(() => toggle(li, true), 700);
      }
    });
    el.addEventListener('dragover', (e) => { if (accepts(e)) { e.preventDefault(); e.stopPropagation(); e.dataTransfer.dropEffect = e.dataTransfer.types.includes('Files') ? 'copy' : 'move'; } });
    el.addEventListener('dragleave', () => { if (--depth <= 0) leave(); });
    el.addEventListener('drop', async (e) => {
      leave();
      if (!accepts(e)) return;
      e.preventDefault();
      e.stopPropagation();
      const files = [...(e.dataTransfer.files || [])];
      // dropped: dasselbe samt dem Inhalt gezogener Ordner
      let data = files.length ? { kind: 'files', files, dropped: droppedFiles(e.dataTransfer) } : null;
      if (!data) try { data = JSON.parse(e.dataTransfer.getData(dragType)); } catch { return; }
      if (dragging) data = { ...data, node: dragging.node };
      dragging = null;
      if (o.canDrop && !o.canDrop(nodeOf(), data)) return;
      await o.onDrop(nodeOf(), data);
    });
  }
  if (o.onDrop) dropTarget(wrap, () => null, null);

  async function toggle(li, force) {
    const open = li.getAttribute('aria-expanded') === 'true';
    const next = force ?? !open;
    if (next === open) return;
    li.setAttribute('aria-expanded', String(next));
    if (next) openKeys.add(li.dataset.key); else openKeys.delete(li.dataset.key);
    label(li);
    let group = li.querySelector(':scope > ul');
    if (next) {
      const fresh = !group;
      if (fresh) { group = h('ul', { role: 'group' }); li.append(group); }
      group.hidden = false;
      if (fresh) await loadInto(group, li._node, li._level + 1);
    } else if (group) group.hidden = true;
  }

  let selectedKey = o.selected ?? null;
  function mark(li) {
    if (selectedLi && selectedLi !== li) selectedLi.setAttribute('aria-selected', 'false');
    selectedLi = li;
    selectedKey = li.dataset.key;
    li.setAttribute('aria-selected', 'true');
    for (const x of ul.querySelectorAll('[role=treeitem][tabindex="0"]')) x.tabIndex = -1;
    li.tabIndex = 0;
  }
  function select(li) {
    mark(li);
    o.onSelect?.(li._node);
  }

  const find = (key) => [...ul.querySelectorAll('[role=treeitem]')].find(li => li.dataset.key === key) || null;
  const visibleItems = () => [...ul.querySelectorAll('[role=treeitem]')].filter(li => !li.parentElement.closest('ul[hidden]'));

  function ensureTabStop() {
    if (!ul.querySelector('[role=treeitem][tabindex="0"]')) {
      const first = ul.querySelector('[role=treeitem]');
      if (first) first.tabIndex = 0;
    }
  }

  let typed = '';
  let typedAt = 0;
  ul.addEventListener('keydown', (e) => {
    const li = /** @type {any} */ (e.target)?.closest?.('[role=treeitem]');
    if (!li || e.target !== li) return;
    const items = visibleItems();
    const i = items.indexOf(li);
    const focus = (x) => { if (!x) return; for (const y of ul.querySelectorAll('[role=treeitem][tabindex="0"]')) y.tabIndex = -1; x.tabIndex = 0; x.focus(); };
    const expandable = li.hasAttribute('aria-expanded');
    const mod = e.ctrlKey || e.metaKey;
    if (mod && e.key.toLowerCase() === 'x' && o.onDrop && o.draggable?.(li._node)) {
      e.preventDefault();
      ul.querySelector('.is-cut')?.classList.remove('is-cut');
      cut = { kind: 'node', keys: [keyOf(li._node)], node: li._node };
      li.firstElementChild.classList.add('is-cut');
      announce(t('ui.tree.cut', { name: nameOf(li._node) }));
      return;
    }
    if (mod && e.key.toLowerCase() === 'v' && cut) {
      e.preventDefault();
      if (o.canDrop && !o.canDrop(li._node, cut)) { announce(t('ui.tree.cannotDrop', { name: nameOf(li._node) }), { assertive: true }); return; }
      const data = cut;
      cut = null;
      ul.querySelector('.is-cut')?.classList.remove('is-cut');
      o.onDrop(li._node, data);
      return;
    }
    switch (e.key) {
      case 'ArrowDown': e.preventDefault(); focus(items[i + 1]); break;
      case 'ArrowUp': e.preventDefault(); focus(items[i - 1]); break;
      case 'Home': e.preventDefault(); focus(items[0]); break;
      case 'End': e.preventDefault(); focus(items[items.length - 1]); break;
      case 'ArrowRight':
        e.preventDefault();
        if (expandable && li.getAttribute('aria-expanded') === 'false') toggle(li, true);
        else if (expandable) focus(li.querySelector(':scope > ul > [role=treeitem]'));
        break;
      case 'ArrowLeft':
        e.preventDefault();
        if (expandable && li.getAttribute('aria-expanded') === 'true') toggle(li, false);
        else focus(li.parentElement.closest('[role=treeitem]'));
        break;
      case 'Enter': case ' ': e.preventDefault(); select(li); break;
      case 'F2': if (o.onRename) { e.preventDefault(); o.onRename(li._node); } break;
      case 'ContextMenu': if (o.onMenu) { e.preventDefault(); select(li); o.onMenu(li._node, li.firstElementChild); } break;
      default:
        if (e.key.length === 1 && !mod && !e.altKey) {
          // Anfangsbuchstaben springen zum nächsten passenden Eintrag
          typed = Date.now() - typedAt < 700 ? typed + e.key.toLowerCase() : e.key.toLowerCase();
          typedAt = Date.now();
          const order = [...items.slice(typed.length > 1 ? i : i + 1), ...items.slice(0, i + 1)];
          const hit = order.find(x => nameOf(x._node).toLowerCase().startsWith(typed));
          if (hit && e.key !== '/') { e.preventDefault(); focus(hit); }
        }
    }
  });

  wrap.reload = async (key) => {
    const li = key != null ? find(key) : null;
    if (li) {
      const group = li.querySelector(':scope > ul');
      if (group) await loadInto(group, li._node, li._level + 1);
    } else await loadInto(ul, null, 1);
  };
  wrap.selected = () => selectedLi?._node ?? null;
  wrap.select = async (key, path = []) => {
    for (const k of path) { const p = find(k); if (p?.hasAttribute('aria-expanded')) await toggle(p, true); }
    const li = find(key);
    if (!li) { selectedKey = key; return false; }
    mark(li);
    li.scrollIntoView({ block: 'nearest' });
    return true;
  };
  wrap.refresh = () => { for (const li of ul.querySelectorAll('[role=treeitem]')) label(li); };
  loadInto(ul, null, 1);
  return wrap;
}
