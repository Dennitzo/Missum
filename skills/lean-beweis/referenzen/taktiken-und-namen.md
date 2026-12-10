# Taktiken, Rezepte und geprüfte Mathlib-Namen

Stand der Namensliste: Lean 4.30.0, Mathlib `c5ea0035`. Alle unten genannten Namen wurden am 8. Dezember 2026 mit
einer Namensprobe in dieser Umgebung bestätigt. In anderen Mathlib-Ständen können Namen umbenannt sein: vor dem
Gebrauch immer erst eine Namensprobe.

## Vorgehen bei Compilermeldungen

| Meldung | Bedeutung | Was tun |
|---|---|---|
| `unknown identifier` / `unknown constant` | Name gibt es nicht (oder Namensraum fehlt), oder er steht in einer anderen Projektdatei | Namensprobe; Präfix prüfen (`Real.`, `Complex.`, `Finset.`, `intervalIntegral.`); mit `exact?` suchen; Hilfssätze anderer Dateien in dieser Datei selbst beweisen |
| `rewrite failed: Did not find an occurrence of the pattern` | das Ziel enthält die linke Seite nicht wörtlich | `target expression` der Meldung lesen. `(fun u => …) x` zuerst mit `beta_reduce` oder `show …` auswerten; Kastungen mit `push_cast`; unter `∑`, `∫`, `fun`: `simp_rw [h]` oder `simp only [h]`; abweichende Form: `rw [show a = b from by ring]` |
| `apply failed: could not unify the conclusion` | der Schluss des Lemmas passt nicht zum Ziel | Signatur per Namensprobe; Ziel mit `show` oder `rw` in die Form des Lemmas bringen; `refine lemma ?_ ?_` für offene Argumente; `exact?` |
| `This simp argument is unused` | Lemma in `simp [...]` trägt nichts bei | Argument streichen; im Entwurf `simp?` und das gemeldete `simp only [...]` übernehmen |
| `simp made no progress` | `simp` kann am Ziel nichts vereinfachen | Zeile streichen oder die passende Taktik wählen (`ring`, `linarith`, `unfold`) |
| `Used tac1 <;> tac2 where (tac1; tac2) would suffice` | `<;>` ohne mehrere Ziele | `;` oder neue Zeile |
| `tactic does nothing` / `this tactic is never executed` | wirkungsloses `try …` oder Taktik hinter geschlossenem Ziel | Zeile streichen |
| `push_neg has been deprecated` | Taktik umbenannt | `push Not` bzw. `push Not at h` |
| `failed to compile definition, consider marking it as 'noncomputable'` | `def` benutzt reelle Division, `Real.sqrt`, `Classical.choice` | `noncomputable def …` oder die Datei mit `noncomputable section` beginnen |
| `unexpected token 'Π'`/`'Σ'`/`'π'`/`'in'` | Syntaxzeichen als Name oder Lean-3-Summe | Namen `Pi`, `Sig`, `p`; `∑ i ∈ s, f i` |
| `typeclass instance problem is stuck` | Typ einer Zahl oder Variablen ist nicht bestimmt | Typ angeben: `(0 : ℝ)`, `(x : ℝ)` |
| `unsolved goals` | Beweis unvollständig; der Zielzustand steht in der Meldung | Ziel lesen, nächsten Schritt danach wählen |
| `No goals to be solved` | eine Taktik läuft nach geschlossenem Ziel (oft `ring` nach `field_simp`, `simp` oder `norm_num`) | die genannte Zeile entfernen |
| `unused variable` (Linter) | Variable oder Hypothese wird nicht gebraucht | aus der Aussage streichen – nie mit `have _ := h` verstecken |
| `failed to synthesize` | Typklasse fehlt, meist ein Zahlentyp | Typ angeben: `(2 : ℝ)`, `((n : ℕ) : ℝ)` |
| `type mismatch` | Ausdruck hat einen anderen Typ als erwartet | Typen beider Seiten ansehen; Kastung `(x : ℝ)`; richtige Form des Lemmas (`.symm`, `.le`) |
| `motive is not type correct` | `rw` ändert einen Term, von dem andere abhängen | Aussage verallgemeinern: `generalize`, oder `suffices` plus `convert` |
| `linarith failed` | Ziel nichtlinear oder Hilfsaussage fehlt | `nlinarith [sq_nonneg (a - b), mul_pos ha hb]`; Zwischenschritt mit `have` |
| `ring` scheitert nach `field_simp` | Nenner nicht weggekürzt, `≠ 0` fehlt im Kontext; oder die Gleichung gilt erst mit einer Hypothese | `have ht : t ≠ 0 := …` vor `field_simp`; Potenzen: `pow_ne_zero`; mit Hypothese `h`: `field_simp` und `linear_combination h` (Koeffizienten wie unten bestimmen) |
| `deprecated` (als Fehler) | Name veraltet; die Meldung nennt den neuen | neuen Namen verwenden |
| Zeitüberschreitung | `simp`, `nlinarith`, `field_simp` zu teuer | `simp only [...]`, weniger Hinweise, Zwischenlemmata |

## Rezepte

**Identitäten:** `ring` für Polynome; `field_simp` für Brüche (alle `≠ 0`-Hypothesen vorher im Kontext), danach
`ring` nur, wenn noch etwas offen ist. Bei Definitionen zuerst `unfold name₁ name₂`.

**Unter Gleichungshypothesen:** `linear_combination c₁ * h₁ + c₂ * h₂`. Die Koeffizienten vorher bestimmen, zum
Beispiel mit SymPy: Ist das Ziel `L = R` und jede `hᵢ : aᵢ = bᵢ` linear in einer eigenen Größe vᵢ, so ist
`cᵢ = ∂(L−R)/∂vᵢ ÷ ∂(aᵢ−bᵢ)/∂vᵢ`; prüfen, dass `(L−R) − Σ cᵢ (aᵢ−bᵢ)` null ist. Eine Variable, die durch eine
Hypothese festgelegt ist, kann man auch mit `have hf : f = … := by linarith` und `subst hf` ersetzen.

**Ungleichungen:** `positivity` für offensichtlich positive Ausdrücke; `linarith`; `nlinarith [sq_nonneg …]`.

**Ableitungen:** Bausteine verketten und mit `convert h using 1` plus `ring`/`simp` an die gewünschte Form
anpassen. Für Funktionen in Lambda-Form gibt es die `fun_`-Varianten (`HasDerivAt.fun_mul`, `.fun_pow`, `.fun_div`).
Konstanz: Funktion mit `funext` als konstant schreiben, dann `HasDerivAt.unique` mit `hasDerivAt_const`.

**Integrale über eine Periode:** `intervalIntegral.integral_eq_sub_of_hasDerivAt (fun x _ => hd x)
(hc.intervalIntegrable _ _)`, Integrierbarkeit über `Continuous.intervalIntegrable`; danach Periodizität einsetzen.

**Reihen:** Schranke `|c n| ≤ C / (n+1)^p` → `Summable.of_nonneg_of_le` mit der Vergleichsreihe
`Real.summable_nat_pow_inv` (Exponent als natürliche Zahl) und `summable_nat_add_iff 1` für die Verschiebung.

**Trigonometrie:** vorher umformen, etwa `rw [show (k + l) * θ = k * θ + l * θ by ring, Real.cos_add]`.

**Komplexe Zahlen:** `Complex.ext_iff`, dann `simp [Complex.mul_re, Complex.mul_im]`; `Complex.I_sq` in
`linear_combination`.

**Endliche Summen:** `Finset.sum_congr rfl`, `Finset.mul_sum`, `Finset.sum_add_distrib`, `Finset.sum_comm`;
kleine Indexmengen ausschreiben mit `Fin.sum_univ_two`, `Fin.sum_univ_three`.

**Lineare Abbildungen:** `map_add`, `map_smul`, `smul_eq_zero`.

## Geprüfte Namen (Auswahl)

- **Ableitungen:** `HasDerivAt.mul`, `HasDerivAt.fun_mul`, `HasDerivAt.pow`, `HasDerivAt.fun_pow`, `HasDerivAt.div`,
  `HasDerivAt.fun_div`, `HasDerivAt.const_mul`, `HasDerivAt.mul_const`, `HasDerivAt.div_const`, `HasDerivAt.add`,
  `HasDerivAt.sub`, `HasDerivAt.neg`, `HasDerivAt.exp`, `HasDerivAt.log`, `HasDerivAt.comp`,
  `HasFDerivAt.comp_hasDerivAt`, `Real.hasDerivAt_exp`, `Real.hasDerivAt_sin`, `Real.hasDerivAt_cos`,
  `Real.hasDerivAt_log`, `hasDerivAt_id`, `hasDerivAt_id'`, `hasDerivAt_const`, `HasDerivAt.unique`,
  `HasDerivAt.deriv`, `HasDerivAt.continuousAt`, `is_const_of_deriv_eq_zero`
- **Integrale:** `intervalIntegral.integral_eq_sub_of_hasDerivAt`, `intervalIntegral.integral_hasDerivAt_right`,
  `intervalIntegral.integral_same`, `intervalIntegral.integral_add`, `intervalIntegral.integral_sub`,
  `intervalIntegral.integral_const_mul`, `intervalIntegral.integral_mul_const`, `Continuous.intervalIntegrable`
- **Reihen:** `Real.summable_nat_pow_inv`, `Real.summable_one_div_nat_pow`, `summable_nat_add_iff`,
  `Summable.of_nonneg_of_le`, `Summable.mul_left`, `Summable.add`
- **Trigonometrie und π:** `Real.cos_add`, `Real.cos_sub`, `Real.sin_add`, `Real.sin_sub`, `Real.sin_sq_add_cos_sq`,
  `Real.cos_sq_add_sin_sq`, `Real.cos_two_mul`, `Real.sin_two_mul`, `Real.cos_pi`, `Real.pi_pos`, `Real.pi_gt_three`
- **Exponential und Logarithmus:** `Real.exp_pos`, `Real.exp_ne_zero`, `Real.exp_add`, `Real.exp_neg`,
  `Real.log_exp`, `Real.exp_log`, `Real.continuous_exp`
- **Komplexe Zahlen:** `Complex.ext_iff`, `Complex.mul_re`, `Complex.mul_im`, `Complex.I_sq`, `Complex.normSq_pos`,
  `Complex.normSq_apply`, `Complex.conj_re`, `Complex.conj_im`, `Complex.add_re`, `Complex.ofReal_re`
- **Summen:** `Finset.sum_congr`, `Finset.mul_sum`, `Finset.sum_mul`, `Finset.sum_add_distrib`, `Finset.sum_comm`,
  `Fin.sum_univ_two`, `Fin.sum_univ_three`, `Finset.sum_range_succ`, `Finset.sum_range_id_mul_two`
- **Algebra und Ordnung:** `map_add`, `map_smul`, `smul_eq_zero`, `sq_nonneg`, `sq_pos_of_pos`, `pow_ne_zero`,
  `pow_pos`, `mul_pos`, `div_pos`, `mul_self_nonneg`, `abs_nonneg`, `add_pow_two`, `sub_eq_zero`, `eq_div_iff`,
  `div_eq_iff`, `mul_div_cancel_left₀`, `sub_nonneg`, `abs_le`, `abs_sub_comm`
- **Stetigkeit:** `Continuous.mul`, `Continuous.add`, `continuous_const`, `Continuous.comp`,
  `Differentiable.continuous`, `continuous_iff_continuousAt`

## Lean-4-Fallen

- Keine Lean-3-Syntax: kein `begin … end`, kein `λ x,` (Lean 4: `fun x => …`), kein `assume`, kein `cases h with a b`
  (Lean 4: `obtain ⟨a, b⟩ := h` oder `rcases`).
- `λ` ist Syntax und kein Bezeichner; als Name `lam` verwenden. `mut` ist reserviert.
- `x / 0 = 0` und `x⁻¹` bei `0` ist `0`: Sätze mit Division ohne `≠ 0`-Hypothese sind oft aus dem falschen Grund wahr.
- In ℕ ist `2 - 3 = 0`, und Division rundet ab: Physik in ℝ formulieren.
- `Real.sqrt` und `rpow` vermeiden, wo eine Quadrat- oder Potenzform genügt; Exponenten möglichst als ℕ.
- Punktweise Ableitungen als Jets (Werte und Ableitungen an einem Punkt als reelle Variablen) sind zulässig, aber im
  Text als solche zu benennen; die Verbindung „diese Zahl ist die Ableitung“ braucht dann einen `HasDerivAt`-Satz
  oder eine ausdrückliche Hypothese.
