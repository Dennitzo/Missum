# Unreal-Werkzeug auf Epics Python — Prüfnachweis

Stand: Lauf vom 22.11.2026, Engine Unreal 5.8.4 (`E:\UnrealEngine\UE_5.8`),
Testprojekt `C:\Users\AMD\Documents\GitHub\GrandTheftCyberpunk`.

## Kanal und Umgebung

Die Erweiterung arbeitet ausschließlich über Epics Python: der Editor startet mit
`-ExecutePythonScript=` auf die Laufzeit unter `extensions/unreal/runtime/`, die
Quittung (Bereitschaft, Kanal, Fähigkeiten) landet in einem temporären Prüfverzeichnis.
Die Quittung meldet `channel.type=python`, `runtimeVersion=0.2.0`, Pumpe
`register_ticker_callback` und Transport `loopback-tcp`; rund 46 Fähigkeiten.
Bekannte Stolpersteine sind im Code und hier dokumentiert: `-NoShaderCompile` verursacht
eine Assertion beim Editorstart und darf nicht gesetzt werden; der Editor beendet sich
nach dem Skript selbst, deshalb hält die Laufzeit ihn mit
`EditorPythonScripting.set_keep_python_script_alive(True)` am Leben.

## Werkzeugkatalog

Das Gateway erlaubt höchstens 16 Modellwerkzeuge pro Aktion
(`ExtensionManifestValidator.MaximumToolsPerAction`). Der Katalog ist deshalb auf
13 Gruppenwerkzeuge konsolidiert: status, connect, launcher.start, level, asset,
material, actor, camera, light, sky, class, blueprint, view.capture. Die Teiloperation
steht im Feld `operation`; für Blueprint- und Materialbearbeitung trägt das Feld `edit`
die eigentliche Teiloperation. Der Adapter übersetzt das in die granularen
Editorbefehle und entfernt die Steuerfelder. Ältere Szenarien unter
`tools/scenarios/` mit granularen Namen wie `unreal.actor.place` laufen mit dem
neuen Adapter nicht mehr; die maßgeblichen Nachweise liegen in den Szenarien
`phaseX-grouped-tools.json`, `phaseY2-quest-component.json`, `phaseS-sky-light.json`
und `phaseW-verify.json`.

## Geprüfte Fähigkeiten

Karten und Schauspieler: Öffnen, Platzieren, Lesen, Ändern, Entfernen und Speichern
liefen mehrfach fehlerfrei; die Karte `MissumCityGrid` meldete zuletzt 20 Schauspieler.
`actor.verify` meldet Lage, Ausdehnung, Materialfelder, Abstand zur Kamera und
Blickfeldlage; die Zuordnung von `M_NeonCyan` und `M_ConcreteGrey` auf die richtigen
Felder zweier Geometrien ist datenbasiert belegt. Materialien mit Parameterausdrücken
und Instanzen sind über die Materialbearbeitung erzeugt und zugewiesen worden.
Himmel und Licht: `sky.create` mit Sonnenhöhe −90 meldet `isNight=true`, die
Himmelsablesung zählt je System eine Instanz, `light.read` und `level.save` laufen grün.
Blueprints: `BP_MissionGameMode`, `BP_PlayerCharacter`, `BP_NPC_Citizen` und
`BPC_QuestTracker` liegen als Assets im Projekt; der Spielmodus steht in
`Config/DefaultEngine.ini`. Graphen (`TickProgress` und weitere) werden angelegt und
kompiliert, das Speichern läuft über das Objekt, nicht über den Pfad.

## Grenzen über Epics Python

Knotenerzeugung und Pin-Verbindung gibt es in dieser Engineversion nicht; es fehlen
SchemaAction- und NodeFactory-Klassen. Variablen lassen sich nicht anlegen: der Probebeweis
zeigt, dass `EdGraphPinType` die Eigenschaft `pin_category` für Python nicht exponiert
(Fehler „Failed to find property ‚pin_category'“), `add_member_variable` scheitert damit
systematisch; die Bauplanvorlagen melden das je Variable mit der echten Fehlermeldung.
Datenassets (`DT_QuestObjective`) lassen sich nicht erzeugen: die Python-Datenfabrik
öffnet ohne gesetzte Klasse einen modalen Auswahldialog und blockiert den Kanal; der
Weg ist deshalb abgeschirmt und bricht mit klarer Fehlermeldung ab. Aufnahmen: der
Editorweg `HighResShot` lieferte im Editor ohne laufendes Spiel keine Datei, und das
Editorfenster stand der Fensteraufnahme nicht offen; die Sichtprüfung wird deshalb
korrekt mit `verdict=unavailable` gebucht (`matchesCapture` greift), die Platzierung
selbst ist datenbasiert über `actor.verify` bestätigt.

## Launcher und Fab

Der Launcher-Locator findet die Installation ohne feste Pfade über laufenden Prozess,
Uninstall-Registry, Launcher-Manifeste und bekannte Ordner; die ausführbare Datei ist
auf diesem Rechner unter dem Portal-Pfad vorhanden, der Prozess lief während der
Prüfung nicht. Der Start läuft über das Anwendungsprogramm, das den Locator-Befund an
den Adapter übermittelt; im Prüfwerkzeug-Kontext fehlt dieser Befund, deshalb meldet
`unreal.launcher.start` dort berechtigt „nicht gefunden“. Der Fab-Durchlauf per
Computersteuerung ist bewusst interaktiv und bleibt offen; alles Vorbereitende
(Locator, Start, Kanal) ist geprüft.

## MissumBridge-Rückbau

Der frühere eigene C++-Editor-Speicher ist vollständig entfernt: im Testprojekt
existiert `Plugins/MissumBridge` nicht, die `.uproject` enthält keinen Eintrag, die
Besitzmarke `.missum-owned` ist gelöscht. Die Entnahme-Logik in
`UnrealApplicationLauncher.cs` bleibt als Schutz für fremde Projekte bestehen; ein
Live-Test im Testsuite verlangt das Fehlen beider Spuren.

## Testnachweise

Gezielte Läufe: `UnrealIntegrationTests`, `UnrealPythonChannelTests` und der
Akzeptanzkatalog-Test in `tests/Missum.Tests` (9 von 9 bestanden), dazu
`UnrealVisionReviewTests` in `tests/Missum.Ai.Server.Tests` (bestanden) und der
Adapter-Bau ohne Fehler. Vom Unreal-Auftrag unabhängige Testfehler in der Gesamtsuite
(Dokumentformel- und Artefakt-Tests, Neustart- und Wissenschaftsklient-Tests) sind
nicht Teil dieser Änderung und bleiben offen; sie wurden hier weder reparabel benannt
noch als erledigt ausgegeben. Zusätzlich wurde die Abdeckliste der tragbaren
Werkzeugakzeptanz um den fehlenden Eintrag der Computersteuerung ergänzt.

## Ausbaustufe 0.4.0: Knoten, Pins, Epics Toolsets (Lauf vom 07.12.2026)

Engine Unreal 5.8.4 (`E:\UnrealEngine\UE_5.8`, deutscher Editor), Wegwerfprojekt aus `TP_BlankBP`,
Editor mit `-EnablePlugins=ToolsetRegistry,EditorToolset,AutomationTestToolset` wie der Produktionsstarter.

**Probe (Phase 0).** `unreal.BlueprintGraphEditor`, `BlueprintGraphPin` und
`BlueprintEditorLibrary.get_basic_type_by_name` sind ohne Plugin erreichbar (Kernmodul
`BlueprintEditorLibrary`, geladen über `Kismet`). Mit den Plugins meldet die Registry 20 Toolsets
(rund 295 000 Zeichen Schema). `list_available_nodes` liefert rund 40 000 Kennungen mit lokalisierten
Kategorien (`Entwicklung|PrintString`, `Eventhinzufügen|EventBeginPlay`). Epics `create_node` mit
`Development|PrintString` und `read_graph_dsl` scheitern deshalb im deutschen Editor; mit englischer
Editorsprache für die Dauer des Aufrufs (je Richtung etwa 0,7 s, nicht gespeichert) laufen beide.
`CaptureViewport` liefert ein PNG synchron in 60 bis 90 ms.

**Kanal direkt (30 + 14 + 5 Schritte).** Variablen (float mit Standardwert, `array<linearcolor>`,
`object:Actor`), Knoten (Ereignis, Funktionsaufruf, Variable lesen, Makro, Verzweigung, eigenes
Ereignis, freie Kennung `Delay`), Verbindungen samt Typfehlermeldung (`Float → Boolean`), Pinwerte
(Text, Farbe), Bauteile (Punktlicht mit `#FF8800`, Static Mesh mit Kegel), DSL schreiben und lesen,
Kompilieren (`BS_UP_TO_DATE`), Variablen entfernen. Toolsets: `list`, `describe` (Signaturen und
volles Schema), `call` synchron und asynchron (`DiscoverTests`), Sperre für
`ProgrammaticToolset.execute_tool_script`, Pflichtparameter, Bilder als Datei. Die Editorsprache ist
nach englischen Aufrufen wieder `de`.

**Echter Adapter.** `phaseAA-blueprint-graph.json` (19 Aufträge), `phaseAB-toolsets.json` (9) und
`phaseAC-scene-capture.json` (10) liefen über `Missum.UnrealAdapter.exe` ohne fehlerhaften Auftrag.
Die Viewportaufnahme mit `annotate` zeigt Raster und Beschriftungen (`SCHALTER`, `BODEN`,
`CAMSCHALTER`), die Kameraaufnahme den Blueprint-Würfel mit orangem Punktlicht.
`AgentSkillToolset.ListSkills` nennt BlueprintBasics, DefaultOutdoorLighting, MaterialBasics und
UnrealSkillBestPractices.

**Gefundene und behobene Fehler.**
- `blueprint.create` mit `replace` auf einen vorhandenen Pfad öffnete den modalen Dialog
  „Bestehendes Objekt überschreiben“ und hielt den Kanal an. `replace` verwendet den Blueprint
  jetzt weiter und setzt nur die Elternklasse.
- `KismetSystemLibrary` heißt in Python `SystemLibrary`; die Funktionssuche nutzt feste Klassenpfade.
- `dsl.read` hinterließ den Blueprint als geändert (Epics Decompiler legt Probeknoten an); war er
  vorher übersetzt, wird er danach erneut kompiliert.
- Die Blueprint-Zusammenfassung zählte geerbte Variablen nie (Selbsttest schlug schon vorher fehl)
  und listete Bauteile doppelt.

**Selbsttests.** `tools/unreal-ops-selftest.py` 71 von 71 (nach den Ende-zu-Ende-Läufen 88 von 88); `dotnet test` gezielt
(`Unreal*`, `ComputerRoutingSelection*`, `ComputerToolBoundary*`: 44 von 44;
`UnrealSkill*`, `ImageSkill*`, `UnrealVisionReview*`: 3 von 3).

## Ende-zu-Ende mit Qwen4-35B-A3B UD-Q8_K_XL (Lauf vom 07.12.2026)

Portables Missum in einem isolierten Profil, Liquid Glass an, Werkzeug „Unreal Engine“ über das
echte Werkzeugmenü, Modell `coding/Qwen4-35B-A3B-UD-Q8_K_XL~d6f11463bda2` (Vision über
`mmproj-F16`, beide GPUs, ohne Subagent). Auftrag: Blueprint `BP_Lichtschalter` mit bool-Variable,
Würfel- und Punktlicht-Bauteil und BeginPlay → PrintString, kompilieren, neue Karte mit Boden und
Lichtschalter, Aufnahme, `media.analyze`, Befund an `unreal.status`.

**Ergebnis.** 36 Werkzeugschritte in 17 Minuten, alle Teile des Auftrags erledigt: Variable,
Bauteile (`#FFA500`, Intensität 5000), Knoten über `node.add` und `pin.connect`, Text über
`pin.set`, `BS_UP_TO_DATE`, Karte, Boden, Lichtschalter bündig auf dem Boden, Himmel nach der
ersten Bildprüfung selbst ergänzt, Nahaufnahme über eine eigene Kamera, Sichtprüfung am Ende mit
`matchesCapture: true`.

**Gefundene und behobene Fehler.**
- `unreal.connect` mit `engineVersion: "5.8.4"` (so meldet es `unreal.status`) scheiterte, nur
  `5.8` wurde erkannt. Beide Formen und `UE_5.8` wählen jetzt dieselbe Engine; die Fehlermeldung
  nennt die installierten Engines.
- Die Sichtprüfung wurde dreimal abgelehnt, obwohl `media.analyze` genau die Aufnahme geprüft
  hatte: zuerst fehlte `analyzedSha256`, danach stand ein `unreal.level save` zwischen Aufnahme
  und Bericht und galt als Änderung. Jetzt ergänzt Missum den Hash aus der Aufnahme mit dieser
  `operationId`; Lesen, Prüfen, Speichern und Kompilieren gelten nicht mehr als Änderung (App
  und Adapter gleich); jede Ablehnung nennt den konkreten Grund.
- `sky.create` setzte die Sonne tagsüber immer senkrecht (Grad und Bogenmaß vermischt): der
  Würfel hatte schwarze Seiten. Der Sonnenstand folgt jetzt der Tageszeit (Mittag rund 49°,
  16:30 rund 22° aus Westen, nachts unter dem Horizont).
- `unreal.actor place` setzt Blueprints über `assetPath` und lädt Blueprint-Klassen für
  `actorClass` nach; Beschreibung und Parameter sagen das jetzt (das Modell wich auf Python aus).
- Aufnahmen lagen in `%TEMP%\missum-program-integrations\captures`; sie liegen jetzt im
  Projektordner der Sitzung unter `Captures\Unreal`.
- `compileStatus` kam als `<BlueprintStatus.BS_UP_TO_DATE: 3>`, `generatedClass` als Objekt mit
  Speicheradresse; jetzt `BS_UP_TO_DATE` und der Klassenpfad.
- Mit `annotate` verdecken Epics Beschriftungen kleine Objekte; die Antwort sagt das jetzt
  (`annotationNote`). Eine neue leere Karte meldet `lightingNote` (kein Licht).
- `CaptureViewport` rendert mit dem Blickwinkel des Viewports, nicht dem der Kamera; Epic bietet
  dafür keinen Parameter und der Viewport-Blickwinkel ist aus Python nicht setzbar. Die Antwort
  nennt die Abweichung (`fieldOfViewNote`).
- Das selbst gestartete Editorfenster stand in `instances` als nicht steuerbar; gesperrte
  Toolsets standen zugleich unter `toolsets` und `denied`.

**Prüflauf 3 (21 Schritte, 8 Minuten).** Neue Karte, Himmel 16:30 (Sonnenhöhe 21,8°, Azimut 259°,
langer Schatten im Bild), Blueprint mit `unreal.actor place` über `assetPath` gesetzt (ohne
Python), `compileStatus` `BS_UP_TO_DATE`, beide Aufnahmen unter `<Projekt>\Captures\Unreal`, im
temporären Ordner keine neue Datei; Speichern zwischen Bildprüfung und Bericht wurde nicht mehr
abgelehnt. Dabei gefunden und behoben:
- `component.set` mit `relative_location: "0,0,120"` scheiterte; Vektoren und Drehungen nehmen jetzt
  auch `"x,y,z"`, `(X=..,Y=..,Z=..)`, `(Pitch=..,Yaw=..,Roll=..)` und Schlüssel in beliebiger
  Schreibweise an.
- Ohne `analyzedSha256` ließ Missum den Befund durch, der Adapter verglich aber den leeren Hash
  (`matchesCapture: false`). Missum trägt den Hash jetzt vor dem Weiterreichen nach.
- Das Himmelslicht von `sky.create` war Stationary und ohne gebaute Beleuchtung wirkungslos:
  sonnenabgewandte Flächen blieben schwarz. Es ist jetzt Movable mit Echtzeiterfassung und wird
  sofort neu erfasst; live geprüft, die Schattenseiten tragen danach Himmelslicht.

**Funktionstest aller 15 Werkzeuge (Lauf 4).** Jede Funktion einmal knapp: status, connect,
launcher.start, level, sky, light, class, asset samt OBJ-Import, material, actor, blueprint (Variable,
Knoten, Verbindung, Pinwert, Kompilieren, Vorlage npc), python, toolset (list, describe, call), camera,
view.capture, image.input, media.analyze. Alle Werkzeuge wurden erreicht; der Lauf geriet danach in
eine Schleife um die Materialfarbe und wurde von Hand beendet. Gefundene und behobene Fehler:
- **Materialien waren nie verdrahtet.** `connect_material_property` und
  `connect_material_expressions` bekamen den Ausgangsnamen `"output"`; Unreal nennt den ersten Ausgang
  `""` und lehnt `"output"` mit `false` ab (live geprüft), was der Code als Erfolg wertete. Jedes von
  Missum erzeugte Material blieb schwarz; das Modell änderte die Farbe immer wieder. Jetzt `""` bzw.
  `"A"`/`"B"`, `"input"` → erster Eingang, `"uv_coordinates"` → `UVs`, der Rückgabewert zählt, und die
  Verbindung wird über `get_material_property_input_node` belegt. `material edit` mit Werten verdrahtet
  vorhandene, lose Parameterknoten nach; `material read` meldet `connections` und bei losen Parametern
  `wiringNote`. Vektor-Standardwerte (`BaseColor`) fehlten in `defaultValues` (Farbe als Vektor gelesen).
- `unreal.light` hatte keinen Parameter für die Farbe, obwohl die Laufzeit `lightColor` kennt; das
  Modell erzeugte einen Aufruf mit siebenfach wiederholtem `lightName`. `lightColor` steht jetzt im
  Manifest; doppelte Argumente meldet Missum als „mehrfach angegeben“ statt „nicht freigegeben“.
- `visible` scheiterte überall: `set_is_hidden_ed` gibt es in UE 5.8 nicht. Sichtbarkeit läuft jetzt
  über die Wurzelkomponente, sonst über das vorübergehende Ausblenden.
- `asset list` mit `/Game` las `/Game/Game` und blieb leer; `classPath` kam als
  `<Struct 'TopLevelAssetPath' …>`, Dateigrößen als 0, Importe als `existsOnDisk: false`.
- `class search "PointLight"` lieferte Interchange-Hilfsklassen ohne Pfad und mit Methoden als
  „Eigenschaften“; jetzt Klassenpfad über `static_class()`, Art (actor, component, object), genaue
  Treffer und Engine-Klassen zuerst.
- Licht- und Materialwerte kamen als Python-Darstellung (`<Struct 'Color' …>`, `<BlendMode…: 0>`);
  jetzt Kanäle mit `#RRGGBB` und Enum-Namen.

Hinweis: Die beiden Ensure-Berichte dieses Laufs stammen aus den Testeingaben (OBJ ohne
Texturkoordinaten, Löschen eines Probematerials), nicht aus dem Werkzeug.

**Wiederholung (Lauf 5, 48 Schritte, 13,5 Minuten).** Derselbe Auftrag mit den Korrekturen: alle 15
Werkzeuge erfolgreich, ohne Schleife und ohne Ensure-Bericht. Die Kiste ist im Bild rot (`connections`
zeigt `baseColor → BaseColor`), das Punktlicht blau (`#0000FF`), `asset list /Game` meldet beide Karten
mit Klassenpfad und Größe, `class search` 7 Treffer mit Pfad, der Import `existsOnDisk: true`, der
Sichtbefund nach dem Speichern sofort `verified`. Danach behoben:
- `material edit` mit `materialPath` (so heißt der Pfad bei `assign`) wurde abgewiesen; `materialPath`,
  `blueprintPath` und `meshPath` gelten jetzt als `assetPath`, `assetPath` hat Vorrang.
- `asset read` mit `/Game/Import/Kiste.Kiste` suchte `Kiste.Kiste.uasset` (`bytes: 0`).
- `actor verify` verglich `expectLocation` mit der Mitte der Begrenzung statt mit der Actor-Position
  aus `place`/`set`; jetzt Pivot, die Mitte zusätzlich als `boundsCenterDelta`.
- `level create` überging `assetPath` und legte mit `levelName` eine zweite Karte an; ein vollständiger
  `assetPath` nennt jetzt Ordner und Namen.

**Hinweis zum Testbetrieb.** Ein mit `taskkill /F` beendeter Testeditor meldet sich beim Nutzer als
„unerwartet beendet“. `tools/check-unreal-channel.ps1` beendet den Editor deshalb regulär über den
Kanal (`quit_editor`, Testinhalte als unverändert markiert) und greift erst nach 90 s hart durch.

## Gegenprobe 0.4.1: Blender-Kiste in Unreal (Lauf vom 07.12.2026)

Lokales Modell `Qwen4-35B-A3B UD-Q8_K_XL`, portables Missum im isolierten Profil mit Liquid Glass,
Werkzeug „Unreal Engine“ über das echte Werkzeugmenü, Unreal Engine 5.8.4. Eingabe war die FBX, die
Blender 1.3.0 mit dem Skill `export_asset` (`preset: unreal`) erzeugt hatte.

**Lauf U1 (21 Schritte, 11 Minuten, ohne fehlgeschlagenen Schritt).**
- `unreal.status` und `unreal.launcher.start` fanden den aktualisierten Epic Games Launcher ohne festen
  Pfad unter `%LOCALAPPDATA%\Epic Games\Launcher\EpicGamesLauncher.exe`, Quelle „Protokoll-Handler
  (HKCU)“. Nach dem Start meldete die Quelle „laufender Prozess“.
- `unreal.connect` legte das Projekt an. Der Import ergab `SM_Kiste` (StaticMesh, 188 Dreiecke) und
  `M_Kiste` (MaterialInstance) unter `/Game/SourceAssets/Blender`; `read` bestätigte Slot, Maße und
  Pivot am Boden.
- Karte, Himmel um 13 Uhr, Boden und Kiste; Kamera; Aufnahme im Projektordner unter `Captures/Unreal`.
- Die erste Sichtprüfung fand die Kiste auf der Schattenseite fast schwarz. Das Modell stellte die
  Kamera auf die Sonnenseite und nahm neu auf; der zweite Befund ging als `verified` an `unreal.status`.

Danach behoben: `level save` mit einem `assetPath` meldete immer „gespeichert unter der bestehenden“,
auch wenn der Pfad die offene Karte selbst nannte. Bei einem anderen Namen meldete es dessen Datei,
obwohl die bestehende gespeichert wurde. Jetzt kommt der Hinweis nur bei einem anderen Namen, mit
`requestedAssetPath`, und berichtet wird immer die tatsächlich gespeicherte Datei. Live im Editor
geprüft: ohne Pfad, mit gleichem Paket- und Objektpfad, mit anderem Namen.

## Ausbaustufe 0.5.1: Assets, Szene, Sichtprüfung (Läufe vom 16.12.2026)

Modell war Claude über die Modell-Brücke (`docs/MODEL-BRIDGE.md`), portables Missum im isolierten
Profil, Werkzeug „Unreal Engine“ über das echte Werkzeugmenü, Unreal Engine 5.8.4, Projekt
MissumPlay mit vorhandenen Asset-Paketen. Testkarten liegen unter `/Game/MissumTest`.

**Lauf L1 „Waldlichtung“ (19 Modellrunden).** Auftrag: neue Karte, großer Felsen in der Mitte,
Baumring mit freier Mitte, kleine Felsen und Büsche, Sichtprüfung aus mehreren Blickwinkeln.
- `asset overview`, drei `asset search` und eine `asset preview` genügten, um Bäume, Felsen und
  Büsche mit Maßen zu wählen; der Bildbefund der Vorschau stand im selben Werkzeugergebnis.
- `actor place` (Felsen, 2,2-fach) und drei `actor scatter` (14 Eichen im Ring, 9 Felsen, 12 Büsche).
- `view.capture` lieferte je Aufruf vier bis fünf Einzelbilder und den Befund mit `review.verdict`;
  der Abschluss wurde nach `verified` ohne weiteren Schritt angenommen.

Im Lauf gefunden und behoben:
- **Gestreutes landete in Baumkronen.** Die Bodensuche nahm die erste Fläche von oben; ein Felsen und
  drei Büsche lagen 14 m hoch auf `Baum_007`. Pflanzen und schlanke Objekte gelten jetzt nicht als
  Boden (`notGround` im Ergebnis, `onlyOn` setzt bewusst darauf). Die Sichtprüfung allein fand das
  nicht: Kronen verdecken es von oben und von der Seite, das Urteil war zu Recht `unclear`.
- **Augenhöhe stand auf dem Wipfel** (Kamera 23 m hoch, „170 cm über dem Boden“): dieselbe Regel gilt
  jetzt für den Standort des Betrachters.
- **Nahansicht steckte in einer Krone.** Die Schrägsicht auf den Felsen zeigte nur Blätter. Ansichten
  von außen prüfen jetzt fünf Sichtlinien zum Ziel und weichen seitlich oder nach oben aus
  („Ausweichsicht“, mit Grund im Ergebnis und in der Bildunterschrift).
- **Ziel füllte ein Drittel des Bildes.** Mit 90° Blickfeld muss die Kamera weit zurück; Ansichten
  von außen nutzen jetzt 50°.
- `actorNames` nannte nur die ersten 12 Gestreuten ohne Hinweis auf den Rest.

**Lauf L2 „Farne“ (11 Modellrunden).** Karte öffnen, Felsen als Vorschau mit Frage, fünf Farne um
den Felsen (`scatter` mit `actorName` als Mitte), Aufnahme mit `expect`, speichern; `verified`.

Im Lauf gefunden und behoben:
- **Vorschauen wurden wie eine Szene geprüft** (Boden, Beleuchtung, `URTEIL`). Der Adapter kennzeichnet
  sie jetzt als `sight.kind: catalog`; das Gateway lässt sie beschreiben und meldet `seen`.
- **Synonymliste fand nichts.** `query: "fern farn plant flower grass"` verlangte alle Wörter zugleich
  und ergab 0 Treffer bei 90 Farnen. Findet die strenge Suche nichts, zählt jetzt jedes Wort einzeln
  (`note` und `hitsPerWord` im Ergebnis).
- **Gleiche Version wird nicht neu aktiviert.** Ein neu gepacktes Paket mit unveränderter Version
  bleibt in `pending` liegen und der alte Adapter aktiv; Inhaltsänderungen brauchen eine neue Version.

Nicht live geprüft: `computer.act` mit `drag`, `button` und `modifiers` (echte Maus, der Rechner war
in Benutzung; Einheitentests decken Validierung und Tastenfolge ab) und der Rückfall ohne
`EditorAppToolset`.
