# Arbeitsstand: Vertrag

`coding.updatePlan` speichert den Arbeitsplan des aktuellen Laufs. Der Plan ist
Buchführung: Er führt keine Projektarbeit aus und ist kein Erfolgsbeleg für
Dateiänderungen oder Tests.

## Kein Aufruf wird abgelehnt

Jeder Aufruf endet mit `success: true`. Missum speichert alles Verwertbare und
nennt unter `notes`, was angepasst wurde oder noch fehlt. Das Modell sendet dann
nur diese Angaben nach, nie den ganzen Plan.

| Gesendet | Ergebnis |
| --- | --- |
| neuer Eintrag ohne `status` | `pending` |
| gespeicherter Eintrag ohne `title` oder mit anderem Titel | Kriterien behalten ihren Originaltitel, Etappen übernehmen einen neuen |
| neuer Eintrag ohne `title` | Titel aus der `id` (falls sie ein Text ist), der Leitfrage, `nextStep` oder „Phase 3“; ein offener Eintrag ohne jeden Text wird nur unter `notes` genannt |
| Kriterium in `steps` oder Etappe in `acceptanceCriteria` | wird dort aktualisiert, wo es gespeichert ist |
| dieselbe neue `id` mit zwei Titeln | zwei Einträge, der zweite mit eigener `id` |
| mehrere Etappen `in_progress` | gespeichert; ein Hinweis nennt sie |
| unbekannte oder frühere Felder, Zahlen als Text, Listen als JSON-Text | werden gelesen, soweit sie einen Sinn ergeben |
| unveränderter Plan | `changed: false` und der Hinweis auf die offene Etappe |

Nur wer achtmal in Folge denselben Plan sendet, ohne dazwischen zu arbeiten,
beendet den Lauf (`CodingPlanProgressGuard`). Je Liste zeigt der Plan höchstens
64 Einträge; darüber verlassen ihn die ältesten abgeschlossenen.

Beispiel für einen neuen Schritt:
`{"steps":[{"id":"tests","title":"Regression prüfen","status":"in_progress"}]}`

Danach genügt:
`{"steps":[{"id":"tests","status":"completed"}]}`

Die Bestätigung enthält in `storedSteps` und `storedAcceptanceCriteria` immer den
vollständigen geordneten Plan.

## Beginn eines Laufs

Codex- und Science-Hauptläufe beginnen mit dem Plan. Weitere Werkzeuge dürfen im
selben Zug folgen; Missum führt den Planaufruf dann zuerst aus. Der Sitzungsvertrag
übernimmt Nachrichten und Befunde in einen Folgelauf, beginnt dessen Planlisten
aber leer (`MISSUM_CODING_RUN_PLAN_SCOPE`); offene Science-Pläne bleiben erhalten.
Im Planmodus steht der Plan in der Antwort: Der Aufruf wird angenommen, aber mit
`stored: false` nicht gespeichert. Ein Subagent führt seinen eigenen Plan, den der
Subagenten-Tab zeigt.

## Science-Etappen

`scienceStages` ergänzt Etappen um Leitfrage, Prüfstrategie, Voraussetzungen,
Prüfungen, offene Fragen, Blockaden und `outcome`. Alles wird gespeichert; nur der
Abschluss hat Bedingungen: `question`, `strategy` und `outcome` liegen vor, die
Voraussetzungen sind abgeschlossen, keine Blockade ist offen, geänderte Lean-Dateien
sind geprüft. Fehlt etwas, bleibt die gemeldete Etappe `in_progress`
(`completionPending`), `notes` enthält den fertigen Ergänzungsaufruf, und der nächste
Planaufruf mit den fehlenden Angaben schließt sie ab. Wird eine Voraussetzung wieder
geöffnet, gehen abhängige abgeschlossene Etappen auf `pending`.

## Weitere Felder

- `facts` und `rejectedHypotheses`: die letzten zwölf Befunde je Liste bleiben aktiv,
  ältere stehen im Journal.
- `nextStep` und `phase` werden übernommen. `phase=final` setzt weder Etappen noch
  Kriterien auf `completed`. `explanation` steht nur im Aufrufjournal.

Code: `CodingPlanInput` (Lesen), `CodingPlanList` (Zusammenführen),
`ScienceStagePolicy` (Science), `RunProcessor.WorkingPlan` (Ausführung).
Tests: `CodingPlanUpdateTests`, `CodingPlanSchemaTests`, `ScienceSkillTests`.
