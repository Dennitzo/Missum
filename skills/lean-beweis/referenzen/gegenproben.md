# Gegenproben für Lean-Sätze

Der Kernel prüft, ob der Beweis zur Aussage passt, nicht ob die Aussage etwas sagt. Gegenproben prüfen das zweite:
Eine absichtlich falsche Variante des Satzes muss scheitern. Besteht sie, ist der ursprüngliche Satz verdächtig.

## Die zwei Pflichtproben

**A – Schluss verschoben.** Die letzte Gleichung des Schlusses `lhs = rhs` wird zu `lhs = (rhs) + 1`, der Beweis
bleibt unverändert.
- gescheitert: gut.
- besteht: Die Voraussetzungen sind widersprüchlich (dann ist jeder Schluss beweisbar) oder der Schluss ist leer.
  Ein Erfüllbarkeitsbeispiel suchen; findet sich keines, sind die Voraussetzungen falsch gewählt.

**B – Hypothese entwertet.** Jede Hypothese `(h : P)` wird einzeln zu `(h : (P) ∨ True)`. Der Name bleibt, damit
ein bloß dekorativer Gebrauch wie `have _ := h` weiter kompiliert, und `P` bleibt im Typ, damit seine Variablen
benutzt bleiben. Mit `(h : True)` würde der Linter für unbenutzte Variablen die Variante abbrechen, sobald eine
Variable nur in `P` vorkommt – das wäre ein Scheitern aus dem falschen Grund (in Prüfumgebungen, die Warnungen als
Fehler werten, ist das der Normalfall).
- gescheitert: gut, `h` wird gebraucht.
- besteht: `h` trägt nichts. Entweder ist `h` überflüssig (streichen und das im Text sagen) oder der Satz zeigt nicht
  das Behauptete, weil das Ergebnis schon in einer Definition oder einer anderen Hypothese steckt.

Mehrere Namen in einer Gruppe, etwa `(h₁ h₂ : P)`, werden zusammen entwertet.

## Ein Beispiel aus der Praxis

Satz F4 aus dem Fehlerkatalog, `tor_ist_theta_bilanz`, mit den Hypothesen `ht : t ≠ 0`, `hE : E ≠ 0` und der
Bohmschen Gleichung `hB` (tatsächlich mit Lean 4.30 und Mathlib geprüft, Warnungen als Fehler):

| Variante | Ergebnis | Bedeutung |
|---|---|---|
| A | gescheitert | Voraussetzungen nicht widersprüchlich |
| B:ht | gescheitert | `t ≠ 0` wird für das Kürzen gebraucht |
| B:hE | gescheitert | `E ≠ 0` wird gebraucht |
| B:hB | **besteht** | die Bohmsche Gleichung trägt nichts – der Satz zeigt nicht, was die Aussagezeile behauptet |

Die berichtigte Fassung (die allgemeine Bilanzformel wird mit Skalarfeld und Quantenspannung gefüllt, `hB` geht über
`subst` in den Beweis ein) besteht alle Gegenproben: Jede Variante scheitert.

## Durchführung

**Mit Lean-Umgebung:**
```
python scripts/lean_gegenprobe.py DATEI.lean --satz NAME --pruefbefehl "lake env lean -DwarningAsError=true {datei}" --arbeitsordner PROJEKT --parallel 3
```
Das Skript prüft zuerst den unveränderten Satz (er muss bestehen), dann die Varianten, und schneidet die Datei hinter
dem Satz ab, damit spätere Sätze nicht stören.

**Nur mit einem Prüfwerkzeug (etwa `math.formalProof`):**
```
python scripts/lean_gegenprobe.py DATEI.lean --satz NAME --nur-erzeugen gegenproben/
```
Dann jede erzeugte Datei als Entwurf prüfen (in Missum über `source`). `…__ORIGINAL.lean` muss bestehen, alle anderen
müssen scheitern. Ohne Skript lassen sich die Varianten auch von Hand bilden: Satz kopieren, eine Änderung, prüfen.

## Grenzen von A und B, Gegenprobe C

A und B erkennen leere und zirkuläre Sätze. Sie erkennen nicht F11 (eine wahre Identität über die falsche Größe:
beide Varianten scheitern korrekt) und nicht F12, wenn die Varianten gar nicht gebildet werden („nicht gebildet,
weil der Schluss eine Äquivalenz/Existenz ist“ stand so in einem Bericht). Für Existenzsätze gilt deshalb
**Gegenprobe C:** dieselbe Aussage mit den Zeugen eines Falls, in dem die Behauptung falsch sein muss (im Beispiel
der Anomalie: gleiche Breiten und `f = 1`), muss scheitern. Lässt sich so ein Fall nicht angeben, weil die Zeugen an
kein definiertes Objekt gebunden sind, sagt der Satz nichts über das Modell.

## Grenzen

- Eine Variante kann aus einem anderen Grund scheitern (etwa ein Typfehler bei `+ 1` in einem nicht-numerischen
  Typ). Das ergibt keinen falschen Alarm, nur eine schwächere Probe.
- Gegenproben finden leere und zirkuläre Sätze, nicht falsche Formeln (F8). Ob die Formel stimmt, entscheidet die
  Herleitung.
- Für Schlüsse ohne Gleichung (`HasDerivAt …`, `Summable …`, `x < y`) entfällt A. Dort selbst eine passende falsche
  Variante bilden, etwa eine andere Ableitung oder die umgekehrte Ungleichung.
