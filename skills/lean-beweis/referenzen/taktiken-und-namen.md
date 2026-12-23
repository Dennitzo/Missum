# Rezepte und Mathlib-Namen

Ergänzung zu `SKILL.md`: Vorlagen für Analysis, Reihen, Matrizen und Logik sowie alte und neue Namen. Alle Lean-Blöcke
sind mit Lean 4.30.0 und Mathlib `c5ea0035` geprüft. Meldungen und ihre Behebung stehen in `SKILL.md`.

Übernimm eine Vorlage als Muster und passe sie in einem Entwurf an. Fehlt dir ein Name, suche ihn mit
`operation=search`; rate nicht.

## Gleichungen

**Mit Hypothesen: `linear_combination`.** Gesucht sind Faktoren, sodass links − rechts des Ziels gleich
c₁ · (a₁ − b₁) + c₂ · (a₂ − b₂) ist. Kommt eine Größe nur linear vor, ist der Faktor der Quotient ihrer Koeffizienten.
```lean
theorem kombination (E m v p : ℝ) (h1 : E = m * v ^ 2 / 2) (h2 : p = m * v) : 2 * E = p * v := by
  linear_combination 2 * h1 - v * h2

theorem einsetzen (a b : ℝ) (h : a = 2 * b) (hb : b ≠ 0) : a / b = 2 := by
  subst h
  field_simp

theorem wurzelImNenner (a X : ℝ) (ha : 0 < a) : (X / Real.sqrt a) ^ 2 = X ^ 2 / a := by
  rw [div_pow, Real.sq_sqrt ha.le]

theorem imaginaer (z : ℂ) : (Complex.I * z) ^ 2 = -z ^ 2 := by
  linear_combination z ^ 2 * Complex.I_sq

theorem konjugation (z : ℂ) (h : ℝ) :
    (starRingEnd ℂ) ((h : ℂ) ^ 2 * Complex.I * z) = -h ^ 2 * Complex.I * (starRingEnd ℂ) z := by
  simp only [map_mul, map_pow, Complex.conj_ofReal, Complex.conj_I]
  ring

theorem komplexeTeile (z : ℂ) (h1 : z.re = 0) (h2 : z.im = 1) : z = Complex.I := by
  apply Complex.ext
  · simp [h1]
  · simp [h2]

theorem exponenten (l x : ℝ) : Real.exp (-(l ^ 2 * x ^ 2)) = Real.exp (-x ^ 2) * Real.exp (x ^ 2 * (1 - l ^ 2)) := by
  rw [← Real.exp_add]
  congr 1
  ring
```

## Ungleichungen

```lean
theorem quadrate (a b : ℝ) : 2 * a * b ≤ a ^ 2 + b ^ 2 := by nlinarith [sq_nonneg (a - b)]

theorem bruch (a b c : ℝ) (hc : 0 < c) (h : a ≤ b * c) : a / c ≤ b := by
  rw [div_le_iff₀ hc]
  exact h

theorem betrag (x : ℝ) (h : |x| ≤ 1) : -1 ≤ x := (abs_le.mp h).1

theorem monotonie (a b : ℝ) (h1 : 0 ≤ a) (h2 : a ≤ b) : a ^ 2 ≤ b ^ 2 := by gcongr
```
Schafft `nlinarith` es nicht, gib ihm das Quadrat oder Produkt, das im Handbeweis vorkommt.

## Ableitungen

Baue `HasDerivAt` aus Bausteinen und passe die Form am Ende mit `convert … using 1` an. Bausteine für Funktionen der
Form `fun s => …` heißen `fun_add`, `fun_sub`, `fun_mul`, `fun_pow`, `fun_div`; dazu `const_mul`, `mul_const`, `exp`,
`log`, `sin`, `cos`, `sqrt`.
```lean
theorem exponentialfunktion (w t : ℝ) : HasDerivAt (fun s => Real.exp (w * s)) (w * Real.exp (w * t)) t := by
  have h := ((hasDerivAt_id' t).const_mul w).exp
  convert h using 1
  ring

theorem produktregel (f g : ℝ → ℝ) (f' g' t : ℝ) (hf : HasDerivAt f f' t) (hg : HasDerivAt g g' t) :
    HasDerivAt (fun s => f s * g s) (f' * g t + f t * g') t := hf.fun_mul hg

theorem ableitungswert (f g : ℝ → ℝ) (t : ℝ) (hf : HasDerivAt f 1 t) (hg : HasDerivAt g 1 t) :
    deriv (fun s => f s - g s) t = 0 := by
  rw [(hf.fun_sub hg).deriv]
  ring

theorem gleicheAbleitung (f g S : ℝ → ℝ) (hf : ∀ t, HasDerivAt f (S t) t) (hg : ∀ t, HasDerivAt g (S t) t) :
    ∃ c : ℝ, ∀ t, f t - g t = c := by
  have h : ∀ t, HasDerivAt (fun s => f s - g s) 0 t := by
    intro t
    simpa using (hf t).fun_sub (hg t)
  have hd : Differentiable ℝ (fun s => f s - g s) := fun t => (h t).differentiableAt
  exact ⟨f 0 - g 0, fun t => is_const_of_deriv_eq_zero hd (fun t => (h t).deriv) t 0⟩
```

## Integrale

`simp` kennt die Integrale von `x`, `x ^ n`, `sin`, `cos` und `exp`. Sonst Hauptsatz mit Stammfunktion:
```lean
theorem einfachesIntegral (a b : ℝ) : ∫ x in a..b, Real.cos x = Real.sin b - Real.sin a := by simp

theorem hauptsatz (f : ℝ → ℝ) (hf : ∀ x, HasDerivAt f (2 * x) x) (a b : ℝ) :
    ∫ x in a..b, 2 * x = f b - f a :=
  intervalIntegral.integral_eq_sub_of_hasDerivAt (fun x _ => hf x)
    ((by fun_prop : Continuous fun x : ℝ => 2 * x).intervalIntegrable a b)
```
Für eine Summe im Integranden brauchst du die Integrierbarkeit beider Teile (`intervalIntegral.integral_add`), für
einen Faktor `intervalIntegral.integral_const_mul`.

## Folgen und Reihen

```lean
theorem grenzwert (a : ℕ → ℝ) (L : ℝ) (h : Filter.Tendsto a Filter.atTop (nhds L)) :
    Filter.Tendsto (fun n => 2 * a n + 1) Filter.atTop (nhds (2 * L + 1)) := (h.const_mul 2).add_const 1

theorem einschliessung (a : ℕ → ℝ) (h0 : ∀ n, 0 ≤ a n) (h1 : ∀ n, a n ≤ 1 / ((n : ℝ) + 1)) :
    Filter.Tendsto a Filter.atTop (nhds 0) :=
  squeeze_zero h0 h1 tendsto_one_div_add_atTop_nhds_zero_nat

theorem geometrischeReihe (r : ℝ) (h0 : 0 ≤ r) (h1 : r < 1) : ∑' n : ℕ, r ^ n = (1 - r)⁻¹ :=
  tsum_geometric_of_lt_one h0 h1

theorem majorante (a : ℕ → ℝ) (h0 : ∀ n, 0 ≤ a n) (h1 : ∀ n, a n ≤ ((n : ℝ) ^ 2)⁻¹) : Summable a :=
  Summable.of_nonneg_of_le h0 h1 (Real.summable_nat_pow_inv.mpr (by norm_num))
```

## Endliche Summen und Matrizen

Kleine Summen ausschreiben (`Fin.sum_univ_two`, `Fin.sum_univ_three`), allgemeine mit `Finset.mul_sum`,
`Finset.sum_add_distrib`, `Finset.sum_comm` umformen.
```lean
theorem dreiModen (l r : Fin 3 → ℝ) (th : Fin 3 → ℝ) :
    ∑ j : Fin 3, l j * r j * Real.cos (th j - th j) = l 0 * r 0 + l 1 * r 1 + l 2 * r 2 := by
  simp only [Fin.sum_univ_three, sub_self, Real.cos_zero, mul_one]

theorem determinante (a b c d : ℝ) : (!![a, b; c, d] : Matrix (Fin 2) (Fin 2) ℝ).det = a * d - b * c :=
  Matrix.det_fin_two_of a b c d

theorem matrixprodukt (a b c d : ℝ) :
    (!![a, b; c, d] : Matrix (Fin 2) (Fin 2) ℝ) * !![1, 0; 0, 1] = !![a, b; c, d] := by
  ext i j
  fin_cases i <;> fin_cases j <;> simp [Matrix.mul_apply, Fin.sum_univ_two]

theorem matrixMalVektor (a b x y : ℝ) : Matrix.mulVec !![a, 0; 0, b] ![x, y] = ![a * x, b * y] := by
  ext i
  fin_cases i <;> simp [Matrix.mulVec, dotProduct, Fin.sum_univ_two]
```

## Logik, Mengen, Zahlen

```lean
theorem gegenbeispiel : ¬ ∀ x : ℝ, x ^ 2 = x := by
  intro h
  have h2 := h 2
  norm_num at h2

theorem fallunterscheidung (a b : ℝ) (h : a * b = 0) : a ^ 2 * b = 0 := by
  rcases mul_eq_zero.mp h with ha | hb
  · rw [ha]
    ring
  · rw [hb]
    ring

theorem eindeutig : ∃! x : ℝ, 2 * x = 6 := by
  refine ⟨3, by norm_num, ?_⟩
  intro y hy
  have h : 2 * y = 6 := hy
  linarith

theorem injektiv : Function.Injective (fun x : ℝ => 2 * x + 1) := by
  intro x y h
  have h2 : 2 * x + 1 = 2 * y + 1 := h
  linarith

theorem mengengleichheit (A B : Set ℝ) (h : A ⊆ B) : A ∩ B = A := by
  ext x
  constructor
  · intro hx
    exact hx.1
  · intro hx
    exact ⟨hx, h hx⟩

theorem induktionAbFuenf (n : ℕ) (h : 5 ≤ n) : n ^ 2 < 2 ^ n := by
  induction n, h using Nat.le_induction with
  | base => norm_num
  | succ k hk ih =>
    rw [pow_succ 2 k]
    nlinarith

theorem geradesQuadrat (n : ℕ) (h : Even n) : Even (n ^ 2) := by
  obtain ⟨k, hk⟩ := h
  exact ⟨2 * k ^ 2, by rw [hk]; ring⟩
```

## Alte und neue Namen

Die linken Namen gibt es in diesem Mathlib nicht mehr:

| Alt | Neu |
|---|---|
| `div_le_iff`, `le_div_iff`, `div_lt_iff`, `lt_div_iff` | `div_le_iff₀`, `le_div_iff₀`, `div_lt_iff₀`, `lt_div_iff₀` |
| `div_le_div_iff` | `div_le_div_iff₀` |
| `pow_le_pow_left`, `pow_lt_pow_left` | `pow_le_pow_left₀`, `pow_lt_pow_left₀` |
| `pow_le_pow_right` | `pow_le_pow_right₀` |
| `inv_le`, `inv_lt` | `inv_le_comm₀`, `inv_lt_comm₀` |
| `integral_mul_left`, `integral_mul_right` | `integral_const_mul`, `integral_mul_const` |
| `Real.rpow_nat_cast` | `Real.rpow_natCast` |
| `tsum_add` | `Summable.tsum_add` |
| `summable_of_nonneg_of_le` | `Summable.of_nonneg_of_le` |
| `Complex.abs z`, `Complex.abs_exp` | `‖z‖`, `Complex.norm_exp` |
| `Complex.sq_abs`, `Complex.normSq_eq_abs` | `Complex.sq_norm`, `Complex.normSq_eq_norm_sq` |
| Taktik `push_neg` | `push Not` |

## Häufig gebrauchte Namen

- **Ableitungen:** `HasDerivAt.deriv`, `HasDerivAt.unique`, `HasDerivAt.continuousAt`, `HasDerivAt.comp`,
  `HasFDerivAt.comp_hasDerivAt`, `hasDerivAt_const`, `Real.hasDerivAt_exp`, `Real.hasDerivAt_log`,
  `monotone_of_deriv_nonneg`, `strictMono_of_deriv_pos`, `exists_deriv_eq_slope`, `intermediate_value_Icc`
- **Integrale:** `intervalIntegral.integral_add`, `intervalIntegral.integral_sub`, `intervalIntegral.integral_same`,
  `intervalIntegral.integral_nonneg`, `intervalIntegral.integral_mul_deriv_eq_deriv_mul`, `Continuous.intervalIntegrable`
- **Reihen:** `Real.summable_nat_pow_inv`, `Real.summable_one_div_nat_pow`, `summable_nat_add_iff`, `Summable.mul_left`,
  `tendsto_nhds_unique`
- **Trigonometrie:** `Real.cos_add`, `Real.cos_sub`, `Real.sin_add`, `Real.sin_sub`, `Real.cos_two_mul`,
  `Real.sin_two_mul`, `Real.cos_neg`, `Real.cos_pi`, `Real.pi_pos`, `Real.pi_gt_three`, `Real.cos_le_one`
- **Exponential, Logarithmus, Wurzel:** `Real.exp_pos`, `Real.exp_add`, `Real.exp_neg`, `Real.exp_log`, `Real.log_exp`,
  `Real.log_mul`, `Real.log_pow`, `Real.sqrt_sq`, `Real.sq_sqrt`, `Real.mul_self_sqrt`
- **Komplex:** `Complex.ext_iff`, `Complex.mul_re`, `Complex.mul_im`, `Complex.normSq_apply`, `Complex.mul_conj`,
  `Complex.exp_mul_I`, `norm_mul`
- **Ordnung:** `abs_le`, `abs_nonneg`, `sq_nonneg`, `mul_pos`, `div_pos`, `mul_self_nonneg`, `div_eq_iff`, `eq_div_iff`,
  `sub_eq_zero`, `mul_eq_zero`, `div_le_one₀`

## Lean-4-Fallen

- Kein Lean 3: nicht `begin … end`, `λ x,`, `assume`, `cases h with a b`. Schreibe `fun x => …` und
  `obtain ⟨a, b⟩ := h`.
- `λ`, `Π`, `Σ`, `∂` sind keine Namen; `mut` ist reserviert.
- Punktweise Ableitungen als reelle Variablen (Jets) sind erlaubt. Sage dann im Text, dass die Verbindung „diese Zahl
  ist die Ableitung“ nicht bewiesen ist, oder nimm sie als `HasDerivAt`-Hypothese auf.
