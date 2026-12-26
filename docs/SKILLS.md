# Skills in Missum

Alle Skills liegen zentral im Ordner `skills/` im Repo-Stamm. Jeder Skill ist ein eigener Ordner im
Agent-Skills-Format (`SKILL.md` mit `name`/`description` im YAML-Kopf, dazu optional `referenzen/`, `scripts/`,
`beispiele/` …) und hat eine Datei `missum-skill.json`. Ein Skill gehört zu seinen Werkzeugen:

```json
{
  "id": "lean-beweis",
  "title": "Lean-Beweis",
  "description": "Eine Zeile für die Karte in den Einstellungen und für den Skill-Index.",
  "icon": "lean",
  "marker": "MISSUM_LEAN_BEWEIS_SKILL_V5",
  "entry": "SKILL.md",
  "tools": ["math.formalProof"],
  "modes": ["codex", "claude-science"],
  "detect": [],
  "readable": ["referenzen/", "beispiele/"]
}
```

- **Felder:** `tools` nennt die Werkzeuge des Skills, als genaue Namen oder Präfixe wie `blender.*`. `modes` nennt
  die Modi, in denen die App diese Werkzeuge von sich aus anbietet (`chatgpt`, `codex`, `claude-science`;
  leer heißt alle). `detect` nennt Dateimuster direkt im Projektordner (etwa
  `*.uproject`, `*.blend`), bei denen die App die Werkzeuge im Codex-Modus empfiehlt; das ist eine Empfehlung, nie
  eine Einschränkung. `preload: true` lädt den vollen Text ab Start (die Rolle eines Modus).
  `workflowProfile` bindet einen Skill mit eigenen Laderegeln an einen Modus (Science: `claude-science-v1`).
- **Gefunden:** Das Projekt `src/Missum.Skills` bettet den ganzen Ordner ein (`SkillCatalog`). App und Missum AI
  Server lesen dieselbe Kopie; das Gateway-Image kopiert `skills/` mit.
- **Genutzt, in zwei Stufen:** Bietet ein Lauf Werkzeuge eines Skills an, steht der Skill in einem kurzen Index
  (Titel, Werkzeuge, Zweck). Den vollen Text (ohne YAML-Kopf) fügt der Server mit dem ersten Aufruf eines seiner
  Werkzeuge als eigene Systemnachricht ein (`SkillInjection`). Ein ändernder erster Aufruf wird dafür einmal
  zurückgestellt und danach wiederholt, ebenso das erste `video.generate`, weil ein Video Minuten rechnet; ein lesender
  läuft, und der Text folgt vor dem nächsten Zug. Der Marker
  verhindert doppeltes Laden; ein geänderter Skill bekommt einen neuen Marker.
- **Referenzen:** Dateien unter `readable` liest die KI bei Bedarf mit `skill.read`, statt sie jedes Mal zu laden.
- **Angezeigt:** Einstellungen → Skills listet jeden Skill als Karte; ein Skill öffnet seine Seite mit Text und
  Dateien.

Ein neuer Skill braucht nur seinen Ordner mit `missum-skill.json`; der Marker muss eindeutig sein und steigt bei
jeder Änderung am Skill. `INTEGRATION-PROMPT.md` (Einbindungsauftrag) bleibt im Ordner, wird aber nicht eingebettet.

## Selbstverbesserung

`skills/selbstverbesserung/` gehört zu den Werkzeugen `selfimprovement.*` (auf dem Server `selfImprovement.*`) und
gilt nur im Codex-Modus des Missum-Projekts. Der Skill ist `preload`: seine Regeln gelten, bevor der erste Build
startet (klein arbeiten, selbst bauen und gefiltert testen, erst dann `selfimprovement.build`).

- `SKILL.md`: Verbote (laufende Installation, Stack und Nutzerdaten bleiben unberührt; keine Prüfung wird
  abgeschaltet), der Ablauf bis zur Übernahme, der Umgang mit Smokes (wer hat recht, Smoke oder Produkt; ein
  veralteter Smoke prüft danach dieselbe Absicht am neuen Aufbau), Regeln des Repositorys, Bericht an den Nutzer.
- `referenzen/smokes.md`: wie Smokes laufen, die Szenarien, Aufbau eines Smokes, der Chatverlauf im Smoke und
  Fehlerbilder mit Ursache. `referenzen/bauweg.md`: Schritte des Kandidaten-Builds, Status lesen, typische Fehler,
  Ergebnisse der Übernahme. `referenzen/repository.md`: Landkarte und Checklisten. Gelesen mit `skill.read`.
- `windows/smoke-part.ps1` ist das Werkzeug dazu: ein einzelner UI-Smoke (oder der ganze) in eigener Umgebung unter
  `%TEMP%\Missum-Smoke`, mit Liquid Glass, ohne echte Mauseingabe; Belege unter
  `artifacts\validation\smoke-part\<name>`, Exit-Code 1 bei Fehlschlag.

## Lean-Beweis

`skills/lean-beweis/` stammt aus dem Projekt De-Broglie-Bohm und ist seit V5 auf lokale Modelle und auf Missum
zugeschnitten: feste Reihenfolge, Taktik nach Zielform, eine Tabelle „Meldung | Tu das“.

- **Eine Quelle:** Das Gateway liest die Tabelle „Meldung | Tu das“ aus `SKILL.md` und schreibt die passende Zeile zu
  jedem Fehler (`LeanResultProjection`). Der Kopf der Tabelle darf nicht umbenannt werden; der Text in Backticks ist
  der Suchtext.
- **Ergebnis für das Modell:** Urteil, Fehler mit Ziel, bewiesene Aussagen und Gegenproben als Text. Der vollständige
  Beleg (Hashes, Läufe, Vorbereitung) bleibt in der Datenbank, in der App und in den Nachweisen.
- `math.formalProof`: `check` mit `source` ist ein Entwurf und nie ein Beleg; `check` mit `path` prüft die endgültige
  Datei; `search` nennt Mathlib-Namen mit Signatur (`scripts/lean_suche.py`); `counterCheck` wiederholt Gegenproben.
- `scripts/lean_ehrlichkeit.py` läuft im isolierten Lean-Runner nach jedem Schreiben einer `.lean`-Datei
  (Ergebnis unter `leanEhrlichkeit`) und vor jeder Prüfung über `path`. FEHLER verhindern KernelAccepted und
  halten die Etappe offen. Beim Schreiben von `Publikation.md` läuft der Abgleich der Satznamen (Regel P1).
- `scripts/lean_gegenprobe.py` läuft neben jeder Prüfung über `path` mit (`lean.gegenproben`). Befunde sind Hinweise,
  sie verhindern KernelAccepted nicht.
- Etappenregeln: Eine gesperrte oder seit ihrer letzten Änderung nicht angenommene Lean-Datei hält die Etappe offen.
  Bleibt ein Satz unbewiesen, nennt die Ablehnung den Ausweg: offenen Satz aus der Datei nehmen und „unbewiesen“ nennen.
- Der Skill lädt mit dem ersten Aufruf von `math.formalProof` und schon vor dem ersten Schreiben einer `.lean`-Datei.
- `LeanSkillLiveTests` schicken die Lean-Blöcke aus `SKILL.md` und `referenzen/taktiken-und-namen.md` durch Lean.
