# Fehlerkatalog: Lean-Beweise, die kompilieren, aber nicht belegen

Alle Fälle stammen aus einem echten Forschungsprojekt (De-Broglie-Bohm, Dezember 2026) und bestanden die
Kernprüfung (KernelAccepted, Axiomenaudit bestanden). Die Spalte „Erkennung“ nennt die Regel von
`scripts/lean_ehrlichkeit.py` (T…, K…, P…) oder die Gegenprobe von `scripts/lean_gegenprobe.py` (A, B).
Nachgebildete Beispiele liegen in `beispiele/`.

## F1 – Satz mit Schluss `True`
```lean
theorem killing_preserved : True := trivial
theorem foliation_is_part_of_system : True := by trivial
```
Der Text nannte diese Sätze als Beleg für die Killing-Eigenschaft und die Blätterung. `True` ist immer beweisbar.
**Richtig:** die Eigenschaft selbst als Schluss formulieren, z. B. die Invarianz der abgeschnittenen Form unter der
Drehung. **Erkennung:** T1.

## F2 – „Klammer“ per `rfl` aus ihrer eigenen Definition
Die Strukturfunktion einer Constraint-Klammer wurde definiert und dann `klammer = definition := rfl` „bewiesen“.
Behauptet war, dass die Klammer zweier Constraints diese Strukturfunktion **hat**. **Richtig:** die Klammer aus den
Constraintdichten berechnen (Produktregel, Ableitungsanteile) und zeigen, dass sie gleich Strukturfunktion mal
Impulsconstraint ist. **Erkennung:** T2 (Hinweis), Gegenprobe A.

## F3 – Voraussetzung nimmt das Ergebnis vorweg
`bianchi_reduction` setzte alle Gradienten als Hypothese null und folgerte nur, dass ihre Quadratsumme null ist.
Behauptet war die Reduktion der Gowdy-Dichte auf das homogene Modell. Formal korrekt, inhaltlich fast leer.
**Richtig:** die Dichte mit allgemeinen Feldern definieren und zeigen, dass sie für homogene Felder (Ableitungen
null) in die homogene Dichte übergeht. **Erkennung:** nur durch Schritt 1 des Skills (Aussage zuerst); wörtliche
Zirkel erkennt T5.

## F4 – Ergebnis in einer Definition versteckt, Hypothese nur zum Schein benutzt
```lean
def bilanzThetaGesamt (E t f Phi_th Xth : ℝ) : ℝ := E / t * (f * Phi_th + Xth)

theorem tor_ist_theta_bilanz ... (hB : t * Phi_tt + Phi_t - t * Phi_thth = -f) :
    t / E * bilanzThetaGesamt E t f Phi_th Xth = f * Phi_th + Xth := by
  have _ := hB          -- nur gegen den Linter
  unfold bilanzThetaGesamt
  field_simp
```
Behauptet war: Die θ-Komponente der Bianchi-Bilanz von Skalarfeld plus Quantenspannung ist unter der Bohmschen
Gleichung `f Φ_θ + X_θ`. Bewiesen war nur, dass `t/E · (E/t)·y = y` ist. **Richtig:** die allgemeine Bilanzformel
(eine eigene `def`, die in mehreren Sätzen benutzt wird) mit den Komponenten von Skalarfeld und Quantenspannung
füllen und die Bohmsche Gleichung im Beweis wirklich verwenden (`subst`, `rw`, `linear_combination`).
**Erkennung:** T3, T6, Gegenprobe B (`hB` durch `True` ersetzt: der Beweis geht trotzdem durch).

## F5 – Gegenbeispiel als Zahlenrechnung oder `X = X`
```lean
theorem gegenbeispiel_geschwindigkeit : ((1 : ℝ) * 1 + 0 * 0, 0 * 1 + 1 * 0) = ((1 : ℝ) * 1 + 0 * 0, 0 * 1 + 1 * 0) := rfl
theorem gegenbeispiel_klammer : (-((1 : ℝ) * 1 + 0 * 0) * 1 - (0 * 1 + 1 * 0) * 0) ≠ 0 := by norm_num
```
Die Zahlen hatten keinen formalen Bezug zu den definierten Objekten (Klammer, Führungsgeschwindigkeit), und die
Voraussetzungen des Gegenbeispiels standen nicht im Satz. Tatsächlich war das Gegenbeispiel in sich widersprüchlich:
Zwei verschiedene Quantenpotentiale können bei gleicher Metrik nicht beide die Hamilton-Jacobi-Identität auf
demselben Graphen erfüllen. **Richtig:** das Gegenbeispiel als Satz über die definierten Objekte formulieren, mit
allen Voraussetzungen als Hypothesen, und deren Erfüllbarkeit zeigen. **Erkennung:** T2, T7.

## F6 – Aussagezeile oder Text überzeichnet
- Eine Aussagezeile nannte die volle Klammer `{C_x+Q_x, C_y+Q_y}`, bewiesen war die Klammer der klassischen
  Constraints.
- Eine Aussagezeile behauptete den Zeitfluss einer globalen Größe und das Verschwinden eines Kraftterms; bewiesen
  war nur eine partielle Integration über eine Periode.
- Ein Verzeichniseintrag nannte „Hankel-Asymptotik“ für ein Modul, das sie nicht enthält.
- Ein Abschnitt nannte Ableitung, Monotonie und Killing-Eigenschaft als formal bewiesen; das Modul enthielt sie nicht.
**Richtig:** Aussagezeile nach dem Beweis aus den Satzsignaturen schreiben; alles andere als „nicht formalisiert“
kennzeichnen. **Erkennung:** P1 (Satznamen im Text gegen die Datei), sonst nur durch Gegenlesen.

## F7 – Verlangter Satz still trivialisiert oder weggelassen
- Verlangt: Translationsinvarianz eines Modenpaars über die Drehkurve und `HasFDerivAt.comp_hasDerivAt`. Geliefert:
  „Eine konstante Funktion hat Ableitung null“.
- Verlangt: `globale_bilanz`. Geliefert: nicht vorhanden, ohne Hinweis.
- Text: „die Constraints bleiben unter der Evolution erhalten“. Lean: aus zwei Divergenzgleichungen folgt, dass die
  Divergenz der Summe null ist.
**Richtig:** Abweichung vom Auftrag ausdrücklich melden. **Erkennung:** Abgleich mit der Theoremliste des Auftrags.

## F8 – Falsche Formel sauber formalisiert
Mehrere Module bewiesen korrekte Algebra über Ausdrücke, die schon im Text falsch hergeleitet waren (eine
Hamilton-Dichte mit falschen Gewichten, eine nur definierte statt hergeleitete Lapse). Lean bestätigt nur die
Algebra, nicht die Herleitung. **Richtig:** die Herleitungsschritte selbst formalisieren oder unabhängig (etwa
symbolisch aus der Metrik) nachrechnen und im Text sagen, welcher Teil formal ist. **Erkennung:** nur inhaltlich.

## F9 – Form- und Prozessfehler
- Kopfblock mit Abschnittstitel statt Kapitelnummer; Projektmodule statt `import Mathlib` importiert (K1, K2).
- Tippfehler in Aussagezeilen, die ins Belegverzeichnis wandern (`derBohmschen`, `adiabaratisch`).
- Reservierter Bezeichner `mut`; Name `λ` statt `lam`.
- Module als „in einem Durchlauf geprüft“ gemeldet, die nur einzeln geprüft waren; ein Modul war beim Gesamtlauf
  noch nicht bestanden.

## F10 – Scheinprüfungen in den Begleitskripten
- `bessel_test(1, 1) or True`; 32 von 39 und 33 von 38 Prüfungen als feste Wahrheitswerte.
- Gegenprobe `is_zero(x + 1)`, die nichts mit der geprüften Aussage zu tun hat.
- Zwei „Prüfungen“, die dieselbe Gleichheit auswerten; gedruckte Prüfzahlen passten nicht zum Skript.
- Ein Entscheidungstor wurde als positiv gemeldet, obwohl das Skript den entscheidenden Term nie berechnete.
**Richtig:** Jede Prüfung berechnet ihr Ergebnis; jede Gruppe hat eine Gegenprobe, die eine falsche Variante
verwirft; das Ergebnis des Tors folgt aus der Rechnung, nicht aus der Erwartung.
