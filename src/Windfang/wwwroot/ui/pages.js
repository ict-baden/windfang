// SPDX-License-Identifier: MIT
// Alle Seiten der Oberfläche. Ein Modul trägt hier seine Dateien ein; die Datei liefert als Vorgabe eine Seite oder eine Liste
// (Beispiel in KIT.md). Beim Laden meldet sie auch Suchquellen und Befehle an.

import overview from './pages/overview.js';
import send from './pages/send.js';
import shipments from './pages/shipments.js';
import approval from './pages/approval.js';
import pickup from './pages/pickup.js';
import slip from './pages/slip.js';
import routes from './pages/routes.js';
import filetypes from './pages/filetypes.js';
import scanners from './pages/scanners.js';
import reports from './pages/reports.js';
import account from './pages/security-account.js';
import users from './pages/security-users.js';
import groups from './pages/security-groups.js';
import roles from './pages/security-roles.js';
import sessions from './pages/security-sessions.js';
import apiClients from './pages/security-api-clients.js';
import providers from './pages/security-providers.js';
import audit from './pages/audit.js';
import settings from './pages/operations-settings.js';
import events from './pages/operations-events.js';
import alerts from './pages/operations-alerts.js';
import alertHistory from './pages/operations-alert-history.js';
import mail from './pages/operations-mail.js';
import announcements from './pages/operations-announcements.js';
import tasks from './pages/operations-tasks.js';
import backup from './pages/operations-backup.js';
import access from './pages/operations-access.js';
import system from './pages/operations-system.js';
import about from './pages/about.js';
import setupNext from './pages/setup-next.js';

/**
 * Bereiche der Seitenleiste in ihrer Reihenfolge (ARCHITEKTUR.md Abschnitt 9). Bereiche ohne sichtbare Seite erscheinen nicht; so entsteht aus einer Liste die Seitenleiste von
 * Büro- und Anlagenseite (oben) und die der Verwaltung.
 */
export const SECTIONS = [
  { id: 'overview', label: 'ui.nav.overview', icon: 'home' },
  { id: 'send', label: 'ui.nav.send', icon: 'send' },
  { id: 'approval', label: 'ui.nav.approval', icon: 'stamp' },
  { id: 'pickup', label: 'ui.nav.pickup', icon: 'pickup' },
  { id: 'routes', label: 'ui.nav.routes', icon: 'route' },
  { id: 'scanners', label: 'ui.nav.scanners', icon: 'scan' },
  { id: 'shipments', label: 'ui.nav.shipments', icon: 'package' },
  { id: 'reports', label: 'ui.nav.reports', icon: 'report' },
  { id: 'users', label: 'ui.nav.users', icon: 'users' },
  { id: 'operations', label: 'ui.nav.operations', icon: 'settings' },
];

/** Alle Seiten. */
export const PAGES = [
  overview, send, shipments, approval, pickup, slip, routes, filetypes, scanners, reports, account, users, groups, roles, sessions, apiClients, providers, audit, settings, events, alerts, alertHistory, mail,
  announcements, tasks, backup, access, system, about, setupNext,
].flat();
