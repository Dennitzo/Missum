# Gegenproben: Sagt der bewiesene Satz etwas?

Lean prüft, ob der Beweis zur Aussage passt, nicht ob die Aussage etwas sagt. Die Gegenproben prüfen das zweite. Missum
führt sie bei jeder Prüfung über `path` für alle Sätze der Datei mit aus; das Ergebnis steht unter „Gegenproben“.
Für einen Satz, der noch nicht bewiesen ist, gibt es keine.

| Probe | Was sie versucht | Befund heißt |
|---|---|---|
| Widerspruch | aus den Voraussetzungen allein `False` beweisen | die Voraussetzungen gelten nie zugleich; der Satz sagt nichts |
| Umstellung | den Schluss aus einer einzigen Voraussetzung ablesen | der Satz formt nur um; als Hilfssatz in Ordnung |
| Definition | den Schluss mit `rfl` beweisen | der Satz wiederholt eine eigene Definition |
| Hypothese | denselben Beweis ohne die Voraussetzung führen | die Voraussetzung trägt nichts |

„Voraussetzungen nachweislich erfüllbar“ heißt: Lean hat Zahlen gefunden, für die alle Voraussetzungen gelten.

## Ein Beispiel aus der Praxis

`tor_ist_theta_bilanz` (F4 im Fehlerkatalog) hat die Hypothesen `ht : t ≠ 0`, `hE : E ≠ 0` und die Bohmsche Gleichung
`hB`. Die Gegenprobe meldet: **Hypothese hB nicht gebraucht.** Der Satz sagt also nichts über die Bohmsche Gleichung,
obwohl die Aussagezeile das behauptet. In der berichtigten Fassung geht `hB` über `subst` in den Beweis ein und wird
gebraucht.

## Was du mit einem Befund machst

- **Widerspruch:** Voraussetzungen berichtigen. Danach ein Zahlenbeispiel als Satz `voraussetzungen_erfuellbar`
  aufnehmen.
- **Umstellung, Definition:** Den Satz als Hilfssatz führen oder das eigentliche Ergebnis aus einer unabhängigen
  Formel herleiten.
- **Hypothese:** streichen oder im Bericht sagen, warum sie dasteht. Nicht mit `have _ := h` verstecken.
- Ein Befund kann beabsichtigt sein (etwa ein Hilfssatz, der nur umstellt). Dann sage es im Bericht.

## Grenzen

- „Ohne Befund“ heißt nicht „richtig“. Eine wahre Rechnung über die falsche Größe (F8, F11) fällt nicht auf.
- Ein Widerspruch, den die eingebauten Taktiken nicht finden, bleibt unbemerkt. Das Zahlenbeispiel schließt diese Lücke.
- „Nicht geprüft“ heißt: Zeitlimit, oder die Probe ließ sich für diesen Satz nicht bilden.
- Existenzsätze: Prüfe selbst, ob die Zeugen an ein definiertes Objekt gebunden sind (F12).

## Ein bewiesener Satz mit einer falschen Variante

Bei einem wichtigen Satz hilft eine eigene Probe: Ändere den Schluss absichtlich (`+ 1`, anderes Vorzeichen) und prüfe
ihn mit demselben Beweis als Entwurf (`source`). Er muss scheitern.
