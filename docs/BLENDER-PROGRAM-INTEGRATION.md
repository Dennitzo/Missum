# Blender in Missum

Im Codex-Modus unter **+ → Programmintegrationen → Blender** wählen. Missum findet eine lokale
Blender-Installation und erkennt bereits geöffnete Blender-Fenster. Für Modellierungsaufträge
startet Missum bei Bedarf ein sichtbares Arbeitsfenster mit Python-Unterstützung. Das signierte
Missum-Erweiterungspaket bringt die Startskripte mit. In Blender sind keine Add-on-Installation
und keine geänderten Einstellungen erforderlich.

## Eine Szene bearbeiten

- Mit `blender.status` und `connect: true` das Arbeitsfenster öffnen oder verbinden. Eine eindeutige `.blend`-Datei im
  Workspace-Hauptordner öffnet Missum direkt. Bei mehreren Dateien den gewünschten Pfad als
  `projectPath` angeben. Damit lassen sich auch Dateien in Unterordnern gezielt öffnen. Ohne
  vorhandene Projektdatei legt Missum `Szene.blend` im Workspace an.
- Mit `blender.scene.read` die Szene untersuchen (`include` mit `mesh` meldet Punkte, Flächen,
  Dreiecke und UV-Karten, `materials` die Werte des Principled-Knotens und die Bildtexturen).
  Fachaufgaben laufen über `blender.skill` (siehe unten), Einzelschritte über `blender.scene.edit`,
  freies Python über `blender.custom.run` nur für den Rest. `blender.scene.edit` beschreibt alle
  Schrittparameter im Schema; `rotation` wirkt wie `rotationDegrees`, `radius` und `depth` setzen
  Kugel, Zylinder, Kegel und Torus, `object.duplicate` nimmt `newName`, und `project.import` lädt
  FBX, glTF/GLB, OBJ, USD, STL und PLY aus dem Projektordner.
  `save: true` speichert auf demselben Pfad. `project.open` öffnet eine andere Datei im
  Arbeitsfenster. Nach einem Szenenwechsel lässt sich das Ziel mit `blender.status` und der
  gemeldeten `instanceId` bestätigen.
- `set_render_engine('eevee')` in `blender.custom.run` und `render.set` mit `engine: 'eevee'`
  wählen die zur laufenden Blender-Version passende Render-Engine. Auch `workbench` und `cycles`
  werden unterstützt. Nach einem Python-Ausführungsfehler den aktuellen Szenenstand prüfen.
- Bei maßhaltigen Modellen das Grundmodell vor der Detailarbeit prüfen. Für Quader übernimmt
  `object.create` unter `dimensions` die vollen Kantenlängen. `blender.scene.read` mit
  `include: ["bounds"]` und gezielten `objectNames` zeigt die achsparallelen Grenzen im Weltkoordinatensystem.
  Damit lassen sich beispielsweise Geschosshöhen und Lücken zwischen Auflagern erkennen.
- `blender.view.capture` nimmt standardmäßig das sichtbare Fenster als PNG auf. Mit `instanceId`
  lässt sich ein bestimmtes Fenster wählen. Viewport, Render (ohne Szenenkamera mit einer
  vorübergehenden) und `review` stehen im steuerbaren Arbeitsfenster zur Verfügung. `review`
  rendert über `blender-asset-qa/review_shots` einen Kontaktbogen aus mehreren Ansichten;
  `reviewMode: random` färbt jedes Teil einzeln und macht lose Teile sichtbar, `wire` zeigt die
  Topologie. Alle Aufnahmen liegen im Projektordner unter `Captures\Blender`, nie in `%TEMP%`.
- Missum verwendet die Aufnahme für die Sichtprüfung. Der Agent vergleicht sie mit dem Auftrag
  und bei Bedarf mit einem angehängten Referenzbild. Bei sichtbaren Abweichungen korrigiert er die
  Szene gezielt und lässt den neuen Stand erneut prüfen. Steht keine Vision-Auswertung zur
  Verfügung, bleibt die Sichtprüfung offen.

Blender bleibt zwischen den Werkzeugaufrufen geöffnet. Änderungen von Hand im Missum-Arbeitsfenster
sind für die Werkzeuge sichtbar. Separat gestartete Blender-Fenster lassen sich visuell prüfen.
Zum Bearbeiten derselben Datei Änderungen im separat geöffneten Fenster zuerst speichern und die
Datei dort schließen.

`blender.status` mit `connect: false` fragt den Status ab, ohne ein Arbeitsfenster zu öffnen.
Wenn die Installation nicht automatisch gefunden wird, lässt sich der vollständige Pfad zu
`blender.exe` über `MISSUM_BLENDER_EXECUTABLE` für den Missum-Prozess angeben.

## Fach-Skills (`blender.skill`)

Das Paket bringt die 28 Agent Skills aus [EL4CTEO/blender-skills](https://github.com/EL4CTEO/blender-skills)
(MIT, Release v1.4.3) mit: Modellieren, Retopo und UV, PBR-Material, Texturen, Backen, Geometry Nodes,
Rigging, Animation, Kleidung, Haare, Optimierung und LODs, Export nach Unreal, Unity, Godot und Web,
Rendern, Licht, Tageszeit, Wetter, Simulation und die Prüfung `blender-asset-qa`. Die Dateien liegen
unverändert unter `extensions/blender/runtime/skills`; `UPSTREAM.md` nennt Quelle, Version und
Inhaltsprüfsumme. Eine neue Version übernimmt `tools/sync-blender-skills.py` aus einem selbst
geprüften, entpackten Release.

`blender.skill` führt sie über Missums gesicherten Kanal aus, nicht über einen MCP-Server und nicht
über den Host-Starter `run_in_blender.py` (der bleibt draußen):

| operation | Wirkung |
|---|---|
| `list` | alle Skills mit Kurzbeschreibung, Skripten und Referenzen |
| `guide` | `SKILL.md` eines Skills (Routing steht in `blender-core`) oder mit `reference` eine Referenz |
| `describe` | Parameter eines Skripts aus `run()` und seinen argparse-Angaben, samt Auswahlwerten |
| `run` | `script.run(**args)` live im Blender-Hauptthread oder `mode: background` auf einer Kopie |
| `job` | Stand und Ergebnis eines Hintergrundauftrags |

Grenzen: Unbekannte Argumente lehnt Missum ab (die Skripte nähmen sie sonst still hin). Pfade
(`out`, `textures`, `hdri`, `image`, Clips, eine `spec` als Datei) müssen im Projektordner liegen;
`//` gilt relativ zur `.blend`. `batch_process` öffnet und leert Dateien und läuft nicht. Vor jedem
Live-Lauf legt Missum in Blender einen Rückgängig-Schritt an. Lesende Skripte (`qa_check`,
`mesh_stats`, `export_asset`, `review_shots`, `scene_audit` ohne `fix`) verlangen keine neue
Sichtprüfung; alle anderen Läufe gelten als Änderung. Im Hintergrund laufen nur Skripte, deren
Ertrag Dateien sind (`bake_maps`, `render_batch`, `export_asset`, `review_shots`, `qa_check`,
`mesh_stats`); Blender startet dazu ohne Oberfläche auf einer Kopie der Szene, die offene Szene
bleibt unverändert. Das letzte `qa_check`-Ergebnis meldet `blender.status` als `lastQa`.

Das Modell bekommt den Skill „Blender“ (`src/Missum.Ai.Server.Core/Skills/blender/SKILL.md`): Ablauf,
welcher Skill für welche Aufgabe, die wichtigsten bpy-Regeln für Blender 5.x, Prüfen vor „fertig“ und
die Übergabe an Unreal (`export_asset` mit `preset: unreal` nach `Import/Blender/<Name>.fbx`).
Nennt ein Auftrag Blender und Unreal, empfiehlt Missum das zuerst genannte Programm.

Prüfung ohne Modell: `blender -b --factory-startup --python-exit-code 1 -P tools/blender-skill-selftest.py -- <leerer Ordner>`
(41 Prüfungen in einem echten Blender 5.2: Katalog, Anleitungen, Parameter aller 42 Skripte,
Argument- und Pfadgrenzen, Live-Läufe der zentralen Skripte, Hintergrundauftrag, Import, Mesh-Daten,
Kontaktbogen und Render ohne Kamera).

## Erweiterungspaket bauen oder aktualisieren

```powershell
.\windows\package-blender-integration.ps1 -PortableBuild -Install -DataDirectory "$env:LOCALAPPDATA\Missum"
```

`-PortableBuild` erzeugt die kompatible Anwendung in
`artifacts\blender-integration\win-x64`. Das signierte Paket
`com.missum.blender-1.3.0.aext` liegt unter `artifacts\blender-integration\package` und enthält den
Adapter, `runtime/bootstrap.py`, `runtime/scene_ops.py`, die Skill-Brücke (`skill_bridge.py`,
`skill_job.py`) und `runtime/skills`. Es ist mit der Schlüsselkennung `missum-blender-2026-12`
signiert (der private Schlüssel der früheren Kennung ging verloren; der neue Vertrauensschlüssel tritt
neben den alten). Mit `-Install` wird das Paket für
den nächsten Start vorgemerkt. Für eine separate Testinstallation das zugehörige Datenverzeichnis
angeben. Beim nächsten Start übernimmt Missum die höhere Paketversion.

Die Registrierung, die sechs Werkzeugbeschreibungen und der Betrieb des Adapters laufen weiterhin
über Missums Erweiterungssystem. Missum startet Blender außerhalb des kurzlebigen ExtensionHost.
Die Startskripte bearbeiten Anfragen im Blender-Hauptthread. Die Verbindung bleibt auf den lokalen
Rechner begrenzt und wird mit einer sitzungsbezogenen Kennung abgesichert. Projektpfade werden gegen
den ausgewählten Workspace geprüft.

## Prüfnachweis 1.3.0 (07.12.2026)

Blender 5.2.2 LTS, portables Missum im isolierten Profil mit Liquid Glass, Werkzeug „Blender“ über das
echte Werkzeugmenü, lokales Modell `Qwen4-35B-A3B UD-Q8_K_XL` mit Vision.

- **Selbsttest ohne Modell:** `tools/blender-skill-selftest.py` in einem echten Blender 5.2, 49 Prüfungen,
  alle bestanden. Er deckt auch die Korrekturen aus B1b bis B4 ab.
- **B1 (Grundwerkzeuge):** Lauf abgebrochen. Nach `scene.read` erzeugte das Modell den nächsten
  `scene.edit`-Aufruf über 58.000 Token lang, ohne ihn abzuschließen. Ursache: llama.cpp lässt bekannte
  Schlüssel nur in Schema-Reihenfolge zu. Die Schrittbeschreibung mischte 64 deklarierte Parameter mit
  freien Schlüsseln, also schrieb das Modell `"name "` statt `"name"`, und der Wert ging still verloren.
  Dieser Fehler bestand schon vor 1.3.0 und erklärt auch das bekannte „rotation wird ignoriert“.
  Seitdem deklariert der Schritt nur `op` und beschreibt die Parameter als Text; die Laufzeit liest Schlüssel
  ohne Leerzeichen sowie die Aliasse `child`, `objectName` und `objectNames`. Ein Test verbietet die
  Mischung in den Manifesten von Blender und Unreal. Zusätzlich bricht das Gateway einen Werkzeugaufruf
  über 131.072 Zeichen Argumente sofort ab und fragt kompakt neu (siehe `docs/DOCKER.md`).
- **B1b (Grundwerkzeuge, 30 Schritte, 18 Minuten):** Alle Werkzeuge und Schrittarten wurden erreicht:
  - Grundkörper mit `radius`, `depth` und `dimensions`; Duplikat mit `newName`; `rotation`; Parenting;
    Collection.
  - Material, Bevel, Keyframes, Kamera, Sonne, Welt, EEVEE, Ausblenden.
  - FBX-Export und -Import, `custom.run`.
  - Aufnahmen `window`, `viewport` und `render` im Projektordner; Sichtprüfung `verified`.
  - `project.open` mit neuer Bindung.

  Dabei gefunden und behoben:
  - `camera.create` nahm `lookAt` nicht als Objektnamen an. Jetzt gelten Name oder Punkt bei Kamera und
    Licht; ein Name zielt auf die Mitte der Weltgrenzen.
  - `view.capture` lehnte eine andere `operationId` ab, obwohl eine neuere Änderung offen war. Die
    Aufnahme übernimmt jetzt die offene Änderung, wie bei Unreal.
  - `project.saveAs` legte einen relativen Pfad im Arbeitsordner von Blender ab. Es lehnte außerdem einen
    neuen Namen für eine schon gespeicherte Szene ab; dann entsteht jetzt eine Kopie, und die Bindung
    bleibt.
  - `dimensions` skalierte das Objekt statt das Netz. Kinder erbten dadurch eine verzerrte Skalierung, und
    Bevels wurden ungleich. Die Maße gehen jetzt ins Netz, die Skalierung bleibt 1.
- **B2 (Fach-Skills, 31 Schritte, 7 Minuten, ohne Fehler):**
  - `list` nennt 28 Skills; `guide` und `guide` mit Referenz funktionieren.
  - `describe` lief für jedes Skript vor dessen erstem Lauf.
  - Live liefen `uv_pack`, `texel_density`, `build_pbr_material`, `apply_stack` (12 → 188 Dreiecke),
    `mesh_stats`, `make_lods` (LOD0 bis LOD3), `scene_audit`, `gn_builder` (describe) und `scene_mood`.
  - `qa_check` meldete `pass: true`.
  - `export_asset` mit `preset: unreal` lief im Hintergrund in 2,6 s.
  - Der Kontaktbogen `review` und die Sichtprüfung wurden angenommen.

  Danach behoben:
  - `describe` zeigte das gemeinsame `--objects` aus `_bpyx.add_common` nicht. Ein einzelner Name kam als
    Text an; die Skripte hätten über seine Buchstaben iteriert. Jetzt wird er zur Liste.
  - Ein innerhalb des Aufrufs abgeschlossener Hintergrundauftrag verwies noch auf `operation=job`.

- **B3 (Prüflauf der Korrekturen, 22 Schritte, 12 Minuten, ohne fehlgeschlagenen Schritt):**
  - Tisch aus 12 Schritten in einer Gruppe; die Platte hat Skalierung 1 und ihre Maße im Netz.
  - `lookAt` mit Objektnamen bei Kamera und Sonne.
  - `qa_check` fand ein fehlendes Material. Das Modell wies Holz zu und prüfte erneut.
  - Die Aufnahme mit der älteren `operationId` wurde übernommen statt abgelehnt.
  - `project.saveAs` legte `Kopien/Tisch_Sicherung.blend` als Kopie im Projekt an.

  Danach verbessert:
  - `view: viewport` zoomt vorher auf die Szene oder `objects` (`frame`, Standard an) und stellt den Blick
    danach wieder her; vorher war der Tisch nur ein Fleck.
  - `custom.run` vergleicht einen Fingerabdruck des sichtbaren Stands (Objekte, Lage, Punkte, Modifier,
    Material- und Weltwerte, Render). Nur lesender Code verlangt keine neue Aufnahme mehr.
- **B4 (Rahmen und Fingerabdruck, 10 Schritte, 4 Minuten, ohne Fehler):** Die Viewport-Aufnahme zeigt die
  Kiste groß und mittig. Die lesende Maßabfrage meldete `changedScene: false`; danach blieb keine
  Sichtprüfung offen. Danach bekam der Rahmen 25 % Rand, damit die Objekte nicht an den Bildkanten
  liegen.

Hinweis zum Testbetrieb: Test-Blender werden über den Kanal regulär beendet (speichern, dann
`quit_blender`), nie hart.
