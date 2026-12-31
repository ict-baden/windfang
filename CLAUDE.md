# CLAUDE.md – Windfang

Windfang: IT/OT-Dateischleuse der ICT Baden GmbH. Bringt Rezepte, Firmware und Dokumente geprüft und freigegeben vom Büronetz in ein Anlagennetz und zurück; der Server steht in der DMZ und wird von beiden Seiten nur angesprochen. .NET 10 / ASP.NET Core, SQLite oder PostgreSQL, Web-Oberfläche in fünf Sprachen.

**Zuerst [`ARCHITEKTUR.md`](ARCHITEKTUR.md) lesen** (Seiten, Module, Daten, Zustände, Sicherheitsregeln, Grenzen). Weicht der Code davon ab, erst das Dokument ändern. Wie ein Modul gebaut wird, steht in `docs/development.md`, die Bausteine der Oberfläche in `src/Windfang/wwwroot/ui/KIT.md`.

Das Repository ist für die Öffentlichkeit bestimmt (`github.com/ict-baden/windfang`).

## Bauen und testen

```bash
dotnet build Windfang.slnx -c Release
dotnet test Windfang.slnx -c Release
node --test tests/ui/*.test.mjs
npm ci --prefix tests/e2e && (cd tests/e2e && node --test "*.test.mjs")   # Browsertests, überspringen sich ohne Chrome/Edge
dotnet run --project src/Windfang -- --demo      # Verwaltung http://127.0.0.1:9340, Büro :9341, Anlage :9342, Beispieldaten
```

„Fertig“ heißt für jede Änderung: Build ohne Fehler und **ohne neue Warnungen**, Tests grün, keine Texte fest im Code, SPDX-Kopf in jeder neuen `.cs`-, `.js`- und `.css`-Datei, öffentliche Typen und Methoden mit deutscher `<summary>`, kein `TODO` ohne Eintrag in `docs/limitations.md`.

## Regeln der Schleuse

- **Im Zweifel nie durchlassen.** „Sauber“ gibt es nur aus einer ausdrücklich erkannten Antwort jedes Pflicht-Scanners. Fehler, Zeitablauf, Abbruch und Unbekanntes heißen „nicht geprüft“.
- **Herausgeben nur mit `ReleaseTicket`,** und den stellt nur `IReleaseGate` aus. Kein zweiter Weg, auch nicht für Administratoren oder zur Fehlersuche.
- **Drei Seiten:** Büro, Anlage, Verwaltung. Welche es ist, entscheidet der Anschluss, nie die Anfrage. Jeder Endpunkt nennt Seite **und** Recht (`.On(…)`, `.Require(…)`), sonst startet der Server nicht. Auf der falschen Seite: 404.
- **Allgemeine Rechte gelten nur in der Verwaltung,** auf Büro- und Anlagenseite nur Rechte an Strecken. Administratoren haben keinen Zugriff auf Dateien. Wer abgibt, gibt nicht frei; API-Zugänge geben nie frei.
- **Dateinamen von außen sind Text, nie Pfade.** Archive werden nie auf die Platte entpackt.
- **Alles von außen hat Grenzen** für Größe, Tiefe, Zahl und Zeit, auch Antworten von Scannern und Hilfsprozess.
- Der Server verbindet sich nur zu eingetragenen Scannern, Anmeldediensten, Mailservern und Webhooks, nie von sich aus zu einer Seite.
- Protokolle und Fehlermeldungen enthalten nie Inhalte, Schlüssel oder Kennwörter.
- Nie „sicher“ oder „virenfrei“ schreiben.

## Allgemeine Regeln

- Commit-Nachrichten, Kommentare und Protokollmeldungen auf Deutsch; Bezeichner, API und Datenbank auf Englisch. `docs/` und `CHANGELOG.md` auf Englisch, Änderungen unter „Unreleased“.
- Kein Text fest im Code: jeder neue Text in alle Sprachdateien (`wwwroot/i18n/<modul>.<sprache>.json`; en, de, es, fr, zh-Hans). Unsicher: englischen Text eintragen und den Schlüssel in `_todo` aufnehmen.
- Fehler immer als `ApiException` mit Code `WFG-nnnn`, eingetragen in `docs/error-codes.md`.
- Seite und Rechte prüft der Dienst in `Windfang.Core` noch einmal. Jede ändernde Aktion schreibt in derselben Transaktion in den Systemverlauf.
- SQL läuft auf SQLite und PostgreSQL unverändert. Keine Zeichenkettenverkettung mit Werten, nur Parameter. Migrationen nur anfügen. Ein Modul ändert nur eigene Tabellen.
- In Schreibtransaktionen nie senden, laden oder auf das Netz warten.
- Kein `innerHTML` mit Daten, keine Inline-Skripte oder -Styles.
- Neue Fremdbibliotheken nur mit freizügiger Lizenz (MIT, BSD, Apache-2.0, ISC, Zlib, PostgreSQL) und Eintrag in `THIRD-PARTY-NOTICES.txt`.
- **Tests und Ausprobieren nur gegen `127.0.0.1`,** mit eigenen Datenordnern in Temp; keine echten Einstellungen des Benutzers verändern. Tests warten auf Bedingungen, nie auf feste Zeiten.
- **Keine Schadsoftware und kein EICAR im Repository,** auch nicht in Teilen; Tests erzeugen es zur Laufzeit.
- Testdaten ohne echte Rechner-, Firmen- oder Personennamen.

## Herkunft des Codes

Code entsteht aus `ARCHITEKTUR.md`, eigenen Beschreibungen und offenen Spezifikationen; das Fundament stammt aus Vorrat und der Setzerei, beide von der ICT Baden GmbH unter MIT. Keine Marken anderer Hersteller in Produktnamen oder Symbolen. Interne Unterlagen, Zugangsdaten und Kundendaten gehören nicht ins Repository.
