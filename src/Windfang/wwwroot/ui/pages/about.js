// SPDX-License-Identifier: MIT
// Über das Programm: Version, Hersteller, Lizenzhinweise fremder Bestandteile.

import { environmentName, isMarked } from '../session.js';
import { t, h, api, replace, store, kv, appIcon, card, pageHeader, link, button, loading, errorNotice, shortcuts } from '../kit.js';

const repository = 'https://github.com/ict-baden/windfang';

export default {
  id: 'about', route: '/info', narrow: true,
  render(el, ctx) {
    ctx.title(t('ui.nav.about'));
    const { info } = store;
    const box = h('div');
    const show = async () => {
      replace(box, loading());
      try {
        const text = await (await api.blob('/third-party-notices', { signal: ctx.signal })).text();
        replace(box, h('pre', { class: 'license-text', tabindex: '0', 'aria-label': t('ui.about.licenses') }, text));
      } catch (e) { replace(box, errorNotice(e, show)); }
    };
    replace(box, button({ label: 'ui.about.showLicenses', icon: 'file', onClick: show }));
    el.append(pageHeader({ title: t('ui.nav.about') }),
      card({ body: h('div', { class: 'about' }, appIcon(56), h('div', {}, h('h2', {}, info.product + ' ' + (info.version || '')), h('p', { class: 'about-claim' }, t('ui.about.claim')),
        kv([{ label: t('settings.operations.general.instanceName'), value: info.instanceName }, isMarked(info.environment) ? { label: t('settings.operations.general.environmentKind'), value: environmentName(info.environment) } : null]),
        h('p', { class: 'about-copy' }, '© 2026 ICT Baden GmbH · ', link('https://ict-baden.de/', 'ict-baden.de')),
        h('p', { class: 'muted' }, t('ui.about.noTelemetry')),
        h('p', { class: 'row' }, link('https://ict-baden.de/impressum/', t('ui.about.imprint')), link(repository + '/blob/main/docs/data-and-privacy.md', t('ui.about.privacy')),
          link(repository + '/blob/main/SUPPORT.md', t('ui.about.support')), link(repository, t('ui.about.source'))),
        h('div', { class: 'row' }, h('a', { href: '/api/v1/openapi.json', class: 'btn btn-small', target: '_blank', rel: 'noopener' }, t('ui.about.api')), button({ label: 'ui.keys.title', icon: 'keyboard', size: 'small', onClick: () => shortcuts() })))) }),
      card({ title: t('ui.about.licenses'), body: [h('p', { class: 'muted' }, t('ui.about.licensesText')), box] }));
  },
};
