# Kandidaten-Build und Übernahme

## Schritte von selfimprovement.build

Der Build-Broker der installierten App kopiert den Arbeitsbaum in einen Schnappschuss (versionierte und neue
Dateien, nichts, was `.gitignore` ausschließt, ohne `.git`) und führt dort aus:

| `logStep` | Was läuft | Dauer etwa |
| --- | --- | --- |
| `portable` | `windows\build.ps1` in einen Kandidatenordner (SingleFile mit Manifest) | 2 min |
| `portable-smoke` | `windows\smoke.ps1 -Mode SingleFile` gegen den Kandidaten | 1,5 min |
| `ai-stack` | `windows\build-ai-stack.ps1` mit eigenen Daten und Image-Version `candidate-<id>`, mit Servertests | 2,5 min (ohne Docker-Cache länger) |
| `app-tests` | `dotnet test tests\Missum.Tests -c Release`, die ganze Suite mit Docker-Tests | 4,5 min |
| `gateway-smoke` | Kandidaten-Gateway als Container: erreichbar, Protokoll 1.0 | unter 1 min |

Ein ganzer Lauf dauert rund 7 Minuten. Nach `portable` wird einmal kompiliert (Tests der App, Tests des Servers),
dann laufen Stack-Build, UI-Smoke und die Übernahme-Tests nebeneinander; der Rest der Testsuite startet, sobald
der UI-Smoke fertig ist. Die Schritte erscheinen im Bericht in der Reihenfolge, in der sie fertig werden, jeder
mit `seconds`. `phase` nennt alle gerade laufenden Schritte (`ai-stack+portable-smoke+app-tests`).

`app-tests` läuft in mehreren Prozessen (Übernahme-Tests je Klasse, übrige Suite); ihr gemeinsames Protokoll
`app-tests` ist erst lesbar, wenn alle fertig sind, und hat je Teil eine Überschrift (`===== app-tests-suite =====`).

Alle Prüfungen laufen auch dann, wenn eine scheitert (der Smoke nur mit gebautem Kandidaten), damit ein Bericht
möglichst alle Fehler nennt. `gateway-smoke` läuft erst, wenn sie bestanden sind. `verified` heißt: alles
bestanden, Image-Digests und Dateiliste des Kandidaten sind festgehalten.

Der Build läuft mit eigener Umgebung (eigene Daten-, Stack- und Laufzeitordner, kein Autostart der Modell-Laufzeit)
und mit dem AI-Modellordner aus den Missum-Einstellungen. Den laufenden AI-Stack und die Installation berührt er nicht.

## Status lesen

- `selfimprovement.status` mit `candidateId`, `waitSeconds=300`: kehrt beim nächsten abgeschlossenen Schritt oder
  nach der Wartezeit zurück. `steps` nennt je Schritt `exitCode` und `diagnostics`.
- `diagnostics` eines gescheiterten Schritts: zuerst die Zeilen mit fehlgeschlagenen Tests, Compilerfehlern oder
  Hängern, dann das Protokollende.
- Ganzes Protokoll: `logStep=<schritt>` und `lineOffset` (weiterlesen mit dem zurückgegebenen Folgewert).
- Ein Test, der länger als 20 Minuten hängt, wird beendet; das Protokoll nennt ihn.

## Was die Schritte typischerweise scheitern lässt

| Schritt | Fehlerbild | Ursache |
| --- | --- | --- |
| `portable` | `error CS…`, `error CA…`, `error IDE…` | Compiler- oder Analyzerfehler; im Debug-Build nachstellen. Release ist strenger bei ungenutztem Code |
| `app-tests` | einzelne Tests rot | im Repository mit Filter nachstellen. Rot nur im Kandidaten: der Test liest die Umgebung des Rechners |
| `app-tests` | Tests brauchen plötzlich zehn Sekunden und mehr statt Bruchteile | ein Test baut seine Datenbank selbst frisch auf statt aus der Vorlage (`TestEnvironment.CreateAsync()`) |
| `app-tests` | viele Tests einer Klasse rot mit „failed“ statt „completed“ | eine neue Abhängigkeit, die der Test mit `null` versorgt |
| `app-tests` | Zähler stimmt nicht (erwartet 4, ist 5) | eine Liste ist bewusst gewachsen (neuer Modus, neues Werkzeug); Test anpassen und den Grund dazuschreiben |
| `app-tests` | `docker compose` startet ein anderes Image als die env-Datei nennt | eine Umgebungsvariable des aufrufenden Prozesses; Compose zieht sie der env-Datei vor. Variablen des Stacks als Argument oder in die env-Datei, nie in die Prozessumgebung |
| `ai-stack` | Servertests rot | `dotnet test tests\Missum.Ai.Server.Tests` mit Filter |
| `ai-stack` | Docker-Build scheitert | Dockerfile oder kopierte Pfade (ein neuer Ordner muss ins Image) |
| `portable-smoke` | „n Teilprüfung(en) des UI-Smokes fehlgeschlagen“ | je Teil: `referenzen/smokes.md` |
| `portable-smoke` | Beleg fehlt oder Feld fehlt | `windows\smoke.ps1` und der Beleg des Smokes passen nicht mehr zusammen |
| `gateway-smoke` | nicht erreichbar | Start des Gateways im Protokoll lesen (fehlende Konfiguration, Ausnahme beim Start) |

Skill-Liste, Werkzeugliste, Modi und Verträge zwischen App und Server haben Tests, die ihre Zahl oder Namen
festhalten. Wächst so eine Liste mit Absicht, gehört die Anpassung des Tests zur Änderung.

## Übernahme (selfimprovement.apply)

Phasen: erneut prüfen, auf das Ende der App warten, andere Läufe abwarten, Besitz prüfen, sichern, App tauschen,
Stack tauschen, Stack prüfen, App starten, Wiederanbindung abwarten. Jede Phase ist festgeschrieben; ein Absturz
des Brokers setzt an derselben Stelle fort.

| Ergebnis | Bedeutung | Was du tust |
| --- | --- | --- |
| übernommen | neuer Stand läuft, dein Lauf geht im selben Chat weiter | kurz prüfen, dass die Änderung da ist, dann berichten |
| abgelehnt vor jeder Änderung (`no_changes`, `…_mismatch`, `apply_in_progress`, `drain_pending`) | nichts wurde angefasst | Ursache lesen; bei laufenden anderen Aufträgen warten, sonst neu bauen |
| zurückgerollt (`app_start_failed`, `gateway_start_failed`, `protocol_mismatch`, `migration_failed`, …) | alter Stand läuft wieder | Ursache beheben, neuen Kandidaten bauen |
| Rollback gescheitert | Zustand unklar | aufhören und den Nutzer bitten, die Installation zu prüfen |
| Ergebnis unbekannt | die Übernahme ließ sich nach dem Neustart nicht zuordnen | nicht wiederholen; dem Nutzer melden |

Getauscht werden die App-Dateien und die Images des Stacks (Version in `stack.env`); Datenbanken werden vorher
gesichert und bei einem Rollback zurückgespielt. Die Struktur des Stacks (Compose-Datei, weitere Dienste) wird
nicht getauscht: eine solche Änderung braucht `windows\deploy-ai-stack.ps1` durch den Nutzer.
