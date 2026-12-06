# Unternehmen

„Unternehmen“ (früher „Unternehmensführung“; intern `management`, `ChatMode.Management = 6`, englisch „Company“) ist der Modus, in dem die lokale KI
eine Firma gründet, aufbaut und führt. Der Modus ist allgemein: Jeder Nutzer gründet seine eigene Firma
mit eigenem Zweck und eigener Struktur. Alles, was die Firma tut, entscheidet und weiß, steht in der
**Firmenakte**, einer SQLite-Datenbank mit unveränderlichem, hash-verkettetem Journal.

Planung, Entscheidungen und Hintergründe: [UNTERNEHMENSFUEHRUNG-PLAN.md](UNTERNEHMENSFUEHRUNG-PLAN.md).

## Bedienung

| Ort | Inhalt |
| --- | --- |
| Rechte Seitenleiste | Nur in der Firmensitzung (Planungschat); in allen Tabs des Cockpits ist sie ausgeblendet |
| Linke Seitenleiste | Projekte wie in den anderen Modi. Das Projekt ist das **Zuhause** der Firma (Planungssitzung, Weisungen). Direkt unter dem Modustitel „Unternehmen“ die **Betriebskarte** (Betrieb starten, Anhalten, aktueller Schritt; zeigt auch, wenn deine Weisung bei angehaltenem Betrieb bearbeitet wird). Sie sieht in jedem Zustand gleich aus, der Button steht mittig; der Statuspunkt leuchtet bei laufendem Betrieb in der Akzentfarbe, angehalten grau. Unter den Projekten die **freigegebenen Projekte** der Firma nach Modus; ein Ladekreis zeigt das Projekt, dessen Sitzung gerade einen AI-Lauf hat (auch Sitzungen des Zuhauses zeigen ihn), ohne den Modus zu wechseln |
| Tab **Gründung** | Nur solange es im Projekt keine Firma gibt: Name, Zweck, Autor, Rechtsform, Lizenzen, Autonomiestufe. Danach öffnet sich der Tab Einstellungen |
| Tabs der Firma | Ansichten, die die Geschäftsführung selbst anlegt (z. B. Überblick, Webseite, Forschung). Ohne Ansichten zeigt **Start** einen Hinweis |
| Tab **Posteingang** | Nur was der Inhaber entscheidet: große Vorhaben in der Einspruchsfrist (Einspruch oder sofort freigeben), offene Anfragen (Einspruch, Zustimmung, Rückfragen), veröffentlichte Inhalte mit „Zurücknehmen“, Berichte. Befunde verwaltet die Geschäftsführung selbst (company.decide mit bezug=INT-… und befund_status behoben/akzeptiert); sie stehen im Journal (Filter „Befunde“). |
| Sitzungsfenster der Geschäftsführung | Jede Eingabe des Inhabers dort ist eine bindende Weisung: Missum bucht sie als Weisung (Status in_arbeit, unabhängig von der Autonomiestufe), die Geschäftsführung bearbeitet sie im selben Lauf und bezieht Aufgaben und Entscheidungen auf ihre ID. |
| Firmensitzungen in ChatGPT, Codex, Claude Science | Eine Eingabe des Inhabers in einer Firmensitzung („Firma · Projekt“, ältere „Firma · Aufgabe“) ist ein Arbeitsauftrag mit Priorität 1: Missum bucht ihn als Weisung (in_arbeit), das Modell führt ihn dort in den Rechten des Projekts nach den Vorstellungen des Inhabers aus; mit dem Lauf wird er erledigt, bei einem Fehler übernimmt ihn die Geschäftsführung, stoppt der Inhaber den Lauf selbst, wird er verworfen. Die Weisung kennt ihre Sitzung: Unterbrechen „Anhalten“ oder ein Neustart den Lauf, setzt „Betrieb starten“ ihn vor allen Firmenaufgaben mit „Fortsetzen“ in derselben Sitzung fort (gilt ebenso für Weisungen aus dem Sitzungsfenster der Geschäftsführung); lässt er sich dort nicht fortsetzen, übernimmt ihn die Geschäftsführung als offene Weisung mit Priorität 1. Hat der Inhaber die Sitzung gelöscht, ist der Auftrag verworfen; die Firma arbeitet ohne ihn weiter. Gelöschte Projekt- oder Planungssitzungen legt „Betrieb starten“ neu an, Bindungen gelöschter Sitzungen bleiben folgenlos. „Fortsetzen“ kann der Inhaber auch drücken, während die Firma selbst arbeitet; ihr Lauf macht Platz. Eine Projektsitzung hat keine eigene Aufgabe. |
| Tab **Journal** | Alle Buchungen mit Filter, Status der Hash-Kette. Neue Buchungen kommen oben dazu, ohne die Liste neu aufzubauen |
| Karte „Sitzung“ | Karte in voller Breite der Ansicht „Übersicht“ direkt unter dem Betriebsstatus, der in allen Ansichten oben steht (ohne sie der ersten Ansicht): der Verlauf der gerade arbeitenden Firmensitzung mit den Bausteinen des Chatfensters (Antworttext, Werkzeugschritte), fünf Zeilen hoch und fortlaufend am Ende; nur der Titel, keine Statusangaben |
| Tab **Einstellungen** | Die Gründungsangaben, später änderbar: Name, Zweck, Autor, Rechtsstatus, Lizenzen, Autonomiestufe, Webseite, dazu die Grenzen des Betriebs (eigene Vorhaben, Module je Ansicht, Veröffentlichungen je Woche, Tage bis zum Pflegebetrieb) und die Karte **Projekte der Firma** (Freigaben je Modus mit Rechten und Commits). Speichern bucht eine Änderung des Inhabers; ändert sich dadurch die Geschäftsordnung, ersetzt eine neue Fassung die alte |
| Tab **Herkunft** | Erscheint beim Klick auf eine Objekt-ID: das Objekt, seine Daten und die Kette „warum gibt es das?“ bis zur Weisung oder Entscheidung |
| Planungschat | Sitzungstab; hier spricht der Inhaber direkt mit der Geschäftsführung |

**Module** im Hauptfenster legt die Geschäftsführung mit `company.layout` an. Fest sind nur die Bausteintypen:
`kennzahl`, `kennzahlreihe`, `liste`, `tabelle`, `karten`, `fortschritt`, `status`, `zeitleiste`, `diagramm`,
`herkunft`, `text`, `aktionen`. Jedes Modul hat ein Menü mit **Anheften/Lösen**, **Ausblenden** und
**Herkunft anzeigen**. Was der Inhaber anheftet oder ausblendet, darf die Geschäftsführung nicht mehr ändern.

## Projekte der Firma

Die Firma hat keinen eigenen Ordnerbaum. Sie arbeitet in den bestehenden Projekten des Inhabers, die er im
Tab Einstellungen je Modus freigibt. Jede Freigabe ist ein **Bereich** der Firma (Modus, Ordner, Rechte,
Commit-Erlaubnis), gebucht als Änderung des Inhabers.

| Modus | Zweck für die Firma | Rechte |
| --- | --- | --- |
| ChatGPT | Recherche-Aufträge; die Antwort ist das Ergebnis | lesen oder voll |
| Codex | Arbeit an Dateien, Webseite | lesen oder voll, Commits erlaubbar |
| Claude Science | Forschung, Publikationen | lesen oder voll, Commits erlaubbar |
| Claude Meetings | nur lesen (Notizen, Chat, Transkripte) | immer lesen |

- Das Missum-Repository ist immer nur lesbar; Commits sind dort nie erlaubt.
- Commits sind aus, bis der Inhaber sie je Projekt erlaubt.
- **Sitzungen des Inhabers sind gesperrt**: Die Firma sieht und durchsucht sie nicht (kein Sitzungsgedächtnis,
  kein Projektrückblick). Wissen über ein Projekt liest sie aus den Projektdateien.
- Neue Projekte entstehen im **Unternehmens-Repository** (dem Projektordner des Modus) unter `ChatGPT\`,
  `Codex\` oder `Claude Science\` im Ordner mit dem Projektnamen: ab Autonomiestufe 2 durch die Firma selbst
  (mit einem Befund, den die Geschäftsführung verwaltet), sonst als Vorschlag, dem der Inhaber zustimmt. Volle Rechte, keine Commits.
- Jedes freigegebene Projekt (außer Meetings) bekommt sofort genau eine Firmensitzung „Firma · Projekt“. Alle
  Aufgaben des Projekts laufen nacheinander in dieser Sitzung; während eines Laufs ist sie an die Aufgabe gebunden,
  danach wieder an das Projekt. Wird ihr Kontext groß (über 96.000 Tokens), komprimiert Missum ihn vor der nächsten
  Aufgabe. Ältere Sitzungen „Firma · Aufgabentitel“ aus früheren Versionen werden nicht mehr verwendet.
- Projekte, deren Ordner es nicht mehr gibt, erscheinen nicht in der Freigabeliste.
- Die Webseite der Firma ist ein freigegebenes Codex-Projekt; wird die Freigabe entzogen, entfällt sie.

## Firmenakte

- Ort: `<Datenordner des Profils>\Companies\<firma>\firmenakte.db`, im Standardprofil
  `%LOCALAPPDATA%\Missum\Companies` (umlenkbar mit `MISSUM_COMPANY_ROOT`), bewusst außerhalb aller
  Arbeitsordner. Isolierte Profile und Smokes haben eigene Akten. Der Ordner ist für jeden Lauf gesperrt.
- Objekte mit ID-Präfix (`ENT-12`, `VOR-3`, `AUF-40` …), Verknüpfungen, Belege (inhaltsadressiert),
  Kennzahlverlauf, Volltextsuche, Sitzungsbindungen.
- Journal: nur anhängen (Trigger verbieten Ändern und Löschen), jede Buchung mit SHA-256 über den
  Vorgänger, Verknüpfungen eingeschlossen. Der Journal-Tab zeigt, ob die Kette intakt ist. Interne
  Zeiger und Zeitstempel (Meta-Schlüssel mit `_`, z. B. Exportstand) werden nicht gebucht.
- Ansehen schreibt nie in die Akte. Ob ein Modul noch Daten zeigt, prüft die Tagespflege (`leer_seit`);
  das Lagebild nennt Module, die seit 14 Tagen leer sind.
- Drei Schreibklassen: **Inhaber** (nur über die Oberfläche), **Modell** (nur über `company.*`),
  **Host** (Missum selbst: Läufe, Schritte, Belege, Commits, Fristen, Kennzahlen).
- Exporte alle 15 Minuten in den Ordner der Akte: `export/` mit `journal/<datum>.jsonl`, `handbuch/`, `berichte/`,
  `kettenkopf.txt`.
  Täglich ein Backup der Akte.

## Werkzeuge der Geschäftsführung

| Werkzeug | Zweck |
| --- | --- |
| `company.find`, `company.show` | Suchen und Lesen in der Akte, mit Herkunft |
| `company.decide` | Entscheidung mit mindestens zwei Optionen und Begründung |
| `company.initiative` | Vorhaben anlegen oder fortschreiben (höchstens `max_eigene_vorhaben` eigene gleichzeitig) |
| `company.task` | Aufgaben anlegen, blockieren, abbrechen; abschließen (mit Ergebnis) nur durch den Lauf der Aufgabe selbst |
| `company.learn` | Erkenntnis oder Fakt (Fakt nur mit Beleg), mit Dublettenprüfung |
| `company.ask` | Anfrage an den Inhaber: Einspruch, Zustimmung oder Rückfrage |
| `company.publish_request` | Inhalt zur Veröffentlichung einreichen, Aussagen mit Belegen; `ueberarbeiten=true` öffnet einen veröffentlichten Inhalt (offline bis zur neuen Freigabe) |
| `company.layout` | Ansichten, Module und Kennzahlen anlegen und pflegen |
| `company.projects` | Freigegebene Projekte mit Aufgaben und Firmensitzungen auflisten; neues Projekt anlegen (Stufe 2) oder vorschlagen |
| `site.build`, `site.check` | Webseite erzeugen und prüfen (nur wenn die Firma eine Webseite hat) |

## Governance

- **Verfahren**: frei · Einspruch (48 h, dann gilt es als angenommen: Sparten, Rollen, Ziele, Vorhaben) ·
  Zustimmung (Richtlinien, Autonomie, neue Projekte unter Stufe 2; Veröffentlichungen an einen Hash
  gebunden und nur einmal verwendbar) · nie. Ein angenommener Vorschlag wird zuerst angelegt; ist er
  ungültig, bleibt die Anfrage offen bzw. wird mit Grund abgelehnt.
- **Autonomiestufe** 0–2 im Tab Einstellungen. Stufe 0: jede neue Aufgabe wartet auf Freigabe. Unter Stufe 2
  braucht jede Veröffentlichung eine Zustimmung. Rücknahmen senken die Stufe.
- **Werkzeugregeln nach Stufe**: Auf Stufe 2 entscheidet die Firma selbst über Werkzeuge, Befehle und Pfade;
  fest gesperrt bleiben nur das Missum-Repository mit der Missum-Anwendung (kein Schreiben, keine Befehle,
  keine Selbstverbesserung) und die Dateien der Firmenakte (nur über `company.*`). Auf Stufe 0 und 1 gelten
  die Regeln unten; was der Inhaber erlauben kann (Code auf der Befehlszeile, weitere Programme, Lesen,
  Schreiben oder Befehle außerhalb des eigenen Projekts, schreibendes Git, Netzwerkadressen, Desktop-Werkzeuge),
  blockiert nicht, sondern legt eine Anfrage „Berechtigung: …“ (Zustimmung) in den Posteingang. Je
  Berechtigung gibt es eine Anfrage; nach „Zustimmen“ gilt sie für alle weiteren Läufe, eine Ablehnung meldet
  Missum dem Lauf mit der Antwort. Zugangsdaten, Missum, Firmenakte und der Veröffentlichungsweg der Webseite
  bleiben auf Stufe 0 und 1 fest.
- **Vorhaben**: Erfolgskriterium, Prüfer und Abbruchkriterium sind nach dem Anlegen fest. Große Vorhaben
  (> 20 h) starten erst nach der Einspruchsfrist; Aufgaben gibt es nur für aktive Vorhaben. „Erreicht“
  bestätigt der Host (alle Aufgaben erledigt) oder der Inhaber im Posteingang.
- **Belege**: Ein Fakt und jede veröffentlichte Aussage stützen sich auf Beobachtetes (Quelle, Beleg,
  Werkzeugschritt, Lauf, Experiment, Publikation, belegter Fakt), nie auf reinen Modelltext.
- **Werkzeuge** (`CompanyPolicy`): Arbeitet der Inhaber selbst in einer Sitzung der Firma, gelten die Regeln
  von Codex mit allen Werkzeugen, auch Computer-Use und Browser-Use. Selbstständige Firmenläufe nutzen
  automatisch die Codex-Werkzeuge (Dateien, Befehle, Dokumente, Bilder, Medien, Recherche, Lean), aber nur im
  eigenen Projekt und ohne Desktop-, Browser- und Programmsteuerung. Immer gilt: nie ins Missum-Repo, den
  Programmordner, die Firmenakte oder `.git` schreiben, keine Zugangsdaten lesen, keine Selbstverbesserung;
  Generator, Design und veröffentlichte Inhalte der Webseite ändern sich nur über den Veröffentlichungsweg.
  Befehle in selbstständigen Läufen: `python`, `node`, `lake`, `lean`, `dotnet` mit Skripten und Projekten
  aus dem eigenen Bereich, ohne Code auf der Befehlszeile, und lesendes `git`. Ein Skript im eigenen Bereich
  kann beim Ausführen trotzdem alles, was das Benutzerkonto darf; vollständige Abschottung bräuchte eine
  Isolation auf Betriebssystemebene.
- **Live-Anzeige**: Firmenläufe senden Nachrichten, Werkzeugschritte, Status und Kontext wie eigene Läufe an
  die Oberfläche; ihre Sitzungen laufen live mit.
- **Host-Git**: Commits sind aus, bis der Inhaber sie je Projekt erlaubt (nur Codex und Science mit vollen
  Rechten). Ohne Hooks, ohne fsmonitor, ohne Netzwerk; Commits je Repository nacheinander. Hat der Inhaber
  vor einer Aufgabe nicht committete Änderungen im Projekt, committet Missum nicht.
- **Anhalten** hält alles der Firma sofort an: Betriebsschleife, jeden Firmenlauf (auch einen, der gerade startet), Läufe in Aufgaben- und Projektsitzungen, die Weisung im Sitzungsfenster und wartende Eingaben; laufende Aufgaben werden wieder offen, offene Läufe geschlossen – auch wenn ein Abbruchschritt scheitert. Eine eigene Notbremse gibt es nicht mehr. Ohne Buchung des Inhabers über
  `totmann_tage` (Vorgabe 30) geht die Firma in den Pflegebetrieb (Totmannschalter).

## Betrieb

Nach „Betrieb starten“ arbeitet die Firma durchgehend, bis „Anhalten“ kommt, auch über
App-Neustarts hinweg. Reihenfolge: Weisungen → Reparaturen → Pflege → Ersatz von fiktivem Altbestand →
Ausbau → Erfindungen → Shop.

- Planung läuft in der Sitzung „Geschäftsführung · Betrieb“ im Zuhause der Firma. Jede Aufgabe nennt ein
  freigegebenes Projekt; Missum führt sie in dessen Firmensitzung „Firmenname · Projekt“ aus (`fortsetzung_von`
  verknüpft nur inhaltlich mit einer früheren Aufgabe). Die Sitzung erscheint im Projekt wie jede andere;
  der Inhaber kann jederzeit hineinschauen. Jeder Lauf beginnt mit einem deterministischen Lagebild.
- Startet der Inhaber selbst einen Lauf, bricht Missum den Firmenlauf auf dem Gateway ab und wartet zwei
  Minuten Ruhe nach dem Ende des Inhaberlaufs.
- Grenzen: Aufgabe 90 min, Planung 30 min (danach Abbruch auf dem Gateway), drei Versuche je Aufgabe,
  nach einem Fehlschlag Pause von 1 bis 30 min, nach fünf Fehlschlägen in Folge Pflegebetrieb. Ohne Arbeit
  wird der Planungsabstand von 20 min bis 4 h verdoppelt.
- Jede Weisung wird einmal geplant; danach ist sie in Arbeit (mit Aufgaben), erledigt (per Entscheidung
  ohne Aufgaben) oder bleibt als geplante Weisung im Lagebild.
- Eingaben des Inhabers in einer Aufgabensitzung werden als erledigte Weisung gebucht.
- Nach Absturz oder Neustart werden laufende Aufgaben wieder geöffnet und offene Läufe als abgebrochen
  gebucht. Eine Firma läuft immer nur in einer Missum-Instanz (`betrieb.lock`).
- Ein fehlschlagender Pflegeschritt (Export, Backup) wird als Befund gemeldet, ohne den
  Betrieb anzuhalten. Gleiche Befunde bleiben einer.

## Webseite

Hat die Firma eine Webseite nach dem Missum-Webseitenvertrag (`tools/build-site.mjs`, `tools/check-site.mjs
--json`, Inhalte in `content/<art>/<slug>/`), veröffentlicht Missum selbst; die Geschäftsführung reicht nur
ein: Wochengrenze (sonst wartet der Inhalt auf die nächste Woche) → Gegenprüfung der Aussagen in frischem
Kontext → Zustimmung (unter Autonomie 2) → `meta.json` auf veröffentlicht, Autor und Lizenz aus der Akte →
erzeugen und prüfen, bei Fehler exakt zurück → Hash muss dem geprüften Stand entsprechen → Commit mit den
Trailern `Missum-Inhalt` und `Missum-Journal` (Kopf der Hash-Kette).

Für Firmenläufe unter Autonomiestufe 2 sind Generator (`tools/`), Vorlagen (`templates/`), Design (CSS/JS), erzeugte Seiten,
Dateien unter `content/_*` und veröffentlichte Inhalte gesperrt; in `meta.json` steht immer `entwurf`. Das
Inhaltsmodell beschreibt die README der Webseite (Abschnitt „Inhalte und Generator“).

## Architektur

| Schicht | Dateien |
| --- | --- |
| Modell, Regeln, Abfragesprache, Bausteine | `src/Missum.Core/Company/` |
| Akte, Firmenverzeichnis | `src/Missum.Infrastructure/Company/` |
| Werkzeugnamen | `src/Missum.Ai.Contracts/CompanyTools.cs` |
| Server: Werkzeuge, Skill, Profil `management-v1` | `src/Missum.Ai.Server.Core/Company/`, `Skills/management/` |
| App: Ausführung, Buchhaltung, Betrieb, Projekte, Webseite, Exporte | `src/Missum.App/Services/Company/` |
| Oberfläche | `src/Missum.App/Pages/NativeAssistantPage.Management*.cs` |

Server-Änderungen wirken erst nach dem Neubau des Gateways (Docker-Stack).

## Tests

```powershell
dotnet test tests/Missum.Tests --filter "FullyQualifiedName~Company|FullyQualifiedName~ManagementMode"
```

```powershell
dotnet test tests/Missum.Ai.Server.Tests --filter "FullyQualifiedName~ManagementSkill"
```

UI-Smoke mit Liquid Glass: `MISSUM_SMOKE_UI_MANAGEMENT=1` (Gründung, Projektfreigaben, leeres Cockpit, alle
Bausteintypen, Posteingang, Journal, Einstellungen).
