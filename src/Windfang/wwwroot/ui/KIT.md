# Bausteine der Oberfläche

Statische ES-Module ohne Build-Schritt. Seiten holen alles aus `ui/kit.js`; die genauen Parameter stehen als JSDoc an jeder Funktion. Diese Datei zeigt, was es gibt und wie eine Seite entsteht. Sie wird nicht mit ausgeliefert.

## Aufbau

| Datei | Aufgabe |
|---|---|
| `app.js` | Start, Hash-Router, Tastatur, Schutz vor verlorenen Eingaben |
| `shell.js`, `palette.js` | Rahmen (Seitenleiste, Kopf, Hinweise) und Suche `Strg+K` |
| `session.js` | Anmeldung, Neuanmeldung im Dialog, Sprache und Design, Kennzeichen der Seite (`sideBadge`) |
| `confirmation.js`, `confirmed.js` | erneutes Ausweisen, etwa für die Notfreigabe |
| `store.js` | angemeldete Person (`store.me`), Serverangaben (`store.info`, darin `side`: `office`, `plant` oder `management`), `can(recht)`, `canOnRoute(recht)`, `prefs` |
| `api.js` | alle HTTP-Aufrufe, `ApiError`, eigene Fehlercodes `UI_ERRORS` |
| `live.js` | Live-Ereignisse über eine gemeinsame Verbindung |
| `i18n.js` | Texte (`t`), Zahlen und Zeiten (`fmt`) |
| `registry.js` | Anmeldestellen für Einstellungen, Suche und Befehle |
| `pages.js` | Liste der Bereiche und Seiten |
| `util.js` | reine Hilfen ohne DOM, getestet in `tests/ui/util.test.mjs` |
| `kit/*.js` | Bausteine, nach Thema getrennt |

## Eine Seite

```js
// SPDX-License-Identifier: MIT
// Beispiel: Liste mit Live-Aktualisierung.

import { t, api, dataList, pageHeader } from '../kit.js';

export default {
  id: 'beispiel.items',
  route: '/beispiel/:id?',
  nav: { section: 'operations', label: 'ui.nav.items', icon: 'box', order: 50, permission: 'example.view' },
  render(el, ctx) {
    el.append(pageHeader({ title: t('ui.nav.items') }), dataList({
      id: 'beispiel.items', ctx, path: '/items', live: 'items', sort: 'name',
      columns: [
        { key: 'name', label: 'example.field.name', primary: true, sort: true },
        { key: 'updatedAt', label: 'example.field.updated', format: 'datetime', sort: 'updated' },
      ],
    }));
  },
};
```

Danach in `pages.js` importieren und in `PAGES` aufnehmen. Eine Datei darf auch eine Liste von Seiten liefern.

| Feld | Bedeutung |
|---|---|
| `id` | eindeutig |
| `route` | Weg hinter `#`, deutsch, `:name` ist ein Wert, `:name?` darf fehlen, `*name` nimmt den ganzen Rest |
| `nav` | Eintrag in der Seitenleiste; ohne `nav` ist die Seite nur über Verweise erreichbar. |
| `sides` | auf welchen Seiten des Servers es sie gibt: `['office', 'plant']`. Ohne Angabe: mit `permission` nur in der Verwaltung, sonst überall |
| `right` | nötiges Recht an irgendeiner Strecke auf dieser Seite (`send`, `approve`, `inspect`, `collect`, `view`, `emergency`; Text oder Liste, eines genügt) |
| `permission` | nötiges allgemeines Recht (Text oder Liste, eines genügt), wenn es nicht schon in `nav` steht |
| `parent` | `id` der Seite, die in der Seitenleiste markiert bleibt |
| `narrow` | schmale Spalte für Formulare |

`ctx` gehört zur offenen Seite:

| | |
|---|---|
| `params`, `path`, `query`, `setQuery(q)`, `onQuery(fn)` | Weg und Filter in der Adresse |
| `signal` | bricht laufende Aufrufe beim Verlassen ab; bei jedem `api`-Aufruf mitgeben |
| `onDispose(fn)` | aufräumen: Live-Ereignisse, Zeitgeber |
| `guard(fn)` | `fn()` ist wahr, solange es ungespeicherte Eingaben gibt |
| `onSave(fn)` | `Strg+S` |
| `missing()` | den Eintrag gibt es nicht mehr: Hinweis mit Weg zur Liste. Beim ersten Laden genügt es, den Fehler `common.notFound` durchzulassen |
| `can(recht)`, `title(text)` | Rechte, Titel des Fensters |

Büro, Anlage und Verwaltung benutzen dieselben Dateien; welche Bereiche die Seitenleiste zeigt, ergibt sich aus `sides`, `right` und `permission`. Losgelegt wird mit dem ersten sichtbaren Eintrag. Eine Seite für mehrere Seiten fragt mit `store.info.side`, wo sie ist, und nennt sie mit `sideName(side)`.

Rechte in der Oberfläche blenden nur aus. Geprüft wird auf dem Server.

## Aufrufe

```js
const item = await api.get('/items/' + seg(id), { signal: ctx.signal });
await api.put('/items/' + seg(id), values, { version: item.version });   // If-Match
```

- Kennungen in Wegen immer mit `seg()`, Filter immer über `query`.
- `api.all(weg)` liest eine Liste vollständig. Nötig für Auswahlfelder, aus denen beim Speichern der ganze Satz zurückgeht.
- Fehler sind `ApiError` mit Code, Schlüssel und Feldern. `errorText(e)` macht daraus einen Satz, `toast(e)` und `errorNotice(e, erneut)` zeigen ihn, `form.setErrors(e)` ordnet ihn den Feldern zu.
- `api.blob(weg, { query })` holt eine Datei oder ein Bild, mit `body` als `POST` (Vorschau mit eingegebenen Werten).
- `isAbort(e)` erkennt den Abbruch beim Verlassen; er wird nie gezeigt.
- `background: true` für Aufrufe ohne Zutun der Person: Sie verlängern die Sitzung nicht.
- Eigene Fehler der Oberfläche kommen aus `UI_ERRORS` (`WFG-1900` bis `WFG-1919`, siehe `docs/error-codes.md`).

## Bausteine

| Thema | Funktionen |
|---|---|
| Elemente | `h`, `svg`, `add`, `replace`, `link`, `icon` |
| Seite | `pageHeader`, `card`, `tabs`, `split`, `breadcrumb`, `kv`, `stat`, `statusDot`, `chip`, `chipList` |
| Zustände | `loading`, `spinner`, `progress`, `emptyState`, `notice`, `errorNotice`, `toast`, `announce` |
| Listen | `dataList` für Listen vom Server (Suche, Filter, Ansichten, Spaltenwahl, Sammelaktionen, Export, Nachladen; mit `tile(zeile)` auch als Kacheln, `layout` ist die Vorgabe), `table` für kleine Listen, die vollständig da sind (`select(schlüssel)` am Element setzt die Auswahl von außen), `tree` |
| Eingaben | `form`, `field`, `chipsInput`, `personPicker` (mit `free` auch freie Eingaben wie E-Mail-Adressen, `paste: false` ohne „Liste einfügen“), `periodPicker`, `fileDrop`, `passwordRules` |
| Speichern | `saveBar` für Seiten, `wizard` für mehrere Schritte |
| Dialoge | `dialog`, `confirm`, `confirmDangerous` (Name eintippen), `prompt`, `menu`, `popover` |
| Rechte | `permissionMatrix`, `accessView`; Rechte an einer Strecke: `routeRightsCard` aus `pages/security-route-rights.js` |
| Seiten des Servers | `sideName(side)`, `sideOptions()`, `SIDES` |
| Ausweisen | `confirmationInput({ onReady })`: `el` in den Dialog setzen, `proof()` mit in den Aufruf geben (`null`: noch nicht bestätigt), nach einem Fehler `failed()`, beim Schließen `dispose()` |
| Auswertung | `lineChart`, `sparkline`, `barChart` (Zeitfolge; `integer: true` für Stückzahlen, sonst stehen bei kleinen Mengen Bruchteile an der Achse), `rankChart` (die größten Posten, mit Marke für den Vergleichswert) |
| Vorschau | `preview` |

Feldarten von `form`: `text`, `email`, `url`, `password`, `textarea`, `number`, `int`, `bool`, `select`, `radio`, `multi`, `chips`, `people`, `date`, `datetime`, `color`, `custom` und `heading`.

`dataList` kann mehr als eine Tabelle: `tile(row)` ergänzt die Ansicht als Kacheln (die Wahl merkt sich der Browser), `drag: { type, data(rows) }` macht Zeilen ziehbar, `contextMenu: true` öffnet die Zeilenaktionen mit der rechten Maustaste, `onKey(e, rows)` bekommt Tasten auf der Liste und liefert `true`, wenn es sie verbraucht hat. `restart()` lädt von vorn, `selection()` und `select(keys)` lesen und setzen die Auswahl. `droppedFiles(dataTransfer)` liest abgelegte Dateien samt Ordnern, `menu(anker, einträge, { x, y })` öffnet ein Menü an einer Stelle, `suggestions` schlägt in `chipsInput` Werte vor. Mit `openFirst: true` öffnet die Eingabetaste im Suchfeld den ersten Treffer, auch wenn er noch unterwegs ist. `empty` darf eine Funktion sein; `{ line }` zeigt statt des großen Hinweises nur eine Zeile, wenn die Seite schon anderes zeigt.

## Felder

Ein gesperrtes Feld (`locked`) sagt mit `lockedHint` und `lockedArgs`, warum; bei Einstellungen mit eigenem Recht macht das die Seite selbst.

Felder stehen zu zweit in einer Zeile. `wide` nimmt die ganze, `newRow` beginnt eine neue – nötig, wenn das Feld davor ausgeblendet sein kann.

## Filter und Ansichten einer Liste

- **Viele Filter:** `group` (Sprachschlüssel) gibt dem Menü Überschriften; gleiche Gruppen stehen hintereinander. Bei `text` prüfen `pattern` (RegExp) und `help` (Sprachschlüssel) die Schreibweise, etwa `>=100` für Zahlen.
- **Filterarten:** `text`, `select`, `multi`, `period`, `person` und `pick`. `pick` wählt mehrere Einträge aus dem, was es wirklich gibt: `load(q, query, signal)` liefert `[{ value, label, count }]` zur Suche `q` unter den übrigen Filtern, die Adresse merkt sich Wert und Name (`parsePicks`, `formatPicks`, `picksText`). So bleibt auch ein gelöschter Rechner als Filter lesbar.
- **Ansichten:** `views` sind mitgelieferte. Eigene liegen im Profil der Person.

## Eingaben schützen

Nichts, was jemand eingegeben hat, geht ohne Nachfrage verloren.

- **Seite:** `saveBar` meldet offene Änderungen an; beim Verlassen, Neuladen und beim Sprachwechsel fragt der Rahmen nach. Sie steht hinter allen Reitern, damit sie in jedem sichtbar bleibt. Liegt ein falsches Feld in einem anderen Reiter, holt die Seite ihn nach vorn.
- **Gleichzeitige Änderung:** `onReload(keep)` lädt den neuen Stand. Mit `keep` überträgt `form.rebase(werte)` die eigenen Änderungen darauf (`permissionMatrix` hat dasselbe). Kommt die Änderung über ein Live-Ereignis und ist die Seite bearbeitet, ruft sie `bar.outdated()` auf, statt die neue Version stillschweigend zu übernehmen.
- **Während des Speicherns** lässt sich weiter tippen. Danach nicht neu zeichnen, sondern `form.settle(gesendet)` rufen: Als gespeichert gilt, was abgeschickt wurde, alles Spätere bleibt offen und steht weiter in der Speicherleiste. Felder brauchen dafür einen `name`; `keepFocus` findet sie darüber wieder, samt Schreibmarke. `tests/e2e/saving.test.mjs` prüft das für jede Seite.
- **Auswahl:** Felder der Art `multi` zeigen und behalten auch gesetzte Werte, die nicht in `options` stehen; `textOf` liefert ihren Namen.
- **Dialog:** Esc, X und ein Seitenwechsel fragen nach, sobald ein Formular darin geändert ist; für andere Eingaben `isDirty` angeben. „Abbrechen“ schließt ohne Frage. Mit `dismissable: false` schließen ihn nur seine Knöpfe, und die Seite lässt sich solange nicht wechseln.
- **Assistent:** `leave` läuft vor „Zurück“, `start` nennt den ersten Schritt nach einem Sprachwechsel. `form.raw()` und `form.setRaw()` sichern Eingaben samt Kennwort.

`label`, `help` und ähnliche Angaben der Bausteine sind Sprachschlüssel. Fertige Texte nehmen nur Stellen, bei denen es im JSDoc steht (etwa `title` von `dialog` und `pageHeader`).

## Anmeldestellen

Eine Seitendatei meldet beim Laden an, was außerhalb ihrer Seite erscheint:

```js
registerSearch({ id: 'shipments', label: 'ui.nav.shipments', icon: 'package', right: ['send', 'view'], search: async (q, signal) => [ … ] });
registerSettings({ id: 'operations.mail', extra(el, ctx, setting, form) { … } });   // „Testmail“ unter dem Formular; form.values() liest auch Ungespeichertes
registerCommand({ id: 'users.create', label: 'security.user.create', icon: 'plus', permission: 'users.manage', run: () => createUser(…) });   // words: Sprachschlüssel mit weiteren Suchwörtern
```

- **Rechte:** Suche und Befehle nehmen `permission` und `right` wie eine Seite.
- **Einstellungen:** Jeder neue Bereich bekommt in `pages/operations-settings.js` seinen Platz in einer Gruppe. Bereiche und Felder findet die Suche von selbst, `?feld=<name>` springt zum Feld.
- **Rollen:** Zur Auswahl gehören die Erklärungen: `options: roleOptions(roles)`.

Einstellungen brauchen meist nichts davon: Der Rahmen zeichnet das Formular aus der Beschreibung, die der Server mitliefert.

## Klassen für eigene Inhalte

| Klasse | Wofür |
|---|---|
| `pills`, `pill` (`is-on`) | Reihe von Schaltflächen mit Zahl und Punkt, die eine Liste filtern; schmal lässt sie sich wischen |
| `with-aside`, dazu `aside-wide` | breite Spalte mit Randspalte, schmal untereinander; `aside-cards` stapelt darin Karten, `aside-sticky` hält eine Vorschau beim Blättern im Blick |
| `more-fields` an `details` | seltener gebrauchte Felder eines Formulars |
| `timeline` mit `timeline-when` | Liste von Vorgängen mit Punkt, Text und Zeit rechts |
| `text-critical` | Zahl, die jemand prüfen muss |
| `answer-title`, `answer-text` | die Antwort einer Karte in einem Satz, darunter, was er bedeutet |
| `verdict` mit `tone-…`, darin `verdict-icon` und `verdict-main` | Urteil mit Symbol und farbigem Rand |
| `facts` | Liste ganzer Sätze mit Symbol; `is-warning` je Zeile |
| `side-badge` | Kennzeichen der Seite in Kopfzeile und Anmeldung |
| `command` mit `code-block` | Befehl mit Knopf zum Kopieren daneben |

## Ein Bild, ein Wort

- **Abstände** kommen aus `--gap` (zwischen Karten), `--card-y` und `--card-x` (in der Karte); schmale Fenster stellen sie einmal um. Eine Karte bekommt keinen eigenen Innenabstand.
- **Schrift:** Titel der Seite 24 px, Antwort einer Karte 22 px (`answer-title`), Überschrift einer Karte 16 px (`card-title`, `part-head`).
- **Wahl zwischen wenigen Wegen:** in Formularen `radio` mit `cards: true`.
- **Seite:** Büroseite, Anlagenseite und Verwaltung heißen überall so (`ui.side.*`) und tragen immer auch Symbol und Text, nie nur eine Farbe.
- **Farben:** Der Akzent ist Moosgrün. „Gut“ ist ein anderes Grün und steht nie ohne Symbol oder Text.
- **Wörter:** Sendung, Strecke, abgeben, prüfen, freigeben, abholen, angehalten, abgelehnt, Begleitzettel, Nachweis. Englisch shipment, route, hand in, check, approve, collect, held, declined, slip, evidence. Dieselbe Sache bekommt in keiner Sprache ein zweites Wort. Nie „sicher“ oder „virenfrei“: Eine Prüfung findet etwas oder findet nichts.

## Regeln

- Daten nie über `innerHTML`, keine `style`-Attribute und keine Inline-Skripte. Die CSP verbietet sie; Maße, die erst zur Laufzeit feststehen, setzt JavaScript über `el.style` oder CSS-Variablen.
- Jeder Text steht in `wwwroot/i18n/<modul>.<sprache>.json` in allen fünf Sprachen. `node --test tests/ui/*.test.mjs` findet fehlende Schlüssel und Übersetzungen.
- Farben nur über die Variablen aus `style.css`. Farbe trägt nie allein eine Bedeutung, immer mit Symbol oder Text.
- Alles geht mit der Tastatur, der Fokus bleibt beim Neuzeichnen stehen (`keepFocus`, dafür Knöpfen in `pageHeader` einen Schlüssel `focus` geben), Änderungen werden angesagt (`announce`).
- Während eine Aktion läuft, sperrt `setBusy(knopf, true)` den Knopf, ohne ihm den Fokus zu nehmen. Nie dafür `disabled` setzen: Der Browser wirft den Fokus dann auf die Seite.
- `form.focusFirst()` darf schon beim Zeichnen einer Seite gerufen werden; der Rahmen setzt den Fokus, sobald die Seite steht.
- Elemente mit `h`, `add` oder `replace` einhängen: Sie lassen `null` weg. `append` aus dem Browser schreibt „null“ auf die Seite.
- Jede Seite funktioniert ab 360 px Breite, hell und dunkel. Spalten verschwinden mit `hideBelow`; was dann noch zu sehen sein muss, zeigt `under` unter dem Namen. `tests/e2e` öffnet alle Seiten in allen Sprachen und meldet Überlauf, fehlende Texte und Skriptfehler.
