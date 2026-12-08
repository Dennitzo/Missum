# Unreal Engine in Missum

Im Codex-Modus unter **+ → Programmintegrationen → Unreal Engine** wählen und einen
Projektordner öffnen. `unreal.status` zeigt erkannte Editorfenster, verfügbare
Engine-Installationen und den Epic Games Launcher. `unreal.connect` startet ein
steuerbares Arbeitsfenster und verbindet es. Eine vorhandene `.uproject` im
Projektordner wird geöffnet; bei mehreren Projekten `projectPath` und bei mehreren
Engine-Installationen `engineVersion` angeben. Ist noch kein Projekt vorhanden, legt
Missum im Projektordner ein Blueprint-Projekt mit der leeren Karte
`Content/Maps/Main.umap` an und trägt sie als Editor- und Spielstartkarte ein.

## Ein Kanal: Epics Python

Die Steuerung läuft ausschließlich über die von Epic mitgelieferte Python-Anbindung
der Engine. Missum startet den sichtbaren Editor mit

```
UnrealEditor.exe "<Projekt>.uproject" -ExecutePythonScript="<Paket>\runtime\unreal_bootstrap.py"
```

und verbindet sich danach über Loopback-TCP mit dem dort geöffneten Kanal. Es wird
**kein eigenes C++-Plugin gebaut**, weder `RunUAT.bat` noch `cmd.exe` sind beteiligt,
und es werden keine C++-Buildwerkzeuge benötigt. Der Editor bleibt zwischen
Aufrufen geöffnet.

Zwei Dinge sind für den Betrieb wichtig und in der Laufzeit berücksichtigt.

`-ExecutePythonScript` beendet den Editor nach dem Skript; die Engine prüft dazu den
Schalter `KeepPythonScriptAlive`. Die Laufzeit setzt ihn über
`unreal.EditorPythonScripting.set_keep_python_script_alive(True)`, damit das Fenster
stehen bleibt.

Der Kanal hat keinen eigenen Annahmefaden. Das Annahmesocket ist nichtblockierend
und wird über `unreal.register_ticker_callback` auf dem Spielthread gepumpt, mit
`register_slate_post_tick_callback` als Rückfall. Alle Editorzugriffe geschehen damit
auf dem Spielthread. Der Tokenvergleich läuft über `hmac.compare_digest`, Aufnahmen
und andere mehrschrittige Vorgänge werden über `operation.status` fortgeschaltet,
ohne den Thread zu blockieren.

## Gefundene Installationen

Die Enginesuche ist frei von festen Pfaden. Sie wertet die Launcher-Installationen,
den Registry-Zweig `HKLM\SOFTWARE\EpicGames\Unreal Engine` mit `InstallDirectory`,
die Umgebungsvariable `MISSUM_UNREAL_ENGINE_ROOT` sowie die Laufwerkswurzeln und die
üblichen Programm- und Benutzerordner bis zwei Ebenen aus, folgt dabei keinen
Verknüpfungspunkten und verwirft unlesbare Zweige. Jede Kandidatur wird über das
vorhandene `Engine/Binaries/Win64/UnrealEditor.exe` und `Engine/Build/Build.version`
verifiziert; akzeptiert werden nur Versionen aus der Reihe 5.

Der Epic Games Launcher wird ohne festen Pfad gesucht. Kandidaten liefern der laufende
Prozess, der Protokoll-Handler `com.epicgames.launcher` (HKCU, dann HKLM), die
Uninstall-Zweige (`DisplayIcon` und `InstallLocation`), App Paths, die Manifeste und die
bekannten Ordner aus den Systemordnern (`LocalAppData\Epic Games`, Programme,
ProgramData). Seit dem Launcher-Update vom Dezember 2026 liegt er je Benutzer unter
`%LOCALAPPDATA%\Epic Games\Launcher`; registrierte Pfade ohne Datei fallen weg. Ein
laufender Prozess gewinnt, sonst die neueste Datei (die Versionsnummer des neuen
Launchers beginnt wieder bei 0.x und taugt nicht als erstes Kriterium). Das Werkzeug
`unreal.launcher.start` öffnet ihn, falls er nicht läuft, und meldet Ausführungspfad,
Erkennungsquelle (z. B. „Protokoll-Handler (HKCU)“) und ob ein Fenster aktiv ist.
Der Launcher wird bewusst in einem Missum-Lauf geöffnet: ein Lauf mit
Computersteuerung darf nur die beiden Steuerwerkzeuge enthalten und kann ihn deshalb
nicht selbst starten.

## Rückbau eines früheren Editor-Plugins

Frühere Missum-Versionen haben ein eigenes C++-Plugin `MissumBridge` in das Projekt
gebaut. Beim ersten Verbindungsaufbau entfernt Missum den Ordner
`Plugins/MissumBridge` und den zugehörigen Eintrag in der `.uproject` — jedoch nur,
wenn die Besitzmarke `.missum-owned` den Ordner als eigenes Werk ausweist. Ein
gleichnamiger Ordner eines Nutzers bleibt samt Eintrag bestehen und wird gemeldet.
Zugleich setzt Missum `PythonScriptPlugin` in der Plugin-Liste der Projektdatei, wenn
es fehlt, und schreibt die Datei atomar ohne Bytezeichenmarkierung zurück.

## Werkzeuge

Karten: `unreal.level.list`, `unreal.level.create`, `unreal.level.open`,
`unreal.level.save`, `unreal.level.read`. Das Aufzählen unterscheidet Karten mit
Welt-Partition an den External-Actors-Ordnern.

Assets: `unreal.asset.list`, `unreal.asset.read`, `unreal.asset.import`. Importiert
werden FBX, obj und glTF aus Dateien innerhalb des Projektordners; Verknüpfungen im
Pfad werden aufgelöst, bevor die Grenze geprüft wird. Die Ablageverabredung für
Blender: das Blender-Werkzeug schreibt nach `Import/Blender` im Projektordner, von
dort holt `unreal.asset.import` die Datei.

Materialien: `unreal.material` mit den Operationen create, read, edit und assign.
Erzeugt werden Materialien mit Parameterausdrücken und
Instanzen auf einem Elternmaterial; `read` nennt Parameter, Ausdrucksknoten, die
Zuordnungen auf Basiseigenschaften und welche Schauspieler das Material in welchem
Feld verwenden.

Schauspieler: `unreal.actor` mit den Operationen place, read, set, remove und verify.
`verify` ist die datenbasierte
Gegenseite der Bildprüfung: tatsächliche Lage, Ausdehnung, umschlossene Grenzen,
belegte Materialfelder, Abstand zu Kamera oder Referenz und die Frage, ob der
Begrenzungsrahmen im Blickfeld liegt.

Licht, Himmel und Kamera: `unreal.light` mit create, set und read, `unreal.sky`
mit create und read, `unreal.camera` mit create, set und frame.

Blueprints und Klassen: `unreal.class` mit search sowie `unreal.blueprint` mit
create, read, edit, compile, save und template. Die Baupläne decken Spielmodus,
Spielfigur, NPC, Aufgabendaten und Aufgabenbauteil ab; beim Spielmodus setzt das
Werkzeug den Standardeintrag in `Config/DefaultEngine.ini` und liest ihn zurück.
`create` mit `replace` verwendet einen vorhandenen Blueprint weiter und setzt nur die
Elternklasse; Anlegen über einen belegten Pfad öffnete den modalen Dialog „Bestehendes
Objekt überschreiben“, der den Kanal anhielt.

`operation=edit` trägt die Teiloperation im Feld `edit`:

| edit | Wirkung |
| --- | --- |
| `variable.add`, `variable.remove`, `variable.default` | Mitglieds- oder lokale Variablen (`graph`) mit `type` (bool, int, int64, float, byte, string, name, text, vector, rotator, transform, vector2d, linearcolor, `object:<Klasse>`, `class:<Klasse>`), `container` (array, set, map) und `defaultValue` |
| `node.add` | Knoten nach `kind`: `event` (eventName BeginPlay, Tick, ActorBeginOverlap …), `customEvent`, `call` (function, z. B. PrintString oder `/Script/Engine.Klasse:Funktion`), `get`/`set` (variable), `branch`, `return`, `macro` (ForLoop, DoOnce …), `type` (nodeType aus `node.types`), `comment` |
| `node.types`, `node.remove` | Knotenarten suchen (exakte Treffer zuerst), Knoten entfernen |
| `pin.connect`, `pin.disconnect`, `pin.set` | Pins verbinden (`fromNode`/`fromPin` → `toNode`/`toPin`, `exec` für Ausführungspins), lösen, Eingangswerte setzen (Text, Zahl, Vektor, Farbe `#RRGGBB`) |
| `component.add`, `component.set`, `component.remove` | Bauteile über das `SubobjectDataSubsystem`, mit `properties` |
| `dsl.read`, `dsl.write`, `dsl.docs` | Epics Graph-DSL (S-Ausdrücke) über das Plugin EditorToolset |
| `graph.create`, `graph.remove`, `event.override` | Funktionsgraphen und Ereignisse |

Knoten werden über ihre Kennung (`id`, z. B. `K2Node_CallFunction_0`) oder einen
eindeutigen Titel (`Event BeginPlay`, `PrintString`) angesprochen; jede Antwort nennt Kennung,
Lage und alle Pins mit Richtung, Typ, Wert und Verbindungen. `blueprint.read` liefert die
Graphen in derselben Form, mit `dsl=true` zusätzlich als DSL.

## Aufnahmen und Sichtprüfung

`unreal.view.capture` nutzt ab UE 5.8 zuerst Epics `EditorAppToolset.CaptureViewport`:
das PNG entsteht synchron (unter einer Sekunde), für eine Kamera wird deren Pose übergeben,
der Viewport bleibt unverändert. Mit `annotate` zeichnet die Engine ein Bodenraster in Metern
und Actor-Beschriftungen ein, was Bildmodellen die räumliche Zuordnung erleichtert. Fehlt das
Toolset, arbeitet die Aufnahme wie bisher über den Editorweg `HighResShot` auf den aktiven
Viewport; für eine Kameraaufnahme wird der Viewport zuvor auf die Kamera gelegt und
danach wiederhergestellt. Das fertige PNG liegt im Projektordner der Sitzung unter
`Captures\Unreal\unreal-<Datum>-<Zeit>-<Kennung>.png` (Bilder aus Epics Toolsets ebenso als
`toolset-*.png`), nie in einem temporären Ordner; Starter, Adapter und Editorlaufzeit nutzen
dieselbe Regel, und die Laufzeit nimmt kein Ziel außerhalb dieses Ordners an. Ein Editor, den
eine ältere Missum-Version mit dem früheren temporären Ordner startete, meldet das mit dem
Hinweis, ihn neu zu öffnen. Das Bild wird auf gültige PNG-Form, Größe und Identität von Projekt,
Welt und Editorinstanz geprüft. Jede Antwort nennt ihren Aufnahmezweig. Steht der Editorweg
nicht zur Verfügung oder läuft die Aufnahme nicht fristgerecht zu Ende, meldet das
Werkzeug das ausdrücklich; dann ist die Fensteraufnahme über `image.input` mit der
Fensterkennung des Editors der vorgesehene Rückfall. Eine Fensteraufnahme wird nie
als Editoraufnahme ausgegeben.

Das geladene PNG prüft `media.analyze`; der Befund geht mit `unreal.status` und
`visionReview` unter Angabe von Operation und Bildhash zurück. Fehlt der Bildhash, ergänzt
Missum ihn aus der Aufnahme mit dieser Operation; `media.analyze` muss genau dieses Bild nach der
letzten Änderung ausgewertet haben. Lesen, Prüfen, Speichern und Kompilieren gelten nicht als
Änderung. Eine Aufnahme, die nicht zur offenen Änderung gehört, wird mit dem konkreten Grund
abgelehnt.

## Knoten, Pins und Typen über Epics Python (UE 5.8)

Die frühere Grenze „keine Knoten und Pins über Python“ beruhte auf der Suche nach
SchemaAction- und Knotenfabrik-Klassen. UE 5.8 bringt im Kernmodul `BlueprintEditorLibrary`
(geladen über `Kismet`, ohne Plugin) die Klasse `BlueprintGraphEditor` mit: Knoten aus
Funktionspfaden, Ereignissen, Variablen, Makros und Verzweigungen, `create_node_from_name`,
`remove_nodes`, lokale und Mitgliedsvariablen. `BlueprintGraphPin` verbindet und setzt Pins
(`try_create_connection`, `set_pin_value`). Pin-Typen für Variablen entstehen über
`get_basic_type_by_name`, `get_struct_type` und `get_object_reference_type`; die für Python
gesperrte Eigenschaft `pin_category` wird nicht mehr gebraucht.

Die Kennungen aus `list_available_nodes` tragen lokalisierte Kategorien
(`Entwicklung|PrintString` im deutschen Editor). Die Laufzeit (`unreal_graph.py`) legt Knoten
deshalb bevorzugt sprachunabhängig an und löst freie Kennungen über den letzten Abschnitt auf.
Epics Graph-DSL (`dsl.read`, `dsl.write`) und die knotenbezogenen Werkzeuge von
`BlueprintTools` erwarten englische Kategorien; sie laufen für die Dauer des Aufrufs mit
englischer Editorsprache (`InternationalizationLibrary.set_current_language`, ohne Speichern,
etwa 0,7 s je Richtung).

Ältere Engines ohne diese Klassen antworten weiter mit `unreal.capability_unavailable`.
Was eine konkrete Engineversion tatsächlich freigibt, meldet der Status getrennt:
`launchChannel` für den Start (samt `enabledPlugins`), `editorCapabilities` für die
Kommandos, `editorFeatures` für Knoten/Pins, DSL und Toolsets und `capabilityLimits` für
bekannte Grenzen. Das Speichern einer Karte unter neuer Kennung ist über Python weiterhin
nicht vorgesehen; die Antwort weist darauf hin.

## Epics Editor-Toolsets (`unreal.toolset`)

UE 5.8 liefert experimentell `ToolsetRegistry` mit rund 30 Toolset-Plugins (Blueprints,
Materialien, Static/Skeletal Meshes, Texturen, Daten-, Kurven- und String-Tabellen, Szene,
Logs, Automationstests, Spielvorschau, Niagara, Sequencer, UMG …). Epic bindet sie für
Claude Code über einen eigenen MCP-Server auf `localhost:8000` an
(`EpicGames/unreal-engine-skills-for-claude-code-plugin`). Dieser Server kennt keine Anmeldung;
jeder Prozess des Benutzers kann ihn erreichen. Missum schaltet ihn deshalb nicht ein.

Stattdessen startet der Launcher den Editor ab 5.8 mit
`-EnablePlugins=ToolsetRegistry,EditorToolset,AutomationTestToolset` (nur Plugins, die die
Engine mitbringt; weitere über `MISSUM_UNREAL_TOOLSET_PLUGINS`, abschalten mit
`MISSUM_UNREAL_TOOLSETS=0`). Die `.uproject` bleibt unverändert. Die Laufzeit
(`unreal_toolsets.py`) ruft die Registry aus Python auf
(`get_all_toolset_json_schemas`, `execute_tool`) – über denselben tokengesicherten Kanal,
mit Vorgangskennung und Editor-Transaktion:

- `list` nennt die geladenen Toolsets mit Kurzbeschreibung,
- `describe` die Werkzeuge eines Toolsets als kompakte Signaturen, mit `tool` das volle Schema
  (die Registry liefert verschachtelte Schemateile als Python-Literal; Missum wandelt sie in JSON),
- `call` führt ein Werkzeug aus; fehlende optionale Parameter werden `null`, asynchrone Ergebnisse
  laufen über `operation.status`, Base64-Bilder landen als Datei im Aufnahmeordner
  (Adapter prüft Ort und SHA-256).

Gesperrt sind `ProgrammaticToolset` (beliebiges Python ohne die Sperrliste von
`unreal.python`), `MCPClientToolset` und `PluginToolset`. `AgentSkillToolset` macht in Projekt
und Engine registrierte Agent Skills lesbar (`ListSkills`, `GetSkills`); EditorToolset bringt
etwa BlueprintBasics, MaterialBasics und DefaultOutdoorLighting mit.

## Unreal-Skill und Werkzeugerkennung

Jeder Lauf mit einem `unreal.*`-Werkzeug erhält einmal den Skill
`src/Missum.Ai.Server.Core/Skills/unreal/SKILL.md` als eigene Systemnachricht (wie der Skill von
„Bild erstellen“). Er übernimmt die Sicherheitsregeln aus Epics `unreal-mcp`-Skill (vor und nach
Sammeländerungen speichern, abhängige Änderungen nacheinander, jedes Ergebnis prüfen, PIE
beachten) und beschreibt Knoten, Pins, DSL, Toolsets und die Sichtprüfung.

Die Werkzeugerkennung empfiehlt die Unreal-Integration zusätzlich, wenn ein Prompt
Unreal-Assetnamen (`BP_`, `WBP_`, `ABP_`, `BPC_`, `NS_`, `MI_` mit CamelCase-Namen), den
`PlayerStart` oder den Content Browser nennt oder der Projektordner selbst eine `.uproject`
enthält – das Gegenstück zum SessionStart-Hook in Epics Plugin. Sie empfiehlt nur und nimmt keine
Werkzeuge weg.

## Paket bauen

```powershell
.\windows\package-unreal-integration.ps1 -PortableBuild -Install -DataDirectory "$env:LOCALAPPDATA\Missum"
```

Der Befehl veröffentlicht den Adapter, kopiert die Python-Laufzeit
(`unreal_bootstrap.py`, `unreal_ops.py`, `unreal_materials.py`, `unreal_graph.py`,
`unreal_toolsets.py`, `unreal_capture.py`, `unreal_light.py`, `unreal_blueprint.py`,
`unreal_python.py`) in das Paket, prüft deren Vorhandensein und
signiert das `.aext` unter `artifacts\unreal-integration\package`. Ein Plugin-Binary
ist nicht mehr Teil des Pakets.

## Nachprüfung

Die tatsächlichen Prüfergebnisse dieser Umstellung, inklusive offener Punkte, stehen
in `docs/UNREAL-TOOL-VALIDATION.md`. Die Laufzeitlogik ohne Engine deckt
`tools/unreal-ops-selftest.py` ab; Kanallauf und Szenarien über den echten Adapter
lassen sich mit `tools/check-unreal-channel.ps1` wiederholen (`-Toolsets` wie der
Produktionsstarter, `-Headless` ohne Fenster und modale Dialoge). Die maßgeblichen Szenarien
dieser Ausbaustufe sind `phaseAA-blueprint-graph.json`, `phaseAB-toolsets.json` und
`phaseAC-scene-capture.json`.

## Missum als Harness ohne eigenes Engine-Plugin (Stand 0.3.0)

Missum startet den Editor mit Epics eigenem `PythonScriptPlugin` (`-ExecutePythonScript=unreal_bootstrap.py`) und spricht über einen lokalen, tokengesicherten Socket mit ihm. Ein eigenes C++-Plugin ist nicht nötig.

| Weg | Werkzeug | Zweck |
| --- | --- | --- |
| Editor-Werkzeuge | `unreal.level`, `unreal.asset`, `unreal.actor`, `unreal.material`, `unreal.camera`, `unreal.light`, `unreal.sky`, `unreal.class`, `unreal.blueprint` | Strukturierte, quittierte Änderungen mit `operationId` |
| Editor-Python | `unreal.python` | Beliebiger Python-Code mit dem Modul `unreal` (Assets, Actors, Subsysteme, Projekteinstellungen, Imports). `print` und `result` kommen zurück, Änderungen laufen in einer Editor-Transaktion (Strg+Z). Prozessstarts und rekursives Löschen sind gesperrt. |
| Vision | `unreal.view.capture` + `image.input` + `media.analyze` | Aufnahme über `HighResShot`; liefert der Editor nach 12 s keine Datei, folgen `AutomationLibrary.take_high_res_screenshot` und ein `SceneCapture2D`-Render-Target. Scheitert alles, wird die Sichtprüfung als ausstehend gemeldet. |
| Computersteuerung | – | Nicht im Unreal-Lauf: Das Gateway erlaubt `computer.observe`/`computer.act` nur in einem isolierten Computersteuerungs-Lauf mit genau diesen beiden Werkzeugen (sonst `run.failed`). Klicks im Epic Games Launcher (`unreal.launcher.start` öffnet ihn) oder im Blueprint-Editor laufen im Modus Computersteuerung. |

## Brücke Blender → Unreal

1. Blender: `blender.scene.edit` mit `{"op": "project.export", "format": "fbx" | "glb" | "gltf" | "obj" | "usd", "objects": [...]}` schreibt nach `Import/Blender/<Name>.<ext>` im Projektordner (FBX mit Unreal-tauglichen Einstellungen: Einheiten skaliert, keine Leaf-Bones, Flächenglättung). Ziele außerhalb des Projektordners werden abgelehnt.
2. Unreal: `unreal.asset` mit `operation: "import"` und `filePath: "Import/Blender/<Name>.fbx"` legt das Asset unter `/Game/SourceAssets/Blender` an; `unreal.actor` `place` setzt es in die Szene, `unreal.view.capture` prüft das Ergebnis.

## Livetest MissumDivided (Stand 0.3.4)

- **Werkzeugwahl:** Nennt ein Codex-Prompt ein installiertes Programm (Unreal Engine, UE5, .uproject,
  Epic Games Launcher, Blender), wählt Missum dessen Integration, bevor die Desktop-Klassifizierung
  gefragt wird. Vorher landete „Erstelle ein neues Unreal Engine Projekt“ in der Computersteuerung.
- **Aufrufprüfung:** Der Launcherpfad heißt im Aufruf `launcherPath`; `executable` galt als
  Prozessanforderung und ließ jeden Unreal-Aufruf scheitern. Unreal-Paketpfade (`/Game`, `/Engine`,
  `/Script`) in `folder` gelten nicht als Dateipfade.
- **Neues Projekt:** Die leere Startkarte entsteht mit `new_level(Assetpfad, WorldPartition)`.
- **Materialien:** Farben als `{r,g,b}`, `[r,g,b]` oder `#RRGGBB`; eine Farbe ohne r/g/b wird
  abgelehnt statt weiß. `edit` ohne Teiloperation setzt Startwerte (`values`), `create` mit
  `replace` übernimmt sie und ergänzt die Emissive-Kette.
- **Licht:** Intensität, Temperatur (mit `use_temperature`), Radius, Kegel, Schatten und Farbe
  werden am Lichtbauteil gesetzt, nicht am Actor.
- **Blueprints:** Bauteile (auch geerbte) kommen über `SubobjectDataSubsystem`. Knotengenaue
  Graphverdrahtung bleibt über Epics Python gesperrt; der Agent weicht auf ein C++-Modul aus.
- **Editor-Python:** Bei `AttributeError` nennt das Ergebnis passende vorhandene Namen.
- **Computersteuerung:** Eine Beobachtung bleibt 15 Minuten gültig (lokale Vision-Modelle brauchten
  rund 2,5 Minuten bis zur Aktion); Vordergrund- und Pixelprüfung am Zielpunkt bleiben bestehen.

## Sitzungsprüfung MissumDivided (Stand 0.3.5)

Befunde aus den Werkzeugaktionen des Agenten und ihre Korrekturen:

- **Bildnamen im Chat:** Der Medienworker nennt jedes Original `original.png`. Der Chat zeigt jetzt den Namen, mit dem image.input das Bild geladen hat (`primaryUpload.fileName`, sonst Pfad des image.input-Schritts). Die Analysetexte gehörten nachweislich zum jeweiligen Bild (gleiche SHA-256). Verwirrend waren die Bilder selbst: der Agent hatte eigene `HighResShot`-Dateien aus `Saved/Screenshots` geraten, darunter ein altes Spielvorschaubild.
- **Drehungen:** `unreal.Rotator` erwartet in Python positionell (roll, pitch, yaw). `make_rotator` und der Sonnenstand übergeben jetzt Schlüsselwörter. Vorher wurden der Nickwinkel als Rollwinkel und der Gierwinkel als Nickwinkel gesetzt (`camera.frame` lieferte pitch 45 / roll 155).
- **Kameraaufnahme:** Die SceneCapture-Rückfallstufe scheiterte für `source=camera` immer (Ort und Drehung lagen als Wörterbuch vor) und wartete dann 120 s. Beides ist behoben; ein Fehlschlag der letzten Stufe meldet sich sofort mit allen Versuchen.
- **Aufnahmedateien:** `HighResShot` und die Automationsaufnahme schreiben mit eindeutigem Dateinamen. Nur eine Datei mit diesem Namen gilt als die Aufnahme, nie eine verspätete fremde Datei.
- **Wiederholte Aufnahmen:** Eine bereits vorliegende, ungeprüfte Aufnahme blockiert keine neue mehr (`vision_operation_mismatch` entfällt).
- **Spielvorschau:** `unreal.view.capture` meldet `unreal.pie_running` statt „keine Editorwelt“. `unreal.python` mit eigenem `HighResShot` liefert einen Hinweis (`captureNotice`).
- **camera.frame:** ohne `cameraName` richtet es den Editor-Viewport aus. Himmel, Wolken, Nebel, Lichter und Weltverwaltung zählen nicht mehr zur Ausdehnung.
- **coding.read:** liest Dateien, die ein anderes Programm zum Schreiben offen hält (Unreal-Log).
- **Prompt:** Hinweise zur Rotator-Reihenfolge und zur Blickrichtung (yaw 90 = +Y) sowie zu unreal.view.capture statt eigenem HighResShot.

Live geprüft im Testprojekt bridge-ws: Kamera mit pitch -35/yaw 90 wird exakt so angelegt, frame für Kamera und Viewport zeigt die Landschaft, Viewport- und Kameraaufnahme liefern Bilder, zwei Aufnahmen mit eigenen operationIds hintereinander laufen durch.
