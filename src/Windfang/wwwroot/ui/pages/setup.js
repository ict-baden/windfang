// SPDX-License-Identifier: MIT
// Erste Einrichtung: Einrichtungscode → Installation → Verwalterkonto. Danach geht es angemeldet weiter mit den ersten Schritten (setup-next.js).

import { t, onLangChange, getLanguage, h, api, store, form, wizard, passwordRules, notice, LANGUAGES, fmt } from '../kit.js';
import { gate } from '../session.js';
import { timeZoneOptions } from './operations-settings.js';

const ENVIRONMENTS = ['production', 'test', 'development', 'other'];

/**
 * Zeigt den Einrichtungsassistenten.
 * @param {HTMLElement} root
 * @returns {Promise<object>} der neue Verwalter, schon angemeldet
 */
export async function setup(root) {
  const server = await api.get('/setup');
  const s = server.suggested;
  /** Eingaben über Schritte und Sprachwechsel hinweg. */
  const data = { code: '', instanceName: s.instanceName, publicUrl: s.publicUrl, language: null, timeZone: s.timeZone, environmentKind: 'production', environmentName: null, environmentColor: null, userName: 'admin', displayName: '', email: null, password: '', repeat: '' };
  return new Promise((resolve) => {
    let step = 'code';
    let current = null;
    /** Merkt sich die Eingaben, wie sie dastehen: auch ungültige und das Kennwort. */
    const remember = () => { if (current) Object.assign(data, current.raw()); };

    function draw() {
      const want = step;
      document.title = t('ui.setup.title') + ' – ' + (store.info?.product || 'Windfang');
      /** Prüft das Formular des Schritts und merkt sich die Werte. */
      const take = () => { const v = current.getValues(); if (!v.ok) return false; Object.assign(data, v.values); return true; };
      const steps = [
        { id: 'code', label: 'ui.setup.code', render() {
          step = 'code';
          current = form({ values: data, fields: [{ name: 'code', type: 'text', label: 'ui.setup.codeLabel', mono: true, example: 'ABCD-EFGH-JKLM' }] });
          return h('div', { class: 'stack' }, h('p', {}, t('ui.setup.codeText')), h('ul', { class: 'plain-list' }, h('li', {}, t('ui.setup.codeConsole')), h('li', {}, t('ui.setup.codeFile'), ' ', h('code', { class: 'mono' }, 'einrichtungscode.txt'))), current);
        }, async next() {
          if (!take()) return false;
          await api.post('/setup/verify', { code: data.code });
          return true;
        } },
        { id: 'instance', label: 'ui.setup.instance', render() {
          step = 'instance';
          current = form({
            columns: 2, values: { ...data, language: data.language || getLanguage() },
            fields: [
              { name: 'instanceName', type: 'text', label: 'settings.operations.general.instanceName', help: 'settings.operations.general.instanceName.description', maxLength: 80, wide: true },
              { name: 'publicUrl', type: 'url', label: 'settings.operations.general.publicUrl', help: 'settings.operations.general.publicUrl.description', maxLength: 500, optional: true, wide: true },
              { name: 'language', type: 'select', label: 'settings.operations.general.defaultLanguage', options: LANGUAGES.map(l => ({ value: l, text: fmt.languageName(l) })) },
              { name: 'timeZone', type: 'select', label: 'settings.operations.general.timeZone', options: server.timeZones?.length ? server.timeZones.map(z => ({ value: z, text: z.replaceAll('_', ' ') })) : timeZoneOptions([s.timeZone]) },
              { name: 'environmentKind', field: 'environment.kind', type: 'select', label: 'settings.operations.general.environmentKind', help: 'settings.operations.general.environmentKind.description', options: ENVIRONMENTS.map(x => ({ value: x, label: 'settings.operations.general.environmentKind.' + x })), wide: true },
              { name: 'environmentName', field: 'environment.name', type: 'text', label: 'settings.operations.general.environmentName', maxLength: 40, optional: true, visibleIf: (v) => v.environmentKind !== 'production' },
              { name: 'environmentColor', field: 'environment.color', type: 'color', label: 'settings.operations.general.environmentColor', optional: true, visibleIf: (v) => v.environmentKind !== 'production' },
            ],
          });
          return h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('ui.setup.instanceText', { database: { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[server.database.kind] || server.database.kind })), current);
        }, next: take },
        { id: 'admin', label: 'ui.setup.admin', render() {
          step = 'admin';
          const rules = passwordRules(server.passwordPolicy);
          const check = (v) => rules.update(v.password, v.userName);
          current = form({
            columns: 2, values: { ...data }, onChange: (_, v) => check(v),
            fields: [
              { name: 'userName', field: 'admin.userName', type: 'text', label: 'security.field.userName', maxLength: 100, autocomplete: 'username' },
              { name: 'displayName', field: 'admin.displayName', type: 'text', label: 'security.field.displayName', maxLength: 200, autocomplete: 'name' },
              { name: 'email', field: 'admin.email', type: 'email', label: 'security.field.email', maxLength: 254, optional: true, autocomplete: 'email', wide: true },
              { name: 'password', field: 'admin.password', type: 'password', label: 'ui.login.password' },
              { name: 'repeat', type: 'password', label: 'ui.password.repeat', validate: (v, all) => (v === all.password ? null : 'ui.password.mismatch') },
            ],
          });
          current.setRaw(data);
          check(data);
          current.append(rules);
          return h('div', { class: 'stack' }, h('p', { class: 'muted' }, t('ui.setup.adminText')), current);
        }, next: take },
      ];
      const wiz = wizard({
        steps, start: want, leave: remember, finishLabel: 'ui.setup.finish',
        onFinish: async () => {
          const isTest = data.environmentKind !== 'production';
          try {
            const me = await api.post('/setup', {
              code: data.code, instanceName: data.instanceName, publicUrl: data.publicUrl || null, language: data.language, timeZone: data.timeZone,
              environment: { kind: data.environmentKind, name: isTest ? data.environmentName || null : null, color: isTest ? data.environmentColor || null : null },
              admin: { userName: data.userName, displayName: data.displayName, email: data.email || null, password: data.password },
            });
            off();
            location.hash = '#/erste-schritte';
            resolve(me);
          } catch (e) {
            if (e.key === 'security.setupDone') { location.reload(); return; }
            if (!e.fields) throw e;
            // Feldfehler: zu dem Schritt, in dem das Feld steht
            const names = Object.keys(e.fields);
            const to = names.some(n => n.startsWith('admin')) ? 'admin' : names.includes('code') ? 'code' : 'instance';
            wiz.goTo(to);
            const rest = current.setErrors(e);
            if (rest.length) wiz.showError(rest.join(' '));
          }
        },
      });
      gate(root, h('div', { class: 'stack' }, h('h1', { class: 'gate-title' }, t('ui.setup.title')), store.info.insecureTransport ? notice('warning', t('ui.setup.insecure')) : null, wiz), { wide: true, name: false });
      current.focusFirst();
    }
    const off = onLangChange(() => { remember(); draw(); });
    draw();
  });
}
