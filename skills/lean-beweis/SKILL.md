---
name: lean-beweis
description: Lean-4-Beweise mit Mathlib treu formulieren, schrittweise beweisen und mit Gegenproben absichern. Verwenden, sobald eine Lean-Datei geschrieben oder geändert, eine mathematische Aussage formalisiert, ein Lean-Prüfergebnis (z. B. KernelAccepted) bewertet oder ein Lean-Satz in einem Text als Beleg genannt wird.
---

# Lean-Beweise: treu, schrittweise, gegengeprüft

Ein angenommener Beweis (KernelAccepted, nur die Axiome `propext`, `Classical.choice`, `Quot.sound`) zeigt
nur eines: **Der geschriebene Schluss folgt aus den geschriebenen Voraussetzungen.** Ob der Satz das ausdrückt, was
im Text behauptet wird, prüft der Kernel nicht. Die gefährlichsten Fehler sind deshalb Sätze, die kompilieren, aber
nichts oder weniger aussagen als behauptet. Dieser Skill verhindert das.

## Ablauf je Satz

1. **Aussage zuerst, Lean danach.** Schreibe in einem Satz auf, was gezeigt wird: Objekte, Voraussetzungen, Schluss.
   Bilde die Größen im Schluss aus Definitionen oder Formeln, die unabhängig vom Ergebnis feststehen (etwa eine
   allgemeine Bilanzformel, in die man einsetzt). Führe nie eine neue Definition ein, die das Ergebnis schon enthält.
2. **Signatur einfrieren.** Steht die Signatur, ändere sie nicht, nur damit ein Beweis gelingt: keine Hypothese
   hinzufügen, die den Schluss enthält; den Schluss nicht abschwächen; einen verlangten Satz nicht still durch einen
   leichteren ersetzen. Ist eine Änderung nötig, sag es und begründe es.
3. **Namen prüfen statt raten.** Erfundene oder veraltete Mathlib-Namen sind die häufigste Fehlerursache. Prüfe jeden
   Namen vor dem Gebrauch mit einer Namensprobe oder lass `exact?`, `apply?`, `rw?` in einem Entwurf suchen und
   übernimm den gefundenen Ausdruck wörtlich (siehe Werkzeugkasten).
4. **Schrittweise beweisen.** Schreibe ein bis zwei Taktiken, dann prüfen. Offene Ziele meldet der Compiler als
   `unsolved goals` mit dem aktuellen Zielzustand: Lies ihn und plane den nächsten Schritt danach. Behebe Fehler in
   dieser Reihenfolge: Syntax, Typen, offene Ziele, Linter. Hänge nach einem Fehler keine weiteren Taktiken an.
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
   der Metrik, Numerik). Nenne nur Satznamen, die in der Datei stehen. Ein nicht gelungener Beweis heißt „unbewiesen“.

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
| Begleitprüfungen, die immer bestehen (`or True`, feste Wahrheitswerte, dieselbe Gleichung zweimal) | Scheinprüfung | jede Prüfung rechnet, jede Gruppe hat eine Gegenprobe |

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

**Lean-4-Fallen:** keine Lean-3-Syntax (`begin … end`, `λ x,`); `λ` ist Syntax, als Name `lam` verwenden; `mut` ist
reserviert. In Lean ist `x / 0 = 0` – Sätze mit Division brauchen `≠ 0`-Hypothesen, sonst sind sie aus dem falschen
Grund wahr. In ℕ ist `2 - 3 = 0` – in ℝ oder ℤ rechnen. Zahlentypen angeben: `(2 : ℝ)`, `((n : ℕ) : ℝ)`.

**Skripte (falls verfügbar):** `scripts/lean_ehrlichkeit.py DATEI` findet die verbotenen Muster statisch;
`scripts/lean_gegenprobe.py DATEI --satz NAME` erzeugt und prüft die Gegenproben A und B.

## Regeln der Prüfumgebung (Missum)

- Prüfen ausschließlich mit dem Prüfwerkzeug (`math.formalProof`, `operation=check`). Endgültige Sätze als Datei
  über `path`; Entwürfe, Namensproben und Gegenproben über `source`. Entwürfe zählen nie als Beleg.
- Warnungen sind Fehler: keine unbenutzten Variablen oder Hypothesen, kein wirkungsloses `<;>`, `try` oder
  `simp`-Argument, keine Taktik nach geschlossenem Ziel.
- Verboten überall, auch in Kommentaren: das Zeichen `#`, `sorry`, `admit`, `axiom`, `set_option`, `macro`,
  `notation` und weitere Metabefehle sowie die Wörter `Lean`, `System`, `IO`, `constant`, `attribute`. Nur
  `import Mathlib`.
- Jede Datei beginnt mit dem Kopfblock `Beweis`, `Kapitel` (Nummer), `Baut auf`, `Aussage`. Die Aussagezeile ist
  ein Satz, der genau das Bewiesene nennt.

## Vor „fertig“

- [ ] Signatur entspricht der in Schritt 1 festgelegten Aussage, oder die Änderung ist gemeldet.
- [ ] Kein verbotenes Muster; `lean_ehrlichkeit.py` meldet keinen Fehler.
- [ ] Gegenproben A und B für jeden Hauptsatz gescheitert.
- [ ] KernelAccepted mit bestandenem Axiomenaudit, geprüft nach der letzten Änderung.
- [ ] Aussagezeile und Text nennen genau das Bewiesene; jeder genannte Satzname existiert.
