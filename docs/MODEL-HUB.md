# Model Hub

Der fünfte Modus neben ChatGPT, Codex, Claude Science und Claude Meetings. Er zeigt die neuesten
**unsloth-GGUF-Modelle** von Hugging Face und lädt sie so herunter, dass Missums lokaler Modellserver sie findet.
Es gibt kein Eingabefeld und keine Sitzungen (der Modus hält intern eine verborgene Platzhalter-Sitzung, Migration 61).

## Aufbau

| Bereich | Inhalt |
|---|---|
| Linke Seitenleiste | Suche „Unsloth-Modelle suchen“, darunter „Neueste Unsloth-Modelle“: Name und Datum (vor 2 Tagen), sonst keine Statistiken. Ein Punkt zeigt „lädt“ (blau) oder „heruntergeladen“ (grün). „Weitere laden“ blättert weiter. |
| Kopf des Hauptfensters | Download-Ordner, deutlich hervorgehoben, mit „Ändern …“ und „Öffnen“. Daneben „Vom Gateway erkannt“ oder „Nicht im AI-Modellordner“ mit „Als AI-Modellordner verwenden“, dazu die erkannte Hardware. |
| Hauptfenster | Titel (Repository, Aktualisierung, Basismodell), dann die vollständige Liste aller GGUF-Quantisierungen mit Größe, Eignung und Aktion, darunter die Modellbeschreibung von Hugging Face. |
| Rechte Seitenleiste | Nur Downloads (Fortschritt in %, GB, Geschwindigkeit, Restzeit; Pausieren, Fortsetzen, Abbrechen) und Fehler mit „Erneut versuchen“. |

## Hugging Face

- **Liste:** `api/models?author=unsloth&filter=gguf&sort=lastModified&direction=-1`. Weitere Seiten kommen über den
  `Link`-Header; die Suche hängt `&search=` an.
- **Details:** `api/models/{repo}` liefert Commit, `gguf` (Parameter, Kontext) und das Basismodell. Alle Dateien mit Größe
  und LFS-SHA-256 kommen aus `api/models/{repo}/tree/{commit}?recursive=true`.
- **Beschreibung:** `{repo}/raw/{commit}/README.md` ohne YAML-Front-Matter. Markdig rendert sie (GitHub-Markdown mit HTML)
  in einem WebView2 (`ModelHubReadmeView`). Relative Bilder laden aus dem Repository; Links öffnen im Standardbrowser.
  Die Höhe folgt dem Inhalt, und hell oder dunkel folgt dem App-Theme.
- Anonym, mit User-Agent `Missum/<Version>`. Bei 429 wartet der Client und versucht es erneut.

## Quantisierungen (`ModelHubQuantizations`)

- Einzeldateien im Wurzelordner (`Model-Q4_K_M.gguf`), Ordner pro Quantisierung (`UD-Q2_K_XL/…`) und geteilte Dateien
  (`-00001-of-00004.gguf`) werden zu einer Zeile. Geteilte Modelle erscheinen nur, wenn alle Teile vorhanden sind.
- `mmproj` (Vision) wird mitgeladen. Dabei gilt die nächste Ebene vom Modellordner aufwärts, F16 vor BF16.
- **Nicht aufgeführt** sind:
  - Entwurfsmodelle für spekulatives Dekodieren (`mtp`, `dspark`, `eagle`, `draft`);
  - `imatrix`-Dateien;
  - `Mainline_Support/`.

## Vorhandene Modelle und Updates

- **Ordner-Scan:** Der Download-Ordner wird nach unsloth-Repositories durchsucht (`LocalHubModels`), beim Öffnen, nach einem
  Ordnerwechsel und nach jedem Download. Ohne Suche stehen sie oben unter „Im Download-Ordner“; in der Liste markiert sie
  ein grüner Punkt.
- **Knopf pro Quantisierung** (`ModelHubVersions`):
  - **Herunterladen:** Keine Modelldatei dieser Quantisierung liegt im Ordner.
  - **Vorhanden:** ausgegraut, ohne Aktion. Alle Dateien liegen im Snapshot des aktuellen Commits, oder in einem älteren
    Snapshot, dessen Dateien laut Hugging Face dieselben SHA-256-Prüfsummen haben wie heute. Eine andere
    Vision-Projector-Variante (z. B. `mmproj-BF16` statt `mmproj-F16`) zählt mit.
  - **Aktualisieren:** Die Kopie ist älter (andere Prüfsumme oder Größe) oder unvollständig. Das Update lädt in den Snapshot
    des aktuellen Commits. Unveränderte Dateien werden per Hardlink übernommen (auf anderen Laufwerken kopiert), nur
    geänderte werden geladen. Danach **ersetzt** die neue Version die alte (`ModelHubVersionCleanup`, siehe unten).
- **Alte Version ersetzen:** Erst wenn der neue Snapshot vollständig und geprüft ist, löscht der Download-Dienst die
  Kopien derselben Quantisierung in den anderen Snapshots desselben Repositorys im selben Download-Ordner:
  - Als Kopie gilt die Quantisierung mit demselben Label oder denselben Modelldateipfaden. So werden auch umbenannte
    oder anders geteilte (`-of-00003` statt `-of-00002`) und unvollständige Kopien erkannt.
  - Vision-Projector und MTP-Entwurf teilen sich alle Quantisierungen eines Snapshots. Sie gehen erst mit dessen letztem
    Modell. Ein leerer Snapshot wird entfernt. Von huggingface_hub verlinkte Blobs gehen, sobald kein Snapshot mehr auf
    sie zeigt.
  - Dateien, die ein noch laufendes Update übernehmen will, bleiben bis zu dessen Ende liegen.
  - Hat die Runtime die alte Version geladen, lässt Windows sie nicht löschen. Der Dienst merkt sich die Dateien
    (`PendingRemoval` in `downloads.json`) und versucht es im Leerlauf jede Minute und nach jedem Start erneut.
  - Die Download-Karte zeigt „Alte Version ersetzt · 12,4 GB frei“. Per Hardlink übernommene Dateien zählen dabei nicht
    als frei, sie liegen ja weiter im neuen Snapshot.
  - Einstellungen, die die alte Katalog-Id nennen, wandern zur neuen: ausgewähltes Modell, Kontextlimit und
    Reasoning-Stufe. Das geschieht nur, wenn der Download-Ordner der AI-Modellordner ist. Sonst könnte die alte Id noch
    eine andere Kopie meinen.
  - Ein unfertiger Download einer älteren Version derselben Quantisierung wird beim Start des neuen abgebrochen. Er wäre
    ohnehin überholt.
- **Vergleich:** Für ältere lokale Snapshots holt der Client die Dateiliste dieses Commits von Hugging Face (höchstens vier
  Commits, zwischengespeichert). Ist sie nicht abrufbar (offline, Ordner ist kein Commit), gelten gleiche Größen als
  unverändert.

## Eignung für diesen PC (`SystemResources`, `ModelFitEstimator`)

- **Hardware:** `nvidia-smi` liefert jede GPU einzeln, `GlobalMemoryStatusEx` den RAM. Beides läuft lokal, also auch ohne
  Docker-Gateway.
- **Bedarf:** Dateien × 1,05 + q8_0-KV-Cache für 32 768 Token (aus der Parameterzahl, mindestens 6 % der Modellgröße)
  + 0,5 GiB.
- **Stufen** (verglichen mit Gesamtspeicher, weil die Runtime andere Modelle vor dem Laden entlädt; Reserve 2 GiB pro
  GPU wie in `catalog.py`):
  - **Passt in VRAM** (grün): auf einer GPU, oder bei mehreren GPUs „Passt in VRAM · n GPUs“ (Layer-Split).
  - **Offload VRAM + RAM** (gelb): VRAM plus 85 % des RAM abzüglich 8 GiB Systemreserve. Der Tooltip nennt den RAM-Anteil.
  - **Zu groß** (rot): passt auch mit Offload nicht. Der Download bleibt möglich, nach einer Rückfrage.

## Max. Kontext (`ContextCapacityEstimator`)

Die Liste hat je Spalte eine Überschrift: Quantisierung, Größe, Speicherbedarf („Passt in VRAM“), Max. Kontext und
Download. Neben „Passt in VRAM“ zeigt jede Quantisierung das größte Kontextlimit, das noch auf **eine** GPU passt, immer
in Token, etwa „bis ca. 628k Token“. Liegt es über dem Modellmaximum, steht „bis 1M Token (Max.)“. Passt nicht einmal ein kleines Fenster auf eine
GPU, steht „–“. Der Wert ist eine Hilfe für das Kontextlimit, das man nach dem Download im Composer einstellt. Am Laden
ändert er nichts.

Gerechnet wird gegen die **kleinere** von GPU0 und GPU1, abzüglich 2 GiB Reserve. Bis zu diesem Limit passt eine zweite
Instanz auf die andere GPU. Eine Instanz braucht einen festen Anteil (Gewichte, Projektor, CUDA-Kontext,
Grundpuffer) und einen Anteil, der pro Token Fenster wächst (q8_0-KV-Cache, ein zweites Fenster für einen
MTP-Entwurf, Attention-Rechenpuffer). Der Tooltip nennt beide Anteile und den freien Speicher, gegen den gerechnet wurde.

- **Gefüllter Punkt (geprüft):** Die Quantisierung liegt im AI-Modellordner, auch wenn der Hub in einen anderen
  Download-Ordner lädt, denn die Katalog-ID hängt nur vom Pfad im Hugging-Face-Cache ab. Der Hub fragt
  `POST /v1/models/placement` ab. Der Supervisor projiziert mit `llama-fit-params` auf den echten Dateien, ohne etwas zu
  laden. Zuerst rechnet er beim Modellmaximum und bei 4096 Token, dann nähert er sich mit der Illinois-Variante der
  Regula falsi dem größten passenden Fenster in 1024er-Schritten (meist 4 bis 7 Projektionen, je 1–2 s). Das Ergebnis
  steht in `context-capacity.json` im State-Ordner der Runtime. Läuft gerade ein Modell von Missum, zählt sein Speicher
  als frei, weil Missum es vor dem Laden entlädt. Den Docker-Stack oder die native Runtime startet der Hub dafür nicht.
- **Ring (geschätzt)**, in dieser Reihenfolge:
  1. **Hochgerechnet:** Eine andere Quantisierung desselben Modells ist schon geprüft. Der Anteil pro Token und der
     freie Speicher werden übernommen, die Gewichte im gemessenen GPU-Anteil der Dateien skaliert. So bleiben Tabellen,
     die llama.cpp im Arbeitsspeicher hält (Qwens „lazy PLE“), auch bei den anderen Quantisierungen außen vor.
  2. **GGUF-Kopf mit Kalibrierung:** Der Hub liest per Range-Anfrage das erste Megabyte der kleinsten Quantisierung
     (einmal je Modellversion). Daraus kommen Architektur, Attention-Schichten (Intervall bzw. KV-Köpfe je Schicht),
     KV-Köpfe, Kopfgröße und Vorhersageschichten. Eine Kalibriertabelle je Architektur korrigiert die Formel. Sie stammt
     aus `llama-fit-params`-Messungen an den lokalen Modellen in `E:\Huggingface\hub` (Qwen3.8, Qwen4, Qwen3VL,
     DeepSeek-V4/V4.1, Muse-Spark; 16k und 64k Token, auf zwei GPUs verteilt):

     | Architektur | KV gemessen / Formel | Rechenpuffer pro Token (2 GPUs) | Gewichte auf der GPU |
     |---|---|---|---|
     | qwen35 | 1,0 | 12,3 KB | 100 % |
     | qwen4exp | 1,25 (Indexer) | 12,9 KB | 70 % (lazy PLE) |
     | qwen3vlmoe | 1,35 | 13 KB | 100 % |
     | deepseek4 | 0,08 (komprimierter KV) | 16,8 KB | 100 % |
     | deepseek41 | 0,96 | 16,8 KB | 56 % (Engram) |
     | muse-spark | 0,26 | 32,8 KB | 100 % |
     | andere | 1,0 | 14 KB | 100 % |

     Pro Token: KV × Faktor × 1,1, bei MTP doppelt, plus Rechenpuffer (auf einer GPU 57 % des Werts für zwei GPUs).
     Fest: Gewichte × GPU-Anteil × 1,05 + Projektor + 2 GiB je GPU.
  3. **Parameterzahl:** etwa 1,6 MB KV pro Milliarde Parameter und 1k Token, plus Standard-Rechenpuffer.

Welcher Wert erscheint, folgt der Spalte „Passt in VRAM“ daneben: eine GPU, „· 2 GPUs“ verteilt auf beide GPUs, oder bei
„Offload VRAM + RAM“ ein Fenster mit Arbeitsspeicher (ohne eigenen Zusatz im Kontextfeld; der Tooltip nennt ihn). Dann
zählt auch der nutzbare Arbeitsspeicher (85 % abzüglich
8 GiB), in dem llama.cpp Schichten auslagert (langsamer). Diese Stufe ist immer geschätzt.

  Ohne Antwort des Gateways gilt die Gesamtgröße der kleineren GPU statt ihres freien Speichers.

## Downloads (`ModelDownloadService`)

- **Hintergrunddienst:** Missum startet den Download-Dienst beim Programmstart, unabhängig vom geöffneten Modus. Downloads
  laufen weiter, während ChatGPT, Codex, Claude Science oder Claude Meetings offen sind. Unterbrochene Downloads setzen
  nach einem Neustart fort, auch wenn der Model Hub nie geöffnet wird. Kehrt man in den Model Hub zurück, zeigen
  Download-Leiste und Quantisierungsliste sofort den aktuellen Stand. Ist inzwischen ein Download fertig geworden,
  liest der Hub den Ordner neu ein.
- **Verbindungsabbrüche:** Ein Netzwerkfehler, ein überlasteter Server (408, 429, 5xx) oder 60 s ohne Daten lassen
  einen Download nicht scheitern:
  - Die Datei setzt nach einer kurzen Pause (2, 5, 10, 20, 30 s, dann jede Minute) am letzten Byte fort.
  - Die Karte zeigt so lange „Verbindung unterbrochen – neuer Versuch in 20 s“.
  - Jede Antwort mit Daten setzt die Zählung zurück. Erst nach 60 Versuchen ohne ein einziges neues Byte (etwa eine
    Stunde) gilt der Download als fehlgeschlagen.
  - Neue Verbindungen nach einem Netzwerkwechsel: `ConnectTimeout` 30 s, gepoolte Verbindungen leben höchstens 5 Minuten.
  - Schreibfehler auf dem Datenträger (voll, kein Zugriff) sind kein Netzwerkproblem und beenden den Download sofort.
- **Ablage:** wie der Hugging-Face-Cache, `<Ordner>\hub\models--unsloth--X\snapshots\<commit>\<Pfad>`, zuletzt `refs\main`.
  Der native Katalog (`workers/coding/catalog.py`) durchsucht diesen Ordner alle 10 s und vergibt die Id
  `coding/<Name>~sha256(Pfad relativ zu hub)[:12]`. `ModelHubCatalogId` rechnet genauso.
- **Zwischenspeicher:** `snapshots\<commit>\.download\<Pfad>.part`. Diese Dateien enden nicht auf `.gguf` und tauchen deshalb
  nie als halbes Modell auf.
- **Fortsetzen:**
  - Per HTTP-Range ab dem letzten Byte.
  - Die signierte CDN-Adresse wird jedes Mal neu über `resolve` geholt.
  - Pausierte und unterbrochene Downloads stehen in `DataDirectory\ModelHub\downloads.json`. Nach einem Neustart laufen
    unterbrochene von selbst weiter, pausierte warten.
- **Prüfung:** SHA-256 gegen den LFS-Hash. Bei Abweichung startet die Datei einmal neu, danach ist es ein Fehler.
- **Reihenfolge:** Begleitdateien und die übrigen Teile zuerst, der `-00001-`-Teil zuletzt. So sieht der Katalog das Modell
  erst, wenn es vollständig ist.
- **Vor dem Start (beim Klick):** Missum prüft den freien Platz auf dem Laufwerk des Download-Ordners. Gezählt wird, was
  noch geschrieben werden muss: vorhandene Dateien, übernommene Dateien eines älteren Snapshots und bereits geladene Teile
  zählen nicht. Dazu kommt, was laufende oder pausierte Downloads auf demselben Laufwerk noch brauchen, plus 5 GB Reserve.
  Reicht es nicht, erklärt ein Hinweis Bedarf und freien Platz, und nichts wird eingereiht. Beim tatsächlichen Start prüft
  der Download-Dienst noch einmal.
- **Abbrechen** löscht die `.part`-Dateien; **Pausieren** behält sie.
- **Nach dem Abschluss** fragt der Dienst `GET /v1/models/coding`, bis die Id erscheint, und zeigt dann „Bereit in Missum“.
  Liegt der Ordner nicht im AI-Modellordner, heißt es „Fertig – Ordner ist nicht der AI-Modellordner“.

## Einstellungen

- `ModelHubDownloadDirectory`: Download-Ordner. Ohne Wert gilt der AI-Modellordner (`LocalAiModelDirectory`), sonst
  `%USERPROFILE%\.cache\huggingface`.
- „Als AI-Modellordner verwenden“ setzt `LocalAiModelDirectory`. Der lokale Modellserver wechselt, sobald er im Leerlauf ist.

## Prüfung

- **Unit-Tests:** `ModelHubTests` deckt ab:
  - Gruppierung der Quantisierungen;
  - Katalog-Id gegen die bekannte Id `coding/Qwen3.8-Flash-Next-UD-Q2_K_XL~8838fac19bdc`;
  - Eignungsstufen;
  - `nvidia-smi`-Parser;
  - Download mit Pause, Range-Fortsetzung, Abbruch und Prüfsummenfehler gegen einen simulierten Server;
  - abgebrochene, hängende und mit 503 beantwortete Verbindungen, die ohne Fehler am letzten Byte fortsetzen;
  - Ersetzen der alten Version: geteilte Begleitdateien bleiben für andere Quantisierungen, Hardlinks zählen nicht als
    frei, gesperrte Dateien gehen später, umbenannte oder anders geteilte Kopien werden über das Label gefunden;
  - Übernahme von Modellauswahl, Kontextlimit und Reasoning-Stufe auf die neue Katalog-Id;
  - Abbruch eines überholten Downloads der älteren Version.

  `ModelHubModeTests` prüft Migration 61 und die Modus-Aliasse.
- **UI-Smoke:** `MISSUM_SMOKE_UI_MODELHUB=1` läuft gegen die echte Hugging-Face-API und prüft:
  - Liste, Sortierung und Suche;
  - Beschreibung und Eignungsabzeichen;
  - dass es kein Eingabefeld gibt;
  - einen echten kleinen Download mit Pause und Fortsetzen in einen temporären Ordner.

  Dazu schreibt er `native-modelhub-validation.json` und `modelhub-*.png`.
