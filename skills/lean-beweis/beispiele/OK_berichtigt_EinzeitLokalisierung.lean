/-
Beweis: Anomalie der lokalisierten Hamiltondichten mit nichtlokalem Quantenanteil,
Zwei-Moden-Modell
Kapitel: 24
Baut auf: keine
Aussage: Im Raum zweier Moden sei A = diag(a1, a2) der Breitenmultiplikator und die
Multiplikation mit einer Verschmierungsfunktion durch eine symmetrische Matrix
M = ((m11, m12), (m12, m22)) dargestellt. Der Quantenanteil
-(h^2/(2t)) (A q)^T M (A q) ist quadratisch in q mit Gradient -(h^2/t) A M A q, der
kinetische Anteil p^T M p/(2t) quadratisch in p mit Gradient M p/t. Die aus beiden
Gradienten gebildete Klammer zweier lokalisierter Dichten ist die Anomalie. Sie ist
fuer f = g = 1 null, fuer f = 1 gleich -(h^2/t^2) g12 (a2 - a1)(a2 p1 q2 - a1 p2 q1),
fuer gleiche Breiten gleich (h a/t)^2 mal dem Kommutator der beiden Matrizen mal
(p1 q2 - p2 q1), und fuer geeignete Werte von null verschieden.
Nicht formalisiert sind die Integration ueber den Kreis, die Darstellung der
Multiplikation durch M und der klassische Anteil bei endlicher Modenzahl
(work/phase53_lokale_algebra.py).
-/

import Mathlib

noncomputable section

namespace EinzeitLokalisierung

/-- **Klammerdichte der klassischen Variationen.** Mit `dH[f]/dq = -t (f q')'` und
`dH[f]/dp = f p / t` ist die Klammerdichte gleich `p q'(f g' - f' g)`, wo
`(f q')' = f' q' + f q''` gesetzt ist. -/
theorem klammer_dichte_jet (f fp g gp qp qpp p t : ℝ) (ht : t ≠ 0) :
    (-t * (fp * qp + f * qpp)) * (g * p / t)
        - (f * p / t) * (-t * (gp * qp + g * qpp))
      = p * qp * (f * gp - fp * g) := by
  field_simp
  ring

/-- Quantenanteil der lokalisierten Dichte im Zwei-Moden-Modell. -/
def quantenanteil (h t a1 a2 m11 m12 m22 q1 q2 : ℝ) : ℝ :=
  -(h ^ 2 / (2 * t)) * (m11 * (a1 * q1) ^ 2 + 2 * m12 * (a1 * q1) * (a2 * q2)
    + m22 * (a2 * q2) ^ 2)

/-- Erste Komponente des Gradienten des Quantenanteils: `-(h^2/t) (A M A q)_1`. -/
def qgrad1 (h t a1 a2 m11 m12 _m22 q1 q2 : ℝ) : ℝ :=
  -(h ^ 2 / t) * a1 * (m11 * (a1 * q1) + m12 * (a2 * q2))

/-- Zweite Komponente des Gradienten des Quantenanteils: `-(h^2/t) (A M A q)_2`. -/
def qgrad2 (h t a1 a2 _m11 m12 m22 q1 q2 : ℝ) : ℝ :=
  -(h ^ 2 / t) * a2 * (m12 * (a1 * q1) + m22 * (a2 * q2))

/-- **Der Gradient des Quantenanteils ist nichtlokal.** Die exakte quadratische
Entwicklung `Q(q+s) = Q(q) + grad Q(q) . s + Q(s)` mit dem Gradienten
`-(h^2/t) A M A q`: der Breitenmultiplikator steht auch AUSSEN vor der
Multiplikationsmatrix. -/
theorem quantenanteil_entwicklung (h t a1 a2 m11 m12 m22 q1 q2 s1 s2 : ℝ) (ht : t ≠ 0) :
    quantenanteil h t a1 a2 m11 m12 m22 (q1 + s1) (q2 + s2)
      = quantenanteil h t a1 a2 m11 m12 m22 q1 q2
        + (qgrad1 h t a1 a2 m11 m12 m22 q1 q2 * s1
          + qgrad2 h t a1 a2 m11 m12 m22 q1 q2 * s2)
        + quantenanteil h t a1 a2 m11 m12 m22 s1 s2 := by
  unfold quantenanteil qgrad1 qgrad2
  field_simp
  ring

/-- **Anomalie im Zwei-Moden-Modell.** Die Klammer aus dem Quantenanteil der einen und
dem kinetischen Anteil der anderen Dichte, antisymmetrisiert; die Gradienten des
kinetischen Anteils sind `M p / t`. -/
def anomalie (h t a1 a2 f11 f12 f22 g11 g12 g22 q1 q2 p1 p2 : ℝ) : ℝ :=
  qgrad1 h t a1 a2 f11 f12 f22 q1 q2 * ((g11 * p1 + g12 * p2) / t)
    + qgrad2 h t a1 a2 f11 f12 f22 q1 q2 * ((g12 * p1 + g22 * p2) / t)
    - ((f11 * p1 + f12 * p2) / t) * qgrad1 h t a1 a2 g11 g12 g22 q1 q2
    - ((f12 * p1 + f22 * p2) / t) * qgrad2 h t a1 a2 g11 g12 g22 q1 q2

/-- **Globaler Erzeuger.** Für `f = g = 1` verschwindet die Anomalie für beliebige
Breiten. -/
theorem anomalie_null_global (h t a1 a2 q1 q2 p1 p2 : ℝ) :
    anomalie h t a1 a2 1 0 1 1 0 1 q1 q2 p1 p2 = 0 := by
  unfold anomalie qgrad1 qgrad2
  ring

/-- **Anomalie für `f = 1`.** Sie ist proportional zur Breitendifferenz `a2 - a1` und
zum Nebendiagonalelement der zweiten Verschmierung. -/
theorem anomalie_f_eins (h t a1 a2 g11 g12 g22 q1 q2 p1 p2 : ℝ) (ht : t ≠ 0) :
    anomalie h t a1 a2 1 0 1 g11 g12 g22 q1 q2 p1 p2
      = -(h ^ 2 / t ^ 2) * g12 * (a2 - a1) * (a2 * p1 * q2 - a1 * p2 * q1) := by
  unfold anomalie qgrad1 qgrad2
  field_simp
  ring

/-- **Gleiche Breiten.** Für `a1 = a2 = a` bleibt der Kommutator der beiden
Multiplikationsmatrizen; er ist der Projektionsrest. -/
theorem anomalie_gleiche_breiten (h t a f11 f12 f22 g11 g12 g22 q1 q2 p1 p2 : ℝ)
    (ht : t ≠ 0) :
    anomalie h t a a f11 f12 f22 g11 g12 g22 q1 q2 p1 p2
      = (h * a / t) ^ 2 * (g12 * (f11 - f22) - f12 * (g11 - g22)) * (p1 * q2 - p2 * q1) := by
  unfold anomalie qgrad1 qgrad2
  field_simp
  ring

/-- **Die Anomalie ist nicht identisch null.** Für `f = 1`, eine Verschmierung mit
Nebendiagonalelement und ungleiche Breiten `a1 = 1`, `a2 = 2` ist sie gleich `-2`. -/
theorem anomalie_nicht_null :
    anomalie 1 1 1 2 1 0 1 0 1 0 0 1 1 0 = -2 := by
  unfold anomalie qgrad1 qgrad2
  norm_num

end EinzeitLokalisierung
