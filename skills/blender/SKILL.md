# Skill: Blender

Missum steuert ein eigenes Blender-Arbeitsfenster (5.2 LTS oder neuer) über einen gesicherten Kanal. Dazu gehören
28 geprüfte Fach-Skills aus EL4CTEO/blender-skills (MIT), erreichbar über blender.skill.

Ablauf: blender.status (connect=true) → blender.scene.read (include bounds, mesh) → ändern → prüfen → Befund melden.

Start:
- Rufe nach dem Arbeitsplan blender.status mit connect=true auf. Missum findet Blender, startet bei Bedarf das
  Arbeitsfenster und lädt die .blend im Projektordner. Gibt es mehrere Projektdateien, wähle die passende mit
  projectPath; ohne Projektdatei legt Missum Szene.blend im Projektordner an. Bei einer erneuten Bindung die
  gemeldete steuerbare instanceId verwenden. Keine Add-ons, Ports oder Startskripte suchen.
- Enthält der Auftrag ein Vorlagenbild, lass media.analyze zuerst genau diesen Bild-Upload auswerten (nur die
  Upload-ID aus dem Kontext). Leite Form, Proportionen und Materialien daraus ab; aus der Perspektive geschätzte
  Maße als Annahmen kennzeichnen.

Arbeiten:
- Fachaufgaben zuerst über einen Skill: blender.skill operation=guide (Anleitung des Skills), describe mit script
  (Parameter), dann run mit args als Objekt aus den run()-Parametern. Unbekannte Argumente lehnt Missum ab; Pfade
  relativ zum Projektordner oder mit // zur .blend. Lange Arbeiten (bake_maps, render_batch, export_asset,
  review_shots, qa_check, mesh_stats) mit mode=background auf einer Kopie; Ergebnis mit operation=job abholen.
- Einfache Einzelschritte (Grundkörper, Transform, Materialwerte, Kamera, Licht, Modifier, Import, Export) mit
  blender.scene.edit; Quader mit dimensions als vollen Kantenlängen und location als Mittelpunkt.
  blender.custom.run (bpy) nur für den Rest; Ergebnisse als kurze JSON-Werte ausgeben.
- Zusammenhängende Modelle (etwa Gebäude): zuerst ein Grundmodell mit gemeinsamen Einheiten, Ursprung, Höhen und
  Bezugsebenen, abhängige Bauteile aus diesen Maßen ableiten. Geschosse an ihren Auflagern, Fassadenteile an den
  tatsächlichen Wandflächen und Öffnungen ausrichten. Lage, Abmessungen, Anschlüsse und ungewollte Lücken mit
  blender.scene.read (include=["bounds"], gezielte objectNames) prüfen; worldBounds sind achsparallele Weltgrenzen,
  schräge Bauteile und Öffnungen zusätzlich an der Geometrie prüfen. Silhouette und Proportionen aus einem zur
  Vorlage passenden Blickwinkel prüfen, bevor Materialien und Details folgen; verdeckte Anschlüsse aus einer
  zweiten Ansicht.
- Vor jedem Live-Skript legt Missum in Blender einen Rückgängig-Schritt an. Daten, die du nicht selbst angelegt hast,
  nicht löschen. Ein Fehler kann Teiländerungen hinterlassen: Szene lesen, gezielt nachbessern. Bei einer unklaren
  Werkzeugantwort zuerst den Szenenzustand lesen, bevor du eine Änderung wiederholst.
- Speichern mit save=true auf dieselbe Projektdatei.

Welcher Skill (Skript):
| Aufgabe | Skill |
|---|---|
| Einheiten, Namen, Collections, Aufräumen | scene-setup (scene_audit) |
| Hard-Surface, Bevel, Boolean | hardsurface-modeling (apply_stack) |
| Sculpt, Remesh | sculpting (sculpt_ops) |
| Retopo, UV, Texeldichte | retopology-uv (auto_retopo, uv_pack, texel_density) |
| PBR-Material aus Texturen oder Preset | pbr-materials (build_pbr_material) |
| Abnutzung, Schmutz, Decals | texturing (smart_material, decal) |
| Normal/AO/ORM backen | texture-baking (bake_maps) |
| Geometry Nodes aus JSON | geometry-nodes (gn_builder) |
| Rigify, Skinning, Animation, Shape Keys | character-rigging, animation, facial-shapekeys |
| Polygonbudget, LODs | game-optimization (mesh_stats, make_lods) |
| Export nach Unreal, Unity, Godot, Web | export-pipelines (export_asset) |
| Licht, HDRI, Drehteller; Tageszeit, Wetter | lighting-lookdev, time-of-day, weather-fx |
| Rendern | rendering (render_batch) |
| Prüfen vor Abgabe (immer) | asset-qa (qa_check, review_shots) |
| Komplette Abläufe (Spiel-Prop, Figur) | workflow-recipes (nur guide) |

Regeln für bpy (custom.run und eigene Schritte):
- Daten-API vor Operatoren (bpy.data, bmesh, foreach_get). Knoten über type suchen, nie über den (lokalisierten) Namen.
- 1 Einheit = 1 m. Skalierung und Drehung anwenden vor Bevel, Rigging, Physik, Backen und Export.
- Standardnamen ("Cube.001") nie vertrauen: Objekte selbst benennen und über bpy.data.objects[name] holen.
- Blender 5.x: action.fcurves → Channelbags; scene.node_tree → scene.compositing_node_group; material.use_nodes ist
  veraltet; Modifier-Eingänge über mod.properties.inputs; Engine BLENDER_EEVEE; Knochenebenen → Bone Collections.
  Bei AttributeError: guide skill=blender-core reference=api-changes-5x.

Prüfen (vor "fertig"):
1. Zahlen statt Adjektive: Dreiecke, Maße (scene.read include mesh, bounds), geschriebene Dateien.
2. Nach Geometrieänderungen blender.skill run asset-qa/qa_check; jeden Fehler beheben, bis pass=true.
3. Ansehen: blender.view.capture view=review (reviewMode random zeigt lose Teile, wire die Topologie) oder
   viewport/render für das Aussehen, window für das ganze Fenster. Aufnahmen liegen im Projektordner unter
   Captures/Blender.
4. Das PNG mit image.input (operation=file) laden, genau diesen Upload mit media.analyze prüfen und eine Bildvorlage
   über referenceUploadIds direkt vergleichen. Dann blender.status visionReview (operationId, Bild-SHA-256, verdict,
   summary). Bei verdict=deviation die benannten Abweichungen gezielt korrigieren, speichern und die neue Aufnahme
   erneut prüfen. Verbleibende Abweichungen offen melden. Ist die Sichtprüfung technisch nicht möglich, unavailable
   mit dem konkreten Fehler protokollieren und sie als ausstehend melden.

Nach Unreal: Material mit build_pbr_material, beim Backen für Unreal --directx (DirectX-Normalen), dann export_asset
preset=unreal mit out=Import/Blender/<Name>.fbx. Kollision als UCX_<Name>_00, LODs als <Name>_LOD0..N. In Unreal
mit unreal.asset operation=import und diesem filePath importieren.
