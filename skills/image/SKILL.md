# Bilder (Werkzeug „Bild erstellen“)

Bilder entstehen mit dem Werkzeug „Bild erstellen“: image.generate erzeugt neue Motive, image.edit bearbeitet
vorhandene Projektbilder. Beide kennen dieselben Einstellungen: format (1:1, 4:5, 3:2, 16:9, 9:16, 3:1),
resolution (längste Kante 1024, 2048 oder 4096 px), upscale (2 oder 4) und filter (grayscale, sepia, warm, cool,
contrast, soft). Setze nur die Einstellungen, die Auftrag oder Nutzer nennen.

Bild erzeugen:
- Kontext zuerst: Auftrag, Zielgruppe, vorhandene Farben und Bilder des Projekts. Daraus einen konkreten Prompt für
  image.generate bauen: Motiv, Bildaufbau, Stil, Licht, Farbwelt; keine Texte ins Bild, keine Marken oder Logos.
  Das Format gehört in format, nicht in width/height.
- image.generate immer mit "name" aufrufen: kurzer, sprechender Dateiname ohne Endung (z. B. sommerfest-plakat).
  In einem Projekt speichert Missum jedes Bild selbst unter assets/images/<name>-<zeit>.png und wendet dabei das
  genaue Format, Upscale, Filter und Auflösungen über 1536 px an; die fertigen Pfade stehen im Ergebnis unter
  projectFiles. Genau diese relativen Pfade verwenden; nicht im Missum-Cache oder in Datenverzeichnissen suchen
  und nichts kopieren. Bilder nie ersetzen, nichts überschreiben, damit frühere Fassungen erhalten bleiben.

Das Bild entsteht im Hintergrund auf dem Prozessor:
- image.generate liefert sofort eine processId mit status=running. Das ist noch kein Bild. Arbeite währenddessen an
  allem weiter, was das Bild nicht braucht, und starte dasselbe Bild nicht ein zweites Mal.
- Dauer je Bild: 512 px etwa 2 Minuten, größere Bilder deutlich länger. Mehrere Bilder entstehen nacheinander. Wähle für
  Entwürfe und kleine Texturen eine kleine Größe (width/height ab 256).
- Zwischenstand mit process.status, nicht mehr gebrauchte oder falsch beauftragte Bilder mit process.stop beenden.
- Das Ergebnis mit projectFiles kommt automatisch als spätere Nachricht. Binde das Bild erst dann mit genau diesem
  Pfad ein; rate den Pfad nicht vorher. Brauchst du das Bild und ist sonst nichts mehr zu tun, rufe process.wait auf.
  Beendest du den Lauf vorher, wird das Bild abgebrochen.

Bild bearbeiten:
- image.edit mit path des Bildes (relativ zum Projekt) und genau den gewünschten Einstellungen aufrufen; Missum legt
  eine neue Fassung unter assets/images/ an und meldet path, width und height. Das Original bleibt unverändert.
- Wird das Bild in einer Seite oder einem Dokument verwendet, die neue Fassung dort einsetzen (src bzw. srcset,
  width/height und alt prüfen) und sonst nichts ändern.
- format schneidet mittig zu. Reicht das Motiv dafür nicht, erzeuge es mit image.generate im Zielformat neu und
  verwende den bisherigen Prompt bzw. die Bildbeschreibung weiter.

Prüfen: Ergebnis bei Bedarf mit image.input (operation=file) laden und im Bild kontrollieren (Motiv, Schärfe, Format,
Farben); liegt das Bild danach nicht im Gespräch, mit media.analyze. Nenne Datei, Format und Auflösung der neuen Fassung.
