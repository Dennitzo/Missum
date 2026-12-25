# Modell-Brücke: ein zweites Gateway, an dem ein Agent das AI-Modell ist

Die Modell-Brücke stellt ein vollständiges zweites Missum-Gateway bereit, dessen „Modell“ kein
lokales Sprachmodell ist, sondern ein Agent (zum Beispiel Claude Code), der jede Modellanfrage
liest und von Hand beantwortet. Damit lassen sich Werkzeuge, Skills und Laufregeln genau so
erleben, wie die lokale AI sie erlebt – ohne echten AI-Lauf, ohne GPU und ohne das installierte
Gateway des Nutzers anzufassen.

Alles liegt unter `tools/model-bridge/`. Laufzeitdaten liegen unter `artifacts/model-bridge/`
(von Git ausgenommen).

## Aufbau

```
Missum (isolierte Instanz aus artifacts\portable-smoke)
   │  http://127.0.0.1:18090            ASSISTANT_GATEWAY_URL
   ▼
Gateway-Container  missum-ai-bridge-gateway   (Image missum-ai/gateway-bridge:dev, Arbeitsstand)
   │  http://host.docker.internal:18191  MISSUM_AI_MODEL_RUNTIME_URL
   ▼
bridge.py  (llama.cpp-Router nachgebildet, nur 127.0.0.1:18191 und :18192)
   │  artifacts\model-bridge\state\requests\NNNN.json   ← Anfrage wartet
   ▼
ctl.py     (der Agent liest die Anfrage und schreibt responses\NNNN.json)
```

Daneben läuft `missum-ai-bridge-media`, weil `media.analyze` Bilder über den Media-Worker
dekodiert. Sprache, Bilderzeugung, SearXNG und Caddy gibt es an diesem Gateway nicht.

| Was | Wert |
| --- | --- |
| Compose-Projekt | `missum-ai-bridge` (das installierte heißt `missum-ai-stack`) |
| Gateway | `http://127.0.0.1:18090` |
| Brücke (Modell-Runtime / Steuerport) | `127.0.0.1:18191` / `127.0.0.1:18192` |
| Modell-ID | `coding/Agent-Bridge~external` (Rollen general, coding, vision; 262 144 Token Kontext) |
| Gateway-Daten | `artifacts\model-bridge\data` |
| Anfragen und Antworten | `artifacts\model-bridge\state\{requests,responses,images}` |
| Profil der isolierten App | `artifacts\model-bridge\profile\Data` |
| Laufordner | `artifacts\model-bridge\runs\<Zeitstempel>` |

## Schnellstart

```powershell
# 1. Brücke und zweites Gateway starten (baut das Image beim ersten Mal)
powershell -NoProfile -ExecutionPolicy Bypass -File tools\model-bridge\start.ps1

# 2. Eine isolierte Missum-Instanz mit einem Auftrag starten
powershell -NoProfile -ExecutionPolicy Bypass -File tools\model-bridge\run-scenario.ps1 `
    -Tool "Unreal Engine" -Workspace "C:\Pfad\zum\UnrealProjekt" `
    -PromptFile artifacts\model-bridge\prompts\auftrag.txt -FollowUps -InstallUnreal

# 3. Als Modell arbeiten
python -X utf8 tools\model-bridge\ctl.py wait
python -X utf8 tools\model-bridge\ctl.py respond 2 --call unreal.status "{}" --wait
```

`start.ps1` weigert sich, die Ports 8080 bis 8082 zu verwenden, und fasst das installierte
Gateway nie an. `-Rebuild` baut das Gateway-Image neu, `-Fresh` leert Anfragen und Antworten.

## Als Modell antworten (`ctl.py`)

| Befehl | Wirkung |
| --- | --- |
| `wait [--timeout 540] [--limit 6000] [--full]` | wartet auf die nächste offene Anfrage und zeigt nur die Nachrichten, die seit der vorigen Anfrage neu sind |
| `status` | alle Anfragen mit Zustand |
| `show N --tools` | Namen aller angebotenen Werkzeuge |
| `show N --tool unreal.asset` | Beschreibung und Schema genau so, wie das Modell sie sieht |
| `show N --message I` | eine Nachricht ungekürzt (0 = Systemprompt) |
| `respond N --text "…"` | Textantwort, beendet den Zug |
| `respond N --call WERKZEUG JSON [--call …] [--wait]` | Werkzeugaufrufe; `--wait` wartet danach gleich auf die Folgeanfrage |
| `respond N --stdin` | vollständige Antwort als JSON: `{"content": "…", "reasoning": "…", "tool_calls": [{"name": "…", "arguments": {…}}]}` |

Werkzeugnamen dürfen logisch geschrieben werden (`unreal.asset`, `coding.updatePlan`); `ctl.py`
bildet sie auf den Transportnamen der Anfrage ab (`missum_unreal_asset_a8fab9cb`) und lehnt
Namen ab, die in dieser Anfrage nicht angeboten sind (`--force` sendet trotzdem).

Bilder in einer Anfrage (Anhänge und geladene Bilder im Gespräch, Computer-Use-Beobachtungen) legt
die Brücke als Datei unter `state\images\` ab; in der Anfrage steht dann `bridge-image://…`.
Die Datei mit dem Lesewerkzeug ansehen und die Bildfrage wie ein Vision-Modell beantworten.

Die Brücke hält die Verbindung mit SSE-Kommentaren offen; das Gateway hat für Modellantworten
keine Leerlaufgrenze. Eine Anfrage darf also beliebig lange offen bleiben.

## Szenario und Folgeaufträge

`run-scenario.ps1` startet `artifacts\portable-smoke\win-x64\Missum Labs.exe` mit eigenem
Datenprofil, wählt das Werkzeug im echten „+“-Menü, sendet den Auftrag und kehrt sofort zurück.
Die Instanz startet und stoppt weder Docker noch llama.cpp.

| Parameter | Bedeutung |
| --- | --- |
| `-Tool` | Menüeintrag: `Unreal Engine`, `Blender`, `Computer-Use` oder `none` (Webseiten im Missum-Browser kann jeder Lauf auch ohne Auswahl bedienen) |
| `-ActionId` | Aktion hinter dem Menüeintrag einer Programmintegration (für Unreal automatisch `com.missum.unreal/edit`) |
| `-Workspace` | vorhandener Projektordner; ohne ihn entsteht ein leerer Ordner im Laufordner |
| `-Prompt` / `-PromptFile` | der Auftrag |
| `-FollowUps` | Sitzung offen halten; weitere Aufträge mit `send-prompt.ps1` |
| `-InstallUnreal` | packt `extensions\unreal` aus dem Arbeitsstand, signiert das Paket und legt es ins isolierte Profil |
| `-Minutes` | Laufgrenze der Instanz (Standard 240) |

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\model-bridge\send-prompt.ps1 -Prompt "Jetzt noch …"
powershell -NoProfile -ExecutionPolicy Bypass -File tools\model-bridge\send-prompt.ps1 -End
```

Im Laufordner entstehen `scenario-progress.txt` (Fortschritt), `turn-N.json` (Antwort und alle
Werkzeugschritte je Auftrag), `screen-N.png` (Fensteraufnahmen) und am Ende
`scenario-report.json`.

## Was nach welcher Änderung neu gebaut werden muss

| Geändert | Nötig |
| --- | --- |
| Gateway (`src/Missum.Ai.*`), Skills (`skills/`, `src/Missum.Skills`) | `start.ps1 -Rebuild` – Skills liegen im Gateway-Image |
| App (`src/Missum.App`, `src/Missum.Core`) | `windows\build.ps1 -PortableOutputDirectory …\artifacts\portable-smoke\win-x64`, danach `run-scenario.ps1` |
| Unreal-Erweiterung (`extensions/unreal`, `src/Missum.UnrealAdapter`) | `run-scenario.ps1 -InstallUnreal` (neue Instanz; ein laufender Editor behält die alte Laufzeit) |

## Regeln

- Das installierte Gateway (`missum-ai-stack`, Ports 8080 bis 8082) und das Missum des Nutzers
  bleiben unberührt. Geschlossen werden nur Prozesse aus `artifacts\portable-smoke`; vorher den
  Pfad des Prozesses prüfen.
- Einen von Missum gestarteten Unreal-Editor regulär beenden (über den Kanal oder das Fenster),
  nie mit `taskkill /F`.
- Die Brücke lauscht nur auf 127.0.0.1; es ist keine Firewall-Freigabe nötig.
- Ein fremdes Unreal-Projekt als Vorlage: Testkarten in einem eigenen Ordner anlegen
  (`/Game/MissumTest/…`), vorhandene Karten nicht speichern.

## Nach Änderungen am Code

| Geändert | Nötig |
| --- | --- |
| Gateway (`src/Missum.Ai.Server.*`) oder `skills/` | `start.ps1 -Rebuild` (Skills liegen im Gateway-Image) |
| App (`src/Missum.App`, `src/Missum.Core`) | isolierte Instanz mit `send-prompt.ps1 -End` schließen, dann `windows\build.ps1 -PortableOutputDirectory …\artifacts\portable-smoke\win-x64`; der Build bricht sonst am belegten Ausgabeordner ab |
| Unreal-Erweiterung (`extensions/unreal`, `src/Missum.UnrealAdapter`) | Version in `extension.json` und `RUNTIME_VERSION` erhöhen, dann `run-scenario.ps1 -InstallUnreal`. Ein Paket mit unveränderter Version bleibt in `pending` liegen und der alte Adapter aktiv. Ein noch offener Testeditor behält die alte Laufzeit und wird vorher über den Kanal geschlossen |

### Unreal: Engine-Version des Testprojekts

Welche Engine startet, bestimmt allein `EngineAssociation` in der `.uproject` (`"5.8"`, `"5.9"`); die Brücke
und `run-scenario.ps1` brauchen dafür keinen Schalter. `unreal.status` nennt Version und Changelist,
`unreal.connect` zusätzlich `editorFeatures` mit `graphDslDialect` (`palette` in UE 5.8, `reference` ab
UE 5.9) und den geladenen Toolsets (UE 5.9: rund 120 ohne Zusatz).

- Der erste Start nach einem Engine-Wechsel dauert mehrere Minuten (Shader, Derived Data); `ctl.py wait`
  bleibt so lange bei `unreal.connect` stehen.
- Liegen Engine und Projekt auf demselben Laufwerk, meldet der Editor den Projektpfad relativ. Die Laufzeit
  schreibt ihn seit 0.7.0 absolut in die Startquittung; mit älteren Paketen hängt `unreal.connect` unter
  UE 5.9, bis der Lauf abbricht.
- Die Graph-DSL unterscheidet sich je Version. Antworten für `unreal.blueprint` mit `dsl.write` erst nach
  `dsl.read`/`dsl.docs` schreiben und die Schreibweise von dort übernehmen.

Eine Aufnahme mit `unreal.view.capture` löst am Gateway sofort eine Bildanfrage aus (ein Bild
je Ansicht, Prompt mit Lagebeschreibung und Erwartung). Sie erscheint in `ctl.py wait` wie jede
andere Anfrage, bevor die eigentliche Modellrunde mit dem Ergebnis der Aufnahme folgt. Die
Antwort schließt mit der Zeile `URTEIL: …`, die der Prompt verlangt.

## Beenden

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\model-bridge\stop.ps1
```

`stop.ps1` fährt nur das Compose-Projekt `missum-ai-bridge` herunter und beendet die Brücke.
`-RemoveData` löscht zusätzlich `artifacts\model-bridge`.

## Nachgebildetes Protokoll

Die Brücke bildet den llama.cpp-Router so weit nach, wie `ModelRuntimeClient` ihn nutzt:

- `GET /v1/models` – ein geladenes Modell mit den Tags `missum-context-train:<n>` und
  `missum-vision:projector`; die ID muss mit `coding/`, `vision/` oder `embedding/` beginnen.
- `GET /props` – `default_generation_settings.n_ctx`.
- `POST /v1/chat/completions` – OpenAI-kompatibel, gestreamt (SSE mit `reasoning_content`,
  `content`, `tool_calls`, `usage`, `timings`) oder als JSON.
- `POST /v1/chat/completions/input_tokens` – Schätzung (Zeichen/3, 1200 je Bild).
- `POST /models/load|unload`, Steuerport `/sessions/*` und `/placement/plan` – harmlose
  Antworten, damit das Gateway seine Sitzungs- und Platzierungslogik überspringt.

Anfragekörper kommen vom Gateway „chunked“; Werkzeugnamen sind transportkodiert.
