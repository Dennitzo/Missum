# Skills in Missum

Alle Skills liegen zentral im Ordner `skills/` im Repo-Stamm. Jeder Skill ist ein eigener Ordner im
Agent-Skills-Format (`SKILL.md` mit `name`/`description` im YAML-Kopf, dazu optional `referenzen/`, `scripts/`,
`beispiele/` …) und hat eine Datei `missum-skill.json`:

```json
{
  "id": "lean-beweis",
  "title": "Lean-Beweis",
  "description": "Eine Zeile für die Karte in den Einstellungen.",
  "icon": "lean",
  "marker": "MISSUM_LEAN_BEWEIS_SKILL_V2",
  "entry": "SKILL.md",
  "activation": { "tools": ["math.formalProof"], "toolPrefixes": [] },
  "readable": ["referenzen/", "beispiele/"]
}
```

- **Gefunden:** Das Projekt `src/Missum.Skills` bettet den ganzen Ordner ein (`SkillCatalog`). App und Missum AI
  Server lesen dieselbe Kopie; das Gateway-Image kopiert `skills/` mit.
- **Genutzt:** Bietet ein Lauf ein Werkzeug aus `activation`, fügt der Server den Skill (ohne YAML-Kopf) einmal je
  Unterhaltung als eigene Systemnachricht ein (`SkillInjection`). Der Marker verhindert doppeltes Laden; ein
  geänderter Skill bekommt einen neuen Marker. `activation.workflowProfile` (Science) lädt mit eigenen Regeln.
- **Referenzen:** Dateien unter `readable` liest die KI bei Bedarf mit `skill.read`, statt sie jedes Mal zu laden.
- **Angezeigt:** Einstellungen → Skills listet jeden Skill als Karte; ein Skill öffnet seine Seite mit Text und
  Dateien.

Ein neuer Skill braucht nur seinen Ordner mit `missum-skill.json`; der Marker muss eindeutig sein und steigt bei
jeder Änderung am Skill. `INTEGRATION-PROMPT.md` (Einbindungsauftrag) bleibt im Ordner, wird aber nicht eingebettet.

## Lean-Beweis

`skills/lean-beweis/` stammt aus dem Projekt De-Broglie-Bohm; geändert ist nur der Hilfetext von
`scripts/lean_gegenprobe.py` (Variante B: `(h : (P) ∨ True)`, Marker V2). Missum ergänzt:

- `scripts/lean_ehrlichkeit.py` läuft im isolierten Lean-Runner nach jedem Schreiben einer `.lean`-Datei
  (Ergebnis unter `leanEhrlichkeit`) und vor jeder Prüfung über `path`. FEHLER verhindern KernelAccepted und
  halten die Etappe offen. Beim Schreiben von `Publikation.md` läuft der Abgleich der Satznamen (Regel P1).
- `scripts/lean_gegenprobe.py` läuft über `math.formalProof` mit `operation=counterCheck`, `path` und `theorems`
  (Lean 4.30.0 mit Mathlib, Warnungen als Fehler).
- Ein ORIGINAL, das schon nicht besteht, macht die Gegenprobe ungültig (`invalidCounterChecks`, kein Befund);
  ein Satzname in `theorems`, den die Datei nicht deklariert, wird vor dem Lauf mit den deklarierten Namen abgelehnt.
- Etappenregeln: Eine von der Ehrlichkeitsprüfung gesperrte Datei bleibt ungeprüft. Mit dem Schalter „Gegenprobe
  für jede Lean-Datei verlangen“ (Einstellungen → Skills, standardmäßig an) braucht jede seit ihrer letzten
  Gegenprobe geschriebene oder geänderte Lean-Datei eine gültige Gegenprobe. Ein FEHLER im Satznamen-Abgleich
  (P1) sperrt Etappen mit Publikationsprüfung.
- Die Compilerausgabe kommt auch bei Erfolg zurück (`compilerMessages`, etwa „Try this“ von `exact?`).
- Im Science-Skill gilt: endgültige Sätze nur über `path`; Entwürfe, Namensproben und Gegenproben über `source`.
