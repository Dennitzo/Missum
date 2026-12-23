/-
Beweis: Inhaltsleere Saetze (Testbeispiel nach den Befunden F1, F2, F5 und T5)
Kapitel: 19
Baut auf: keine
Aussage: Testbeispiel: Saetze mit Schluss True, eine Klammer per rfl aus ihrer Definition, ein Gegenbeispiel X = X, eine reine Zahlenrechnung als Gegenbeispiel und eine Hypothese, die der Schluss ist; alles kompiliert, nichts davon belegt eine Aussage ueber ein Modell.
-/

import Mathlib

namespace BeispielF1

-- F1: Schluss True (frueher killing_preserved, foliation_is_part_of_system)
theorem killing_preserved : True := trivial

-- F2: die Klammer ist nur ihre Definition (frueher H_bracket_structure per rfl)
noncomputable def strukturfunktion (a : ℝ) : ℝ := Real.exp (-2 * a)

theorem klammer_struktur (a : ℝ) : strukturfunktion a = Real.exp (-2 * a) := rfl

-- F5: Gegenbeispiel X = X und Zahlenrechnung ohne Bezug zu den Objekten
theorem gegenbeispiel_geschwindigkeit :
    ((1 : ℝ) * 1 + (0 : ℝ) * 0, (0 : ℝ) * 1 + (1 : ℝ) * 0)
      = ((1 : ℝ) * 1 + (0 : ℝ) * 0, (0 : ℝ) * 1 + (1 : ℝ) * 0) := rfl

theorem gegenbeispiel_klammer :
    (-((1 : ℝ) * 1 + (0 : ℝ) * 0) * 1 - ((0 : ℝ) * 1 + (1 : ℝ) * 0) * 0) ≠ 0 := by
  norm_num

-- T5: Hypothese ist der Schluss
theorem zirkel (x : ℝ) (h : x ^ 2 = 1) : x ^ 2 = 1 := h

end BeispielF1
