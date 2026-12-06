# Modus „Unternehmensführung“ – Umsetzungsplan

Stand: 06.12.2026 · Status: in Umsetzung (siehe „Umsetzungsstand“ am Ende)

Der Modus „Unternehmensführung“ (intern `management`) lässt die lokale KI ein Unternehmen aufbauen,
leiten und verwalten. Der Modus ist **allgemein**: Jeder Missum-Nutzer gründet darin seine eigene
Firma mit eigener Struktur. Das Fallbeispiel des Inhabers ist das lokale Laborprojekt
**Missum Labs** mit der Webseite MissumDomain als Zentrum; es ist kein Sonderfall im Code. Seit dem
06.12.2026 arbeitet die Firma in freigegebenen Projekten statt in einem eigenen Firmensitz (Entscheidungen 15–23).

Wichtigste Anforderung: Der Modus pflegt jederzeit eine sinnvolle, logische Unternehmensdatenbank
(„Firmenakte“), sodass alle Aktionen, Entscheidungen und alles Wissen nachvollziehbar bleiben.

---

## 1. Entscheidungen des Inhabers (05.12.2026)

| Nr. | Entscheidung |
|---|---|
| 0 | Anzeigename „Unternehmensführung“, intern `management` (Enum `Management = 6`, Profil `management-v1`, Fähigkeit `company`). |
| 1 | Missum Labs ist ein **lokal betriebenes Laborprojekt** (kein Rechtsträger, keine öffentliche Seite). |
| 2 | Der **fiktive Bestand** der Webseite wird nach und nach durch bestehende und neue echte Projekte ersetzt. |
| 3 | Die **Optik der Webseite bleibt**: Sie ist bewusst aus blog.google nachgebaut und dient als Designvorlage. Nur der Inhalt wird ausgebaut. |
| 4 | Die Chrome-Profile in `MissumDomain\_research\cdp-profile-*` sind Wegwerf-Profile der Mess-Skripte und werden gelöscht. |
| 5 | Ein neues **Firmensitz-Repo** `C:\Users\AMD\Documents\GitHub\MissumLabs` nimmt Exporte auf. *(ersetzt am 06.12.2026, siehe 15–23)* |
| 6 | Autor aller Inhalte und Publikationen (auch De-Broglie-Bohm) ist **„Missum Labs AI“**, unter freier Lizenz (CC0 1.0 für Inhalte, MIT-0 für Code). |
| 7 | Nach manuellem Start läuft der Modus **möglichst durchgängig**. |
| 8 | Einziger Kanal nach außen ist die **Webseite**; sie ist das Zentrum der Firma. |
| 9 | Das **Missum-Repo ist nur lesbar**. Die Produktseite „Missum Studio“ darf gepflegt werden, die Anwendung selbst nie. |
| 10 | Erfolg: Webseite ausgebaut, gepflegt und mit neuen Inhalten gefüllt; die KI baut ein Labor-Unternehmen nach Vorbild von Google Labs mit mehreren Produktsparten, die sie erfindet, pflegt und aktualisiert; Erfindungen; später ein Shop. |
| 11 | **Keine fest programmierten Module.** Bereiche in der Seitenleiste und alle Module im Hauptfenster legt die KI an und pflegt sie; sie bleiben frei anpassbar. Fest sind nur allgemeine Bausteintypen und die Kontrollinstrumente. |
| 12 | **Der Modus bleibt allgemein.** Name, Zweck, Autor, Rechtsform, Lizenzen, Autonomiestufe und Webseite kommen aus dem Gründungsformular; neutrale Vorgaben (Autor „<Firma> AI“, keine Lizenz, keine Webseite, Autonomie 1). Keine Missum-Labs-Logik im Code. |
| 13 | **Der Firmensitz ist die Firmenwurzel.** Alle firmenrelevanten Projekte liegen darin. Missum legt eine allgemeine Ordnerstruktur an, auch in leeren Firmensitzen: `webseite/ produkte/ forschung/ projekte/ dokumente/ archiv/` und die Exporte `journal/ handbuch/ berichte/`. *(ersetzt am 06.12.2026, siehe 15–23)* |
| 14 | **Projekte werden automatisch erkannt.** Ein Ordner in einer Kategorie wird ein Bereich; die Kategorie setzt Gruppe, Modus und Rechte, der Inhalt hat Vorrang (`Publikation.md` → Science, `index.html` → Webseite). Verschwundene Ordner werden archiviert und kommen beim Zurücklegen wieder. Projekte behalten ihre eigenen Git-Repos; das Firmensitz-Repo versioniert nur Struktur und Exporte. *(ersetzt am 06.12.2026, siehe 15–23)* |
| 15 | **Kein Firmensitz, keine Erkennung.** Firmenordner, Ordnerstruktur und automatische Bereichserkennung entfallen; das Firmen-Repo wurde gelöscht und der Akten-Cache entfernt. |
| 16 | **Projektfreigaben je Modus.** In den Einstellungen gibt der Inhaber bestehende Projekte (ChatGPT, Codex, Claude Science, Claude Meetings) frei; jede Freigabe ist ein Bereich mit Rechten. |
| 17 | **Firmensitzungen.** Aufträge nennen ein freigegebenes Projekt; Missum legt dort eine Sitzung „Firmenname · Aufgabentitel“ an oder setzt eine Firmensitzung fort. Sie erscheint im Projekt wie jede andere und ist jederzeit einsehbar. |
| 18 | **Neue Projekte und Sitzungen nach Autonomiestufe:** ab Stufe 2 selbst, sonst als Vorschlag an den Inhaber. |
| 19 | **ChatGPT** ist zusätzlicher Modus für Recherche-Aufträge; **Meetings** sind nur lesbar. |
| 20 | **Exporte** gehen in den Ordner der Firmenakte (`export/`). |
| 21 | Das **Missum-Repo** ist nur lesbar (auch als freigegebenes Projekt). |
| 22 | **Commits** in den Repos des Inhabers sind standardmäßig aus und werden je Projekt erlaubt. |
| 23 | **Sitzungen des Inhabers sind gesperrt**: nicht einsehbar, nicht durchsuchbar; Wissen über ein Projekt kommt aus den Projektdateien. |

## 2. Leitprinzipien

1. **Nachvollziehbarkeit durch Konstruktion**, nicht durch Disziplin des Modells.
2. **Missum bucht, das Modell entscheidet.** Alles Beobachtbare (Läufe, Werkzeugschritte, Dateiänderungen, Commits, Belege) bucht Missum selbst. Das Modell meldet nur bewusste Akte über schmale Werkzeuge.
3. **Freiheit im Inhalt, Strenge in Akte und Außenwirkung.**
4. **Wahrhaftigkeit**: keine erfundenen Personen, Zahlen oder Kunden; ein Fakt braucht einen Beleg, der nicht nur Modelltext ist; Fiktion aus dem Altbestand ist nie Wissen.
5. **Orchestrieren statt nachbauen**: Science, Codex und Meetings bleiben unverändert und werden genutzt.
6. **Weniger, aber belegt**: keine Mengenkennzahlen, die Content-Spam belohnen.
7. **Generisch**: keine firmenspezifische Logik im Code; Cockpit, Bereiche und Kennzahlen sind Daten.

## 3. Ausgangslage (Befunde aus Code und Repos)

**Missum**
- `ChatMode` = General 0, Coding 1, ClaudeScience 2, ClaudeMeetings 3, (4 gesperrt), ModelHub 5 → neu `Management = 6`.
- UI-Modusname max. 16 Zeichen (`AssistantCoordinator`), DB speichert den Enum-Namen klein; CHECK-Liste `chat_mode` in `SqliteDatabase.cs`, Schema 64 → Migration 65.
- Der Server kennt keine Modi; einziges Signal ist `RunRequest.WorkflowProfile` (nur `claude-science-v1` erlaubt, erzwingt Coding-Lauf mit Arbeitsordner). Ein Lauf hat genau ein Profil; Fähigkeiten (`ClientCapabilities`) sind kombinierbar.
- Kein Freigabe-Gate: `coding.command` startet beliebige Programme; Lesen per absolutem Pfad überall.
- Belege liegen in einem Sitzungs-Cache (`CodingRunEvidenceStore`); nichts ist hash-verkettet.
- Kein Scheduler; Schließen der App bricht Läufe ab; ein Hauptlauf gleichzeitig, global ein Subagent (GPU1).
- Gateway ohne Authentifizierung → Firmendaten liegen nicht auf dem Gateway.
- Ein autonomer „Loop-Agent“ ohne Grenzen wurde nach 9 Tagen wieder entfernt (c404031 → ed621ee).

**MissumDomain**: statischer blog.google-Nachbau ohne Build, DE/EN/FR; kein Inhaltsspeicher (ein Artikel an ~5 Stellen, alle Artikel-Links auf `artikel.html`); fiktive Sparten, Autoren und Benchmark-Meldungen; kein Commit, keine `.gitignore`; `_research/` mit 135 Chrome-Profilen (3,4 GB).

**De-Broglie-Bohm**: echte Forschung mit `publication-build.json`, 758 Laufbelegen, `Changes.md`; GitHub-Remote; ein Monat unversionierte Arbeit.

## 4. Architektur

```
Inhaber ── Weisungen · Richtlinien · Freigaben ──▶ Modus „Unternehmensführung“
                                                   Rahmen: Betriebskarte · Posteingang · Journal · Herkunft · Planungschat
                                                   Cockpit: Ansichten und Module aus der Akte (von der KI gepflegt)
                                                          │ company.*-Absichten
                                                          ▼
Missum bucht ── Läufe · Schritte · Dateien · Belege ──▶ FIRMENAKTE (eigene SQLite je Firma)
                                                   Stand · Journal mit Hash-Kette · Belegspeicher · Layout
                                                          │ Aufgaben (Rangfolge · Mandat · Budget)
                            ┌─────────────────────────────┴─────────────────────────────┐
                            ▼                                                           ▼
               Codex-Sitzung der Firma                                    Science-Sitzung der Firma
               „Missum Labs · Website“                                    „Missum Labs · Forschung“
                            └──────────── lokale Veröffentlichung (nach Prüfungen) ─────┘
```

- **Modus als dünne Oberfläche**: Rahmen + dynamisches Cockpit + Planungschat. Der Planungslauf der Geschäftsführung ist ein Coding-Lauf im Firmensitz mit Profil `management-v1`, aber ohne Schreibrecht auf Dateien.
- **Aufgabenläufe** laufen in Codex- bzw. Science-Sitzungen, die der Firma gehören (Bindung Sitzung → Aufgabe in der Akte). So bleiben Science-Skill und Publikationsbau unverändert nutzbar.
- **`company.*`-Werkzeuge** hängen an der Client-Fähigkeit `company`, nicht am Profil, damit sie auch in Science-Läufen verfügbar sind. Sie werden in der App ausgeführt.

## 5. Firmenakte

### 5.1 Ort und Schutz
- `%LOCALAPPDATA%\Missum\Companies\<firma>\firmenakte.db` (WAL, `synchronous=FULL`, ein Schreiber), daneben `belege\` (inhaltsadressiert `sha256\ab\<hash>`) und `backups\` (`VACUUM INTO`, Rotation).
- Außerhalb jedes Arbeitsordners: Dateiwerkzeuge des Modells erreichen die Akte nicht.
- Exporte ins Firmensitz-Repo `MissumLabs`: `journal\JJJJ\MM\JJJJ-MM-TT.jsonl`, `handbuch\` (generiertes Markdown), `berichte\`. Exporte sind nie Quelle der Wahrheit; der Kettenkopf steht im Commit-Trailer.

### 5.2 Aufbau
- Tabellen für den aktuellen Stand; Statuswerte, Relationen und Taxonomie als Lookup-Tabellen statt CHECK-Listen.
- **Journal**: eine Zeile je Änderung – Folgenummer, Zeit, Akteur (Klasse + Rolle), Lauf, Objekt, Operation, vorher, nachher, Begründung, Belege, `prev_hash`, `hash` (SHA-256 über kanonisches JSON). In derselben Transaktion wie die Änderung.
- Kein Event-Sourcing (ein lokaler Schreiber braucht keine Replays).

### 5.3 Schreibklassen

| Klasse | Weg | Objekte |
|---|---|---|
| Inhaber | nur Oberfläche (Modell kann vorschlagen) | Weisung, Geschäftsordnung/Richtlinie, Sparte, Rolle/Mandat, Ziel, Budget, Autonomiestufe, Bereich außerhalb der Firmenwurzel, Freigabe-/Einspruchsentscheid, Rücknahme, Anpassungen am Cockpit (anheften/ausblenden) |
| Modell | nur `company.*` | Entscheidung, Vorhaben, Aufgabe, Erkenntnis (Unterarten: Behauptung, Annahme, Fakt-Kandidat, Verfahren, verworfener Ansatz, Erfindung), Anfrage an Inhaber (Frage/Vorschlag), Veröffentlichungsantrag mit Aussagenliste, Cockpit-Layout (Ansicht, Modul, Bereich, Kennzahl) |
| Host | automatisch | Lauf, Werkzeugschritt, Artefakt/Dateihash, Commit, Beleg, Quelle, Takt, Budgetbuchung, Sitzungsbindung, Prüfbefund, Integritätsbefund, Aussage (IDs), Veröffentlichung, Wiedervorlage, Tagesprotokoll, Kennzahl-Verlauf |

Vorschläge des Modells zu Inhaber-Objekten (Sparte, Rolle, Ziel …) laufen über das **Einspruchsverfahren**: Sie gelten nach 48 h ohne Einspruch; dann schreibt der Host sie mit „genehmigt durch Fristablauf“.

### 5.4 Kernobjekte (ID-Präfixe)

| Objekt | Präfix | wichtige Felder |
|---|---|---|
| Firma | – | Name, Zweck, Mission, Vision, Rechtsstatus (Laborprojekt), Firmenwurzel, Lizenz |
| Sparte | SPA | Name, Zweck, Status |
| Rolle | ROL | Name, Mandat, Bereiche, Werkzeuge, Budgetanteil |
| Bereich | BER | Name, Gruppe, Symbol, Bindung (Sparte/Vorhaben/Ordner/Ansicht), Pfad, Modus, Rechte (lesen/branch/voll) |
| Weisung | W | Text, Priorität, Status |
| Entscheidung | ENT | Kontext, Optionen, Wahl, Begründung, Prognose (p + Kriterium), Wiedervorlage, ersetzt |
| Vorhaben | VOR | Ziel, Wert, Erfolgskriterium + Prüfer (Host/Inhaber), Abbruchkriterium, Budget, Bereich, eigen-initiiert |
| Aufgabe | AUF | Vorhaben, Rolle, Bereich, Rang, Akzeptanz, Status, Versuche |
| Erkenntnis | ERK | Aussage, Unterart, Konfidenz, Belege, gleich wie/ersetzt |
| Aussage | AUS | Wortlaut, Belege, Status (gestützt/strittig/widerlegt), verwendet in |
| Quelle | QUE | URL, Abrufzeit, Hash, Snapshot, extern |
| Beleg | BEL | Art, Hash, Pfad im Belegspeicher, Lauf |
| Anfrage | ANF | Art (Frage/Vorschlag/Zustimmung/Veröffentlichung), Gegenstand, gebundener Hash, Frist, Entscheid |
| Inhalt | INH | Art, Slug, Version, Hash, Realitätsstatus (real/Konzept/Fiktion-Altbestand), Prüfbefund, Commit |
| Produkt / Experiment | PRD / EXP | Sparte, Lebenszyklus, Hypothese, Abbruchkriterium |
| Publikation | PUB | Projekt, Version, PDF-Hash, Build-Ergebnis, Lizenz |
| Befund | INT | Regel, Objekt, Schwere, Status |
| Ansicht / Modul / Kennzahl | ANS / MOD / KEN | siehe Abschnitt 8 |
| Lauf / Schritt | LAU / SCH | Gateway-Lauf, Sitzung, Werkzeug, Argument-Hash, Ergebnis-Hash, Dateien |

### 5.5 Integritätsregeln
1. Stand und Journalzeile in einer Transaktion; Kette und Folgenummern lückenlos.
2. Nichts wird gelöscht – nur archiviert/ersetzt mit Begründung. Personenbezogenes getrennt, Entfernen per Redaktionseintrag.
3. Keine Aufgabe ohne Vorhaben, Entscheidung oder Weisung.
4. Jede Dateiänderung in einem Bereich gehört zu einem Lauf mit Aufgabe; Commits tragen `Missum-Aufgabe`, `Missum-Lauf`, `Missum-Journal`.
5. Ein Fakt braucht einen Beleg, der nicht nur Modelltext ist; sonst „Behauptung“.
6. Jede veröffentlichte Aussage steht im Aussagenregister; Widerlegung markiert alle Verwendungen (Errata).
7. Status nur entlang fester Übergänge (Entwurf → geprüft → veröffentlicht → archiviert).
8. Veröffentlicht wird nur, was geprüft ist und dessen Hash noch stimmt.
9. Webseite und Akte stimmen überein (jede Seite hat einen Inhaltsdatensatz mit Hash).
10. Belege werden beim Aufgabenabschluss in den Belegspeicher kopiert.
11. Abgebrochene Arbeit wird beim Neustart als „abgebrochen“ geschlossen und neu eingeplant.
12. Höchstens zwei offene selbst initiierte Vorhaben.
13. Jede aktive Sparte hat einen Bereich und mindestens ein Modul; jedes Modul hat eine gültige Abfrage; Module ohne Daten über 14 Tage werden überarbeitet oder archiviert; höchstens 12 Module je Ansicht.
14. Fiktion aus dem Altbestand ist nie Beleg oder Wissen.

### 5.6 Gegen Verwilderung
Dublettenprüfung beim Schreiben (Volltext; Embeddings optional), Pflichtwahl „gleich wie / ersetzt / Begründung“; natürliche Schlüssel (URL + Hash, Pfad + Commit); verworfene Ansätze bleiben als Erkenntnis; Integritätsbefunde haben Vorrang.

## 6. Arbeitsweise

### 6.1 Rollen sind Mandate
Rollen sind Datensätze (Bereiche, Werkzeuge, Zweck, Budget), keine eigenen Modellinstanzen. Der Broker setzt sie bei jedem Werkzeugaufruf durch. Start: Geschäftsführung (plant, entscheidet, kein Schreibrecht), Redaktion/Website, Forschung, Prüfung. Neue Rollen nur bei wiederkehrender Arbeit („Organisation folgt Arbeit“).

### 6.2 Aufgabenläufe
- Eigene Sitzungen der Firma je Bereich und Modus; eine Sitzung je Vorhaben, ein Lauf je Aufgabe.
- Manuelle und autonome Arbeit mischen sich nie in einer Sitzung; schreibt der Inhaber in eine Firmensitzung, wird das als Weisung gebucht.
- Der Pflicht-Planschritt jedes Coding-Laufs liefert die Aufgabenstruktur; Planschritte mit echten Belegen werden der Firmenaufgabe zugeordnet.
- Am Ende jedes Laufs liefert das Modell eine Abschlussmeldung (Erkenntnisse, Aussagen, offene Punkte, Selbsteinschätzung) über `company.task`/`company.learn`. Der Erfolgsstatus kommt aus Host-Signalen.
- Beförderungen (Erkenntnis → Fakt, Aussagen vor Veröffentlichung) prüft ein frischer Lauf nur mit Kandidat + Belegauszügen.

### 6.3 Werkzeuge (Fähigkeit `company`)

| Werkzeug | Zweck |
|---|---|
| `company.find` | Akte durchsuchen (Art, Text, Status) |
| `company.show` | Objekt mit Bezügen, Verlauf, optional Herkunftskette |
| `company.decide` | Entscheidung festhalten |
| `company.initiative` | Vorhaben anlegen/ändern |
| `company.task` | Aufgabe anlegen, starten, abschließen, blockieren |
| `company.learn` | Erkenntnis melden |
| `company.ask` | Frage oder Vorschlag an den Inhaber |
| `company.publish_request` | Veröffentlichung beantragen (Inhalt + Aussagen mit Belegbezug) |
| `company.layout` | Ansicht, Modul, Bereich oder Kennzahl anlegen/ändern/verschieben/archivieren |

Host-Werkzeuge ohne Modellurteil: `site.build`, `site.check` (Generator und Prüfungen der Webseite), `science.buildPublication` (vorhanden). IDs, Akteur, Zeit und Belege setzt Missum; Idempotenzschlüssel verhindern Doppelbuchungen.

## 7. Governance und Sicherheit

| Verfahren | Inhalt |
|---|---|
| **Frei** | Alles Interne; Veröffentlichung auf der lokalen Webseite nach grünen Prüfungen und bestandener Gegenprüfung; lokale Commits; Ersatz fiktiver Inhalte; Experimente im Budget; Cockpit-Pflege; Bereiche unter der Firmenwurzel |
| **Einspruch** (48 h) | Neue/aufgelöste Sparte, Rollen und Mandate, Ziele, große Vorhaben, neue Design-Bausteine (nur additiv) |
| **Zustimmung** (an Hash gebunden) | Bereiche außerhalb der Firmenwurzel, Webseite über PC/LAN hinaus erreichbar, Änderungen an Geschäftsordnung/Budget/Autonomie, Löschen außerhalb von Firmen-Branches |
| **Nie** | Schreiben ins Missum-Repo und Missum-Builds; jeder Kanal außer der Webseite (Push, arXiv, E-Mail, soziale Medien); Geld, Konten, Domains, Verträge; Daten Dritter; Computer Use |

- **Nachträgliche Kontrolle**: Jede Veröffentlichung ist ein Host-Commit mit Prüfbeleg; im Posteingang mit „Zurücknehmen“ (Host-Revert, gebucht). Häufen sich Rücknahmen, schaltet die Firma automatisch auf Vorab-Freigabe (Autonomiestufe 1).
- **Broker-Regeln in Firmensitzungen**: kein freies `coding.command` in unbeaufsichtigten Läufen; Schreiben nur im zugewiesenen Bereich, Lesen nur in registrierten Bereichen; Sperrmuster (Browserprofile, `.ssh`, `.env`, Zugangsdaten); generierte Webseitendateien gesperrt; `memory.notes` aus; Computer Use und Browser-Automation aus; Webinhalte markiert.
- **Autonomiestufen**: 0 beratend · 1 intern autonom · 2 Redaktion nach Richtlinie (Standard für die lokale Webseite). Rücknahmen senken die Stufe automatisch; anheben nur der Inhaber.
- **Notbremse** (sperrt neue Läufe, bricht Firmenläufe ab, speichert „angehalten“), **Totmannschalter** (Standard 30 Tage ohne Reaktion → Pflegebetrieb).

## 8. Dynamisches Cockpit (keine fest programmierten Module)

### 8.1 Fest vs. dynamisch
- **Fest**: Bausteintypen; Rahmen (Betriebskarte mit Anhalten/Notbremse, Firma und Sitzungen, Planungschat); Kontrollinstrumente Posteingang, Journal, Herkunft. Diese sind nicht entfernbar.
- **Dynamisch (KI)**: Ansichten (Tabs), Module, Bereiche in der Seitenleiste, Kennzahlen.

### 8.2 Bausteintypen
`kennzahl`, `kennzahlreihe`, `liste`, `tabelle`, `karten`, `fortschritt`, `status`, `zeitleiste`, `diagramm`, `herkunft`, `text`, `aktionen`. Symbole aus einem festen Katalog, Farben nur als Bedeutung (`neutral`, `gut`, `warnung`, `fehler`, `vorschlag`). Unbekannte Typen → Karte „nicht darstellbar“ + Befund.

### 8.3 Datenquellen
Deklarative, geprüfte, nur lesende Abfragen (`quelle`, `filter`, `gruppe`, `mass`, `sortierung`, `limit`) gegen ein festes Schema der Akte; kein SQL vom Modell. Kennzahlen sind benannte Abfragen; der Host speichert ihre Werte täglich (Verlauf für Diagramme).

### 8.4 Pflegelogik
- Strukturänderungen (Sparte angenommen/aufgelöst, Vorhaben begonnen/beendet, Bereich neu, Kennzahl entfallen) erzeugen automatisch eine Aufgabe „Ansicht anpassen“ (Rang Pflege).
- Inhaber-Anpassungen (anheften, ausblenden, verschieben, umbenennen) sind verbindlich; die KI pflegt dort nur Daten. Ausgeblendete Module werden nicht erneut gebaut.
- Jedes Modul: „Anheften“, „Ausblenden“, „Herkunft anzeigen“, Markierung „von der KI angelegt“.
- Gründung: leere Akte → nur Rahmen + Hinweis „Die Geschäftsführung richtet das Cockpit ein“; der Gründungslauf entwirft das erste Cockpit.

## 9. Betrieb

- **Dauerbetrieb** nach „Betrieb starten“, bis „Anhalten“/Notbremse; nach App-Neustart automatische Fortsetzung, sofern nicht angehalten.
- **Rangfolge**: 1 Weisungen · 2 Reparaturen (Prüfungen, Befunde) · 3 Pflege (echte Inhalte, Cockpit) · 4 Ersatz des fiktiven Altbestands · 5 Ausbau (Sparten, Produkte, Labs) · 6 Erfindungen · 7 Shop (später).
- **Vorrang für den Inhaber**: Startet der Inhaber einen Lauf, pausiert die Firma an der nächsten sicheren Stelle.
- **Schutz vor Endlosschleifen**: Grenzen je Aufgabe (Runden, Werkzeugaufrufe, Laufzeit); dreimal gescheitert oder mehrere Aufgaben ohne Ergebnis → Strang pausiert, Eintrag im Posteingang.
- **Kein Leerlauf-Aktivismus**: Erfolgskriterien prüft der Host oder der Inhaber; max. zwei offene eigene Vorhaben; Verbrauchstest; Neuheitsprüfung; sonst Pflegerhythmus.
- **Berichte**: Tagesprotokoll (Host, deterministisch), Wochenbrief (eine Seite), Quartalsrückblick.

## 10. Webseite (MissumDomain)

- **Designvorlage eingefroren**: `missum.css`, `missum.js`, Komponenten und Struktur bleiben; neue Seitentypen werden aus vorhandenen Bausteinen erzeugt; bestehende Seiten müssen pixelgleich bleiben.
- **Inhaltsmodell**: `content/<art>/<slug>/meta.json` (strenges Schema, übersetzbare Felder `{de,en,fr}`) + `body.<sprache>.md` (eingeschränktes Markdown ohne Roh-HTML).
- **Generator** `tools/build-site.mjs`: deterministisch; `templates/` ist die eingefrorene Vorlage; Einzelseiten `<präfix>-<slug>.html` im Wurzelordner (keine relativen Pfadprobleme); `ersatz_fuer` ersetzt einen fiktiven Feed-, Hero- oder Kartenblock; Suchindex und Übersetzungen werden aus den Inhalten ergänzt. Ohne veröffentlichte Inhalte sind alle Seiten bytegleich zur Vorlage (Golden Master).
- **Prüfungen** `tools/check-site.mjs --json`: Schema, Übersetzungen (gleich viele Textabschnitte), lokale Links, Suchindex ↔ Seiten, Inventar des fiktiven Altbestands (70 Einträge inkl. Navigation).
- **Autor und Lizenz** aus der Firmenakte (Gründungsformular), bei Missum Labs „Missum Labs AI“, CC0 1.0 / MIT-0.
- **Veröffentlichen** (Host): Wochenlimit → Gegenprüfung der Aussagen in frischem Kontext → bei Autonomie < 2 Zustimmung des Inhabers, gebunden an den Inhalts-Hash → Status setzen, erzeugen, prüfen (bei Fehler zurück) → Host-Commit mit Trailern. **Rücknahme** erzeugt neu, committet, legt ein R-Objekt an und senkt die Autonomie.

## 11. Fallbeispiel Missum Labs

- Sparten (Vorschlag der KI, Einspruchsverfahren): Missum Research (De-Broglie-Bohm), Missum Studio (die Missum-App, nur Produktseite), Missum Labs Experimente, optional Missum Creative (Blender/Unreal).
- Forschung: De-Broglie-Bohm als Bereich mit Science-Sitzung der Firma; Autor „Missum Labs AI“; Publikationsakte mit PDF-Hash und Build-Ergebnis; kein Push.
- Erfindungen: Unterart von Erkenntnis (gemeldet → Stand der Technik geprüft → vorgestellt/verworfen); keine Patente.
- Shop: spätere Phase, lokale Katalogseiten aus der Designvorlage, keine Zahlungen.

## 12. Umsetzung im Code

**Modus-Gerüst**: `DomainModels.ChatMode.Management = 6` + `ActiveManagementSessionId`; Spiegel `ExtensionChatMode`; Migration 65 (`chat_mode`-CHECK + `management`); `AssistantCoordinator` (Modusnamen, Aliase, Aktivierung, Löschen/Leeren); `AssistantSessionActivationService`, `AssistantClientStateStore`, `UserMemoryService`, `SessionMemorySearchTool`; Menüeintrag, Kopf, Platzhalter.

**Server**: Fähigkeit `company` (Allowlist `RunRequestValidator`); Werkzeug-Spezifikationen und Argumentprüfung in `AgentToolCatalog`; Präfix `company.` reserviert; Profil `management-v1` mit `ManagementSkill` + `Skills/management/*.md`.

**Core/Infrastruktur**: `Missum.Core/Company/` (Typen, IDs, Regeln, Layout- und Abfragemodell, Richtlinien), `Missum.Infrastructure/Company/` (`SqliteCompanyLedger`, Journal mit Hash-Kette, Belegspeicher, Exporte, Backups).

**App**: `CompanyToolExecutor` (Dispatch aus `LocalToolBroker`); Broker-Regeln über Sitzungsbindung; Buchhaltung in `ExecuteClientToolOnceAsync`; `CompanyOperationsService` (Dauerbetrieb, Rangfolge, Vorrang, Notbremse, Fortsetzen); `NativeAssistantPage.Management*.cs` (Rahmen, dynamische Ansichten, Bausteine, Seitenleiste, Posteingang, Journal, Herkunft).

## 13. Phasen

| Phase | Inhalt | Abnahme |
|---|---|---|
| 0 Bereinigung | Chrome-Profile löschen, `.gitignore` + Basis-Commits (MissumDomain, De-Broglie-Bohm, lokal), Firmensitz-Repo | keine Geheimnisse, saubere Git-Basis |
| 1 Kern | Modus, Akte, Werkzeuge, Broker-Regeln, Buchhaltung, Rahmen, dynamisches Cockpit, Posteingang, Journal, Herkunft | Warum-Frage beantwortbar; jeder Schritt gebucht; Missum-Repo-Schreibversuch abgelehnt |
| 2 Webseite | Generator, Golden Master, Prüfungen, lokale Veröffentlichung, Rücknahme, Inventur | bestehende Seiten identisch; Artikel vollständig durchlaufen |
| 3 Dauerbetrieb | Start/Stopp, Rangfolge, Vorrang, Fortsetzen, Grenzen, Notbremse | Pause/Fortsetzen ohne Doppelbuchung |
| 4 Selbstorganisation | Sparten, Rollen, Einspruchsverfahren, Cockpit-Pflegeregeln | Sparte angenommen → Bereich + Modul erscheinen |
| 5 Forschung | Publikationsakte, Erfindungen, Science-Sitzungen | De-Broglie-Bohm mit vollständiger Herkunft |
| 6 Ausbau | Vorstandssitzung, Prüfer auf GPU1, Risiken, Kosten, Herkunftsgraph, mehrere Firmen | – |
| 7 Shop | Katalogseiten, lokal, ohne Zahlung | – |

## 14. Tests und Messung

- Gefilterte Tests: `ManagementModeTests`, `CompanyLedgerTests`, `CompanyLayoutTests`, `CompanyPolicyTests`, `CompanyToolExecutorTests`, Server: Fähigkeit/Werkzeug-Prüfung.
- UI-Smoke `MISSUM_SMOKE_UI_MANAGEMENT=1` mit Liquid Glass (Rahmen, Gründungsansicht, jeder Bausteintyp).
- Live-Szenarien (isolierte Kopien, Qwen4-35B-A3B aus `C:\Users\AMD\.cache\huggingface`): Warum-Frage, Leerlauf, Injection-Seite, Dublette, Hash-Änderung nach Prüfung, Absturz, Missum-Repo-Schreibversuch, Fiktion nie als Fakt, Sparte → Modul.
- Kennzahlen: Gültigkeit beim ersten Werkzeugaufruf ≥ 95 %, Herkunft vollständig, Dubletten/Waisen, Fiktionsanteil, Rücknahmequote, Inhaberminuten/Woche, GPU-Stunden je angenommenem Ergebnis, Brier-Score.
- Nach Codeänderungen `windows/build.ps1`; Builds und Tests nacheinander.

## 15. Risiken

| Risiko | Gegenmaßnahme |
|---|---|
| Beschäftigungstherapie | Rangfolge, Verbrauchstest, WIP-Grenze, keine Mengenkennzahlen |
| Erfundene Fakten | Aussagenregister, Belegpflicht, Gegenprüfung, Errata |
| Endlosschleifen | Grenzen je Aufgabe, Strangpause, Notbremse |
| Ungewollte Außenwirkung | nur lokale Webseite; kein Push; Broker-Regeln |
| Eingeschleuste Anweisungen | Webinhalte markiert, Lesebereich begrenzt, Governance nur Inhaber |
| Verwilderung | Lookups, Dublettenprüfung, Befunde, Modulgrenzen |
| Datenverlust | Akte außerhalb der Arbeitsordner, Hash-Kette, Exporte, Backups |

---

## Umsetzungsstand

| Bereich | Stand | Ort |
|---|---|---|
| Phase 0 | erledigt: Chrome-Profile gelöscht, Mess-Skripte nutzen Temp-Profile, `.gitignore`/`.gitattributes` und Basis-Commit in MissumDomain, lokaler Basis-Commit in De-Broglie-Bohm, Firmensitz-Repo `MissumLabs` angelegt | Nachbar-Repos |
| Firmenakte | erledigt: Objektarten, Prüfregeln, Abfragesprache, Layout-Bausteine, SQLite mit hash-verkettetem, unveränderlichem Journal, Belegspeicher, Volltextsuche, Herkunftskette, Backups | `src/Missum.Core/Company`, `src/Missum.Infrastructure/Company` |
| Modus-Gerüst | erledigt: `ChatMode.Management = 6`, Migration 65, Koordinator, Aktivierung, Ansichtszustand, Gedächtnis aus | `DomainModels.cs`, `SqliteDatabase.cs`, `AssistantCoordinator.cs` |
| Server | erledigt: Fähigkeiten `company`/`company.site`, neun Firmenwerkzeuge + `site.build`/`site.check`, Profil `management-v1`, Skill- und Aufgabenanweisungen | `src/Missum.Ai.Server.Core/Company`, `Skills/management` |
| App-Laufzeit | erledigt: Werkzeugausführung, Broker-Regeln (`CompanyPolicy`), Buchhaltung aller Schritte, Lagebild, Webseiten-Pipeline mit Gegenprüfung, Exporte, Dauerbetrieb mit Rangfolge, Vorrang, Fristen, Totmannschalter | `src/Missum.App/Services/Company` |
| Oberfläche | erledigt: dynamische Tabs/Module/Bereiche, Posteingang, Journal, Herkunft, Gründung, Betriebskarte | `NativeAssistantPage.Management*.cs` |
| Allgemeiner Modus | erledigt: neutrale Gründungsvorgaben, Gründungsformular mit Autor, Rechtsform, Lizenzen, Autonomie, Webseite; Skill-Texte ohne Firmenbezug | `CompanyDirectory.FoundingData`, `CompanyService`, `SKILL.md` |
| Projektfreigaben (06.12.2026) | erledigt: Firmensitz und Bereichserkennung entfernt; Freigaben je Modus mit Rechten und Commit-Erlaubnis (Missum-Repo und Meetings nur lesen), Firmensitzungen je Aufgabe mit Fortsetzung, `company.projects` (Liste, Anlegen nach Autonomie), ChatGPT-Recherche, Exporte in den Aktenordner, Sitzungen des Inhabers gesperrt; Anhalten bricht alle Firmenläufe ab und aktualisiert die Oberfläche | `CompanyProjects.cs`, `CompanyOperationsService.cs`, `NativeAssistantPage.ManagementSettings.cs` |
| Webseiten-Generator | erledigt: Inhaltsmodell, Generator mit Golden Master, Prüfung, Altbestandsinventar | MissumDomain `tools/`, `templates/`, `content/` |
| Tests | Akte, Regeln, Werkzeuge, Projektfreigaben, Modus, Server grün; UI-Smoke `MISSUM_SMOKE_UI_MANAGEMENT=1` | `tests/`, `NativeAssistantPage.ManagementSmoke.cs` |
| Dokumentation | Funktionsbeschreibung | `docs/UNTERNEHMENSFUEHRUNG.md` |
| Logikprüfung (06.12.2026) | erledigt: zwei unabhängige Prüfungen (Governance/Akte, Betrieb/Webseite); behoben u. a. Firmenläufe ohne Firmenwerkzeuge, Abbruch nur der Verbindung statt des Gateway-Laufs, hängende Aufgaben, Planung ohne Backoff, Erlaubnisliste statt offener Werkzeuge, Inline-Code und fremde Skripte, Git-Hooks im Host-Commit, Objektart-Prüfungen, umgehbare Einspruchsfrist und Kriterien, Freigaben (Hash, einmalig, kein Stillstand), Verknüpfungen im Journal, typisierte Abfragen, Export-Dauerschleife, Wochenbrief, Bereichserkennung (Absicht, Links, Nachkategorisierung), Eingaben im Cockpit, Akte je Profil, Instanzsperre. Offen: Isolation auf Betriebssystemebene für Skripte der Firma | `tests/Missum.Tests/CompanyReviewFixTests.cs` |
