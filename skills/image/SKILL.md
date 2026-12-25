# Bilder (Werkzeug „Bild erstellen“)

Bilder entstehen mit dem Werkzeug „Bild erstellen“: image.generate erzeugt neue Motive und verändert den
Inhalt vorhandener Bilder, image.edit wendet nur Einstellungen auf ein vorhandenes Bild an. Beide kennen dieselben Einstellungen: format (1:1, 4:5, 3:2, 16:9, 9:16, 3:1),
resolution (längste Kante 1024, 2048 oder 4096 px), upscale (2 oder 4) und filter (grayscale, sepia, warm, cool,
contrast, soft). Setze nur die Einstellungen, die Auftrag oder Nutzer nennen, und gib sie als diese Argumente weiter,
nicht im prompt („16:9“ stünde sonst als Schrift im Bild; 4K ist resolution 4096, Schwarzweiß ist filter grayscale).
Gibt es einen genannten Wert nicht (z. B. 21:9 oder Upscale 3x), nimm den nächstliegenden und sage es dem Nutzer.

Bild erzeugen:
- Kontext zuerst: Auftrag, Zielgruppe, vorhandene Farben und Bilder des Projekts. Daraus einen konkreten Prompt für
  image.generate bauen: Motiv, Bildaufbau, Stil, Licht, Farbwelt; keine Texte ins Bild, keine Marken oder Logos.
  Das Format gehört in format, nicht in width/height.
- image.generate immer mit "name" aufrufen: kurzer, sprechender Dateiname ohne Endung (z. B. sommerfest-plakat).
  In einem Projekt speichert Missum jedes Bild selbst unter assets/images/<name>-<zeit>.png und wendet dabei das
  genaue Format, Upscale, Filter und Auflösungen über 1536 px an; die fertigen Pfade stehen im Ergebnis unter
  projectFiles, Breite und Höhe der gespeicherten Datei unter size. Genau diese relativen Pfade verwenden; nicht im Missum-Cache oder in Datenverzeichnissen suchen
  und nichts kopieren. Bilder nie ersetzen, nichts überschreiben, damit frühere Fassungen erhalten bleiben.

Das Bild zeichnet ein Bild-Subagent mit dem im Modellmenü gewählten Text-to-Image-Modell:
- Ist eine GPU frei, liefert image.generate sofort status=started mit runId. Das ist noch kein Bild. Arbeite an allem
  weiter, was das Bild nicht braucht, bestelle dasselbe Bild nicht erneut und hole es mit subagent.wait ab, sobald du
  es brauchst.
- Sonst wartest du im Aufruf und erhältst direkt das fertige Bild; ein geladenes Sprachmodell wird dafür bei Bedarf
  entladen und danach wieder geladen.
- Mehrere Aufträge zeichnen nacheinander (Warteschlange). Ein Bild mit 1024 px dauert meist unter einer Minute.
- Binde das Bild erst mit genau dem Pfad aus projectFiles ein; rate den Pfad nicht vorher.

Inhalt eines vorhandenen Bildes ändern (angehängtes Bild, Foto, Projektbild), z. B. Tag zu Nacht, Hintergrund, Stil:
- image.generate mit referenceUploadIds aufrufen: bei einem angehängten Bild die uploadId aus der Zeile vor dem Bild, bei
  einem Projektbild die uploadId aus image.input (operation=file). Das Bild nicht nur beschreiben und neu erzeugen:
  Ohne referenceUploadIds entsteht ein anderes Motiv.
- Im prompt auf Englisch genau sagen, was sich ändert und was gleich bleibt, z. B. „Edit <Picture 1>. Turn the scene into
  night with a full moon. Keep the boats, the quay and the composition unchanged.“ Weitere Vorlagen heißen <Picture 2> usw.
- Ohne format behält das Ergebnis das Seitenverhältnis der Vorlage; bei einem anderen format ordnet das Bildmodell die
  Szene neu an (Ränder fallen weg oder kommen dazu).
- Format, Auflösung, Upscale und Filter aus demselben Auftrag gleich im selben Aufruf mitgeben.

Nur Format, Auflösung, Upscale oder Filter ändern:
- image.edit mit path (Projektbild, relativ zum Projekt) oder uploadId (angehängtes Bild) und genau den gewünschten
  Einstellungen aufrufen; Missum legt eine neue Fassung unter assets/images/ an und meldet path, width und height. Das
  Original bleibt unverändert.
- Wird das Bild in einer Seite oder einem Dokument verwendet, die neue Fassung dort einsetzen (src bzw. srcset,
  width/height und alt prüfen) und sonst nichts ändern.
- format schneidet mittig zu. Reicht das Motiv dafür nicht, erzeuge es mit image.generate im Zielformat neu und
  verwende den bisherigen Prompt bzw. die Bildbeschreibung weiter.

Prüfen: Ergebnis bei Bedarf mit image.input (operation=file) laden und im Bild kontrollieren (Motiv, Schärfe, Format,
Farben); liegt das Bild danach nicht im Gespräch, mit media.analyze. Nenne Datei, Format und Auflösung der neuen Fassung.
