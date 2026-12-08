# Skill „lean-beweis“

Ein Agent Skill für KI-Modelle, die Lean-4-Beweise mit Mathlib schreiben, besonders für lokale Modelle. Er richtet
sich gegen die Fehler, die in einem echten Projekt aufgetreten sind: Sätze, die kompilieren und die Kernprüfung
bestehen, aber nichts oder weniger zeigen als behauptet. Dazu kommen die üblichen Compilerfehler wie erfundene
Mathlib-Namen.

## Inhalt

| Datei | Zweck |
|---|---|
| `SKILL.md` | Kern: Ablauf je Satz, verbotene Muster, Werkzeugkasten, Regeln der Prüfumgebung, Abschlussliste. Wird bei jedem Lauf mit Lean-Werkzeug geladen. |
| `referenzen/fehlerkatalog.md` | zehn echte Fehlerfälle mit Ursache, richtiger Form und Erkennung |
| `referenzen/gegenproben.md` | Gegenproben A (Schluss verschoben) und B (Hypothese entwertet), Durchführung, Grenzen |
| `referenzen/taktiken-und-namen.md` | Meldungen und ihre Behebung, Rezepte, 103 geprüfte Mathlib-Namen, Lean-4-Fallen |
| `scripts/lean_ehrlichkeit.py` | statische Prüfung ohne Lean: Regeln K1–K3, T1–T7, P1 (siehe Kopf des Skripts) |
| `scripts/lean_gegenprobe.py` | erzeugt die Gegenproben und prüft sie mit einem Lean-Befehl oder schreibt sie für ein Prüfwerkzeug |
| `scripts/selbsttest.py` | Selbsttest der Skripte an den Beispielen, ohne Lean |
| `beispiele/` | zwei fehlerhafte Beispieldateien und eine berichtigte |
| `INTEGRATION-PROMPT.md` | Beschreibung, wie der Skill gedacht ist, als Vorlage für die Einbindung |

## Schnellstart

```
python scripts/selbsttest.py
python scripts/lean_ehrlichkeit.py PFAD/ZU/lean --publikation Publikation.md --wurzel work
python scripts/lean_gegenprobe.py DATEI.lean --satz NAME --pruefbefehl "lake env lean -DwarningAsError=true {datei}" --arbeitsordner LEAN_PROJEKT --parallel 3
python scripts/lean_gegenprobe.py DATEI.lean --satz NAME --nur-erzeugen gegenproben/
```
Python 3.9 oder neuer, keine weiteren Pakete.

Ohne die Missum-Regeln (Kopfblock, Wortverbote) prüfen: `lean_ehrlichkeit.py --ohne-missum`.

## Geprüft

- Selbsttest bestanden.
- Statische Prüfung über die 226 Lean-Module des Projekts De-Broglie-Bohm: 5 Fehler, alle echt, in einem Modul,
  das den Schluss als Hypothese voraussetzt und zwei Hypothesen nur zum Schein bindet
  (`work/lean/Konsistenz/Wahrscheinlichkeit/FubiniConditions.lean`). Dazu 5 Warnungen und 28 Hinweise zum
  Nachsehen; Laufzeit etwa 4 s.
- Abgleich mit `Publikation.md` (Regel P1): 9 Warnungen, bei denen der Text einen Satz einer anderen Datei
  zuordnet als der, in der er steht (zum Teil echte Zuordnungsfehler, zum Teil Aufzählungen mehrerer Dateien),
  und 4 Hinweise auf Mathlib-Namen.
- Gegenproben mit Lean 4.30.0 und Mathlib `c5ea0035` (Warnungen als Fehler): Beim alten Satz
  `tor_ist_theta_bilanz` überlebt die Variante ohne Bohmsche Gleichung (Befund). Beim berichtigten Satz scheitern
  alle sechs Varianten.
- Alle 103 Namen in `taktiken-und-namen.md` in derselben Umgebung bestätigt.

## Einbindung

- **Missum:** siehe `INTEGRATION-PROMPT.md`.
- **Claude Code:** Ordner nach `.claude/skills/lean-beweis/` (Projekt) oder `~/.claude/skills/lean-beweis/` kopieren.
- **Andere Hosts mit Agent Skills:** Der Kopf von `SKILL.md` (`name`, `description`) folgt dem offenen
  Agent-Skills-Format.

## Quellen und Vorbilder

- Offizielle Agent Skills der Lean-Entwickler, besonders `lean-proof` (schrittweise, Fehlerreihenfolge):
  https://github.com/leanprover/skills
- Community-Paket `lean4-skills` (Aussage nicht ändern, Abnahme ohne `sorry` und nur Standardaxiome, Suche erst
  lokal): https://github.com/cameronfreer/lean4-skills
- `lean-lsp-mcp` (Zielzustand, Diagnosen, Namenssuche, `lean_verify`, `lean_minimal_hypotheses`):
  https://github.com/oOo0oOo/lean-lsp-mcp
- Erfundene Bezeichner als häufigste Compilerfehler von KI-Beweisern: https://arxiv.org/html/2604.23135 und
  https://arxiv.org/pdf/2602.01291
- Untreue und leere Formalisierungen, Abwehr durch eingefrorene Aussagen und Gegenkandidaten:
  https://arxiv.org/html/2606.29493v1, https://arxiv.org/pdf/2610.34490
