---
name: lean-beweis
description: Lean-4-Beweise mit Mathlib treu formulieren, schrittweise beweisen und mit Gegenproben absichern. Verwenden, sobald eine Lean-Datei geschrieben oder geändert, eine mathematische Aussage formalisiert, ein Lean-Prüfergebnis (z. B. KernelAccepted) bewertet oder ein Lean-Satz in einem Text als Beleg genannt wird.
---

# Lean-Beweise: treu, schrittweise, gegengeprüft

Ein angenommener Beweis (KernelAccepted, nur die Axiome `propext`, `Classical.choice`, `Quot.sound`) zeigt
nur eines: **Der geschriebene Schluss folgt aus den geschriebenen Voraussetzungen.** Ob der Satz das ausdrückt, was
im Text behauptet wird, prüft der Kernel nicht. Die gefährlichsten Fehler sind deshalb Sätze, die kompilieren, aber
nichts oder weniger aussagen als behauptet. Dieser Skill verhindert das.

## Lean im Lauf

- **Selbstständig nutzen:** math.formalProof (Lean 4 mit vorinstalliertem Mathlib) ist für formal ausdrückbare
  mathematische Teilbehauptungen, Identitäten und Folgerungen aus klaren Voraussetzungen gedacht. Lean ist empfohlen,
  aber keine allgemeine Abschlussvoraussetzung. Hoher Aufwand ist ausdrücklich erwünscht und kein Grund, einen
  fachlich sinnvollen Beweis nicht anzufangen; es gibt keinen künstlichen Zeitdruck. Aufwand allein ist keine Blockade.
- **Operationen:** operation=initialize bereitet nur die Umgebung vor; operation=check prüft source (Entwurf, nie
  Beleg) oder einen relativen .lean-path (endgültiger Satz); operation=counterCheck führt die Gegenproben einer Datei
  aus. Die Compilerausgabe kommt auch bei Erfolg zurück (compilerMessages, etwa „Try this“ von exact?).
- **Fehler lesen:** Die Fehlerliste nennt Zeile, Quellzeile, Satz und Meldung mit Zielzustand. Korrigiere gezielt
  den ersten Fehler zuerst; wiederhole keinen unveränderten Fehler. Bei wiederholt gleicher Blockade Strategie,
  Zerlegung oder Hilfslemma wechseln, statt denselben Gedankengang zu wiederholen.
- **Keine Abkürzungen:** Annahmen als Parameter oder Hypothesen; keine neuen Axiome, keine sorry/admit-Lücken, keine
  Metaprogramme.
- **Bleibt Lean blockiert:** die genaue offene Formalisierung dokumentieren und mit unabhängigen analytischen
  Herleitungen, Quellenvergleich oder passenden numerischen Prüfungen weiterarbeiten. Diese nie einen Lean-Beweis
  nennen; ohne Kernel-Beleg keine formale Verifikation behaupten.
- **Beleg:** Nur formalVerification=KernelAccepted mit bestandenem axiomAudit ist ein formaler Beleg. Speichere seine
  Quellen- und Prüfbindung bei der erläuterten Aussage in der Projektdatei. Der Kernel bestätigt den geschriebenen Satz
  unter seinen Voraussetzungen; physikalische Modellannahmen und empirische Übereinstimmung brauchen eigene Belege.
- **In Texten und Publikationen:** geprüfte Beweise wie in einer Mathematikvorlesung ausarbeiten: Voraussetzungen und
  Satz, ein nachvollziehbarer Beweis mit erläuterten Gleichungen und Zwischenschritten, dann die Folgerung.
  Mathematischer Fließtext mit LaTeX, keine Lean-Syntax, Taktiken oder umformatierter Quellcode. Knapp auf die
  separate Lean-Datei und das tatsächliche Prüfergebnis verweisen. Die Darstellung gibt genau die geprüfte Aussage
  und ihre Voraussetzungen wieder; ihr Geltungsbereich wird nicht erweitert.

## Ablauf je Satz

1. **Aussage zuerst, Lean danach.** Schreibe in einem Satz auf, was gezeigt wird: Objekte, Voraussetzungen, Schluss.
   Bilde die Größen im Schluss aus Definitionen oder Formeln, die unabhängig vom Ergebnis feststehen (etwa eine
   allgemeine Bilanzformel, in die man einsetzt). Führe nie eine neue Definition ein, die das Ergebnis schon enthält.
   **Variablen-Legende:** Schreibe für jede Variable der Signatur auf, wofür sie steht. Steht eine Variable für eine
   abgeleitete Größe (Operatorbild `A q`, Ableitung, Integral, Funktionalableitung), dann ist die Beziehung zu ihren
   Ausgangsgrößen entweder Hypothese oder steht in der Aussagezeile als nicht formalisiert – und die eingesetzte
   Formel für sie ist vorher unabhängig nachgerechnet. Ist die Beziehung der Kern der Behauptung, formalisiere sie
   in einem kleinen endlichen Modell, statt sie als freie Zahl einzusetzen.
2. **Signatur einfrieren.** Steht die Signatur, ändere sie nicht, nur damit ein Beweis gelingt: keine Hypothese
   hinzufügen, die den Schluss enthält; den Schluss nicht abschwächen; einen verlangten Satz nicht still durch einen
   leichteren ersetzen. Ist eine Änderung nötig, sag es und begründe es.
3. **Namen prüfen statt raten.** Prüfe einen Mathlib-Namen, den du nicht aus der geprüften Liste
   (`referenzen/taktiken-und-namen.md`) kennst, vor dem Gebrauch mit einer Namensprobe oder lass `exact?`, `apply?`,
   `rw?` in einem Entwurf suchen und übernimm den gefundenen Ausdruck wörtlich (siehe Werkzeugkasten).
4. **Schrittweise beweisen.** Schreibe ein bis zwei Taktiken, dann prüfen – als Entwurf, bevor der Satz in die Datei
   kommt. Schreibe nie eine Taktik „auf Verdacht“ hinter eine andere: Ob nach `field_simp`, `simp` oder `norm_num`
   noch ein Ziel offen ist, zeigt nur die Prüfung. Hänge nach einem Fehler keine weiteren Taktiken an.
   Wiederhole keinen unveränderten Versuch; nach drei erfolglosen Anläufen zerlege in Hilfslemmata.
5. **Gegenproben – Pflicht für jeden Hauptsatz.** Prüfe als Entwurf, dass falsche Varianten scheitern:
   - **A – Schluss verschoben:** `lhs = rhs` wird zu `lhs = (rhs) + 1`. Wird das bewiesen, sind die Voraussetzungen
     widersprüchlich oder der Schluss ist leer.
   - **B – Hypothese entwertet:** Ersetze eine Hypothese `(h : P)` durch `(h : (P) ∨ True)`, der Name bleibt. So
     bleiben die Variablen von `P` benutzt (der Linter bricht nicht ab), aber `P` ist aus `h` nicht mehr zu gewinnen.
     Wird das bewiesen, trägt `h` nichts: streichen oder die Aussage überdenken. Für jede Hypothese einzeln.
   - Bei vielen Hypothesen zusätzlich ein **Erfüllbarkeitsbeispiel**: konkrete Werte, für die alle gelten.
   Ergebnis im Bericht nennen: „Gegenproben A und B gescheitert“ oder der Befund.
6. **Ehrlich abschließen.** Prüfe die endgültige Datei mit dem Prüfwerkzeug. Erst KernelAccepted mit bestandenem
   Axiomenaudit nach der letzten Änderung ist ein formaler Beleg. Aussagezeile und Text nennen genau das Bewiesene:
   die exakten Satznamen, ihre Hypothesen und was nicht formalisiert ist (zum Beispiel Asymptotik, Herleitung aus
   der Metrik, Numerik). Nenne nur Satznamen, die in der Datei stehen. Ein nicht gelungener Beweis heißt „unbewiesen“;
   Hilfssätze (reine Umformungen wie `Im(i z) = Re z`) heißen Hilfssätze, nicht Hauptsätze.

## Fehler lesen und beheben

Eine gescheiterte Prüfung liefert `errors`: je Fehler `line` (Zeile in deiner Datei), `source` (die Zeile selbst),
`theorem` (der betroffene Satz) und `message` (Compilermeldung; bei offenen Zielen steht am Ende der Zielzustand nach
`⊢`). `errorCount` nennt die Gesamtzahl, `theoremsWithoutErrors` die Sätze ohne Fehler.

- Behebe **den ersten Fehler zuerst** und prüfe erneut; spätere Fehler sind oft Folgefehler.
- Ändere nur den betroffenen Satz. Sätze in `theoremsWithoutErrors` bleiben, wie sie sind.
- Lies den Zielzustand, bevor du etwas änderst: Die nächste Taktik richtet sich nach dem Ziel hinter `⊢`, nicht nach
  dem Plan von vorher.
- Derselbe Fehler zum zweiten Mal heißt: andere Taktik oder Zwischenschritt mit `have`, nicht dieselbe Zeile nochmal.

**Die häufigsten Fehler** (Auswertung von 431 gescheiterten Prüfungen eines Forschungsprojekts) und ihr Rezept:

| Meldung | Anteil | Ursache | Rezept |
|---|---|---|---|
| `unsolved goals`, `ring failed` | 42 % | `ring` kann keine Hypothesen und keine Nenner; nach `field_simp` bleibt eine Gleichung, die erst mit einer Hypothese stimmt | Ziel lesen. Mit Gleichungshypothese: `field_simp` und dann `linear_combination h` (statt `ring`). Fehlt `≠ 0`: `have ht : t ≠ 0 := …` vor `field_simp`. Sonst Zwischenschritt mit `have` |
| `No goals to be solved` | 27 % | eine Taktik steht hinter einem schon geschlossenen Ziel, meist `ring` nach `field_simp`, `simp` oder `norm_num` | die genannte Zeile löschen, nichts anderes ändern |
| `rewrite failed: Did not find an occurrence of the pattern` | 22 % | das Ziel enthält das Muster nicht wörtlich: nicht ausgewertetes `(fun u => …) x`, Kastung `↑n`, andere Klammerung, Muster unter `∑`/`∫`/`fun` | Muster mit dem `target expression` der Meldung vergleichen. `(fun …) x`: erst `beta_reduce` oder `show <ausgewertetes Ziel>`. Kastung: `push_cast`. Unter Bindern: `simp_rw [h]` oder `simp only [h]` statt `rw`. Andere Form: `rw [show a = b from by ring]` |
| `This simp argument is unused` | 20 % | Lemma in `simp [...]` wird nicht gebraucht | das genannte Argument streichen; besser: im Entwurf `simp?` und das gemeldete `simp only [...]` übernehmen |
| `Type mismatch`, `Application type mismatch` | 19 % | Lemma hat eine andere Form oder andere Argumente als angenommen | Signatur per Namensprobe ansehen; `.symm`, `.le`, `.ne'`; Zahlentyp `(2 : ℝ)`; Kastung `exact_mod_cast` |
| `Unknown identifier`, `Unknown constant` | 9 % | Name erfunden, veraltet oder aus einer anderen Projektdatei | Namensprobe oder `exact?`. Sätze anderer Projektdateien gibt es hier nicht: Jede Datei importiert nur Mathlib und beweist, was sie braucht, selbst |

Weitere Meldungen: `referenzen/taktiken-und-namen.md`.

## Verbotene Muster (alle schon vorgekommen)

| Muster | Warum falsch | Stattdessen |
|---|---|---|
| `theorem foo : True := trivial` | Satz ohne Inhalt | die eigentliche Aussage formalisieren |
| Ergebnis in eine `def` schreiben und per `unfold`, `rfl` oder `field_simp` „beweisen“ | Satz sagt nur „Definition = Definition“ | Schluss aus der unabhängigen allgemeinen Formel herleiten |
| Hypothese, die den Schluss enthält oder voraussetzt | Zirkelschluss | Voraussetzungen und Schluss trennen |
| `have _ := h`, `have h_use : P := h` ohne spätere Verwendung, `(_h : P)` | Hypothese nur zum Schein benutzt, Linter umgangen | Hypothese wirklich verwenden oder streichen |
| `X = X := rfl` oder reine Zahlenrechnung als „Gegenbeispiel“ | kein Bezug zu den Objekten, Voraussetzungen fehlen | Gegenbeispiel als Satz über die Objekte mit allen Voraussetzungen |
| Aussagezeile oder Text behauptet mehr als bewiesen | falscher Beleg | Bewiesenes nennen, Rest als „nicht formalisiert“ |
| verlangten Satz still trivialisieren oder weglassen | Leser glaubt an einen Beweis, den es nicht gibt | Abweichung ausdrücklich melden |
| Begleitprüfungen, die immer bestehen (`or True`, feste Wahrheitswerte, dieselbe Gleichung zweimal) oder die die angenommene Formel auf beiden Seiten einsetzen; numerische Effekte ohne Nullkontrolle; Toleranz größer als der Effekt (F15) | Scheinprüfung | jede Prüfung rechnet, jede Gruppe hat eine Gegenprobe |
| Abgeleitete Größe als freie Variable, wenn ihre Abhängigkeit der Kern der Behauptung ist | Satz beweist Algebra über eine Größe, die es so nicht gibt (F11) | Beziehung als Hypothese oder endliches Modell mit ausdrücklichem Operator |
| `∃`-Satz, dessen Zeugen frei wählbare Zahlen ohne Bezug zu einer Definition sind | sagt nur „es gibt Zahlen ungleich null“ (F12) | Wert oder geschlossene Formel eines definierten Objekts |
| Ergebnis gegen eine Vorgabe oder gegen ein früheres Projektergebnis ohne zweite unabhängige Rechnung | der Fehler steckt meist in der eigenen Annahme (F13, F14) | zweiten Rechenweg ohne die strittige Formel; Widerspruch melden, nicht überschreiben |

## Werkzeugkasten

**Namensprobe** – nur als Entwurf, nie als Projektdatei:
```lean
import Mathlib

theorem namensprobe : True := by
  have _h1 := @Real.cos_sub
  trivial
```
`unknown identifier` oder `unknown constant` heißt: Den Namen gibt es nicht. Jede andere Meldung bestätigt ihn und
druckt meist seine Signatur, auch `failed to infer universe levels` bei universumspolymorphen Sätzen.

**Suche:** In einem Entwurf `exact?`, `apply?`, `rw?` oder `simp?` an die offene Stelle setzen. Die Ausgabe
`Try this: …` nennt den Ausdruck. In die endgültige Datei kommt der Ausdruck, nicht der Suchbefehl.

**Rezepte:**
- Polynomidentität: `ring`. Mit Nennern: `field_simp` (die `≠ 0`-Hypothesen müssen im Kontext stehen), danach `ring`
  nur, wenn noch ein Ziel offen ist.
- Unter Gleichungshypothesen: `linear_combination c₁ * h₁ + c₂ * h₂` mit vorher (etwa mit SymPy) bestimmten
  Koeffizienten. Ungleichungen: `linarith`, `nlinarith [sq_nonneg (a - b)]`, `positivity`.
- Ableitungen: `HasDerivAt`-Bausteine verketten, am Ende `convert … using 1` und `ring`.
- Mehr: `referenzen/taktiken-und-namen.md`; Fehlerbeispiele: `referenzen/fehlerkatalog.md`; Gegenproben im
  Einzelnen: `referenzen/gegenproben.md`.

**Lean-4-Fallen:** keine Lean-3-Syntax (`begin … end`, `λ x,`, `∑ i in s` – jetzt `∑ i ∈ s`); `λ`, `Π`, `Σ`, `π`
sind Syntax oder vergeben: als Namen `lam`, `Pi`, `Sig`, `p` verwenden, die Kreiszahl ist `Real.pi`; `mut` ist
reserviert. `push_neg` ist veraltet: `push Not at h`. Mehrere Taktiken auf demselben Ziel trennt `;` oder eine
neue Zeile – `<;>` nur, wenn die linke Taktik mehrere Ziele erzeugt. In Lean ist `x / 0 = 0` – Sätze mit Division brauchen `≠ 0`-Hypothesen, sonst sind sie aus dem falschen
Grund wahr. In ℕ ist `2 - 3 = 0` – in ℝ oder ℤ rechnen. Zahlentypen angeben: `(2 : ℝ)`, `((n : ℕ) : ℝ)`.

**Skripte (falls verfügbar):** `scripts/lean_ehrlichkeit.py DATEI` findet die verbotenen Muster statisch;
`scripts/lean_gegenprobe.py DATEI --satz NAME` erzeugt und prüft die Gegenproben A und B.

## Regeln der Prüfumgebung (Missum)

- Prüfen ausschließlich mit dem Prüfwerkzeug (`math.formalProof`, `operation=check`). Endgültige Sätze als Datei
  über `path`; Entwürfe, Namensproben und Gegenproben über `source`. Entwürfe zählen nie als Beleg.
- Unbenutzte Variablen und Hypothesen sind immer Fehler, ebenso jede Taktik nach geschlossenem Ziel. Reine
  Stilwarnungen (unbenutztes `simp`-Argument, `<;>` statt `;`, wirkungsloses `try`, veralteter Satzname) kommen je
  nach Einstellung als `styleHints` zurück, ohne die Annahme zu verhindern, oder zählen als Fehler (`styleWarnings`
  im Ergebnis sagt, was gilt). Behebe sie in beiden Fällen, wenn du die Datei ohnehin änderst.
- Verboten überall, auch in Kommentaren und Namen: die Zeichen `#`, `«`, `»` (schreibe „Nr. 3“, keine
  Markdown-Überschriften), `sorry`, `admit`, `axiom`, `set_option`, `macro`, `notation` und weitere Metabefehle
  sowie die Wörter `Lean`, `System`, `IO`, `constant`, `attribute`, `export`, `prefix`. Die Prüfung nennt Zeile und
  Spalte des Verstoßes. Nur `import Mathlib` – keine Importe anderer Projektdateien.
- Jede Datei beginnt mit dem Kopfblock `Beweis`, `Kapitel` (Nummer), `Baut auf`, `Aussage`. Die Aussagezeile ist
  ein Satz, der genau das Bewiesene nennt.

## Vor „fertig“

- [ ] Signatur entspricht der in Schritt 1 festgelegten Aussage, oder die Änderung ist gemeldet.
- [ ] Kein verbotenes Muster; `lean_ehrlichkeit.py` meldet keinen Fehler.
- [ ] Gegenproben A und B für jeden Hauptsatz gescheitert.
- [ ] KernelAccepted mit bestandenem Axiomenaudit, geprüft nach der letzten Änderung.
- [ ] Aussagezeile und Text nennen genau das Bewiesene; jeder genannte Satzname existiert.
- [ ] Jede Variable, die für eine abgeleitete Größe steht, ist in der Aussagezeile erklärt; ihre Formel ist
      unabhängig nachgerechnet.
- [ ] Kein Widerspruch zu einem früheren Ergebnis des Projekts oder zur Vorgabe des Auftrags; falls doch: zweiter
      Rechenweg liegt vor und die Abweichung ist gemeldet.
