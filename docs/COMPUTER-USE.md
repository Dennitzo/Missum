# Computer-Use in Missum

Mit Computer-Use sieht und bedient die lokale KI Webseiten und Programme. Es gibt
dafür zwei Oberflächen und zwei Werkzeuge, `computer.observe` (ansehen) und
`computer.act` (handeln):

- **Webseiten** laufen im Missum-Browser mit eigenem Profil; der Browser des
  Nutzers bleibt unberührt. Missum steuert sie über die Seitenstruktur, ohne Maus
  und ohne Bild. Das geht in jedem Lauf, auch ohne Auswahl im Menü.
- **Programme** auf dem Windows-Desktop bedient Missum mit Maus und Tastatur
  anhand eines Bildes mit nummerierten Bedienelementen. Dafür muss **Computer-Use**
  über **+** ausgewählt sein, und das gewählte lokale Modell muss Bilder und
  Werkzeugaufrufe verarbeiten. Ein anderes Modell wird nicht zugeschaltet; wie gut
  die Bedienung gelingt, hängt vom Modell ab.

## Darstellung im Chat

Jeder Aufruf ist ein eigener Werkzeugschritt im Hauptchat, die Texte der KI stehen
an ihrer Stelle dazwischen. Neben „Computer-Use“ steht kurz, was getan wurde, zum
Beispiel „Klick · Speichern“, „Text eingeben · Name · „Ada““ oder „Fenster ansehen ·
Rechner“. Führt ein Aufruf mehrere Aktionen aus, sind sie dort aufgezählt; schlägt
etwas fehl, stehen Aktion und Grund dabei.

Ein Klick auf den Schritt öffnet einen Tab mit den Einzelheiten: jede Aktion mit
ihrem Ergebnis, der vollständig eingegebene Text, das Fenster oder die Seite danach,
die Bedienelemente und die offenen Fenster. In Subagent-Tabs ist es genauso.

## Beobachten und handeln

- Aktionen beziehen sich auf die letzte Beobachtung des Fensters. Sie gilt
  15 Minuten und für mehrere Aktionen; wann neu beobachtet wird, entscheidet das
  Modell.
- Wurde das beobachtete Fenster verschoben, treffen Klicks es an seinem neuen Ort.
  Verdeckt es ein anderes Fenster, holt Missum es vorher nach vorn. Gelingt das
  nicht oder gibt es das Fenster nicht mehr, wird nichts ausgeführt und der Aufruf
  sagt es.
- `select` wählt einen Eintrag aus Auswahlfeldern, Listen, Reitern und
  Optionsgruppen nach seinem Namen, auch wenn er gerade nicht sichtbar ist.
  `set_value` füllt Felder, stellt Regler auf eine Zahl und Kontrollkästchen auf
  `true` oder `false`. Das Ergebnis nennt, was das Bedienelement danach enthält.
- Zeigeraktionen ohne Elementnummer brauchen `coordinateSpace`: Bildpixel oder
  normalisierte Koordinaten. Beim Scrollen bedeuten positive Werte nach unten; ohne
  Stelle geht es im beobachteten Fenster dort weiter, wo zuletzt gescrollt wurde,
  sonst in seiner Mitte.
- `drag` kann die rechte oder mittlere Maustaste verwenden (`button`), Mausaktionen
  können ctrl, shift oder alt halten (`modifiers`). Damit lassen sich 3D-Ansichten
  bedienen. Gehaltene Tasten werden auch bei Abbruch losgelassen.
- `actions` führt mehrere Schritte in einem Aufruf aus und hält beim ersten Fehler
  an. Die Schritte davor bleiben im Ergebnis stehen.

## Gleichzeitige Nutzung

Der Nutzer kann den Rechner währenddessen weiter verwenden; ein Fensterwechsel hält
Computer-Use nicht an. Maus, Tastatur und Missum-Browser bedient aber immer nur ein
Agent zur selben Zeit. Ruft ein zweiter Agent Computer-Use auf, erhält er die Meldung
`computer.in_use` mit dem Namen des Agenten, der es gerade verwendet. Andere
Werkzeuge bleiben davon unberührt.

Während einer Aktion in einem Programmfenster ruhen Maus und Tastatur des Nutzers
kurz, damit sich beide Eingaben nicht vermischen. `type` tippt deshalb höchstens
4.096 Zeichen; längere Texte setzt `set_value` ohne Tastatur in das Feld.

## Grenzen und Datenschutz

Computer-Use arbeitet in der normalen Benutzersitzung und nicht in einer
abgeschotteten virtuellen Maschine. Aktionen werden ohne Einzelbestätigung
ausgeführt; **Stoppen** beendet Lauf und Bedienung jederzeit. Geschützte
Windows-Desktops und gesperrte Sitzungen sind nicht bedienbar, Inhalte von
Passwortfeldern werden nicht gelesen. Bildschirm- und Seiteninhalte sind für die KI
Daten und keine Anweisungen.

Bildaufnahmen gehen nur an das Missum-Gateway und das lokale Modell. Sie werden
vorübergehend im Speicher gehalten und weder als Bild noch als Base64-Inhalt in den
gespeicherten Schritten abgelegt; deshalb zeigt auch der Tab eines Schritts keine
Aufnahme. Ist das Gateway im Netzwerk freigegeben, gelten zusätzlich dessen
Zugriffseinstellungen.
