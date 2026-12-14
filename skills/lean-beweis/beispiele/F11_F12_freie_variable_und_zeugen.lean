/-
Beweis: Abgeleitete Groesse als freie Variable und Existenzsatz mit freien Zeugen (Testbeispiel nach den Befunden F11 und F12)
Kapitel: 24
Baut auf: keine
Aussage: Testbeispiel: eine wahre Polynomidentitaet, in der F fuer das Bild eines nichtlokalen Operators stehen sollte und doch eine beliebige reelle Zahl ist, und ein Existenzsatz, dessen Zeugen sechs Einsen sind; beides kompiliert, keines belegt eine Aussage ueber die Algebra der lokalisierten Dichten.
-/

import Mathlib

namespace BeispielF11

-- F11: F stand fuer A q mit einem nichtlokalen Multiplikator A. Im Satz ist F frei, und die eingesetzte
-- Funktionalableitung -(hh^2/t) f F ist falsch (richtig waere -(hh^2/t) A (f F)).
theorem anomalie_null_lokal (f fp g gp qp qpp p t hh F : ℝ) (ht : t ≠ 0) :
    (-t * (fp * qp + f * qpp) - hh ^ 2 / t * f * F) * (g * p / t)
        - (f * p / t) * (-t * (gp * qp + g * qpp) - hh ^ 2 / t * g * F)
      = p * qp * (f * gp - fp * g) := by
  field_simp
  ring

-- F12: alle Groessen sind existenzquantifiziert, keine ist an ein definiertes Objekt gebunden.
theorem mischterm_kann_nicht_null_sein :
    ∃ (f g p F t hh : ℝ), hh ≠ 0 ∧ t ≠ 0 ∧ f ≠ 0 ∧ g ≠ 0 ∧ p ≠ 0 ∧ F ≠ 0
      ∧ hh ^ 2 / t ^ 2 * f * g * p * F ≠ 0 := by
  refine ⟨1, 1, 1, 1, 1, 1, by norm_num, by norm_num, by norm_num, by norm_num, by norm_num, by norm_num, by norm_num⟩

end BeispielF11
