# Videos (Werkzeug „Video erstellen“)

video.generate erzeugt Videos mit Ton: aus einer Beschreibung, ab einem Startbild oder zwischen Start- und Endbild. Das
Video rechnet das im Modellmenü gewählte Text-to-Video-Modell; du wartest im Aufruf, dein Sprachmodell wird dafür entladen
und danach wieder geladen, dein Gesprächsstand bleibt erhalten.

Einstellungen: seconds (1 bis 20, sonst 5), format (16:9, 9:16, 1:1, 4:5, 4:3, 21:9; sonst 16:9), resolution (kürzere Kante
576, 720 oder 1080 px, sonst 720), sound (false: ohne Ton), seed. Setze nur, was Auftrag oder Nutzer nennen, und gib es als
Argument weiter, nie im prompt. Gibt es einen Wert nicht, nimmt Missum den nächstliegenden; note nennt die Anpassung, sage
sie dem Nutzer. Mehr Sekunden und eine höhere Auflösung rechnen deutlich länger.

## Prompt

Schreibe jeden prompt auf Englisch, auch wenn der Nutzer deutsch schreibt; nur den prompt, mit dem Nutzer sprichst du
weiter in seiner Sprache. Ein zusammenhängender Absatz im Präsens, 4 bis 8 Sätze, in der Reihenfolge, in der es geschieht.
Keine Stichworte, keine Nummern, keine Drehbuchköpfe. Hinein gehören:
1. Einstellung: Bildausschnitt und Stil („A medium close-up in documentary style …“).
2. Ort und Licht: Ort, Tageszeit, Wetter, Farben, Oberflächen und genau eine Lichtstimmung.
3. Handlung: was nacheinander passiert, jeder Satz mit einem Verb, das etwas tut (walks, turns, pours, lifts). Wer nur das
   Aussehen beschreibt, bekommt ein fast stehendes Bild.
4. Figuren: Alter, Haare, Kleidung, Merkmale. Gefühle als sichtbare Zeichen („her shoulders drop, she breathes out“), nicht
   als Wort („sad“).
5. Kamera: eine Bewegung, wann sie beginnt und was danach zu sehen ist („the camera slowly pushes in until the key fills
   the frame“). Soll sie stehen: „static frame“.
6. Ton: Geräusche der Umgebung, Musik, Stimme, und was davon im Vordergrund zu hören ist („clearly audible footsteps
   crunching in the snow“); quiet und soft werden fast unhörbar. Gesprochenes steht wörtlich in Anführungszeichen in
   seiner Sprache, davor Sprache und Stimme: She says in German, in a calm, low voice: "Wir sind da." Soll niemand
   sprechen oder keine Musik spielen, schreibe das dazu („no music, no speech, only wind and water“).

Damit es gelingt:
- Die Handlung passt zur Dauer: in 5 Sekunden eine Handlung, in 10 zwei bis drei Schritte, in 20 eine kleine Szene. Pausen
  entstehen nur, wenn sie dastehen („a beat of silence“). Gesprochen passen etwa zwei Wörter in eine Sekunde.
- Wenige, klar unterscheidbare Figuren und eine alltägliche, nachvollziehbare Bewegung. Gedränge, Explosionen und verknäulte
  Bewegungen misslingen leicht.
- Schrift im Bild wird oft falsch geschrieben. Titel, Untertitel und Logos gehören später in die Seite oder darüber, nicht
  ins Video. Keine Marken.

Beispiel: "A wide shot at dawn shows a small wooden fishing boat tied to a stone quay, mist drifting over flat grey water.
An old man with a short white beard and a dark blue sweater steps onto the deck and lifts a coiled rope onto his shoulder.
The camera tracks slowly along the quay from left to right and keeps him in the middle of the frame. He stops, looks out to
sea and breathes out, his breath visible in the cold air. Soft orange light reaches the tops of the masts. Water laps
against the hull and gulls call in the distance; there is no music and no speech."

Mehrere Einstellungen in einem Video: 2 bis 4 im selben Absatz. Benenne jeden Schnitt („A hard cut jumps to a close-up of
…“, „The image dissolves into …“) und sage danach neu, was zu sehen ist: Ausschnitt, Blickwinkel, wer im Bild ist, Licht.
Nenne dieselbe Figur immer mit denselben Merkmalen und sage, ob Ton oder Musik über den Schnitt weiterläuft.

## Bild als Anfang oder Ende

- startImage nimmt die uploadId eines Anhangs (aus der Zeile vor dem Bild), den Pfad eines Bildes oder Videos im Projekt
  (bei erzeugten aus projectFiles, projectFile) oder den name eines früheren Eintrags aus videos. Von einem Video zählt das
  letzte Bild.
- Soll sich ein vorhandenes Bild bewegen, gib es immer als startImage mit. Es nur zu beschreiben ergibt ein anderes Motiv.
- Der prompt sagt dann kurz, was zu sehen ist, und beschreibt vor allem, was sich ab diesem Bild bewegt, dazu Kamera und
  Ton; in einer durchgehenden Einstellung und ohne Widerspruch zum Bild (andere Kleidung, anderes Licht).
- Ohne format behält das Video das Seitenverhältnis des Bildes; ein anderes format schneidet es mittig zu.
- endImage ist das letzte Bild. Es zeigt denselben Ort und dieselben Figuren wie der Anfang, sonst verformt sich das Bild.
- Gleiche Figur oder gleicher Ort in mehreren Videos: erst die Anfangsbilder zusammen mit image.generate erzeugen und
  ansehen, dann jedes als startImage seines Videos verwenden. Worte allein ergeben jedes Mal ein etwas anderes Gesicht.

## Mehrere Videos und längere Filme

Immer EIN Aufruf mit videos, nie ein Aufruf je Video: Das Videomodell lädt so nur einmal. Einstellungen neben videos gelten
für alle Einträge, ein prompt neben videos wird an jeden prompt angehängt (gemeinsamer Stil, gleiche Figur).

Länger als 20 Sekunden wird es aus mehreren Einträgen. Schreibe zuerst den Ablauf auf (Szenen, Dauer, Übergänge), dann alle
Einträge, und bestelle sie zusammen mit join:
{"videos":[{"name":"hafen-1","seconds":10,"prompt":"…"},{"name":"hafen-2","seconds":10,"prompt":"…","startImage":"hafen-1"},
{"name":"hafen-3","seconds":8,"prompt":"…"}],"join":["hafen-1","hafen-2","hafen-3"],"name":"hafen-film"}
- Fortsetzung (startImage = name des vorigen): läuft genau am letzten Bild weiter. Wiederhole Ort, Licht und Figuren mit
  denselben Worten und beschreibe nur, was jetzt geschieht. Lass das vorige Video in einem ruhigen Moment enden, in dem
  alles Wichtige zu sehen ist: Was am Ende verdeckt ist, erfindet die Fortsetzung neu. Das letzte Bild legt auch den Ort
  fest: Was darin fehlt (ein Fluss, ein anderer Raum), erscheint nicht, nur weil der prompt es nennt.
- Schnitt (ohne startImage oder mit eigenem Anfangsbild): neuer Ort, neue Szene oder neuer Blickwinkel. Setze spätestens
  nach drei bis vier Fortsetzungen einen, weil sich kleine Abweichungen aufsummieren.
- Der Ton läuft nicht weiter: Jedes Video erzeugt seinen eigenen, Musik und Stimme wechseln also an der Naht. Nimm für Teile
  eines Films nur Umgebungsgeräusche („no music“) und lege einen Satz nie über zwei Videos.
- join nennt die Teile in Abspielreihenfolge: name aus diesem Aufruf, Projektpfad oder uploadId. Der Film entsteht
  zusätzlich, die Teile bleiben erhalten. join ohne videos und prompt fügt nur vorhandene Videos zusammen.

## Prüfen

- Siehst du Bilder, folgt auf das Ergebnis zu jedem Video ein Blatt mit Einzelbildern samt Zeit, zeilenweise zu lesen. Jedes
  Feld ist das ganze Bild: Wohin sich etwas bewegt, sagt seine Lage innerhalb der Felder, nicht die Stelle des Feldes im
  Blatt. Sieh alle durch: Motiv, Ablauf, Gesichter und Hände, Anschluss an das vorige Video.
- Den Ton zeigt das Blatt nicht. Kommt es auf Gesprochenes oder einen genauen Ablauf an, nenne media.analyze die Pfade
  aller Videos und stelle eine genaue Frage: Es erkennt die gesprochenen Worte und sieht weitere Einzelbilder. Musik und Geräusche hört es nicht; ob sie passen, beurteilt der Nutzer. Sage ihm das.
- Bestelle danach nur die durchgefallenen neu, wieder in einem Aufruf, samt denen, die an sie anschließen; ändere dabei den
  prompt an der Stelle, die misslungen ist. Füge den Film dann mit join aus den Pfaden der guten und den Namen der neuen
  Teile zusammen.
- Schlägt ein Video fehl, nennt error den Grund und die übrigen sind fertig. Ersetze ein fehlendes Video nicht durch eine
  selbst gebaute Animation oder ein anderes Modell, sondern sage es dem Nutzer.

## Verwenden

- In einem Projekt speichert Missum jedes Video selbst unter assets/videos/<name>-<zeit>.mp4 (H.264 mit AAC-Ton, läuft in
  allen Browsern). Verwende genau den Pfad aus projectFile, rate ihn nicht vorher, kopiere nichts und überschreibe nichts.
- Gib name immer an: kurz, sprechend, ohne Endung (hafen-morgen).
- In einer Webseite: <video src="assets/videos/…" controls playsinline preload="metadata"> mit width und height aus dem
  Ergebnis. Ein Hintergrundvideo braucht autoplay muted loop playsinline, denn mit Ton startet es nicht von selbst; bestelle
  es mit sound=false.
- Ein Subagent mit vollem Zugriff bestellt seine Videos selbst. Nenne ihm im Auftrag Motive, Stil, Dauer, Format und Namen.
- Nenne dem Nutzer am Ende Datei, Dauer und Größe.
