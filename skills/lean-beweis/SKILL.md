---
name: lean-beweis
description: Lean-4-Beweise mit Mathlib treu formulieren, in kleinen Schritten beweisen und mit Gegenproben absichern. Verwenden, sobald eine Lean-Datei geschrieben oder geändert, eine mathematische Aussage formalisiert, ein Lean-Prüfergebnis (z. B. KernelAccepted) bewertet oder ein Lean-Satz in einem Text als Beleg genannt wird.
---

# Lean-Beweise: treu formulieren, in kleinen Schritten beweisen, ehrlich berichten

Diese Fassung ersetzt frühere Fassungen dieses Skills im Verlauf.

KernelAccepted mit bestandenem axiomAudit heißt: **Der geschriebene Schluss folgt aus den geschriebenen
Voraussetzungen.** Ob der Satz das sagt, was du behaupten willst, prüft Lean nicht. Das prüfst du.

**Arbeite immer in dieser Reihenfolge:**
1. Aussage in Worten → 2. Signatur prüfen → 3. Gerüst → 4. Schritte füllen → 5. Datei prüfen →
6. zurückübersetzen und berichten.

**Vier Grundsätze:**
- Schreibe nie einen langen Beweis am Stück. Erst das Gerüst, dann einen Schritt nach dem anderen.
- Lies nach jeder Prüfung das Ziel hinter `⊢`. Die nächste Taktik richtet sich danach, nicht nach dem alten Plan.
- Hast du mehrere Ideen, prüfe sie zusammen in einem Entwurf (Sätze `v1`, `v2`, `v3`), nicht nacheinander.
- Rate keine Mathlib-Namen. Suche sie (`operation=search` oder `exact?`).

## Werkzeugaufrufe

Alle Aufrufe gehen an `math.formalProof`. Für `projectId` übernimmst du den Wert `research-…` aus dem Werkzeugschema.

| Zweck | Argumente |
|---|---|
| Entwurf prüfen (nie ein Beleg) | `{"projectId":"research-…","operation":"check","source":"import Mathlib\n\ntheorem v1 (a b : ℝ) : a + b = b + a := by\n  ring\n"}` |
| Datei prüfen (endgültiger Satz) | `{"projectId":"research-…","operation":"check","path":"work/lean/Basis/Name.lean"}` |
| Mathlib-Namen suchen | `{"projectId":"research-…","operation":"search","query":["div_le_iff","cos two mul"]}` |

- Die Datei schreibst du vorher mit coding.write. operation=initialize bereitet nur die Umgebung vor.
- Kommt nur „läuft noch“ zurück, warte mit `process.wait`. Das Ergebnis folgt als spätere Nachricht. Starte dieselbe
  Prüfung nicht noch einmal.
- operation=counterCheck wiederholt die Gegenproben einer Datei (`path`, `theorems`). Nötig ist das selten: Jede
  Dateiprüfung bringt sie schon mit.

## Schritt 1 – Aussage in Worten

Schreibe drei Zeilen: **Gegeben** (Objekte und Voraussetzungen), **Gezeigt** (der Schluss), **Nicht gezeigt** (was
offen bleibt). Dazu eine Legende: wofür steht jede Variable?

- Steht eine Variable für etwas Abgeleitetes (Ableitung, Integral, Operatorbild), gehört diese Beziehung als
  Hypothese in den Satz oder unter „Nicht gezeigt“.
- Der Schluss darf nicht in einer Definition oder Hypothese stecken, die du selbst dafür angelegt hast.

**Von der Formel zu Lean:**

| Mathematik | Lean | Achtung |
|---|---|---|
| x reell, y > 0 | `(x y : ℝ) (hy : 0 < y)` | jede Größe deklarieren |
| x², √x, x^a | `x ^ 2`, `Real.sqrt x`, `x ^ (a : ℝ)` | `x ^ (1 / 2)` bedeutet `x ^ 0` |
| eˣ, ln x, sin x, π | `Real.exp x`, `Real.log x`, `Real.sin x`, `Real.pi` | nie `π` allein schreiben |
| i, z̄, Betrag von z, Re z | `Complex.I`, `(starRingEnd ℂ) z`, `‖z‖`, `z.re` | `conj` nur nach `open ComplexConjugate` |
| a · b | `a * b` | `a b` und `a (b + c)` sind kein Produkt |
| Σ von k = 0 bis n | `∑ k ∈ Finset.range (n + 1), a k` | `range n` endet bei n − 1 |
| Σ über drei Moden | `∑ j : Fin 3, a j` | in `Fin 3` ist `2 + 1 = 0` |
| unendliche Reihe | `∑' k : ℕ, a k` und `Summable a` | ohne Konvergenz ist der Wert 0 |
| ∫ von a bis b | `∫ x in a..b, f x` | nicht integrierbar: Wert 0 |
| f′(x) = y | `HasDerivAt f y x` | `deriv f x = 0` gilt auch ohne Ableitung |
| ∂u/∂t an (t, x) | `HasDerivAt (fun s => u s x) y t` | |
| aₙ → L | `Filter.Tendsto a Filter.atTop (nhds L)` | |
| für alle x > 0 | `∀ x : ℝ, 0 < x → …` | |
| es gibt x > 0 mit | `∃ x : ℝ, 0 < x ∧ …` | nach `∃` immer `∧`, nie `→` |
| Matrix | `(!![a, b; c, d] : Matrix (Fin 2) (Fin 2) ℝ)` | |
| eigene Größe | `noncomputable def dichte (a x : ℝ) : ℝ := …` | |

Lean gibt jedem Ausdruck einen Wert: `x / 0 = 0`, `Real.sqrt (-4) = 0`, `Real.log 0 = 0`, in ℕ `2 - 3 = 0` und
`7 / 2 = 3`. Deshalb gehören Definitionsbereiche als Hypothesen in den Satz (`t ≠ 0`, `0 < a`), und du rechnest in ℝ.

## Schritt 2 – Signatur prüfen

Schreibe die Aussage mit `:= by skip`. Kommen nur `+ - * /`, feste Potenzen wie `^ 2` und Vergleiche vor, hänge
dieselbe Aussage mit `ℚ` statt `ℝ` als Zahlenprobe an. Beides geht in einem Entwurf:
```lean signatur
theorem geschwindigkeitAusEnergie (E V m v : ℝ) (hE : E = m * v ^ 2 / 2 + V) :
    v ^ 2 = 2 * (E - V) / m := by skip

theorem probe (E V m v : ℚ) (hE : E = m * v ^ 2 / 2 + V) : v ^ 2 = 2 * (E - V) / m := by
  subst_vars
  plausible
```
- **Signatur:** Richtig ist genau eine Meldung, `unsolved goals` mit deinem Ziel. Jede andere Meldung betrifft die
  Aussage selbst; behebe sie zuerst. Lies das Ziel: Steht dort, was du in Schritt 1 geschrieben hast?
- **Zahlenprobe:** `Found a counter-example!` heißt: Die Aussage ist falsch. Hier nennt Lean `m := 0`; es fehlt
  `(hm : m ≠ 0)`. Berichtige die Aussage und prüfe noch einmal. `Unable to find a counter-example` heißt: weiter, aber
  bewiesen ist nichts. Bei `Gave up`, `timeout` oder `Failed to create a testable instance` lass die Probe weg.
- Mit ∀, ∃, √, sin, Ableitung oder Integral geht die Zahlenprobe nicht. Rechne dann ein Beispiel mit math.numeric.

**Ab jetzt bleibt die Signatur fest.** Füge keine Hypothese hinzu, nur damit der Beweis gelingt, und schwäche den
Schluss nicht ab. Muss sie doch geändert werden, sage im Bericht, was und warum.

## Schritt 3 – Gerüst

Teile den Beweis in Zwischenschritte. Jeder noch offene Schritt bekommt `by skip`:
```lean offen
theorem geschwindigkeitAusEnergie (E V m v : ℝ) (hm : m ≠ 0) (hE : E = m * v ^ 2 / 2 + V) :
    v ^ 2 = 2 * (E - V) / m := by
  have h1 : 2 * (E - V) = m * v ^ 2 := by skip
  rw [h1]
  field_simp
```
Meldet die Prüfung nur noch die `by skip`-Zeilen, trägt der Plan. Meldet sie etwas anderes, stimmt der Plan nicht:
erst das Gerüst ändern, dann füllen.

## Schritt 4 – Schritte füllen

Fülle einen Schritt nach dem anderen. Wähle die Taktik nach dem Ziel hinter `⊢`:

| Ziel | Schreibe |
|---|---|
| Gleichung aus `+ - * ^`, ohne Hypothese | `ring` |
| Gleichung, die aus `h : a = b` folgt | `linear_combination c * h`; c so, dass links − rechts = c · (a − b) |
| Gleichung mit Brüchen (`≠ 0` im Kontext) | `field_simp <;> ring`, mit Hypothese `field_simp <;> linear_combination h` |
| `a / b = c` | `rw [div_eq_iff hb]` |
| `a / c ≤ b` mit `hc : 0 < c` | `rw [div_le_iff₀ hc]` |
| lineare Ungleichung | `linarith` |
| Ungleichung mit Quadraten oder Produkten | `nlinarith [sq_nonneg (a - b), mul_pos ha hb]` |
| `0 < …`, `0 ≤ …`, `… ≠ 0` aus positiven Teilen | `positivity` |
| beide Seiten gleich gebaut (`a ^ 3 ≤ b ^ 3`) | `gcongr` |
| nur Zahlen | `norm_num` |
| ganze Zahlen, linear | `omega` |
| `↑(n + 1)` (Kastung) | `push_cast`, danach `ring`; ganze Aussage: `exact_mod_cast h` |
| `A ∧ B`, `A ↔ B` | `constructor`, dann je Teil ein Punkt `·` |
| `∀ x, …`, `A → B` | `intro x` |
| `∃ x, …` | `exact ⟨Wert, Beweis⟩` |
| Funktionen `f = g` | `funext x` |
| `∑ j : Fin 3, …` | `simp only [Fin.sum_univ_three]`, danach `ring` |
| `∑ k ∈ Finset.range (n + 1), …` | Induktion, Vorlage unten |
| `HasDerivAt …` | Bausteine, Vorlage unten |
| `Continuous …` | `fun_prop` |
| Hypothese `h : ∃ x, P x ∧ Q x` / `h : A ∨ B` | `obtain ⟨x, hp, hq⟩ := h` / `rcases h with ha \| hb` |
| nichts davon passt | `hint` oder `exact?` in einem eigenen Entwurf |

`t1 <;> t2` ist erlaubt und sicher: `t2` läuft nur, wenn nach `t1` noch ein Ziel offen ist.

**Vorlagen:**
```lean
theorem ableitung (w t : ℝ) : HasDerivAt (fun s => Real.sin (w * s)) (w * Real.cos (w * t)) t := by
  have h := ((hasDerivAt_id' t).const_mul w).sin
  convert h using 1
  ring

theorem summe (n : ℕ) : ∑ k ∈ Finset.range (n + 1), (k : ℝ) = n * (n + 1) / 2 := by
  induction n with
  | zero => simp
  | succ k ih =>
    rw [Finset.sum_range_succ, ih]
    push_cast
    ring

theorem widerspruch (k f : ℝ) (hk : 0 < k) (h : 0 ≤ -k * f) : f ≤ 0 := by
  by_contra hf
  push Not at hf
  nlinarith [mul_pos hk hf]
```

**Suchen:** Setze `exact?` oder `hint` in einen eigenen kleinen Satz mit nur den nötigen Hypothesen, vor allen anderen
Versuchen mit derselben Aussage (sonst findet es deinen eigenen Satz). Übernimm nur den Taktiktext, ohne `[apply]` und
ohne Bildzeichen davor. In die Datei kommt der gefundene Ausdruck, nie der Suchbefehl. Die Signatur eines Namens
zeigt `theorem s1 : False := by exact @Real.cos_sub` in der Fehlermeldung.

## Fehler beheben

Behebe den ersten Fehler zuerst; spätere sind oft Folgefehler. Ändere nur den betroffenen Schritt.

| Meldung | Tu das |
|---|---|
| `unsolved goals` | Ziel hinter `⊢` lesen, Taktik aus der Tabelle in Schritt 4 wählen. Steht dort `⊢ False` oder eine falsche Zahlengleichung, stimmen Zahlen oder Voraussetzungen nicht |
| `ring failed`, `Try this: ring_nf` | Restziel lesen (nächste Tabelle). `ring_nf` nicht übernehmen, es schließt das Ziel nicht |
| `linarith failed` | fehlende Tatsache mit `have` bereitstellen; bei Produkten `nlinarith [...]`. Das `⊢ False` in dieser Meldung ist normal |
| `No goals to be solved`, `made no progress` | die genannte Zeile streichen |
| `rewrite failed` | Muster mit dem Ziel vergleichen. Unter `∑`, `∫`, `fun`: `simp only [h]`. Bei `(fun x => …) a`: vorher `beta_reduce`. Sonst `rw [show alt = neu by ring]` |
| `type mismatch` | Signatur ansehen; Argumente mit Namen übergeben (`(x := a)`); `.symm`, `.le`, `.ne'`; Zahl als `(2 : ℝ)` |
| `Unknown identifier`, `Unknown constant`, `Invalid field` | Name suchen; ist es eine Variable, in der Signatur deklarieren; `π` heißt `Real.pi` |
| `deprecated` | den neuen Namen aus der Meldung nehmen |
| `Function expected` | Malzeichen fehlt (`a * (b + c)`), oder der Name davor ist unbekannt |
| `failed to synthesize`, `instance problem is stuck`, `know how to synthesize` | Typ oder fehlendes Argument angeben: `(2 : ℝ)`, `((n : ℕ) : ℝ)`, `(x := a)` |
| `unexpected token`, `unexpected identifier`, `expected token` | Schreibfehler an dieser Stelle oder in der Zeile davor. `λ`, `Π`, `Σ`, `∂` sind keine Namen (`lam`, `Pi`, `Sig`, `dt`); `fun x => …`; `∑ i ∈ s, …` |
| `noncomputable` | `noncomputable def …` schreiben |
| `unused variable` | Variable oder Hypothese aus der Aussage streichen, nicht mit `have _ := h` verstecken |
| `simp argument is unused` | nur ein Stilhinweis; das genannte Argument streichen |
| `timeout` | den Schritt teilen; `simp only [...]` statt `simp` |
| `declaration uses` | im Beweis steht noch ein Suchbefehl; ersetze ihn durch den gefundenen Ausdruck |

| Im Restziel steht noch | Schreibe |
|---|---|
| `Complex.I ^ 2` | `linear_combination (Faktor) * Complex.I_sq` |
| `√a ^ 2` | vorher `rw [Real.sq_sqrt ha.le]` mit `ha : 0 < a` |
| `Real.sin x ^ 2` und `Real.cos x ^ 2` | `linear_combination (Faktor) * Real.sin_sq_add_cos_sq x` |
| `Real.cos (x - y)` und `Real.cos (y - x)` | `rw [show y - x = -(x - y) by ring, Real.cos_neg]` |
| `Real.cos 0` | `simp only [sub_self, Real.cos_zero]` |
| `Real.exp (a + b)` | `rw [Real.exp_add]` |
| `(starRingEnd ℂ) (…)` | `simp only [map_mul, map_pow, Complex.conj_ofReal, Complex.conj_I]`, danach `ring` |
| `m * m⁻¹`, `a / a` | `≠ 0` im Kontext, dann `field_simp` |
| eine Seite einer Hypothese `h` | `linear_combination c * h` |

**So liest du eine Meldung.** `theorem t (a : ℝ) (ha : 0 < a) : Real.sqrt a ^ 2 + 1 = a + 1 := by ring` ergibt
`unsolved goals … ⊢ 1 + √a ^ 2 = 1 + a`. Rechts und links unterscheiden sich nur in `√a ^ 2` und `a`. `ring` kennt keine
Wurzeln. Die Tabelle nennt den Handgriff: `rw [Real.sq_sqrt ha.le]`. Danach ist kein Ziel mehr offen, also folgt
auch kein `ring`.

**Wenn es hängt:**
1. Derselbe Fehler zum zweiten Mal: anderer Weg, nicht dieselbe Zeile noch einmal.
2. Löse den Schritt heraus: eigener kleiner Satz, nur mit den nötigen Hypothesen; lange Teilterme durch Variablen ersetzen.
3. Prüfe diesen Satz mit der Zahlenprobe. Stimmt er, prüfe drei bis fünf Beweisideen nebeneinander, dazu `exact?` und `hint`.
4. Bleibt er offen, zerlege ihn in Hilfssätze. Behalte, was bewiesen ist.
5. Kommst du nicht weiter: Nimm den offenen Satz aus der Datei, damit die bewiesenen Sätze gültig bleiben. Schreibe die
   offene Aussage genau auf, nenne sie „unbewiesen“ und arbeite mit einer unabhängigen Herleitung, einer Quelle oder
   Zahlen weiter. Nenne das nie einen Lean-Beweis. Eine Etappe, die diesen Beweis verlangt, bleibt offen.

Hoher Aufwand ist erwünscht, es gibt keinen Zeitdruck. Aufwand allein ist keine Blockade.

## Schritt 5 – Datei prüfen

Schreibe die Datei mit Kopfblock und prüfe sie über `path`:
```lean
/-
Beweis: Geschwindigkeit aus der Energie
Kapitel: 1
Baut auf: keine
Aussage: Aus E = m v²/2 + V und m ≠ 0 folgt v² = 2 (E - V)/m.
-/
import Mathlib

theorem geschwindigkeitAusEnergie (E V m v : ℝ) (hm : m ≠ 0) (hE : E = m * v ^ 2 / 2 + V) :
    v ^ 2 = 2 * (E - V) / m := by
  have h1 : 2 * (E - V) = m * v ^ 2 := by linear_combination 2 * hE
  rw [h1]
  field_simp

theorem voraussetzungen_erfuellbar : ∃ E V m v : ℝ, m ≠ 0 ∧ E = m * v ^ 2 / 2 + V :=
  ⟨1, 0, 2, 1, by norm_num, by norm_num⟩
```
Nur formalVerification=KernelAccepted mit bestandenem axiomAudit, geprüft nach der letzten Änderung, ist ein Beleg.
Missum prüft dabei auch die Aussage. Lies die Zeilen unter „Gegenproben“ im Ergebnis. Es sind Hinweise, keine Fehler:

| Befund | Bedeutung | Tu das |
|---|---|---|
| Widerspruch | Die Voraussetzungen gelten nie zugleich, der Satz sagt nichts | Voraussetzungen berichtigen |
| Umstellung | Der Schluss folgt schon aus einer einzigen Voraussetzung | nenne ihn Hilfssatz; ist er dein Hauptsatz, fehlt der eigentliche Beweis |
| Definition | Der Satz gilt allein durch eine Definition | nenne ihn nicht Ergebnis; leite die Formel aus einer unabhängigen her |
| Hypothese h nicht gebraucht | Der Beweis geht auch ohne h | h streichen oder erklären, warum sie nicht eingeht |
| nicht geprüft | Missum konnte es nicht entscheiden | Erfüllbarkeitsbeispiel mit Zahlen in die Datei schreiben, wie oben |

„Ohne Befund“ heißt nur: Diese Proben haben nichts gefunden. Ob die Formel die richtige ist, zeigen nur Herleitung
und Schritt 6.

## Schritt 6 – Zurückübersetzen und berichten

Lies im Ergebnis, was unter „Bewiesen ist genau das“ steht, und übersetze den Satz Wort für Wort zurück. Vergleiche mit Schritt 1:
gleiche Voraussetzungen, gleicher Schluss, gleicher Zahlbereich, gleiche Quantoren? Schreibe die Aussagezeile danach.

- Behaupte nur, was der Satz sagt. Nenne nur Satznamen, die in der Datei stehen. Der Rest heißt „nicht formalisiert“.
- Fehlt ein verlangter Satz oder ist er leichter als verlangt, sage es ausdrücklich.
- Widerspricht das Ergebnis dem Auftrag oder einem früheren Ergebnis, rechne auf einem zweiten, unabhängigen Weg nach
  und melde den Widerspruch.
- Lean belegt Mathematik; physikalische Modellannahmen und Messdaten brauchen eigene Belege.
- In Texten und Publikationen: Beweis wie in einer Mathematikvorlesung mit LaTeX, erläuterten Gleichungen und
  Zwischenschritten; keine Lean-Syntax, keine Taktiken. Verweise knapp auf die Lean-Datei.
  Der Geltungsbereich wird nicht erweitert.

## Was nichts beweist

| Nicht so | Sondern |
|---|---|
| `theorem foo : True`, `X = X`, reine Zahlenrechnung ohne deine Objekte | die Aussage über die definierten Größen |
| Ergebnis in eine `def` schreiben und mit `rfl` oder `unfold` „beweisen“ | aus der allgemeinen Formel herleiten |
| Hypothese, die den Schluss schon enthält | Voraussetzung und Schluss trennen |
| `∃`-Satz mit frei gewählten Zahlen als Beleg für dein Modell | Wert oder Formel eines definierten Objekts (als Erfüllbarkeitsbeispiel ist der `∃`-Satz richtig) |
| Prüfskript mit `or True`, festen Wahrheitswerten oder derselben Formel auf beiden Seiten | jede Prüfung rechnet selbst und hat eine Variante, die scheitern muss |

## Regeln der Prüfumgebung

- Nur `import Mathlib`. Sätze aus anderen Projektdateien gibt es hier nicht; beweise, was du brauchst, in derselben Datei.
- Verboten, auch in Kommentaren und Namen: die Zeichen `#`, `«`, `»` und unter anderem die Wörter `sorry`, `admit`,
  `axiom`, `constant`, `set_option`, `macro`, `elab`, `notation`, `syntax`, `attribute`, `prefix`, `export`, `unsafe`,
  `native_decide`, `run_cmd`, `Lean`, `System`, `IO`.
- Unbenutzte Variablen und Hypothesen sind Fehler. Stilhinweise (`styleHints`) verhindern nichts.
- Der Kopfblock (Beweis, Kapitel als Nummer, Baut auf, Aussage) gehört in jede Datei eines Forschungsprojekts.

## Vor „fertig“

- [ ] Die Signatur ist die aus Schritt 2, oder die Änderung steht im Bericht.
- [ ] KernelAccepted und axiomAudit bestanden, geprüft nach der letzten Änderung.
- [ ] Jeder Befund der Gegenproben ist behoben oder im Bericht genannt.
- [ ] Aussagezeile und Text sagen genau das, was im Ergebnis als bewiesen steht.
- [ ] Offene Sätze heißen „unbewiesen“.

Mehr bei Bedarf mit skill.read: `referenzen/taktiken-und-namen.md` (Analysis, Integrale, Reihen, Matrizen, alte und
neue Namen), `referenzen/fehlerkatalog.md` (echte Fälle leerer Sätze).
