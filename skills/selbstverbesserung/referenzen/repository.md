# Landkarte des Repositorys

## Wo was liegt

| Ordner | Inhalt |
| --- | --- |
| `src\Missum.App` | Die Windows-App (WinUI 3, .NET 10). `Pages\` Oberfläche (der Chat ist `NativeAssistantPage.*.cs`, viele Teil-Dateien einer Klasse), `Controls\` eigene Steuerelemente, `Services\` Logik (Läufe, Werkzeuge, Einstellungen, Selbstverbesserung) |
| `src\Missum.Core` | Modelle, Verträge und der Katalog der Aktionen und Werkzeuge (`Extensions\ExtensionActionCatalog.cs`) |
| `src\Missum.Infrastructure` | SQLite-Speicher (Chats, Gedächtnis, Unternehmen) |
| `src\Missum.Ai.Contracts` | Verträge zwischen App und AI-Server (Läufe, Ereignisse, Werkzeugnamen). Eine Änderung hier betrifft beide Seiten |
| `src\Missum.Ai.Server.Core`, `src\Missum.Ai.Gateway` | Der Missum AI Server: Läufe (`Runs\`), Regeln der Modi (`Policies\`, `Coding\`), Werkzeugkatalog des Servers (`Runs\AgentToolCatalog.cs`) |
| `src\Missum.Skills`, `skills\` | Die Skills; `skills\<id>\` mit `SKILL.md` und `missum-skill.json` (Beschreibung in `docs\SKILLS.md`) |
| `src\ExtensionHost`, `extensions\` | Erweiterungen (Blender, Unreal) und ihr Prozess |
| `workers\` | Python-Worker des Stacks (Modell-Laufzeit, Bild, Medien, Sprache) |
| `windows\` | Skripte: bauen, prüfen, Stack, Selbstverbesserung (`README.md` dort) |
| `tests\Missum.Tests` | Tests der App (xUnit), `tests\Missum.Ai.Server.Tests` Tests des Servers |
| `docs\` | Beschreibungen und Prüfberichte; `artifacts\` Bauergebnisse (nicht versioniert) |

Skripte in `windows\`:

| Skript | Zweck | Für dich |
| --- | --- | --- |
| `smoke-part.ps1` | ein UI-Smoke in eigener Umgebung | ja |
| `build.ps1` | Portable-Build; ohne Parameter in die laufende Installation | nur mit `-PortableOutputDirectory artifacts\portable\<eigener Name>` |
| `smoke.ps1` | ganzer UI-Smoke mit Belegprüfung gegen einen Portable-Build | nur gegen den eigenen Ordner |
| `build-ai-stack.ps1`, `deploy-ai-stack.ps1`, `start-ai-stack.ps1`, `stop-ai-stack.ps1`, `update-ai-stack.ps1` | bauen und betreiben den laufenden AI-Stack | nein; der Kandidaten-Build baut den Stack isoliert |
| `self-improvement-broker.ps1`, `self-improvement-apply.ps1` | Build- und Übernahme-Broker | nicht aufrufen; ändern nur mit ihren Tests (`SelfImprovement*Tests`) |

## Die Selbstverbesserung selbst

| Teil | Ort |
| --- | --- |
| Werkzeuge, Anfrage an den Broker | `src\Missum.App\Services\SelfImprovementTool.cs` |
| Prüfung eines Kandidaten vor der Übernahme | `SelfImprovementCandidateValidator.cs` |
| Übernahme, Wiederaufnahme | `SelfImprovementApply.cs`, `windows\self-improvement-apply.ps1` |
| Build-Broker | `windows\self-improvement-broker.ps1` |
| Beschreibung, Grenzen | `docs\SELF-IMPROVEMENT-APPLY.md` |

## Checklisten

**Verhalten der App ändern**

1. Aufrufer und Tests der Stelle suchen (`coding.search` nach dem Namen der Methode und nach dem Text der Oberfläche).
2. Ändern; Unit-Test ergänzen oder anpassen.
3. Sichtbares Verhalten: Smoke der Oberfläche anpassen und fahren.
4. Neuer Text der Oberfläche: Übersetzung in `NativeText.English.cs`.

**Neues Werkzeug für die KI**

1. Beschreibung und Schema im Katalog (`ExtensionActionCatalog.cs` für Werkzeuge der App, `AgentToolCatalog.cs` für
   Werkzeuge des Servers). Namen klein mit Punkt (`bereich.aktion`), Beschreibung höchstens 300 Zeichen.
2. Ausführung in der App (`LocalToolBroker*.cs`) oder im Server (`AgentToolExecutor.cs`), mit Prüfung der Argumente.
3. Sperren bedenken: ChatGPT-Läufe sind nur lesend; Unternehmensläufe bekommen nur, was ihre Liste nennt, und nie
   etwas, das Missum liest oder ändert.
4. Tests: Katalog (Zahl und Namen), Ausführung, Sperren. Anleitung für die KI in einem Skill, nicht im Code.

**Vertrag zwischen App und Server ändern** (`Missum.Ai.Contracts`)

1. Neue Felder optional und mit Standardwert: die alte App muss mit dem neuen Server reden können und umgekehrt,
   weil eine Übernahme zurückgerollt werden kann.
2. Beide Seiten und beide Testprojekte anpassen.
3. Die Protokollversion (1.0) bleibt; eine Änderung, die sie bräche, bespreche erst mit dem Nutzer.

**Datenbank ändern**

1. Schema nur vorwärts und so, dass ein Rollback der App die Daten wieder lesen kann (die Übernahme spielt bei
   einem Fehler die gesicherten Datenbanken zurück; nach einer erfolgreichen Übernahme gibt es keinen Weg zurück).
2. Migration mit Test auf einer Datenbank des alten Stands.

**Skill ändern oder anlegen**

1. `skills\<id>\SKILL.md` und `missum-skill.json`; Marker bei jeder Änderung erhöhen.
2. `SkillCatalogTests` (Liste der Skills, Marker) anpassen; `docs\SKILLS.md` ergänzen.

**Build, Prüfung oder Übernahme ändern**

1. Skript und zugehörige Tests zusammen ändern (`SelfImprovementApplyBrokerTests`, `…StackTests`, `…ResumeTests`,
   `SelfImprovementCandidateValidatorTests`).
2. `docs\SELF-IMPROVEMENT-APPLY.md` nachziehen.
3. Bedenke, wer das Skript ausführt: der Broker kommt aus der installierten App, die Bau- und Prüfskripte aus dem
   Schnappschuss.

## Regeln im Code

- Analyzer-Warnungen brechen den Build ab. Häufig: ungenutzte Variablen und Parameter, fehlendes
  `ConfigureAwait(false)` in Diensten, Vergleiche von Zeichenketten ohne `StringComparison`, zu allgemeine `catch`.
- Dateien behalten ihre Zeilenenden (CRLF oder LF) und ihr BOM. Ein Werkzeug, das die ganze Datei neu schreibt,
  darf beides nicht ändern; sonst zeigt `coding.gitDiff` die ganze Datei als geändert.
- Oberfläche: Arbeit am UI-Thread klein halten; lange Arbeit asynchron, Ergebnis über den Dispatcher zurück.
- Dienste der App bekommen ihre Abhängigkeiten über den Konstruktor; Tests bauen sie mit `TestEnvironment` auf.
- `TestEnvironment.CreateAsync()` startet aus einer einmal je Testprozess migrierten Datenbank-Vorlage. Tests
  und Smokes nutzen immer diese Vorlage statt einer frisch migrierten Datenbank; nur Migrationstests bauen ihre
  Datenbank von Hand.
