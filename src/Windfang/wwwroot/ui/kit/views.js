// SPDX-License-Identifier: MIT
// Gespeicherte Ansichten: Name für Filter, Sortierung und Spalten. Sie liegen in den Vorlieben der
// Person. Benutzt von dataList().

import { t } from '../i18n.js';
import { prefs } from '../store.js';
import { dialog, toast } from './dialog.js';
import { form } from './form.js';

/** Speicher der Ansichten einer Liste. Eine Ansicht: { id, name, query, columns }. */
export function personalViews(id) {
  const key = 'views.' + id;
  const items = () => prefs.get(key) || [];
  return {
    items,
    async save(v) {
      const saved = { id: 'v' + Date.now().toString(36), name: v.name, query: v.query, columns: v.columns };
      await prefs.set(key, [...items().filter(x => x.name.toLowerCase() !== v.name.toLowerCase()), saved]);
      return saved;
    },
    async remove(v) {
      const rest = items().filter(x => x.id !== v.id);
      await prefs.set(key, rest.length ? rest : null);
    },
  };
}

/**
 * Fragt nach dem Namen und speichert. Ein vorhandener Name überschreibt die alte Ansicht.
 * @param {object} store Speicher
 * @param {object|null} current offene Ansicht, deren Name vorgeschlagen wird
 * @param {() => {query: object, columns?: string[]}} content was gespeichert wird
 * @returns {Promise<object|null>} die gespeicherte Ansicht oder null
 */
export async function askView(store, current, content) {
  const f = form({
    values: { name: current?.name },
    fields: [{ name: 'name', type: 'text', label: 'ui.view.name', maxLength: 60, help: 'ui.view.nameHelp' }],
  });
  const saved = await dialog({
    title: t('ui.view.saveTitle'), icon: 'save', size: 'small', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      return v.ok ? store.save({ ...content(), ...v.values }) : false;
    } }],
  }).closed;
  if (saved) toast(t('ui.view.saved', { name: saved.name }), 'success');
  return saved || null;
}
