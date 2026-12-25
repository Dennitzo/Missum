# Docker-Dienste

Missum verwendet den vorhandenen Missum-Stack über http://127.0.0.1:8080.
Der native Modellprozess bleibt auf 8081, sein Kontrollport auf 8082.

Übernommene Dienste: Caddy, Gateway, SearXNG, Speech und Media. Bilder zeichnet kein Docker-Dienst
mehr, sondern der native Supervisor (siehe Missum-AI-SERVER.md).
Die Compose-Datei unter deploy/missum-ai ist die Infrastrukturvorlage.
Ihre Container-Namen und Ports gehören zum vorhandenen Stack. Ein zweiter
gleichzeitiger Start würde kollidieren. Missum muss keinen zweiten Stack starten.

Prüfen:

```powershell
docker ps
Invoke-RestMethod http://127.0.0.1:8080/v1/health/live
Invoke-RestMethod http://127.0.0.1:8080/v1/health/ready
```

Ein gesunder Container bedeutet nicht, dass ein Sprachmodell geladen ist.
Die Readiness-Antwort benennt dies ausdrücklich. Missum zeigt Modell-Laden,
Werkzeugschritte, Abbruch und Fehler im nativen Chat.

Missum wurde als Quelle gelesen und nicht verändert. Die Chat-Datenbank von
Missum ist separat; große Modell-Dateien und Docker-Images werden wiederverwendet.

Der Portable-Smoke-Test verwendet eine neue temporäre Datenbank und Instanzkennung.
Auch bereits gesetzte `ASSISTANT_DATA_ROOT`- und `ASSISTANT_INSTANCE_KEY`-Variablen
werden dafür überschrieben und anschließend wiederhergestellt. Der Autostart des
nativen Modellservers ist während des Tests deaktiviert. Das normale Beenden von
Missum lässt den gemeinsam verwendeten Modellprozess weiterlaufen.

## Ausgabegrenze für Werkzeugaufrufe

Das Gateway liest die Antwort des nativen Modells als Strom. Ein einzelner Werkzeugaufruf darf dabei
höchstens 131.072 Zeichen Argumente haben (`ModelRuntimeClient.MaximumToolArgumentCharacters`). Das ist
das Doppelte des größten Textarguments, das ein Werkzeug deklariert (65.536 Zeichen); ein gültiger Aufruf
bleibt auch mit JSON-Escaping darunter. Außerdem bricht das Gateway den Strom ab, sobald ein Modellturn
mehr Aufrufe liefert als erlaubt (einer, bei parallelen Aufrufen 120).

Grund: `max_tokens` ist bei Modellen mit langem Kontext der ganze Rest des Kontexts, oft Hunderttausende
Token. Ein Grammatik- oder Sampling-Fehler kann einen Aufruf deshalb sehr lange wachsen lassen. Im
Blender-Test mit Qwen4 wuchs ein `scene.edit`-Aufruf auf über 58.000 Token, und der Lauf schien zu
hängen.

Ablauf bei Überschreitung:
- Das Gateway trennt die Verbindung sofort; llama.cpp beendet daraufhin die Generierung.
- Es fragt erneut, mit einem Hinweis, den Aufruf kompakt zu wiederholen, große Inhalte aufzuteilen und
  höchstens die erlaubte Zahl Aufrufe zu liefern. Der Fortschritt zeigt dabei `generationRetry` mit
  `tool_arguments_limit` oder `tool_call_count_limit`.
- Nach drei erfolglosen Versuchen endet der Modellaufruf mit `tool_output_limit`. Der Lauf meldet dann
  `provider.tool_output_limit` als wiederholbaren Fehler; der Arbeitsstand bleibt erhalten. Das ist kein
  Verbindungsfehler und löst keine dauerhafte Anbieter-Wiederholung aus.
