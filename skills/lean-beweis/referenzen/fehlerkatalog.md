# Fehlerkatalog: Lean-Beweise, die kompilieren, aber nicht belegen

Alle Fälle stammen aus einem echten Forschungsprojekt (De-Broglie-Bohm, Dezember 2026) und bestanden die
Kernprüfung (KernelAccepted, Axiomenaudit bestanden). Die Spalte „Erkennung“ nennt die Regel von
`scripts/lean_ehrlichkeit.py` (T…, K…, P…) oder die Gegenprobe (Widerspruch, Umstellung, Definition, Hypothese).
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
Impulsconstraint ist. **Erkennung:** T2 (Hinweis), Gegenprobe Definition.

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
**Erkennung:** T3, T6, Gegenprobe Hypothese (der Beweis geht auch ohne `hB`).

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

## F11 – Abgeleitete Größe als freie Variable (Jet-Falle)
```lean
theorem anomalie_null_lokal (f fp g gp qp qpp p t hh F : ℝ) (ht : t ≠ 0) :
    (-t * (fp * qp + f * qpp) - hh ^ 2 / t * f * F) * (g * p / t)
        - (f * p / t) * (-t * (gp * qp + g * qpp) - hh ^ 2 / t * g * F)
      = p * qp * (f * gp - fp * g) := by field_simp; ring
```
Behauptet war: Die Algebra der lokalisierten Hamiltondichten schließt ohne Anomalie. `F` stand für `F = A q` mit
einem nichtlokalen Fourier-Multiplikator `A`; im Satz ist `F` eine freie reelle Zahl, und die eingesetzte
Funktionalableitung `-(ħ²/t) f F` war falsch (richtig: `-(ħ²/t) A(f F)`). Der Satz ist als Polynomidentität wahr,
formalisiert aber die falsche Rechnung; die wirkliche Anomalie `-(ħ²/t²)∮ p (g[A,f] − f[A,g]) F` ist nicht null.
Die Gegenproben finden hier nichts. **Richtig:** den Operator im kleinsten endlichen Modell
ausdrücklich machen (hier zwei Moden, `A = diag(a1, a2)`, Multiplikation als symmetrische Matrix) und die
eingesetzte Ableitung selbst beweisen (exakte quadratische Entwicklung `Q(q+s) = Q(q) + grad·s + Q(s)`), siehe
`beispiele/OK_berichtigt_EinzeitLokalisierung.lean`. **Erkennung:** nur durch die Variablen-Legende (Schritt 1 des
Skills); statisch der Hinweis T8.

## F12 – Existenzsatz mit frei wählbaren Zeugen
```lean
theorem mischterm_kann_nicht_null_sein :
    ∃ (f g p F t hh : ℝ), hh ≠ 0 ∧ t ≠ 0 ∧ f ≠ 0 ∧ g ≠ 0 ∧ p ≠ 0 ∧ F ≠ 0
      ∧ hh ^ 2 / t ^ 2 * f * g * p * F ≠ 0 := by
  refine ⟨1, 1, 1, 1, 1, 1, by norm_num, …⟩
```
Im Text als „formal gesicherte Existenzaussage“ für das Nichtverschwinden eines Terms genannt. Der Satz sagt nur:
Ein Produkt von Einsen ist nicht null. Alle Größen sind existenzquantifiziert, keine ist an ein definiertes Objekt
gebunden (verwandt mit F5). **Richtig:** „nicht identisch null“ als Wert eines definierten Objekts beweisen
(`anomalie 1 1 1 2 … = -2` mit `unfold` und `norm_num`) oder als geschlossene Formel mit sichtbarem Faktor
(`… = -(h²/t²) * g12 * (a2 - a1) * …`). Als Erfüllbarkeits- oder Gegenbeispiel ist ein solcher Satz richtig.
**Erkennung:** T9 (Hinweis).

## F13 – Formal belegtes Ergebnis widerspricht einem früheren Ergebnis desselben Projekts
Das neue Modul „bewies“ das Schließen der Algebra; ein früherer Abschnitt derselben Publikation (mit eigenem
Modul und Skript) hatte für dieselbe Quantenpotentialdichte bereits eine von null verschiedene Anomalie. Der
Widerspruch wurde nicht bemerkt. **Richtig:** vor einem Satz mit dem Ergebnis „verschwindet“, „schließt“ oder „ist
null“ im Projekt nach derselben Größe suchen; bei Widerspruch ist einer der beiden Sätze falsch formalisiert, und
das wird vor dem Weiterarbeiten geklärt. **Erkennung:** nur inhaltlich (Suche im Projekt).

## F14 – Vorgegebene Hilfestellung überstimmt, ohne unabhängig nachzurechnen
Der Auftrag gab die erwartete Formel (Anomalie ungleich null) als Hinweis vor. Das Ergebnis war das Gegenteil,
vermerkt als „Abweichung gegenüber der Hilfestellung, dokumentiert“, und wurde so formalisiert. Die eigene Rechnung
benutzte auf beiden Seiten dieselbe (falsche) Annahme. **Richtig:** Weicht das Ergebnis von einer Vorgabe ab, ist
eine zweite, von der ersten unabhängige Rechnung Pflicht (hier: Poisson-Klammer direkt in Modenkoordinaten, ohne
Formel für die Funktionalableitung). Erst wenn beide übereinstimmen, wird die Abweichung gemeldet – als offener
Befund, nicht als Ergebnis. **Erkennung:** nur inhaltlich.

## F15 – Scheinprüfungen im Begleitskript, zweite Generation
Alle mit `all_pass`:
- Die Prüfung setzt die angenommene Formel auf beiden Seiten ein (Klammer aus der angenommenen Funktionalableitung
  gegen dieselbe Klammer).
- Eine Dichte wurde nie mit ihrer Definition `|ψ|²` verglichen; geprüft war nur die Kontinuitätsgleichung, die jede
  Dichte der Form `s^(-1/2) g((x-kτ)/√s)` erfüllt. Der Exponent war um den Faktor 2 falsch.
- „Relaxation“ an einem Ensemble gemessen, das aus der Gleichgewichtsdichte gezogen war: Der Effekt ist dann exakt
  null, gemeldet wurde Stichprobenrauschen (0,0095 → 0,0075) als Ergebnis. Die im selben Skript sichtbare
  Gitterabhängigkeit (0,037 gegen 0,0075) wurde als „Konvergenz“ mit Schranke 0,05 durchgewinkt.
- Eine Gegenprobe verlangt exakte Gleichheit zweier Gleitkommazahlen und „erkennt“ nur die Rundung.
**Richtig:** (i) Jede abgeleitete Größe einmal direkt aus ihrer Definition berechnen. (ii) Zu jedem numerischen
Effekt eine Nullkontrolle, in der der Effekt exakt null sein muss; der gemeldete Effekt liegt deutlich über deren
Rest. (iii) Toleranzen sind klein gegen den Effekt, nicht größer als er. (iv) Gegenproben prüfen eine inhaltlich
falsche Variante, keine Rundung.

## F16 – Text und Bericht passen nicht zur eigenen Rechnung
- Richtungsaussagen falsch herum („die lokale Schwelle ist kleiner als die globale“, „das schwerere Paket zerfließt
  schneller“), obwohl das eigene Zahlenbeispiel das Gegenteil zeigte (0,2078 > 0,19245).
- Ein numerischer, gitterabhängiger Einzelbefund als Punkt eines Satzes; Tabellenspalte „allgemein bewiesen“ für
  Aussagen über zwei Terme.
- Triviale Sätze als „Hauptsätze“ geführt (`Im(i·z) = Re z`; Vorzeichen eines Produkts mit positivem Faktor).
- Sinnloser Tabelleneintrag (`s = 2H`: Exponent gleich Rate).
- Modulzahl im Verzeichnis um eins erhöht statt gezählt (tatsächlich acht neue Module); neue Module fehlten im
  Belegverzeichnis.
- Prozessreste im Haupttext („Berichtigung: Die erste Fassung des Skripts …“, „das alte Beispiel war falsch“).
**Richtig:** jede „größer/kleiner/schneller“-Aussage gegen ein Zahlenbeispiel halten; Sätze enthalten nur
Hergeleitetes; Zählungen werden gezählt (Dateiliste), nicht fortgeschrieben; Prozessgeschichte gehört ins Journal.
**Erkennung:** nur durch Gegenlesen.
