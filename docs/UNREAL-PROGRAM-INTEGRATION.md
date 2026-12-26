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
`unreal.project` mit `operation=launcher` öffnet ihn, falls er nicht läuft, und meldet Ausführungspfad,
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

Assets: `unreal.asset` mit overview, search, list, read, preview und import. `overview` zeigt
den Aufbau des Projektinhalts (Pakete, Anzahl je Klasse, Karten), `search` findet Assets nach
Wörtern (deutsch oder englisch, `|` für ODER, `-wort` schließt aus), Klasse, Ordner und Größe,
`read` liefert den Steckbrief (Maße, Pivot, Materialfelder, Kollision, Verwendung) und `preview`
einen beschrifteten Bildbogen von bis zu 16 Assets, damit nach Aussehen statt nach Dateinamen
gewählt wird. Assetangaben sind tolerant: Paketpfad, Objektpfad, `Content/…`, Dateipfad oder der
bloße Name; bei mehreren gleichnamigen Assets nennt der Fehler alle Pfade, bei einem Tippfehler
die ähnlichsten. Der Adapter sperrt nur Pfade mit `..`. Importiert werden FBX, obj und glTF aus
Dateien innerhalb des Projektordners; Verknüpfungen im Pfad werden aufgelöst, bevor die Grenze
geprüft wird. Die Ablageverabredung für Blender: das Blender-Werkzeug schreibt nach
`Import/Blender` im Projektordner, von dort holt `import` die Datei.

Materialien: `unreal.material` mit den Operationen create, read, edit und assign.
Erzeugt werden Materialien mit Parameterausdrücken und
Instanzen auf einem Elternmaterial; `read` nennt Parameter, Ausdrucksknoten, die
Zuordnungen auf Basiseigenschaften und welche Schauspieler das Material in welchem
Feld verwenden.

Schauspieler: `unreal.actor` mit place, scatter, read, set, remove und verify. `place` setzt
ein Asset, eine Grundform oder eine Klasse, einzeln oder als `items`; ohne Höhenangabe steht das
Objekt auf der Fläche darunter, der Pivot wird berücksichtigt. `scatter` verteilt Assets
wiederholbar (`seed`) über Kreis oder Rechteck, mit Mindestabstand, Maßstabsspanne, Hangneigung
und freier Mitte; ein FoliageType wird als Foliage gestreut. Als Boden gilt, was trägt: Pflanzen
und schlanke Objekte werden bei der Bodensuche durchdrungen (`notGround` im Ergebnis, `onlyOn`
setzt bewusst darauf), sonst landet Gestreutes in Baumkronen. `set` ändert einen oder mehrere
Actors (Ort, `offset`, Drehung, Maßstab, Ordner, `snapToGround`, Eigenschaften), `remove`
entfernt Actors, Ordner oder gestreutes Foliage. `verify` ist die datenbasierte Gegenseite der
Bildprüfung: tatsächliche Lage, Ausdehnung, belegte Materialfelder, Abstand zu Kamera oder
Referenz und die Frage, ob der Begrenzungsrahmen im Blickfeld liegt. Actors werden über Name,
Beschriftung oder einen eindeutigen Teil davon gefunden.

Licht, Himmel und Kamera: `unreal.light` mit create, set und read sowie sky und skyRead für den
Himmel, `unreal.camera` mit view, create, set und frame. `view` steuert den Editor-Viewport wie von
Hand (Ort und Blickpunkt, `move`, `turn`, `orbit`, Vorgabe mit Ziel, `viewMode`) und meldet, was
er zeigt; das zählt nicht als Änderung der Karte. `frame` rückt ein Ziel ins Bild, passend zum
Quader des Ziels statt zu einer Kugel darum.

Blueprints und Klassen: `unreal.blueprint` mit create, read, edit, compile, save, template und
classes (Suche nach Elternklassen). Die Baupläne decken Spielmodus,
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
Graphen in derselben Form, mit `dsl=true` zusätzlich als DSL. Fehler beim DSL-Schreiben meldet
Epics Bibliothek nur im Output-Log; die Laufzeit liest die neuen Logzeilen und gibt sie als
`unreal.dsl_not_applied` zurück, statt einen unveränderten Graphen als Erfolg zu melden.

### Gelände, PCG, Oberflächen, Projekt und Oberflächen (0.6.0)

| Werkzeug | Operationen | Umsetzung |
| --- | --- | --- |
| `unreal.landscape` | generate, create, heightmap, material, read | Höhenkarte rechnet der Adapter (`Heightmaps.cs`, eigener PNG-Codec, Vorschau mit Schummerung). create bedient den Landschaftsmodus über Slate, heightmap importiert über ein Render-Target und ruft danach `force_layers_full_update()` (Edit-Layers). material baut ein Automaterial nach Hang (`VertexNormalWS.z`) und Höhe |
| `unreal.landscape` | scatter, regenerate, pcgRead | PCG-Graph über die Python-API (GetLandscape → SurfaceSampler → Hangfilter → SelfPruning → TransformPoints → StaticMeshSpawner) in einem PCG-Volumen |
| `unreal.material` | surface (neu) | PBR aus Texturen, Bilddateien (Import mit passender Kompression und sRGB) oder einem vorhandenen Material |
| `unreal.project` | read, plugin, restart, launcher, fab… | PluginToolset und FabToolset; Fab-Vorschaubilder als Bogen mit Sichtprüfung (`kind=catalog`); Installation wartet auf neue Pakete |
| `unreal.ui` | create, read, preview, attach, snapshot, act, look | UMGToolSet für Widget-Bäume, Klick-Aktionen als DSL, Spielvorschau im PIE mit Bild (`kind=ui`). Epics synthetische Slate-Klicks erreichen UMG-Buttons im PIE nicht; Spiel-Buttons löst die Laufzeit über ihr `OnClicked` aus. Editorbedienung über SlateInspectorToolset |

Während das Spiel im Editor läuft, lehnt die Laufzeit Änderungen ab (`unreal.play_running`): eine
Asset-Änderung legte sonst Spielobjekte in den Undo-Puffer, und das Spielende brach den Editor mit
„Old GameInstance not cleaned up by GC“ ab.

### Gesamtlauf über die Modellbrücke (0.6.2)

Ein kompletter Kartenablauf als Agent (Gelände, Material, PCG, Blender-Hütte, Hebel-Blueprint, Hauptmenü) brachte
folgende Korrekturen:

- PCG-Drehung nur mit Schlüsselwörtern (`Rotator(roll, pitch, yaw)`): vorher stand die Hälfte der Instanzen kopf.
- Augenhöhe-Ansicht misst die Reichweite entlang der Blickachse; sie stand sonst jenseits des Landschaftsrandes.
- `landscape read` misst `points` in Metern wie Heightmap und PCG; `terrain.waterLevel` setzt bei `create` eine
  Wasserfläche, statt nur die Vorschau blau zu färben.
- Graph-DSL: manche Kategorien bleiben auch bei englischer Editorsprache übersetzt („Benutzeroberfläche|CreateWidget“).
  `write_dsl` ordnet unbekannte Knotenkennungen über den Endabschnitt der echten Kennung zu; `ui.create` meldet
  Buttons ohne Logik unter `buttonsWithoutLogic`.
- `ui.preview` mit `moveTo` und `observe` testet Spiellogik (Überlappungen, Lichter, Variablen vorher/nachher). Ohne
  PlayerStart entsteht keine Figur; `moveTo` startet sie dann am Ziel. PlayerStart und Figuren stehen beim Setzen
  mit der Kapsel auf dem Boden.
- `actor read` listet Bauteile und eigene Blueprint-Variablen; `componentPath` findet „LightComponent0“ auch als
  „LightComponent“ oder über die Klasse; `actor set` nimmt `properties`.
- `status` meldet `playing`; ein quit-Button in `preview` liefert kein Bild statt eines Fehlers. Die Inhalts-Schublade,
  die Importe offen lassen, wird vor Spielbildern geschlossen.
- Streuen (PCG `landscape scatter` und `actor scatter`) hält ein Höhenband ein: `minHeight`/`maxHeight` in Metern
  (Weltkoordinaten). Liegt Wasser in der Karte (Actor „Wasser“ aus `waterLevel` oder ein Wasserkörper des
  Water-Plugins), bleibt alles darunter und `shore` Meter darüber frei (Vorgabe 1 m; `avoidWater=false` hebt das
  auf). Im PCG-Graphen ist das ein Knoten *Filter Attribute Elements By Range* auf `$Position.Z`.

### Unreal Engine 5.9 (0.7.1)

Die Laufzeit erkennt am geladenen Editor, welche Schnittstelle gilt, und bedient UE 5.8 und UE 5.9 aus
demselben Paket. Geprüft im Projekt MissumPlay unter UE 5.9.0 (CL 61469031, Python 3.13).

| Bereich | UE 5.8 | UE 5.9 |
| --- | --- | --- |
| Viewport-Aufnahme | `EditorAppToolset.CaptureViewport` | `SceneCaptureToolset.CaptureEditorViewport`; Kamera unter `metadata.camera` |
| Kamera setzen | `SetCameraTransform(transform)` | `SetCameraTransform(translation, rotation)` |
| Widgets bauen | Plugin `UMGToolSet` (`AddWidget`) | `WidgetBlueprintEditorSubsystem` (`CreateAndAddWidget`, Klassen als `{refPath}`) |
| Widget lesen | `GetWidgetDescription` | `WidgetStaticAnalysisToolset.DescribeWidget` |
| Graph-DSL | Python-Paket `editor_toolset`, Palettenkennungen `Development\|PrintString` | Toolset `BlueprintDslToolset` (`Read`, `Write`, `Docs`), Namen in Backticks als `Owner.Member`; Schreiben ändert nur die genannten Einträge und ist transaktional |
| Slate `Click`/`Hover`/`Drag` | Zusätze auf oberster Ebene | Zusätze in `params` |
| PCG erzeugen | `PCGComponent.generate` | `PCGEditorSubsystem.ExecuteGraphInstance` |
| Landschaft anlegen | Dialog „Neue Landschaft“ über Slate (rund 20 s) | `LandscapeEditorSubsystem.create_landscape` + `import_heightmap_from_file` (rund 1,5 s, kein Moduswechsel) |
| Spielvorschau-Bild | Slate-Bildschirmfoto | `SceneCaptureToolset.CaptureGameViewport`, Slate als Ersatz |

`capabilities.editorFeatures.graphDslDialect` nennt die DSL-Schreibweise (`palette` oder `reference`).
`ui.create` und `ui.attach` erzeugen ihre Klick- und BeginPlay-Logik in der passenden Schreibweise; ein
`dsl.write` mit alter Schreibweise wird unter UE 5.9 mit `unreal.dsl_syntax_outdated` und einem Beispiel
abgewiesen.

UE 5.9 lädt rund 120 Toolsets ohne Zusatz. Über `unreal.toolset` gesperrt sind dort zusätzlich
`ShellToolset` (beliebige Prozesse), `FileSystemToolset` (Dateien außerhalb des Arbeitsbereichs, Downloads),
`PythonScriptingTools.execute_python` (Python ohne Sperrliste) und `EditorAppToolset.ExitEditor`. Während
das Spiel im Editor läuft, sind Toolsets zum Bedienen und Messen erlaubt (`InputToolset`,
`WidgetExecutorSubsystem`, `WidgetFinderSubsystem`, `SceneCaptureToolset`, Konsole, Log, Profiler).

Nicht übernommen: Epics eigener MCP-Server (Plugin `ModelContextProtocol`, Port 8000, ohne Anmeldung;
Missum bleibt bei seinem gesicherten Python-Kanal), Unreal Canvas (experimentell, braucht Schlüssel
fremder Dienste und legt sie im Klartext unter `Intermediate/MerlinKeys.json` ab) und der Web-Export
(diese Installation enthält weder `Engine/Binaries/Wasm` noch das Emscripten-SDK).

## Aufnahmen und Sichtprüfung

Eine Aufnahme ist eine Sichtprüfung. `unreal.view.capture` nimmt in einem Aufruf bis zu sechs
Blickwinkel auf (`views`) und liefert den Bildbefund im selben Ergebnis:

1. **Editor:** Die Laufzeit berechnet die Posen (Vorgaben wie `check`, `around`, `top`, `eye4`,
   eigene Posen, relative Schritte `move`/`turn`/`orbit`, Kameras der Karte, eigene Ziele je
   Ansicht), setzt den Viewport je Ansicht, wartet einige Bilder und nimmt über Epics
   `EditorAppToolset.CaptureViewport` auf. Danach stellt sie Pose, Sichtmodus, Blickfeld und
   Game-View wieder her (außer mit `keepView`). Ansichten von außen nutzen 50° Blickfeld, damit
   das Ziel das Bild füllt, und prüfen mit fünf Sichtlinien, ob etwas zwischen Kamera und Ziel
   steht; dann weichen sie seitlich oder nach oben aus („Ausweichsicht“ mit Grund im Ergebnis).
   Augenhöhe steht auf dem tragenden Boden, nicht auf einer Baumkrone. Ohne `views` gilt: das seit der letzten Aufnahme
   Geänderte aus vier Richtungen, sonst der aktuelle Viewport. Solange ein Auftrag läuft, setzt
   die Laufzeit die Hintergrunddrossel des Editors (3 Bilder je Sekunde) aus und stellt sie
   danach wieder her; der Editor muss dafür nicht im Vordergrund sein.
2. **Dateien:** Eine einzelne Ansicht ist ein PNG, mehrere sind je ein beschriftetes JPEG
   (höchstens 1600 Pixel breit) und ein Bogen. Alles liegt unter
   `Captures\Unreal\unreal-<Datum>-<Zeit>-<Kennung>` im Projektordner, nie in einem temporären
   Ordner. Jede Ansicht nennt Standort, Blickrichtung und die Actors im Blickfeld.
3. **Adapter:** prüft jedes Bild (Aufnahmeordner, PNG- oder JPEG-Form, Größe, Projekt, Welt,
   Editorinstanz), berechnet die Hashes und legt den Prüfauftrag `sight` bei (`expect`,
   `question`, Bildbeschreibung). `analyze=false` schaltet die Auswertung ab.
4. **Missum:** lädt die Einzelbilder hoch (nur Dateien im Projektordner, Hash muss stimmen) und
   trägt je Bild `uploadId` ein.
5. **Gateway:** wertet alle Ansichten in einer Bildanfrage aus, journalisiert das als
   `media.analyze`-Schritt und schreibt `analysis` und `review.verdict` in das Ergebnis der
   Aufnahme: `verified` oder `deviation` gegen `expect`, `seen` als Durchsicht ohne `expect`,
   `unclear`, wenn die Bilder nicht reichen, `unavailable` bei einem technischen Fehler.

Die Abschlussprüfung eines Laufs verlangt nach der letzten sichtbaren Änderung
(`visualCheck.required`) einen Befund: entweder eine spätere Aufnahme mit `review.verdict` oder
den früheren Weg (`media.analyze` mit `imagePath`, `unreal.status` mit `visionReview`), der
weiter gilt und den automatischen Befund überstimmen kann. `deviation` verlangt Nacharbeit,
`unclear` andere Blickwinkel; nach drei solchen Befunden darf der Lauf mit offenem Befund enden.
Lesen, Suchen, Vorschau, Speichern, Kompilieren und das Bewegen des Viewports gelten nicht als
Änderung.

`viewMode` (unlit, wireframe, lightingonly, collision …) trennt Material- von Lichtfehlern,
`annotate` zeichnet Bodenraster und Actor-Namen ein, `source=editor` nimmt das ganze
Editorfenster auf (Outliner, Details, offene Asset-Editoren), `source=camera` eine Kamera der
Karte. Fehlt das Toolset (vor UE 5.8), nimmt ein transienter SceneCapture die Ansichten auf; als
letzter Weg bleibt `HighResShot` mit einer Ansicht. Schlägt die Aufnahme fehl, meldet das
Werkzeug das ausdrücklich; eine Fensteraufnahme über `media.analyze` wird nie als Editoraufnahme
ausgegeben.

`media.analyze` nimmt in `files` beliebig viele Bilder, Videos, Tonaufnahmen und offene Programmfenster in einem Aufruf:
`uploadId`s (die der Ansichten stehen im Ergebnis der Aufnahme), Pfade im Projekt oder `window:<Titel>`. Missum lädt die
Dateien selbst; das frühere `image.input` gibt es als Werkzeug des Modells nicht mehr. Hinweise des Adapters, die es noch
nennen, übersetzt das Gateway.

Editor-Python (`unreal.python`) sperrt Prozessstarts und das Löschen von Dateien. Geprüft wird
der Syntaxbaum (Importe und Aufrufe), nicht der Text: ein Kommentar, der `subprocess` nennt, ist
erlaubt. Von Epics Toolsets bleiben nur `ProgrammaticToolset`, `MCPClientToolset` und
`PluginToolset` gesperrt.

Epics Plugin „Unreal MCP“ (`Engine\Plugins\Experimental\ModelContextProtocol`) wird nicht
verwendet: es bietet dieselbe `ToolsetRegistry` wie `unreal.toolset` an, aber über einen
HTTP-Dienst auf 127.0.0.1:8000 ohne Authentifizierung. Der tokengesicherte Kanal von Missum
erreicht dieselben Werkzeuge.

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

Der Befehl veröffentlicht den Adapter, kopiert die Python-Laufzeit (alle `unreal_*.py`,
darunter seit 0.6.0 `unreal_landscape.py`, `unreal_pcg.py`, `unreal_project.py`,
`unreal_ui.py`, `unreal_widgets.py` und `unreal_surface.py`) in das Paket, prüft deren
Vorhandensein und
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
| Editor-Werkzeuge | `unreal.level`, `unreal.asset`, `unreal.actor`, `unreal.material`, `unreal.landscape`, `unreal.camera`, `unreal.light`, `unreal.blueprint`, `unreal.ui`, `unreal.project` | Strukturierte, quittierte Änderungen mit `operationId` |
| Editor-Python | `unreal.python` | Beliebiger Python-Code mit dem Modul `unreal` (Assets, Actors, Subsysteme, Projekteinstellungen, Imports). `print` und `result` kommen zurück, Änderungen laufen in einer Editor-Transaktion (Strg+Z). Prozessstarts und rekursives Löschen sind gesperrt. |
| Vision | `unreal.view.capture` + `media.analyze` | Aufnahme über `HighResShot`; liefert der Editor nach 12 s keine Datei, folgen `AutomationLibrary.take_high_res_screenshot` und ein `SceneCapture2D`-Render-Target. Scheitert alles, wird die Sichtprüfung als ausstehend gemeldet. |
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

- **Bildnamen im Chat:** Der Medienworker nennt jedes Original `original.png`. Der Chat zeigt jetzt den Namen, mit dem Missum das Bild geladen hat (`primaryUpload.fileName`). Die Analysetexte gehörten nachweislich zum jeweiligen Bild (gleiche SHA-256). Verwirrend waren die Bilder selbst: der Agent hatte eigene `HighResShot`-Dateien aus `Saved/Screenshots` geraten, darunter ein altes Spielvorschaubild.
- **Drehungen:** `unreal.Rotator` erwartet in Python positionell (roll, pitch, yaw). `make_rotator` und der Sonnenstand übergeben jetzt Schlüsselwörter. Vorher wurden der Nickwinkel als Rollwinkel und der Gierwinkel als Nickwinkel gesetzt (`camera.frame` lieferte pitch 45 / roll 155).
- **Kameraaufnahme:** Die SceneCapture-Rückfallstufe scheiterte für `source=camera` immer (Ort und Drehung lagen als Wörterbuch vor) und wartete dann 120 s. Beides ist behoben; ein Fehlschlag der letzten Stufe meldet sich sofort mit allen Versuchen.
- **Aufnahmedateien:** `HighResShot` und die Automationsaufnahme schreiben mit eindeutigem Dateinamen. Nur eine Datei mit diesem Namen gilt als die Aufnahme, nie eine verspätete fremde Datei.
- **Wiederholte Aufnahmen:** Eine bereits vorliegende, ungeprüfte Aufnahme blockiert keine neue mehr (`vision_operation_mismatch` entfällt).
- **Spielvorschau:** `unreal.view.capture` meldet `unreal.pie_running` statt „keine Editorwelt“. `unreal.python` mit eigenem `HighResShot` liefert einen Hinweis (`captureNotice`).
- **camera.frame:** ohne `cameraName` richtet es den Editor-Viewport aus. Himmel, Wolken, Nebel, Lichter und Weltverwaltung zählen nicht mehr zur Ausdehnung.
- **coding.read:** liest Dateien, die ein anderes Programm zum Schreiben offen hält (Unreal-Log).
- **Prompt:** Hinweise zur Rotator-Reihenfolge und zur Blickrichtung (yaw 90 = +Y) sowie zu unreal.view.capture statt eigenem HighResShot.

Live geprüft im Testprojekt bridge-ws: Kamera mit pitch -35/yaw 90 wird exakt so angelegt, frame für Kamera und Viewport zeigt die Landschaft, Viewport- und Kameraaufnahme liefern Bilder, zwei Aufnahmen mit eigenen operationIds hintereinander laufen durch.
