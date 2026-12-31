# Architektur – Windfang (IT/OT-Dateischleuse)

Ein Windfang ist der Raum zwischen zwei Türen: außen abgeben, innen abholen, nie direkter Durchzug. Untertitel: „Zwei Türen, nie beide offen.“ / „Two doors, never both open.“ Repo `ict-baden/windfang`, Image `ghcr.io/ict-baden/windfang`, Fehlercodes `WFG-nnnn`, Umgebungsvariablen `WINDFANG_*`.

Windfang bringt Rezepte, Firmware und Dokumente kontrolliert vom Büronetz in ein Anlagennetz und zurück: hochladen, prüfen, freigeben, auf der anderen Seite abholen, alles im Protokoll. Der Server steht in der DMZ, wird von beiden Seiten nur angesprochen und verbindet sich nie selbst in die Anlage.

Dieses Dokument ist der Vertrag für alle Teile. Weicht der Code ab, wird erst dieses Dokument geändert. Das Fundament stammt aus [Vorrat](https://github.com/ict-baden/vorrat), einzelne Regeln aus der [Setzerei](https://github.com/ict-baden/setzerei), beide von der ICT Baden GmbH und unter MIT.

## 1. Entscheidungen

| Thema | Entscheidung | Warum |
|---|---|---|
| Laufzeit, Daten | .NET 10, Kestrel; Windows x64, Linux x64/arm64, Container. SQLite als Vorgabe, PostgreSQL möglich | ein SQL-Text für beide |
| Aufbau | **ein** Server in der OT-DMZ mit einem Netzanschluss dort | NIST SP 800-82r3 und BSI empfehlen Dienste in der DMZ statt direktem Verkehr [1][2] |
| Zugänge | drei getrennte Anschlüsse: **Büro**, **Anlage**, **Verwaltung** | Welche Seite jemand benutzt, entscheidet der Anschluss, nie die Anfrage |
| Richtung der Verbindung | beide Seiten rufen den Server, er ruft keine Seite | BSI: Aufbau idealerweise von der Zone mit höherem Schutzbedarf [2] |
| Im Zweifel | Fehler, Zeitablauf, fehlender Scanner, unbekannte Antwort ergeben nie „sauber“ | ClamAV meldet in der Grundeinstellung auch bei erreichten Grenzen `OK` [3] |
| Wortwahl | nie „sicher“ oder „virenfrei“, sondern „keine Auffälligkeiten nach diesen Regeln“ | Eine Prüfung beweist keine Harmlosigkeit |
| Scanner | getrennte Programme, nichts wird mitgeliefert: ClamAV, Befehlszeile, ICAP. Defender als **experimentelles** Profil | ClamAV steht unter GPLv2; Windfang spricht nur mit dem laufenden Programm |
| Datei | bleibt unverändert, SHA-256 von Eingang bis Abholung, Feld „Prüfsumme des Herstellers“ | Entschärfen (CDR) bräche Signaturen von Firmware (eigene Einschätzung) |
| Ablage | jede Datei verschlüsselt mit eigenem Schlüssel und Zufallsnamen | Nichts startet versehentlich, der Virenschutz des Servers räumt nichts weg |
| Prüf-Engine | eigenes Projekt ohne Web und Datenbank, Zerlegen in einem Hilfsprozess | auch für andere Programme nutzbar; ein Absturz trifft nur die eine Datei |
| Freigabe | feste Abfolge, keine frei gestaltbaren Abläufe | Wer freigibt und wer nicht, muss man an der Strecke ablesen können |
| Datenträger | Abholen auch als **signiertes Paket**, das `windfang verify` ohne Server prüft | Nutzen für getrennte Netze ohne zweiten Server; das Einlesen in einen zweiten Server kommt in 1.1 mit demselben Format |
| Automatik | Befehle `send` und `fetch` auf Rechnern der jeweiligen Seite, keine Ordnerüberwachung im Server | ein Weg statt zwei, und der Server bleibt ohne Verbindung in die Anlage |
| Fremdbibliotheken | zu denen des Fundaments kommt nur SharpCompress (MIT) für 7z, ausschließlich im Hilfsprozess und nur als Strom | Beim Entpacken auf Platte hatte es drei Pfadlücken [4] |
| Ports | Verwaltung `127.0.0.1:9340`, Büro `https://*:9341`, Anlage `https://*:9342`, alle einstellbar | 9320 und 9330 benutzen Setzerei und Vorrat |

**Firewall:** Büro → DMZ 9341, Anlage → DMZ 9342, Verwaltung nur von benannten Rechnern. DMZ → Anlage: nichts. DMZ → Büro: nur Anmeldedienst, Mail, Signaturen.

## 2. Projekte

```
src/IctBaden.Inspection/   Prüf-Engine: Typ, Namen, Archive, Inhalte, Signaturen, Scanner, Hilfsprozess. Kein Bezug auf Core, Web oder Datenbank
src/Windfang.Core/         Logik ohne ASP.NET: Daten, Module; benutzt IctBaden.Inspection
src/Windfang/              Host: Endpunkte, drei Zugänge, Befehlszeile, wwwroot
tests/IctBaden.Inspection.Tests/ · tests/Windfang.Tests/ · tests/ui/ · tests/e2e/
```

Die Prüf-Engine heißt nicht nach dem Produkt, weil auch andere Programme sie benutzen sollen. Sie liegt in diesem Repository und erscheint nicht auf NuGet.

### Herkunft

Daten, Anmeldung, Rechte, Systemverlauf, Betrieb, Host und Bausteine der Oberfläche stammen aus Vorrat und der Setzerei. Umgebaut wurden vor allem die Zugänge (drei gleichwertige Seiten statt eines Zugangs ohne Anmeldung) und `Security` (Seiten an Sitzung, Anmeldedienst und API-Zugang, Rechte je Strecke, erneute Anmeldung).

### Module in `Windfang.Core`

Gleichnamig in `src/Windfang/Api/<Modul>/`, `wwwroot/ui/pages/<modul>*.js` und `wwwroot/i18n/<modul>.<sprache>.json`.

| Modul | Inhalt | Fehlercodes `WFG-` |
|---|---|---|
| `Data`, `Security`, `Audit`, `Operations` | Fundament | 1000, 7000 |
| `Routes` | Strecken, Rechte je Strecke, eigene Dateitypen | 2000 |
| `Vault` | verschlüsselte Ablage, Hochladen in Stücken, Lesen mit Position, Löschen | 3000 |
| `Shipments` | Sendungen, Zustände, Zeitleiste, Abholung | 4000 |
| `Inspection` | Warteschlange, Ablauf der Prüfung, Scanner und ihr Zustand, erneutes Prüfen | 5000 |
| `Approval` | Freigeben, Ablehnen, Ausnahmen, Vertretung, Notfreigabe | 5500 |
| `Package` | signiertes Paket, Begleitzettel | 6000 |
| `Reports` | Nachweis, Kennzahlen, CSV und XLSX | 6500 |
| `Demo` | Beispieldaten, nachgestellter Scanner | – |

## 3. Prüf-Engine `IctBaden.Inspection`

```csharp
public interface IInspectionSource { long Length { get; } ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct); }
public enum Verdict { Allowed, Notice, Unchecked, Blocked }          // das Schlechteste gewinnt
public sealed record Finding(string Id, Verdict Verdict, string Path, IReadOnlyDictionary<string, string> Values);
public sealed record InspectionReport(Verdict Verdict, string? TypeId, IReadOnlyList<Finding> Findings, bool Complete, string RulesVersion);
public interface IFileInspector { Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct); }
public interface IUnpackedReceiver { bool Together { get; } Task ReceiveAsync(IInspectionSource content, CancellationToken ct); }   // bekommt alles Ausgepackte

public enum ScanOutcome { Clean, Infected, Unchecked }
public sealed record ScanResult(ScanOutcome Outcome, string? Threat, string? Reason, bool Transient, string Scanner, string? EngineVersion, DateTimeOffset? SignaturesAt, string? SignatureStamp, TimeSpan Duration);
public sealed record ScannerStatus(bool Ready, string? Reason, string? EngineVersion, DateTimeOffset? SignaturesAt, string? SignatureStamp);
public interface IScanner { string Id { get; } int Parallel { get; } long? MaxBytes { get; } bool StartsProgram { get; }
    Task<ScannerStatus> StatusAsync(CancellationToken ct); Task<ScanResult> ScanAsync(IInspectionSource content, CancellationToken ct); }
```

`Finding.Id` ist fest und nie wiederverwendet (`name.bidi`, `archive.appended`, `office.macros`); der Klartext steht in `findings.<sprache>.json`, der zu Gründen, Warnungen und falschen Einstellungen der Scanner in `scanners.<sprache>.json`. `Transient` trennt „Scanner gerade nicht da“ von „diese Datei ist nicht prüfbar“.

**Zwei Grundsätze für alle Zerleger:**

- **Eine Lesart.** Kann ein Programm aus einer Datei etwas anderes herausholen als diese Prüfung, ist sie gesperrt oder nicht prüfbar. Beispiele: zwei Namen für denselben Eintrag, ein PDF-Verzeichnis, das auf Ungelesenes zeigt, zwei gleichnamige Ströme in einem alten Dokument.
- **Bekanntes geht durch, nicht Unauffälliges.** Teile eines Dokuments, zusätzliche Angaben in TAR und Kodierungen von Webseiten stehen auf Listen bekannter harmloser Dinge. Was nicht darauf steht, ist nicht prüfbar, nie erlaubt.

### Schritte, billigste zuerst

1. **Name:** Steuer- und Formatzeichen (deckt U+202E ab), verbotene und reservierte Windows-Namen, Punkt oder Leerzeichen am Ende, Überlänge: gesperrt. Gemischte Schriften und vollbreite Zeichen: Hinweis.
2. **Echter Typ:** Kennbytes plus Strukturprobe für rund 60 Formate, selbst geschrieben. Widerspruch zur Endung: gesperrt. Skripte über Endung und Anfang erkannt; sie zählen wie Programme, sind also gesperrt, bis die Strecke Programme zulässt, und nie einzeln wählbar. Unbekannt: nicht prüfbar. Die erlaubten Typen einer Strecke (`AllowedTypes`) gelten auch für Dateien in Archiven: Wer CSV im ZIP will, erlaubt beide.
3. **Archive:** ZIP mit eigener strenger Strukturprüfung **vor** `ZipArchive`: genau ein Ende, kein Präfix, kein Anhang, keine Überlappung, lokaler Kopf gleich Verzeichnis, Länge und CRC selbst gerechnet. `ZipArchive` in .NET 10 nahm in einer Probe angehängte Daten, falsche Prüfsummen und gelogene Längen ohne Fehler an. TAR mit eigenem Leser, GZ mit Bordmitteln, 7z mit SharpCompress. Pfade haben höchstens 1024 Zeichen und 64 Ebenen. RAR, CAB, ISO nur erkannt: nicht prüfbar. Verschlüsselt: nicht prüfbar.
   - **Steht ein Name zweimal da, zählen beide.** ZIP: Der Unicode-Name (Feld 0x7075) braucht die richtige Prüfsumme und darf nur abweichen, wo der alte Name ein Zeichen nicht darstellen kann, nie in der Endung. GZ: Der Inhalt muss unter dem Dateinamen ohne seine letzte Endung und unter dem Namen im Kopf bestehen. TAR: globale Angaben zu Name oder Länge, `GNU.sparse.*` und widersprüchliche Längen sind gesperrt.
   - **Was Scanner stillschweigend übergehen, hält die Engine an, in jeder Ebene:** ZIP-Einträge mit anderen Verfahren als ungepackt, Deflate, Deflate64 und BZip2 sowie Einträge über `MaxEntryBytes` gelten als nicht prüfbar, abgeschnittene ZIPs sind gesperrt. ClamAV antwortet darauf `OK`. Das sind die Verpackungen, die auch die Engine nicht öffnet; alle anderen deckt Schritt 6 ab. „Jede Ebene“ schließt TAR, GZ, 7z, Office-Teile, OLE-Objekte und PDF-Anhänge ein. Wo niemand hineinsieht (ZIP hinter einem Programm, Objekte in RTF, gespeicherte E-Mails), heißt es ebenfalls nicht prüfbar.
4. **Inhalt:**
   - **Office:** VBA, Excel-4-Makros, OLE, ActiveX, DDE, externe Ziele. Was ein Teil ist, sagen Inhaltstyp, Beziehungen und Inhalt; Ordner und Namen zählen nur zusätzlich. Dieselben Regeln gelten für Dokumente, die als eine XML-Datei gespeichert sind (Word und Excel 2003, Flat OPC, flaches OpenDocument); dazu gibt es immer einen Hinweis. In alten Dokumenten zählt jeder Strom mit Text oder Tabellen, was die Datei ist, sagt aber nur die Wurzel. Ströme, die Office nicht selbst anlegt, werden wie eingebettete Dateien geprüft, Unbekanntes ist nicht prüfbar. Den Text alter Word-Dateien setzt die Engine nach der Stücktabelle zusammen und sucht daneben in den rohen Bytes. RTF läuft in zwei Lesarten: mit und ohne das, was ein Leser überspringt (`\bin`, Ersatzzeichen hinter `\u`, unbekannte Ziele); zwischen Feldanfang und Befehlsnamen sind nur bekannte Formatierungen erlaubt. Jede Art von OpenDocument wird auf Makros geprüft, erkannt an `mimetype` oder Manifest. Altes `.ppt`: immer „nicht prüfbar auf Makros“.
   - **PDF:** der Reihe nach gelesen, ohne dem Verzeichnis der Datei zu trauen. Danach muss jeder Eintrag des Verzeichnisses auf ein gelesenes Objekt zeigen. Angehängt ist, worauf ein `/EF` zeigt, und eine Objektsammlung ist, was `/N` und `/First` hat oder im Verzeichnis so heißt; `/Type` ist freiwillig.
   - **Webseiten:** HTML mit eigenem Zerleger nach dem HTML-Standard. In `<style>`, `<title>` und Verwandten, in bedingten Kommentaren und in `<noscript>` läuft die zweite Lesart mit, bei einem angefangenen Tag auch über das Ende des Elements hinaus, bis beide wieder gleich sind. `.xhtml` wird als XML gelesen, mit Namensräumen.
   - **CSV:** Kodierung, Spaltenzahl, Formelanfänge; DDE-Befehle in jeder Lesart, also mit jedem üblichen Trennzeichen; nach `+`, `-` und `@` zählt nur, was der Schreibweise `programm|thema!eintrag` folgt. **XML** ohne DTD.
5. **Signatur:** nur PE. Eigener Dateihash **und** `SignedCms`; `CheckSignature` allein meldete in der Probe auch bei veränderter Datei „ok“. Fünf Aussagen: unsigniert, verändert, gültig mit bekanntem Herausgeber, gültig mit unbekannter Kette, nicht prüfbar. Bekannt ist, wem der Rechner vertraut oder wessen Zertifikat die Strecke nennt (`TrustedCertificates`, SHA-256 des Signaturzertifikats oder einer ausstellenden Stelle).
6. **Scanner:** alle Pflicht-Scanner bekommen die ganze Datei **und alles, was die Engine in den Schritten 3 und 4 ausgepackt hat**, einzeln. Ob ein Scanner eine Verpackung öffnet, ist nie gewiss: In einer Reihe von 364 Verpackungen sagte ClamAV 1.4.7 zu 164 `OK`, obwohl die Testdatei darin steckte, zu jedem ZIP mit ZIP64-Längen, zu 7z mit BZip2, Deflate oder den Filtern neuerer Prozessoren, zu manchem TAR und GZ. Deshalb:
   - **Wer etwas auspackt oder herausholt, gibt es weiter** (`Examination.HandOver`): Einträge aus ZIP, TAR, GZ und 7z in jeder Ebene, alle Teile von Office-Dokumenten, OLE-Objekte, PDF-Anhänge, Daten hinter Bildern und Programmen, Base64 in XML samt `data:`-Adressen, dazu Text in UTF-16 oder mit Kennzeichen noch einmal in schlichtem UTF-8. Innere Archive selbst nur, wenn daran etwas nicht stimmt; ihr Inhalt ist ja schon da.
   - **Ein neues Format braucht einen Eintrag in der Reihe** `Packings` (Tests). Sie läuft ohne Scanner bei jedem Lauf und mit echtem ClamAV vor jedem Release.
   - Was die Engine nicht auspacken kann, ist nicht prüfbar. Zusammen heißt das: Durch geht nur, was beide gesehen haben.

Vorgaben, je Strecke einstellbar (Erfahrungswerte, keine Norm): Tiefe 5, 10.000 Einträge, 4 GB entpackt, Verhältnis 200:1 ab 100 MB, 10 Minuten. Grenze erreicht heißt gesperrt, nie „Rest übersprungen“.

Eine Grenze ist anders: `MaxEntryBytes`, der größte einzelne Archiveintrag. Sie kommt nicht von der Strecke, sondern vor jeder Prüfung aus `ScannerLimits.Apply` (kleinste Höchstgröße der Pflicht-Scanner). Ein größerer Eintrag gilt als nicht prüfbar, wird aber wie alle anderen untersucht; das Archiv darf insgesamt mehr enthalten.

### Hilfsprozess

- Schritte 2 bis 5 laufen in `windfang inspect-worker`, je Datei ein Prozess. Er bekommt **keinen** Schlüssel, keinen Pfad und keine `WINDFANG_*`-Variablen: Der Server beantwortet über Standardeingabe und -ausgabe Leseanfragen „Position, Länge“. Der Rahmen ist längenbegrenzt.
- **Ausgepacktes für die Scanner** bleibt im Hilfsprozess. Er kündigt nur die Länge an und wartet; der Server liest es über dieselbe Leitung, während die Scanner arbeiten, und gibt es dann frei. So braucht es keinen weiteren Platz, und der Hilfsprozess erfährt nichts über die Scanner. Seine Zeitgrenze steht dabei still; die Scanner haben ihre eigene und zusammen höchstens 30 Minuten je Datei für das Ausgepackte (`UnpackedScans.Longest`).
- Speichergrenze über `DOTNET_GCHeapHardLimit`, unter Windows dazu ein Job-Objekt. Zeitgrenze mit Beenden des Prozessbaums; unter Windows ist das der einzige Weg, denn das Lesen aus einer Leitung lässt sich dort nicht abbrechen. Absturz oder Zeitablauf: nicht prüfbar.
- Verschachtelte Archive liegen bis 64 MB im Speicher, darüber in einer Zwischendatei mit Wegwerfschlüssel (`inspectionFolder`, sonst `tmp/pruefung`).
- **Platz auf dem Datenträger** erbittet der Hilfsprozess vor dem Schreiben in Stücken von 64 MB. Der Server rechnet andere Prüfungen und die Reserve von 1 GB gegen, dazu angekündigte Uploads, wenn der Tresor auf demselben Laufwerk liegt. Das entscheidet das Laufwerk, nicht der Pfad (`Volumes`); lässt es sich nicht feststellen, gilt es als geteilt. Alle Prüfungen zusammen bekommen bis zu 8 GB, auf großen Laufwerken bis zur Hälfte des freien Platzes. Reicht es gerade nicht, endet die Prüfung mit `inspection.space` und wird später wiederholt. Braucht eine Datei allein mehr, heißt es `inspection.tooLarge`: Das ist eine Aussage über die Datei und wird nicht wiederholt.
- **Reihum:** Von den wartenden Dateien kommt die des Absenders an die Reihe, der am längsten nicht dran war. So hält niemand mit vielen großen Dateien die anderen auf.
- Andere Programme benutzen die Bibliothek mit eigenem Hilfsprogramm; dafür nimmt `IsolatedInspector` Pfad und Argumente entgegen.

### Scanner

| Weg | Sauber nur bei | Besonderheit |
|---|---|---|
| **ClamAV** (`clamd`, `INSTREAM`) | genau `stream: OK` **und** bestandenen Proben | Beim Senden zugleich lesen. `Heuristics.Limits.*` und `Heuristics.Encrypted.*`: nicht prüfbar. Obergrenze unter 2 GB |
| **Befehlszeile** | ausdrücklich zugeordnetem Rückgabewert | Programm und Argumente als Liste, nie über eine Shell. Nur in der Konfigurationsdatei auf dem Server, nicht im Browser einstellbar |
| **ICAP** (RESPMOD) | 204, oder 200 mit bytegleichem Rumpf, jeweils ohne Fundkopf | bewusst ohne Preview, sonst darf der Scanner nach den ersten Bytes abwinken [5] |
| **Defender** (experimentell) | Code 0, laut WMI aktiv, Datei danach unverändert da | immer `-DisableRemediation`, nur ein Scan zugleich, Klartext kurz im Arbeitsordner. Code 0 allein kann „gefunden und bereinigt“ heißen [6] |

- **Vier Proben** beim Start, nach jeder Änderung und täglich; ohne sie ist der Scanner nicht bereit und gibt nichts frei:
  1. **Selbsttest:** EICAR muss gefunden werden.
  2. **Harmlose Datei:** Ein kurzer Text muss durchgehen, sonst meldet der Scanner einfach alles.
  3. **Grenzprobe:** ein ungepacktes ZIP in Höhe der Höchstgröße mit EICAR als letztem Eintrag. Der Fund beweist, dass er so große Dateien bis zum Ende liest.
  4. **Überlaufprobe:** EICAR in 120 ineinander gepackten ZIPs. Jede Antwort außer „sauber“ besteht. Die Grenzprobe allein reicht nicht: ClamAV besteht sie in der Grundeinstellung und verschweigt trotzdem überschrittene Grenzen.
- **ZIP-Verzeichnis:** Bevor ein Scanner eine ZIP-Datei bekommt, liest Windfang ihr Verzeichnis. Zu große, verschlüsselte oder ungewöhnlich gepackte Einträge und abgeschnittene Dateien heißen nicht geprüft, denn ClamAV sagt dazu auch mit `AlertExceedsMax yes` `OK`. Das gilt für die äußere Ebene; die inneren hält Schritt 3 an.
- **Ausgepacktes** (`UnpackedScans`): Je Scanner zählt das schlechteste Ergebnis aus der ganzen Datei und allen Stücken, mit dem Stand der Signaturen des ersten Stücks. Als neueste Abfrage des Scanners gilt dieser Stand nur, wenn seit dem Beginn der Prüfung niemand sonst gefragt hat; sonst löste ein langes Archiv den neueren Stand wieder ab. Nach einem Fund oder Ausfall bekommt er nichts mehr davon. Scanner, die für jede Datei ein Programm starten (Befehlszeile, Defender), bekommen Kleines gesammelt: bis 1000 Dateien und 64 MB in einem ungepackten ZIP, gebaut wie die Grenzprobe, die er bestanden hat. Alles ab 16 MB und alle anderen Scanner: einzeln. Bei `clamd` ist das auch schneller als jedes Archiv.
- EICAR steht nirgends im Klartext, auch nicht als zusammengesetzte Konstante; es entsteht zur Laufzeit aus kodierten Bytes.
- **Signaturalter:** warnen ab 3 Tagen, nicht bereit ab 7 Tagen, einstellbar. Bei ICAP ist das Alter nicht erkennbar, dort nur eine Warnung.
- Mitgelieferte `clamd`-Vorgabe: `AlertExceedsMax yes`, `AlertEncrypted yes`, `StreamMaxLength` gleich `MaxFileSize`, nur Unix-Socket oder internes Netz.
- **Große Dateien nacheinander:** Ab 100 MB (`ScannerSettings.LargeBytes`) bekommt ein Scanner nur eine Datei zugleich, kleinere laufen nebenher. ClamAV hält ungepackte Archive im Speicher (gemessen: 1 GB Grundbedarf, 2,1 GB für ein ZIP mit 1,8 GB); zwei zugleich beendeten `clamd` bei 4 GB. Damit die Wartenden nicht alles aufhalten, haben große Dateien höchstens die Hälfte der Plätze in der Warteschlange.
- **Reihenfolge der Warteschlange:** zuerst, worauf jemand wartet (Abgeschicktes, erneut Geprüftes, was jemand gerade abholen will), dann im Hintergrund Bereitliegendes und auf Freigabe Wartendes mit altem Stand der Signaturen, zuletzt schon Abgeholtes. Innerhalb davon reihum nach Absender. Gibt es mehr als einen Platz, lässt das Erneuern einen frei. Ein Abholversuch reiht nichts doppelt ein: Er zieht vor, was schon wartet (`IInspections.RenewAsync`).
- **Ohne den Tresor beginnt keine Prüfung.** Verschwindet er mittendrin, geht der Lauf zurück in die Warteschlange, ohne als Fehlversuch zu zählen. Ist er oder ein Scanner wieder da, kommt sofort an die Reihe, was auf einen späteren Versuch wartete.
- **Was zuletzt über einen Scanner bekannt ist, sagt nur `ScannerChecks`.** Zeilen aus der Zukunft (`Clock.Ahead`) zählen nicht und verschwinden beim nächsten Vermerk, sonst gälte nach einer vorgehenden Uhr der falsche Zustand bis zu diesem Datum.

## 4. Daten

| Tabelle | Wichtigste Spalten | Hinweis |
|---|---|---|
| `routes` | `id, name, description, from_side, to_side, approval, own_allowed, allow_unchecked, emergency_allowed, office_decides, policy, max_bytes, available_days, state` | `approval`: `always` (Vorgabe) oder `whenNotice`. `allow_unchecked`, `emergency_allowed` und `office_decides` (auch das Büro entscheidet) sind aus. `from_side` ≠ `to_side` |
| `route_rights` | `route_id, role_id, granted` | `send`, `approve`, `inspect`, `collect`, `view`, `emergency` |
| `file_types` | `id, name, extensions, magic, container, min_bytes, max_bytes` | eigene Typen ohne Programmieren, z. B. Projektdateien |
| `vault_blobs` | `id, wrapped_key, size, sha256, state` | `state`: `uploading`, `sealed`, `erased` |
| `vault_uploads` | `blob_id, owner, announced, received, touched_at` | angekündigter Platz zählt für alle mit, höchstens drei Viertel des freien Platzes je Absender und nur, solange binnen einer Stunde etwas ankommt |
| `shipments` | `id, number, route_id, sender, subject, purpose, state, state_reason, state_since, manifest_sha256, submitted_at, expires_at, erase_at, version` | `number` ist eine laufende Zahl, angezeigt kurz und vorlesbar als `W-2041` |
| `shipment_files` | `shipment_id, position, blob_id, name, size, sha256, vendor_sha256, type_id, verdict` | `name` ist nur Text, nie ein Pfad |
| `shipment_events` | `shipment_id, at, actor, kind, args` | Zeitleiste, nur anfügen |
| `inspections` | `id, shipment_id, shipment_file_id, run, cause, state, verdict, report, rules_version, started_at, finished_at, attempts, next_at` | jeder Lauf bleibt stehen; `state` und `next_at` sind die Warteschlange |
| `inspection_scans` | `inspection_id, scanner, outcome, threat, reason, engine, signatures_at, signature_stamp` | |
| `scanners` | `id, name, kind, settings, secret, required, enabled` | `secret` ist verschlüsselt (`AddSecretColumn`) |
| `scanner_checks` | `scanner_id, at, ready, reason, self_test, limit_test, steps` | Proben und Zustandsabfragen; daraus folgt „bereit“ auch für `status` und andere Knoten |
| `approval_decisions` | `shipment_id, decided_at, person, on_behalf_of, kind, reason, manifest_sha256, side, own, covers` | nur anfügen. `on_behalf_of`: vertretene Person; `own`: eigene Sendung, nur mit `own_allowed`. `covers`: bei einer Ausnahme die Dateien und Läufe, über die entschieden wurde. `kind`: `approved`, `declined`, `exception`, `emergency`, `acknowledged` |
| `approval_deputies` | `person_id, deputy_id, starts_at, ends_at` | |
| `pickups` | `id, shipment_id, actor, address, started_at, form` | `form`: `files` oder `package` |
| `pickup_files` | `pickup_id, file_id, bytes, complete, confirmed` | „vollständig gesendet“ und „vom Empfänger bestätigt“ sind zweierlei; bestätigen kann nur `fetch` |
| `package_identity` | `public_key, fingerprint, secret` | Schlüsselpaar, mit dem Pakete signiert werden |

`security_sessions`, `security_providers` und `security_api_clients` bekommen die Seite(n), für die sie gelten.

### Zustände einer Sendung

```
draft → checking → awaitingApproval → available → collected
            ├→ held      (nicht vollständig prüfbar)  → awaitingApproval · checking · declined
            └→ rejected  (Fund oder Regelverstoß)     → checking
awaitingApproval → declined · checking · held · expired
awaitingApproval · available · held → recalled      held · available → expired
awaitingApproval · available → held (erneute Prüfung: neu nicht prüfbar)
available · collected → rejected (späterer Fund)
available → awaitingApproval (ohne menschliche Freigabe bereit, erneute Prüfung mit Hinweis)
```

Aus `checking` geht es immer erst nach `awaitingApproval`; ob daraus sofort `available` wird (`whenNotice`, Freigabe zusammen mit der Ausnahme), entscheidet allein das Modul `approval`. Alle erlaubten Übergänge stehen in `ShipmentTransitions`.

`version` steigt mit jedem Übergang **und mit jedem Ergebnis einer Prüfung**, auch wenn es gleich geblieben ist. Wer entscheidet, schickt die Fassung mit, die er vor sich hatte; ist sie überholt, muss er neu hinsehen (`WFG-5502`).

- **Abschicken friert den Inhalt ein.** `manifest_sha256` umfasst Strecke, Absender, Betreff, Zweck und je Datei Name, Größe und SHA-256. Prüfung und Freigabe gelten genau dafür; jede Änderung ist eine neue Sendung.
- **Entscheidungen gelten in ihrer Reihenfolge.** Jede bekommt eine Zeit nach der vorigen, auch wenn die Uhr zwischendurch zurückgestellt wurde; die wirkliche steht im Systemverlauf.
- **Nur `IShipmentFlow.MoveAsync` ändert den Zustand**, mit erwartetem Ausgangszustand und in derselben Transaktion wie Zeitleiste und Systemverlauf.
- **Mails zu Sendungen verschickt nur `ShipmentNotifier`** (Modul `shipments`), je Vorgang höchstens eine an jede Person: wer mehrere Rollen hat, bekommt die, bei der er etwas tun kann. Wer selbst gehandelt hat, bekommt keine. Ob eine geprüfte Sendung auf jemanden wartet, meldet ihm `approval`.
- **Wie etwas durchkam, sagt überall dasselbe:** `ReleaseForms` (Modul `approval`) macht aus den Entscheidungen und den Urteilen der Dateien eine von sechs Arten (`approved`, `automatic`, `emergency`, `exception`, `emergencyException`, `outdated`). Mail, Abholkarte, Einzelansicht, Begleitzettel, `fetch` und `verify` benutzen dieselben Sätze (`approval.release.*`). „Geprüft und freigegeben“ steht nur dort, wo alles geprüft ist und ein Mensch freigegeben hat; nicht prüfbare Dateien werden beim Namen genannt. „Mit Ausnahme“ verlangt, dass die Ausnahmen den heutigen Befund jeder nicht prüfbaren Datei decken (`IApprovals.IsExceptedAsync`); sonst heißt es `outdated`, und abzuholen ist es nicht mehr.
- **`held` hat zwei Arten.** Technisch (Scanner fehlt, Signaturen veraltet, Zeitablauf): wird von selbst wiederholt und ist durch niemanden zu übergehen. Scheitert dieselbe Datei dreimal hintereinander an Zeit oder Speicher, liegt es an ihr, und es gilt als inhaltlich. Inhaltlich (verschlüsselt, unbekannter Typ, zu groß für den Scanner): eine Person mit `inspect` kann mit Begründung weitergeben, wenn die Strecke `allow_unchecked` erlaubt.
- **Eine Ausnahme gilt je Datei und Lauf,** nie für die ganze Sendung. Ein späterer Lauf, der nichts Neues über die Datei sagt (Urteil, Typ und Fundstellen gleich, keine neue Beanstandung eines Scanners), ändert daran nichts, sonst hielte jede neue Signatur längst Entschiedenes wieder an. Dass ein nicht vorgeschriebener Scanner gerade ausfällt oder zurückkommt, sagt nichts über die Datei. Wird eine andere Datei nicht prüfbar oder ändert sich der Befund, geht die Sendung auf `held`, ob sie wartet oder schon bereitliegt. Freigabe und Freigabestelle fragen dieselbe Regel (`ApprovalCase.IsJudged`).
- **`rejected` lässt niemand durch**, auch kein Administrator. Bei Fehlalarm wird die Ausnahme beim Scanner eingetragen oder die Regel der Strecke geändert, danach „Erneut prüfen“.
- **Neue Signaturen:** Bereitliegendes wird im Hintergrund erneut geprüft. Wer früher abholt, löst die Prüfung aus und sieht das. Findet sich etwas, nachdem schon jemand abgeholt oder damit begonnen hat, gehen Meldungen an Absender, Freigeber und Abholer, solange der Inhalt noch da ist. Ob es ein später Fund ist, hängt nicht am Zustand davor allein: Eine zum Teil abgeholte Sendung kann dazwischen gewartet haben oder angehalten gewesen sein. Hat ein API-Zugang abgeholt, bekommen sie alle mit dem Abholrecht an der Strecke, und diese sehen die Sendung dann auch.
- **Fristen (Vorgaben):** entscheiden 30 Tage ab dem Abschicken, bereit 14 Tage (an der Strecke), Inhalt nach Abholung 30 Tage, verworfener Inhalt 7 Tage, unberührter Entwurf 7 Tage (Einstellung `shipments.retention`). Beim Löschen verschwindet zuerst der Schlüssel, dann die Datei; stündlich wird die WAL-Datei von SQLite geleert, damit auch dort kein vernichteter Schlüssel stehen bleibt; Prüfsumme, Befund und Entscheidungen bleiben.
- **Nach dem Zurückspielen einer Sicherung** gehen offene Sendungen auf `held` und werden neu geprüft; fehlen einzelne Dateien, enden sie als `expired`; fehlt der richtige Tresor, bleiben sie technisch angehalten, und der Abgleich folgt, sobald er wieder da ist. Neue Nummern beginnen beim nächsten vollen Tausend, damit keine schon gedruckte ein zweites Mal vorkommt.

### Tresor

- AES-256-GCM in Blöcken zu 64 KB, Schlüssel je Datei, verpackt mit dem Hauptschlüssel. **Zufälliger Nonce je Block**, denn beim Fortsetzen kann ein Block zweimal mit anderem Inhalt entstehen. Kennung, Blocknummer und Endmarke sind mit gesichert, Länge und SHA-256 stehen in der Datenbank.
- Stücke von 16 MB (höchstens 64 MB) mit Position (`offset`) und eigener SHA-256 (Kopf `X-Content-SHA256`). Fortgesetzt wird nach dem letzten fest gespeicherten Stück; fiel der Server mitten im Neuschreiben eines angefangenen Blocks aus, an der Blockgrenze davor, auch nach Neuladen der Seite, wenn dieselbe Datei wieder gewählt wird.
- **Platz für ankommende Stücke:** je Seite 128 MB (oder das Doppelte von `maxRequestMegabytes`), je Konto oder API-Zugang höchstens die Hälfte. Ein Stück hat 10 Minuten und muss nach 30 Sekunden im Takt dafür sein, sonst macht es mit 408 Platz und kommt noch einmal.
- Eigener Ordner `tresor/`, nur für das Dienstkonto. Unter 1 GB freiem Platz beginnt kein Upload.
- **Ordner und Datenbank tragen dieselbe Kennung** (Datei `tresor-kennung`, Serverwert `vault.id`). Fehlt sie oder ist sie fremd, etwa am leeren Einhängepunkt, gilt nichts als verloren: Weder Zurückspielen noch stündliches Aufräumen löschen Dateien oder vernichten Schlüssel, Hochladen, Prüfen und Abholen warten (`WFG-3007`). Protokoll, Hinweis und `windfang status` sagen, was zu tun ist. Geprüft wird bei jedem Vorgang, also auch, wenn ein Laufwerk im Betrieb verschwindet; kommt es zurück, geht es ohne Neustart weiter. Von selbst markiert der Server einen Ordner nur beim Start und nur, solange kein Inhalt darin liegen müsste.
- **Aufgeben** kann einen verlorenen Tresor nur ein Administrator (*Verwaltung › Server*, `POST /vault/give-up`), mit Eintrag im Systemverlauf. Der eingestellte Ordner bekommt eine neue Kennung; was darin fehlt, verliert seinen Schlüssel, offene Sendungen enden als `expired`, ihre Absender bekommen eine Mail (`IVaultLoss`).

## 5. Drei Zugänge

| | Büro 9341 | Anlage 9342 | Verwaltung 9340 |
|---|---|---|---|
| Abgeben | Strecken ab Büro | Strecken ab Anlage | nie |
| Freigeben, Ausnahme | nur wenn die Strecke es erlaubt | Vorgabe | nie |
| Abholen | Strecken zum Büro | Strecken zur Anlage | nie, auch nicht für Administratoren |
| Strecken, Konten, Scanner, Protokoll | nein | nein | ja |

- Jeder Endpunkt nennt Seite **und** Recht (`.On(Side.Office, Side.Plant).Require(…)`). Fehlt eines, startet der Server nicht (`EndpointCheck`). Jede Seite hat ein eigenes Routing, das nur ihre Endpunkte kennt; auf der falschen Seite gibt es deshalb 404 wie bei jeder unbekannten Adresse.
- **Sitzungen gelten nur auf ihrer Seite.** Browser trennen Cookies nicht nach Port, deshalb trägt der Name des Cookies die Seite (`windfang_office`, `windfang_plant`, `windfang_management`), und die Sitzung in der Datenbank ebenso.
- **Anmeldedienste gelten je Seite.** Ein übernommenes Büro-Verzeichnis öffnet so nicht die Anlagenseite. Lokale Konten bekommen ihre Seiten einzeln.
- Die Dienste in Core prüfen die Seite über `IAccess.Side` noch einmal.
- **Allgemeine Rechte gelten nur in der Verwaltung.** Auf Büro- und Anlagenseite zählen allein die Rechte an Strecken.
- Büro und Anlage verlangen HTTPS, außer auf `127.0.0.1`: eigenes Zertifikat je Seite (`officeHttps`, `plantHttps`) oder die eigene Stelle mit Namensbeschränkung. Bis ein Zertifikat da ist, legt der Server dort auf; danach geht es ohne Neustart.

## 6. Rollen und Rechte

| Rolle | Darf |
|---|---|
| **Absender** | auf seinen Strecken abgeben, eigene Sendungen sehen und zurückziehen |
| **Freigeber** | freigeben, ablehnen, Bereitliegendes zurückziehen, Vertretung eintragen |
| **Prüfer** | über inhaltlich angehaltene Sendungen entscheiden, erneut prüfen lassen |
| **Abholer** | Freigegebenes auf seiner Seite abholen |
| **Betrachter** | Sendungen, Protokoll und Nachweis lesen, keine Inhalte |
| **Administrator** | Strecken, Konten, Scanner, Betrieb |

- **Administrator heißt nicht Zugriff auf Dateien.** Rechte an Strecken muss auch er ausdrücklich bekommen; das steht im Systemverlauf.
- **Vier Augen:** Wer abgibt, gibt nicht frei. Ausnahme nur mit `own_allowed` je Strecke; Oberfläche und Nachweis nennen sie dauerhaft.
- Entscheidet jemand über eine angehaltene Sendung und hat auch `approve`, gilt beides zusammen als Freigabe. Zwei Personen genügen also.
- `whenNotice` überspringt die Freigabe nur, wenn jede Datei „erlaubt“ ist. Ergibt eine erneute Prüfung später einen Hinweis, wartet die Sendung doch noch auf eine Freigabe.
- **Notfreigabe:** eigenes Recht, je Strecke einzuschalten, mit Begründung und erneuter Anmeldung. Sie ersetzt nur die Freigabe, **nie die Prüfung**. Alle Freigeber werden sofort benachrichtigt, und einer muss sie nachträglich zur Kenntnis nehmen.
- **Vertretung:** Wer vertritt, darf an den Strecken der vertretenen Person freigeben, solange die Vertretung läuft, und nur auf Seiten, auf denen diese selbst noch arbeiten darf. Beide Namen stehen an der Entscheidung.
- **Konten verwalten heißt nicht Rechte übernehmen:** Kennwort, Name, E-Mail, Seiten, Rollen, Gruppen, Sitzungen und Anmeldedienst eines Kontos ändert nur, wer selbst alles darf, was dieses Konto darf, und selbst auf alle Seiten darf, auf denen es gilt; Seiten gesperrter Konten und ausgeschalteter Anmeldedienste zählen mit. Auch wer eine Gruppe, eine Rolle oder ein Recht an einer Strecke vergibt, braucht die Seiten derer, die es bekommen. Dazu zählt das Freigeben aus laufenden und künftigen Vertretungen. Was jemand selbst nur als Vertretung darf, zählt für ihn nicht. Das eigene Konto bearbeitet jeder mit `users.manage` weiter, auch während er jemanden vertritt; was er sich dabei neu gibt, muss er selbst haben. Die eine Stelle dafür ist `RightsGuard`.
- API-Zugänge gehören zu genau einer Seite, können abgeben und abholen, nie freigeben.

## 7. Schnittstellen der Module

Den genauen Vertrag enthalten `Contracts.cs` und `Schema.cs` im Ordner des Moduls. Ein Modul ändert nur eigene Tabellen.

| Modul | Schnittstelle | Kern |
|---|---|---|
| `Security` | `IAccess`, `IRouteRights`, `IReauthentication` | `Side`, `HasOnRoute`, `DeputyFor`; Rechte der Rollen an Strecken; erneutes Ausweisen |
| `Routes` | `IRoutes` | `GetAsync`, `RequireAsync(session, access, routeId, right)` prüft Recht **und** Seite, `ForAsync(access, right)` |
| `Vault` | `IVault` | `BeginAsync`, `AppendAsync`, `SealAsync` → SHA-256, `OpenForInspectionAsync(blobId)`, `OpenForPickupAsync(ReleaseTicket, fileId)`, `EraseAsync(tx, blobId)` |
| `Shipments` | `IShipments`, `IShipmentFlow`, `IPickups` | lesen, abschicken, abholen, `MoveAsync(tx, id, from, to, actor, reason)` |
| `Inspection` | `IInspections` | `EnqueueAsync(tx, shipmentId, cause)`, `IsCurrentAsync(session, shipmentId)`, `ScannersAsync` |
| `Approval` | `IApprovals`, `IReleaseGate` | `InspectedAsync(tx, shipmentId)` nach jeder Prüfung, die nach `awaitingApproval` führt oder etwas Bereitliegendes betraf; `IsExceptedAsync(session, shipmentId)`: ist alles nicht Prüfbare durch eine Ausnahme gedeckt; `CheckAsync(session, access, shipmentId)` → `ReleaseTicket` oder Grund; `IsReleasedAsync(session, shipmentId)`: gilt die Freigabe für einen laufenden Abruf noch |
| `Package` | `IPackages` | `WriteAsync(ReleaseTicket, Stream)`, `IdentityAsync` |
| `Reports` | `IEvidence` | Nachweis je Sendung und Zeitraum |

**Der wichtigste Vertrag:** Einen `ReleaseTicket` kann nur `IReleaseGate` erzeugen (interner Konstruktor), und ohne ihn gibt der Tresor zum Abholen nichts heraus. Die Stelle prüft Zustand, Seite, Recht, Ablauf, gültige Freigabe für genau dieses Manifest und ob die Prüfung auf dem Stand der Signaturen ist.

**Ein begonnener Abruf** darf länger dauern als sein Schein, aber nicht länger als seine Erlaubnis: Vor jeder Datei und in großen alle 64 MB fragt der Server nach (`IPickups.RequireOngoingAsync`, für Dateien und Pakete dieselbe Stelle). Nach einem Fund, einem Halt, dem Zurückziehen, dem Sperren des Kontos oder dem Entzug des Rechts bricht er die Verbindung ab, ebenso wenn die Freigabe den heutigen Befund nicht mehr deckt; Abgeholtes behält dabei seinen Zustand, deshalb genügt dieser allein nicht.

## 8. API unter `/api/v1`

| Weg | Seite | Recht an der Strecke |
|---|---|---|
| `GET /info` (nennt die Seite), Anmeldung, Profil, `/me/confirmation` | alle | – |
| `GET /routes/mine` | Büro, Anlage | – |
| `POST /shipments` · `PUT`, `DELETE /shipments/{id}` (Entwurf) | Absenderseite | `send` |
| `POST /shipments/{id}/files` · `PUT`, `DELETE /shipments/{id}/files/{n}` · `GET`, `PATCH /shipments/{id}/files/{n}/content?offset=` | Absenderseite | `send` |
| `POST /shipments/{id}/submit` | Absenderseite | `send` |
| `POST /shipments/{id}/recall` | Büro, Anlage | `send` (Eigenes) oder `approve` (Bereitliegendes) |
| `GET /shipments`, `/shipments/{id}`, `/shipments/{id}/slip` | alle | nur Sichtbares |
| `POST /shipments/{id}/approve` · `/decline` · `/emergency` · `/acknowledge` | laut Strecke | `approve`, `emergency` |
| `POST /shipments/{id}/exception` · `/recheck` | laut Strecke | `inspect` |
| `GET /approval`, `/approval/{id}` · `/approval/deputies` | laut Strecke | `approve`, `inspect`, `emergency` · `approve` |
| `GET /package/identity` (Fingerabdruck für signierte Pakete) | alle | – |
| `GET /pickup` | Empfängerseite | `collect` |
| `GET /shipments/{id}/files/{n}/download` (mit `Range`, ETag = SHA-256) · `/package` | Empfängerseite | `collect` |
| `POST /pickups/{id}/confirm` | Empfängerseite | `collect` |
| `GET /vault` (Platz), `/vault/folder` (ist es der richtige Ordner?) | Verwaltung | allgemeines Recht `operations.system` |
| `POST /vault/give-up` | Verwaltung | Administrator |
| `/routes`, `/routes/{id}/roles`, `/file-types`, `/file-types/suggest`, `/scanners`, `/scanners/{id}/test`, `/reports`, `/audit`, Fundament | Verwaltung | allgemeine Rechte |

Fehlt eine Sichtberechtigung, heißt es 404. Heruntergeladen wird immer als `application/octet-stream` mit `Content-Disposition: attachment`.

## 9. Oberfläche

Bausteine nach `KIT.md`, fünf Sprachen, hell und dunkel, ab 360 px. Farbpaar Moosgrün `#7BB32E` → `#2F7D4F`. Icon: zwei offene Türblätter mit einem Blatt Papier dazwischen, weiß. Eine Leiste oben sagt immer, wo man ist: **Büroseite**, **Anlagenseite** oder **Verwaltung**.

### Das Bild: der Windfang im Schnitt

Ein Schnitt durch ein echtes kleines Gebäude, in Übersicht, Einzelansicht und auf der Webseite: links die Büroseite mit Fenster, Schreibtisch und Lampe, rechts die Halle mit Rohren, Kessel und Schaltschrank, dazwischen der Windfang mit **zwei Türen**. Darin steht das Paket auf einem Tisch unter einer Prüflampe, daneben ein Pult mit Stempel.

| Zustand | Linke Tür | Im Windfang | Rechte Tür |
|---|---|---|---|
| Entwurf, Hochladen | offen | Paket wird hereingetragen, füllt sich mit dem Fortschritt | zu |
| Prüfung | zu | Lichtstreifen wandert über das Paket, je Schritt ein Haken an der Wand | zu |
| Wartet auf Freigabe | zu | Stempel liegt bereit, der Name steht am Pult | zu |
| Bereit | zu | Paket trägt den Stempel | offen |
| Abgeholt | zu | Tisch leer, Lieferschein bleibt am Haken | zu, Paket steht in der Halle |
| Angehalten | zu | gelbes Band ums Paket, Grund darunter | zu |
| Abgelehnt, Fund | zu | Paket im roten Kasten mit Schloss | zu |

- **In keinem Bild sind beide Türen offen.** Ein Test geht alle Zustände durch und prüft das.
- In der Gegenrichtung spiegelt sich die Bewegung, nicht das Gebäude: Büro bleibt links, Anlage rechts.
- Ein Satz darunter sagt immer dasselbe in Worten: „Wartet seit 20 Minuten auf Freigabe durch die Schicht in Halle 2.“ Bei `prefers-reduced-motion` steht das Bild still.
- Listen zeigen dieselbe Szene als kleinen Streifen: Tür, Paket, Tür.
- Eine Datei: `ui/pages/windfang-scene.js` mit `windfangScene({ state, direction, progress, steps, labels })`, Farben in `windfang.css`.

### Seiten

| Seite | Zugang | Zweck |
|---|---|---|
| **Übersicht** | Büro, Anlage | große Szene der eigenen jüngsten Sendung, „Das wartet auf Sie“, zuletzt Angekommenes |
| **Abgeben** | Büro, Anlage | eine Seite: Dateien hineinziehen, Strecke, Zweck, abschicken. Sagt vorher, was dort erlaubt ist |
| **Sendungen** | alle | Liste mit Filtern. Einzelansicht mit Szene, Befund in ganzen Sätzen, Dateien mit SHA-256, Zeitleiste |
| **Freigeben** | laut Strecke | links Wartendes, rechts alles für die Entscheidung: wer, wozu, was geprüft wurde und **was nicht**, Vergleich mit der Hersteller-Prüfsumme |
| **Abholen** | Büro, Anlage | große Karten, ein Knopf, wie es geprüft und weitergegeben wurde, Prüfsumme, wahlweise Paket für den Datenträger. Mit Handschuhen am Touchpanel bedienbar |
| **Begleitzettel** | alle | Druckansicht je Sendung |
| **Strecken** | Verwaltung | Karte mit Büro und Anlage und den Strecken als Wegen; Assistent: Richtung, Erlaubtes, Freigabe, Personen |
| **Scanner** | Verwaltung | je Scanner Zustand, Alter der Signaturen, „Jetzt testen“, letzte Selbsttests |
| **Dateitypen** | Verwaltung | eigene Typen, „aus Beispieldatei vorschlagen“ |
| **Nachweis** | Verwaltung | Zeitraum und Strecke, zum Drucken und Abzeichnen, CSV, XLSX |
| Verwaltung | Verwaltung | Konten, Rollen, Anmeldedienste, Einstellungen, Sicherung, Systemverlauf (Fundament) |

**Einrichtung:** Administrator → Adressen und Zertifikate → Scanner (weiter nur nach bestandenem Selbsttest oder mit klarer Warnung) → erste Strecke → Personen. Ohne bereiten Pflicht-Scanner wird keine Strecke aktiv.

**Wörter:** Sendung, Strecke, abgeben, prüfen, freigeben, abholen, angehalten, abgelehnt, Begleitzettel. Dieselbe Sache bekommt in keiner Sprache ein zweites Wort.

## 10. Demo

`windfang --demo` öffnet alle drei Zugänge auf `127.0.0.1:9340` bis `9342`, schreibt nur in einen eigenen Ordner und verbindet sich mit nichts. Der Scanner ist nachgestellt und heißt überall „Demo-Scanner“; eigene Dateien lassen sich wirklich hochladen, prüfen und abholen.

- Erfundenes Werk mit vier Strecken: Rezepte → Linie 2, Firmware → Anlagennetz, Unterlagen → Leitstand, Messdaten → Büro.
- Etwa 60 Sendungen aus 90 Tagen, über die echten Dienste mit zurückgestellter Uhr angelegt. Jeder Zustand kommt vor: Firmware mit passender Prüfsumme, ein verschlüsseltes Archiv, ein Rezept mit falscher Endung, ein Fund, eine Notfreigabe in der Nachtschicht, eine laufende Prüfung.
- Eine Person je Rolle, Zugangsdaten auf der Konsole. Namen in `demo.<sprache>.json`, keine echten Firmen oder Personen.

## 11. Befehlszeile

| Befehl | Zweck |
|---|---|
| `windfang` · `--demo [--language]` · `--data` · `--urls` · `--office-urls` · `--plant-urls` | Server |
| `service install\|uninstall` · `backup` · `restore` · `certificate` · `admin reset-password` · `audit verify` · `--info` · `--version` | Betrieb |
| `status [--json]` | für die Überwachung, auch Scanner und Signaturalter |
| `scanner test [name]` | alle vier Proben |
| `send <datei\|ordner> --server --route --reason [--subject] [--sha256] [--settle] [--wait [--timeout]] [--then move\|delete]` | abgeben, in Stücken und fortsetzbar. Eine Datei zählt erst, wenn sie ruht; `.part` wird übergangen. Aus einem Ordner mit mehr als 200 Dateien, über der Höchstgröße der Strecke oder mit Namen, die sich nur in Groß- und Kleinschreibung unterscheiden, werden mehrere Sendungen |
| `fetch --server --route --to <ordner> [--shipment] [--flat [--replace]] [--package] [--no-mark]` | abholen: als `.part` schreiben, SHA-256 prüfen, umbenennen, bestätigen. Liegt dasselbe schon da, nur bestätigen. Unter Windows bleibt das Internet-Kennzeichen, mit `--no-mark` nicht |
| `verify <paket> [--fingerprint]` | signiertes Paket ohne Server prüfen, wahlweise gegen einen erwarteten Fingerabdruck |

- `send` und `fetch` nehmen beide `--key-file` und `--ca` (nur diese Zertifikatsstelle gilt). Alle Optionen: `docs/command-line.md`.
- API-Schlüssel nur aus Datei oder Umgebungsvariable, nie als Argument.
- Exitcodes: 0 in Ordnung, 1 gescheitert, 2 falscher Aufruf. `status`: 3 Aufmerksamkeit, 4 ernst. `send --wait`: 5 angehalten, 6 abgelehnt.
- SFTP: Anleitung mit dem OpenSSH des Betriebssystems und einem geplanten `send`.

## 12. Pakete

MSI und ZIP für Windows x64, `tar.gz`, deb und rpm für Linux x64/arm64, Container für amd64/arm64, dazu `SHA256SUMS.txt`, Stückliste und Herkunftsnachweis. Dienst `ictbaden-windfang` unter Windows und Linux. Die Compose-Vorlage verweist auf das offizielle Bild `clamav/clamav`, Zweig 1.4 LTS, mit 6 GB Speicher in einem internen Netz und unserer `clamd`-Vorgabe; `clamd` ist der Hauptprozess, damit der Container bei dessen Ende neu startet, und ein zweiter holt die Signaturen. ClamAV selbst liefern wir nicht aus.

## 13. Sicherheitsregeln

1. **Im Zweifel nie durchlassen.** „Sauber“ entsteht nur aus einer ausdrücklich erkannten Antwort jedes Pflicht-Scanners. Leere Scannerliste, Ausnahme, Abbruch, Zeitablauf, unbekannter Text: nicht geprüft.
2. Herausgeben kann nur, wer einen `ReleaseTicket` hat. Es gibt keinen zweiten Weg, auch nicht für Administratoren, Sicherung oder Fehlersuche.
3. Dateinamen von außen werden nie zu Pfaden. Archive werden nie auf die Platte in ihre Pfade entpackt (kein `ExtractToDirectory`, kein `WriteToDirectory`).
4. Alles von außen hat Grenzen für Größe, Tiefe, Zahl und Zeit, auch Antworten der Scanner und Nachrichten des Hilfsprozesses.
5. Der Server verbindet sich nur zu eingetragenen Scannern, Anmeldediensten, Mailservern und Webhooks.
6. Jede ändernde Aktion schreibt in derselben Transaktion in den verketteten Systemverlauf, ebenso jede begonnene Abholung.
7. Protokolle und Fehlermeldungen enthalten nie Inhalte, Schlüssel oder Kennwörter.
8. Programme für den Befehlszeilen-Scanner stehen nur in der Konfigurationsdatei.
9. Tests sprechen nur Nachbauten auf `127.0.0.1` an. Im Repo liegt weder EICAR noch echte Schadsoftware.

## 14. Grenzen von 1.0

- Kein Entschärfen (CDR), keine Sandbox, kein DLP, keine mitgelieferten Scanner, keine mehrstufigen Freigabeketten, keine Gäste von außen, kein USB-Kiosk.
- Ein Server, keine Hochverfügbarkeit. Kein Einlesen von Paketen in einen zweiten Server (1.1).
- **ClamAV prüft nichts über 2 GB.** Solche Dateien werden angehalten, außer ein anderer Pflicht-Scanner schafft sie.
- **Defender ist experimentell**, bis er unter `NT SERVICE\…` auf echtem Windows Server belegt ist. **ICAP** ist nach RFC 3507 gebaut; genannt wird nur, womit es wirklich getestet ist.
- Die Prüfung liest Dokumente nach öffentlichen Beschreibungen; mit Microsoft Office selbst sind die Fälle nicht nachgestellt.
- Projektdateien von Steuerungen: Der Behälter wird erkannt, der Inhalt nicht beurteilt. Präparierte Projekte können Lücken im Engineering-Programm ausnutzen.
- „Signiert“ heißt Herkunft und Unverändertheit, nicht Harmlosigkeit. Sperrlisten werden ohne Internet nicht geprüft.
- Der Hilfsprozess läuft unter demselben Konto wie der Server; er hat keine Schlüssel, ist aber keine vollwertige Sandbox.
- Windfang ersetzt weder Firewall noch Datendiode. Wer Datenbank **und** Hauptschlüssel hat, kann das Protokoll fälschen.
- Nicht in einer echten Anlage erprobt, Installationsdateien nicht signiert, keine Prüfung durch unabhängige Sicherheitsfachleute (Pentest).
- **Normen:** Die Doku enthält eine Tabelle „Womit Windfang hilft“, vor allem BSI IND.3.2.A9 (Prüfung auf Schadsoftware, Anstoß durch die OT, Protokoll) [7]. Eine Aussage zur Konformität mit NIS2 oder IEC 62443 ist das nicht.

## 15. Abnahme

| Nr. | Kriterium |
|---|---|
| 1 | Build ohne Warnungen, alle Tests grün auf Windows und Linux, SQLite und PostgreSQL |
| 2 | **10-GB-Datei:** hochladen, Server mittendrin hart beenden, fortsetzen, mit `Range` abholen, SHA-256 gleich. Speicher des Servers bleibt dabei unter 500 MB |
| 3 | **Echtes ClamAV im Container:** EICAR roh, im ZIP, im 7z und hinter der Größengrenze wird nie als sauber gemeldet |
| 4 | Ausfalltest: Scanner aus, hängend, mitten im Senden getrennt, veraltet, mit Unsinnsantwort. In keinem Fall wird etwas bereit |
| 5 | Feindliche Dateien, im Test erzeugt: verkettetes ZIP, Präfix, Anhang, gelogene Länge, falsche CRC, Überlappung, `..` und `\`, TAR-Verknüpfung, tiefe Verschachtelung, U+202E, `docm` als `docx`, externe Vorlage, veränderte signierte EXE. Dazu Zufallsveränderungen ohne Absturz des Servers |
| 6 | Alle Endpunkte × drei Seiten × alle Rollen: falsche Seite 404, ohne Recht nichts, Cookie der Büroseite wirkt auf der Anlagenseite nicht |
| 7 | Niemand gibt Eigenes frei, auch kein Administrator und kein API-Zugang; Notfreigabe umgeht keine Prüfung |
| 8 | Test über alle Zustände und Übergänge: Ohne gültige Prüfung und Freigabe gibt der Tresor nichts heraus |
| 9 | Auf der Platte liegt nach allen Tests kein Klartext und kein Originalname |
| 10 | Szene: nie beide Türen offen, in beiden Richtungen, hell, dunkel und ohne Bewegung lesbar |
| 11 | Alle Seiten in fünf Sprachen ab 360 px ohne Überlauf, fehlende Texte oder Skriptfehler |
| 12 | Dienst startet aus MSI, deb, rpm und Container; `verify` erkennt ein verändertes Paket |
| 13 | Unabhängige Durchsicht mit Schwerpunkt Freigabestelle, Seiten und Zerleger; Blocker behoben |
| 14 | Einrichtung nach Anleitung mit ClamAV gemessen; nur die gemessene Zeit steht in der Werbung |

## Belege

1. NIST SP 800-82r3, PDF-Seite 103: https://nvlpubs.nist.gov/nistpubs/SpecialPublications/NIST.SP.800-82r3.pdf
2. BSI ICS-Security-Kompendium 2.0, Seiten 27, 94, 97: https://www.bsi.bund.de/SharedDocs/Downloads/DE/BSI/ICS/ICS-Security_kompendium_pdf.pdf?__blob=publicationFile
3. ClamAV, `scanners.c` und `clamd.conf.sample` (Zweig main): https://raw.githubusercontent.com/Cisco-Talos/clamav/main/etc/clamd.conf.sample · 2-GB-Grenze: https://manpages.debian.org/unstable/clamav-daemon/clamd.conf.5.en.html
4. SharpCompress: https://github.com/advisories/GHSA-6c8g-7p36-r338
5. RFC 3507, Abschnitte 4.5 und 4.6: https://www.rfc-editor.org/rfc/rfc3507.txt
6. MpCmdRun: https://learn.microsoft.com/en-us/defender-endpoint/command-line-arguments-microsoft-defender-antivirus
7. IT-Grundschutz-Kompendium 2023, IND.3.2.A9, PDF-Seite 691: https://www.bsi.bund.de/SharedDocs/Downloads/DE/BSI/Grundschutz/IT-GS-Kompendium/IT_Grundschutz_Kompendium_Edition2023.pdf?__blob=publicationFile&v=4

Eigene Festlegungen ohne Quelle: Ports, Fristen, Grenzwerte der Archive, Farbpaar, Zufalls-Nonce je Block, Leseanfragen statt Schlüssel im Hilfsprozess, Cookie-Name je Seite, Trennung von Administrator und Dateizugriff.