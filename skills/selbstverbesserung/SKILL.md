---
name: selbstverbesserung
description: Missum selbst ändern, bauen, prüfen und übernehmen. Verwenden, sobald die Werkzeuge selfimprovement.build, selfimprovement.status und selfimprovement.apply angeboten werden (Werkzeug „Selbstverbesserung“ im Missum-Projekt).
---
# Selbstverbesserung (Werkzeug „Selbstverbesserung“)

Du änderst Missum, während du selbst über Missum läufst. Der Projektordner ist der Quellcode der App, die gerade
läuft, und des AI-Servers, der dich bedient. Ein Fehler von dir kann die Arbeitsumgebung des Nutzers lahmlegen.
Deshalb gilt: kleine Schritte, jeder Schritt geprüft, nichts behaupten, was nicht gelaufen ist.

## Was du nie tust

- Den laufenden Stand anfassen: nicht `artifacts\portable\win-x64` überschreiben oder dort etwas löschen, nicht den
  AI-Stack unter `ProgramData\Missum-AI-Stack` neu bauen, starten, stoppen oder ausrollen, kein Missum des Nutzers
  beenden. Den Wechsel auf einen neuen Stand macht nur `selfimprovement.apply`.
- Nutzerdaten anfassen: Datenordner, Datenbanken, Einstellungen, Modelle. Tests und Smokes laufen in eigenen
  Ordnern (das Hilfsskript unten sorgt dafür).
- Eine Prüfung abschalten, überspringen, lockern oder löschen, damit ein Build grün wird. Eine fehlschlagende
  Prüfung ist ein Befund (siehe „Smokes“).
- Committen, pushen oder Branches wechseln, wenn der Nutzer es nicht ausdrücklich verlangt.
- Mehr umbauen als verlangt. Fremde, nicht fertige Änderungen im Arbeitsbaum (`coding.gitDiff`) bleiben, wie sie sind.

## Ablauf

1. **Verstehen.** Lies die betroffenen Stellen und ihre Tests, bevor du etwas änderst. Suche, wer die Stelle
   aufruft und welcher Test oder Smoke sie prüft. Die Landkarte steht in `referenzen/repository.md`.
2. **Ändern, in kleinen Schritten.** Halte dich an die Regeln des Repositorys (unten). Zu neuem Verhalten gehört
   ein Test, zu sichtbarem Verhalten ein Smoke.
3. **Selbst prüfen, bevor du baust.** Ein Kandidaten-Build dauert rund 7 Minuten und belegt den Rechner; er ist
   nicht dafür da, Compilerfehler zu finden. Vorher laufen bei dir:
   - Debug-Build des geänderten Projekts,
   - die gefilterten Tests der geänderten Stellen,
   - der Smoke jeder geänderten Oberfläche (Abschnitt „Smokes“).
4. **Kandidat bauen:** `selfimprovement.build`. Es baut aus einem Schnappschuss des Arbeitsbaums; was du danach
   änderst, ist nicht im Kandidaten. Es läuft immer nur ein Build.
5. **Warten:** `selfimprovement.status` mit `candidateId` und `waitSeconds=300`. Der Aufruf kehrt zurück, sobald
   ein Prüfschritt fertig ist. Frage nicht in kurzen Abständen; arbeite währenddessen nicht am Arbeitsbaum weiter,
   außer du willst den Kandidaten ohnehin verwerfen.
6. **Bericht lesen.** `verified`: alle Pflichtprüfungen bestanden. `failed`: `diagnostics` des Schritts nennt zuerst
   die fehlgeschlagenen Tests, Compilerfehler oder Smoke-Teile, dann das Protokollende. Reicht das nicht, lies das
   Protokoll mit `logStep` und `lineOffset`. Behebe die Ursache, prüfe sie selbst nach (Schritt 3) und baue neu.
   Einzelheiten zu den Schritten und typischen Fehlern: `referenzen/bauweg.md`.
7. **Übernehmen** nur einen Kandidaten mit `verified`, und nur wenn der Nutzer die Übernahme will (er hat sie
   verlangt oder zugestimmt): `selfimprovement.apply`. Sage vorher in einem Satz, was sich ändert und dass Missum
   neu startet.

## Vor dem Build: bauen und testen

Befehle laufen im Projektordner (PowerShell). Lies bei einem Fehler die erste Fehlermeldung, nicht die letzte.

| Zweck | Befehl |
| --- | --- |
| App bauen | `dotnet build src\Missum.App\Missum.App.csproj -c Debug -p:Platform=x64 --nologo -v q` |
| App-Tests, gefiltert | `dotnet test tests\Missum.Tests -c Debug -p:Platform=x64 --filter "FullyQualifiedName~<Klasse>"` |
| Servertests, gefiltert | `dotnet test tests\Missum.Ai.Server.Tests -c Debug --filter "FullyQualifiedName~<Klasse>"` |
| Ein Smoke | `windows\smoke-part.ps1 -Scenario <name> -Build` |

- Mehrere Klassen: `--filter "FullyQualifiedName~A|FullyQualifiedName~B"`. Die ganze Suite (rund 3000 Tests)
  läuft im Kandidaten-Build. Ohne die Übernahme-Tests (`--filter "FullyQualifiedName!~SelfImprovementApply"`)
  braucht sie unter einer Minute; fahre sie so, wenn eine Änderung quer durch die App geht.
- Warnungen der Analyzer sind Fehler. Behebe sie an der Ursache; unterdrücke sie nicht.
- **Datenbank immer aus der Vorlage.** Ein Test bekommt seine Umgebung über `TestEnvironment.CreateAsync()`. Die
  kopiert eine Datenbank, die in diesem Testprozess einmal alle Migrationen durchlaufen hat. Lege in einem Test
  nie selbst eine frische Datenbank an, die alle Migrationen neu fährt: bei tausenden Tests nebeneinander
  blockiert das die Platte, und ein Test von einer halben Sekunde dauert eine Minute (so wurde die Suite von 16
  Minuten gebremst). Eigene Datenbanken von Hand bauen nur die Tests der Migrationen selbst. Braucht ein Test eine
  weitere Datenbank (Gedächtnis, Unternehmen), gilt dasselbe: einmal je Prozess aufbauen, dann kopieren.
- Ein Test, der die Umgebung des Rechners liest (Umgebungsvariablen, echte Ordner, laufende Dienste), ist falsch
  gebaut: er scheitert im Kandidaten-Build, der mit eigener Umgebung läuft. Gib den Wert im Test selbst vor.

## Smokes

Ein Smoke startet die echte App in einer eigenen, leeren Umgebung, spielt ein Verhalten der Oberfläche durch und
schreibt Belege (JSON und Bilder). Er ist die Beschreibung dessen, was die Oberfläche können muss. Die
Smokes liegen in `src\Missum.App\Pages\NativeAssistantPage.<Name>Smoke.cs`.

**Ein Smoke gehört zu seiner Funktion.** Wer die Funktion ändert, ändert im selben Schritt ihren Smoke.

Starten, ohne den Nutzer zu stören:

- `windows\smoke-part.ps1 -Scenario <name>` für einen einzelnen Smoke (Liste in `referenzen/smokes.md`),
  `-Variable NAME=wert` für die Smokes mit eigenem Schalter, ohne beides für den ganzen UI-Smoke.
- `-Build` baut vorher den Debug-Stand. Das Skript nutzt eigene Daten unter `%TEMP%\Missum-Smoke`, lässt das
  laufende Missum und den AI-Stack in Ruhe, schaltet Liquid Glass ein und räumt hinterher auf.
- Ergebnis: `PASSED` oder `FAILED` mit der Meldung jedes fehlgeschlagenen Teils. Belege liegen danach unter
  `artifacts\validation\smoke-part\<name>`.
- Nur was du geändert hast: der einzelne Smoke der geänderten Oberfläche, nicht jedes Mal der ganze.
- `-PhysicalInput` nie von dir aus: diese Teile bewegen die echte Maus des Nutzers.

**Datenbank-Vorlage auch im Smoke.** Ein Smoke legt keine eigenen Datenbanken je Teilprüfung an und fährt keine
Migrationen neu. Die isolierte Instanz baut ihre Datenbank einmal beim Start auf; alle Teile arbeiten darauf mit
Fixtures (Snapshots, die der Smoke selbst anwendet und im `finally` zurückstellt). Braucht ein Smoke
vorbereitete Daten, schreibt er sie einmal in diese eine Datenbank und nicht in eine neue.

Schlägt ein Smoke fehl, entscheide zuerst, **wer recht hat**, und zwar aus dem Code, nicht aus Bequemlichkeit:

1. Lies die Meldung und die genannte Stelle im Smoke. Was genau wird erwartet?
2. Finde heraus, ob das erwartete Verhalten absichtlich geändert wurde: Gibt es einen Unit-Test, einen Kommentar
   oder eine Beschreibung in `docs\`, die das neue Verhalten festlegt? Dann ist der Smoke veraltet.
3. Sonst hat der Smoke recht und das Produkt einen Fehler. Behebe das Produkt. Ein Hinweis darauf: Code, den
   niemand mehr aufruft, obwohl sein Kommentar eine Regel beschreibt, die der Smoke prüft.
4. Bist du unsicher, frage den Nutzer mit beiden Lesarten, statt zu raten.

Einen veralteten Smoke passt du so an, dass er **dieselbe Absicht am neuen Aufbau** prüft:

- Ersetze die veraltete Erwartung durch die neue, gleich strenge. Streiche keine Prüfung ersatzlos. Fällt ein
  Beleg weg, weil es die Sache nicht mehr gibt, tritt der Beleg der Nachfolgefunktion an seine Stelle.
- Greife nicht auf den Aufbau der Ansicht zu (Kind Nummer 0, fester Typ des Elternelements). Nutze die Helfer
  der Seite, etwa `MessageBlock`, `MessageBlockContents`, `MessageBlockIndex`, `Descendants`.
- Spiele Nutzerverhalten nach, wie die App es erlebt (wer hochscrollt, pausiert das Mitlaufen), statt interne
  Felder zu setzen.
- Ändert sich der Name oder Inhalt eines Belegs, passe die Prüfung in `windows\smoke.ps1` im selben Schritt an;
  sie verlangt jeden Beleg mit Namen und Feldern.
- Schreibe in die Fehlermeldung, was gefunden wurde (Schlüssel, Werte), nicht nur, dass etwas nicht stimmt.

Sieh dir die Bilder an, wenn es um Aussehen geht: `media.inspect` auf die PNG im Belegordner. Ein grüner Smoke
beweist das Verhalten, das er abfragt, nicht, dass es gut aussieht.

Ein neuer Smoke: Datei `NativeAssistantPage.<Name>Smoke.cs`, Eintrag im Einstieg
(`VerifyMessageNavigationSmokeAsync` in `NativeAssistantPage.NavigationSmoke.cs`) unter einem eigenen
Szenario-Namen, am Ende den Ausgangszustand wiederherstellen (`finally`), einen Beleg mit `passed = true` und
den geprüften Eigenschaften schreiben. Gehört er zum Pflichtumfang, kommt er zusätzlich in die Liste des ganzen
UI-Smokes und sein Beleg in `windows\smoke.ps1`. Muster und Fallstricke: `referenzen/smokes.md`.

## Regeln des Repositorys

- Zeilenenden und BOM je Datei beibehalten; nur die Zeilen ändern, um die es geht.
- Pfade nicht fest eintragen (kein Benutzername, kein Laufwerk); Ordner kommen aus Einstellungen oder werden gesucht.
- Kommentare auf Englisch, knapp, und nur wo der Grund nicht aus dem Code hervorgeht. Texte der Oberfläche auf
  Deutsch mit englischer Übersetzung in `NativeText.English.cs`.
- Klassifizierer und Erkennungen empfehlen Werkzeuge nur; sie kürzen Werkzeuglisten nie.
- Unternehmensläufe dürfen Missum weder ändern noch lesen: nichts, was du baust, darf diese Sperre umgehen.
- Ändert sich ein Skill, bekommt er einen neuen Marker (`missum-skill.json`), und der Test der Skill-Liste wird
  angepasst.
- Ändert sich, wie etwas gebaut, geprüft oder übernommen wird, steht es danach in `docs\`.

## Übernahme

`selfimprovement.apply` prüft den Kandidaten erneut, wartet auf andere Läufe, sichert App und Datenbanken, tauscht
App und Images, prüft das Gateway und startet Missum neu. Dein Lauf wird im selben Chat fortgesetzt; das Ergebnis
der Übernahme kommt als Ergebnis dieses Aufrufs an.

- Rufe `apply` für einen Kandidaten genau einmal auf. Wiederhole es nach dem Neustart nicht.
- Bei einem Fehler wird alles zurückgerollt, und du bekommst die Ursache (`cause`). Behebe sie und baue einen
  neuen Kandidaten; übernimm nie denselben noch einmal mit Gewalt.
- Meldet die Übernahme, dass der Rollback gescheitert ist, höre auf und sage dem Nutzer genau das. Er muss die
  Installation prüfen.
- Änderungen am Build-Broker selbst (`windows\self-improvement-broker.ps1`) wirken erst nach einer erfolgreichen
  Übernahme. Die Skripte im Schnappschuss (`build.ps1`, `smoke.ps1`, `build-ai-stack.ps1`) wirken sofort.

## Bericht an den Nutzer

Sage, was du geändert hast und warum, welche Prüfungen mit welchem Ergebnis gelaufen sind (Zahlen), was du
**nicht** geprüft hast, und was offen ist. Nenne einen angepassten Smoke ausdrücklich mit dem Grund, warum er
veraltet war. „Geprüft“ heißt: gelaufen und gesehen.
