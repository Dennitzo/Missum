# Smokes in Missum

## Wie ein Smoke läuft

- Die App erkennt eine Smoke-Instanz an `MISSUM_SMOKE_INSTANCE_KEY`. Nach dem Start ruft
  `NativeAssistantPage.OnLoaded` den Einstieg `VerifyMessageNavigationSmokeAsync`
  (`src\Missum.App\Pages\NativeAssistantPage.NavigationSmoke.cs`) auf.
- Der Einstieg wählt nach Umgebungsvariablen einen einzelnen Smoke und kehrt zurück. Ist keine gesetzt, läuft der
  **ganze UI-Smoke**: jede Teilprüfung wird über `Part(...)` gefahren, auch nach einem Fehlschlag; am Ende nennt eine
  Meldung alle fehlgeschlagenen Teile mit Ort.
- Ergebnis im Datenordner der Instanz: `native-ui-ready.json` (bestanden) oder `native-ui-failure.json`
  (`error` mit Meldung und Aufrufliste). Dazu schreibt jeder Smoke seine Belege `native-<thema>-validation.json`
  und Bilder `native-<thema>-preview.png`.
- `windows\smoke.ps1` (Pflichtschritt `portable-smoke` des Kandidaten-Builds) startet den Portable-Build mit dem
  ganzen UI-Smoke und prüft danach Manifest, Dateien und **jeden Beleg mit Namen und Feldern**. Ein umbenanntes
  Feld oder ein weggefallener Beleg lässt den Schritt scheitern, auch wenn die App „bestanden“ meldet.
- `windows\smoke-part.ps1` ist der Weg für dich: ein Smoke, eigene Umgebung, Belege unter
  `artifacts\validation\smoke-part\<name>`. Es prüft die Belege nicht gegen `smoke.ps1`; nach einer Änderung an
  Belegen fährst du deshalb einmal `windows\smoke.ps1` gegen einen Portable-Build in einem **eigenen** Ordner:

  ```powershell
  windows\build.ps1 -PortableOutputDirectory artifacts\portable\pruefung
  windows\smoke.ps1 -PublishDirectory artifacts\portable\pruefung -Mode SingleFile
  ```

  (`artifacts\portable\win-x64` ist die laufende Installation des Nutzers und bleibt unberührt.)

## Einzelne Smokes

`windows\smoke-part.ps1 -Scenario <name>` setzt `MISSUM_SMOKE_UI_RESPONSIVENESS`:

| Szenario | Prüft |
| --- | --- |
| `focused` | Textauswahl und Zwischenablage, Fußzeile, Denk-Zeile, Werkzeug-Tabs, Deep Research, Quellen, Bedienbarkeit (ohne echte Maus) |
| `chat-tail`, `scrolling`, `lazy-load`, `text-stability` | Chatverlauf: aktuelles Ende, Mitlaufen und Lesen, Nachladen, stabile Textabschnitte |
| `streaming-reveal`, `slow-reveal`, `static-thinking` | Einblenden gestreamter Antworten, die eine stabile Zeile „Denke nach“ |
| `expansion`, `steering`, `working-plan` | Werkzeug-Tabs, Lenk-Prompts, Arbeitsplan |
| `continuation`, `compaction`, `context-limit` | Fortsetzen, Kontext-Komprimierung, Kontextgrenze |
| `deep-research`, `deep-research-tools`, `sources`, `palette` | Recherche-Tabs, Quellen, Symbolfarben |
| `math`, `speech`, `speech-read-from` | Formeln, Vorlesen (`speech-read-from` bewegt die echte Maus: nicht von dir aus) |
| `memory-notes` | Seite „Gedächtnis“ |
| `model-picker`, `prompt-identity`, `composer-attachments` | Modellauswahl, Prompt-Zuordnung, Anhänge |
| `inspector-sidebar`, `inspector-appearance`, `glass-hover` | Seitenleiste, Erscheinungsbild, Liquid Glass |
| `plan-mode`, `science-plan-mode`, `science-project`, `computer-use` | Planmodus, Science-Projekt, Computer-Use-Ansicht |

Mit eigenem Schalter, `windows\smoke-part.ps1 -Variable NAME=wert` (setzt `MISSUM_SMOKE_UI_<NAME>`):

| Schalter | Prüft |
| --- | --- |
| `TOOLMENU=1` | Werkzeugmenü |
| `PROCESSES=1`, `SECTIONTAB=1`, `LLAMACARD=1` | Prozesse, Abschnitts-Tabs, Laufzeit-Karte |
| `MODELHUB=1`, `MODELHUB=context` | Model Hub |
| `MEETINGS=1` | Claude Meetings |
| `PUBLICATIONBUILD=1`, `LEANNET=growing` | Publikation, Lean-Netz |
| `COMPANY=<leerer Ordner>`, `COMPANYPROJECTS=<leerer Ordner>` | Unternehmen (der Ordner liegt außerhalb des Datenordners der Instanz und außerhalb von Missum) |
| `BROWSERUSE=<Ordner>`, `LIQUIDGLASS=<Ordner>`, `COMPUTERUSE=<Ordner>` | Browser-Use, Liquid Glass, Computer-Use mit Arbeitsordner |

Die verbindliche Liste ist der Einstieg selbst: Kommt ein Smoke dazu, steht er dort.

## Aufbau eines Smokes

```csharp
private async Task VerifyBeispielSmokeAsync(JsonElement original)
{
    // Fixture: a snapshot built from the original one, applied the way the app receives it.
    var snapshot = original.Deserialize<Dictionary<string, JsonElement>>(JsonOptions)!;
    // ... set activeSessionId, messages, isRunning ...
    try
    {
        ApplyEvent("state.snapshot", JsonSerializer.SerializeToElement(snapshot)); RenderMessagesNow(); UpdateLayout();
        // ... act as the reader does, then check what is shown ...
        if (/* expectation not met */ false)
            throw new InvalidOperationException("Was erwartet war und was gefunden wurde: " + /* values */ "");
        await SaveMathPreviewAsync(LayoutRoot, "native-beispiel-preview.png");
        await File.WriteAllTextAsync(Path.Combine(App.Current.DataDirectory, "native-beispiel-validation.json"),
            JsonSerializer.Serialize(new { passed = true, processId = Environment.ProcessId /* , checked properties */ }));
    }
    finally { ApplyEvent("state.snapshot", original); RenderMessagesNow(); UpdateLayout(); }
}
```

- Kein Modell, kein Netz, keine Nutzerdaten: Fixtures kommen aus dem Smoke selbst.
- Eine Datenbank je Instanz: die Instanz migriert sie einmal beim Start. Kein Teil legt eine weitere frische
  Datenbank an oder fährt Migrationen neu; vorbereitete Daten kommen in diese eine Datenbank.
- Warte auf Zustände (`WaitForPagingSmokeAsync(() => Bedingung, "Meldung")`), nicht auf Zeiten.
- Stelle im `finally` alles wieder her, was der Smoke verändert hat (Snapshot, Sitzungen, Schalter). Der nächste
  Teil des ganzen Smokes läuft in derselben Instanz.
- Der Beleg nennt die geprüften Eigenschaften einzeln als `true`; `windows\smoke.ps1` fragt sie einzeln ab.

## Der Chatverlauf im Smoke

Eine Nachricht ist eine Liste von Abschnitten in einem virtualisierenden Panel. Nur Abschnitte nahe dem
sichtbaren Bereich sind als Elemente vorhanden.

| Brauchst du | Nimm |
| --- | --- |
| den Inhalt eines Abschnitts | `MessageBlock(messageId, key)` (null, solange er nicht vorhanden ist) |
| alle vorhandenen Inhalte | `MessageBlockContents(messageId)` |
| die Reihenfolge zweier Abschnitte | `MessageBlockIndex(messageId, key)` (-1, solange er nicht vorhanden ist) |
| die Schlüssel für eine Fehlermeldung | `MessageBlockKeys(messageId)` |
| Elemente unterhalb einer Ansicht | `Descendants(view).OfType<T>()` |
| eine Nachricht kalt neu aufbauen | `ReleaseMessageProjection(messageId)`, dann den Snapshot anwenden |

Schlüssel: `header`, `source:<Startposition>` für Antworttext, `tool:<Schritt-Id>`,
`artifacts:step:<Schritt-Id>`, `artifacts`, `activity:…` für die laufende Aktivität.

Verhalten, das Smokes kennen müssen:

- Nahe dem Ende läuft die Ansicht mit dem Verlauf mit und kehrt nach einer bloßen Positionsänderung dorthin
  zurück. Lesen beginnt, wenn der Leser hochscrollt (`TryHandleFollowingWheel` ab drei Zeilen) oder einen Schritt
  öffnet (`OnToolDisclosureInteraction`). Ein Smoke, der eine Stelle ansehen will, tut zuerst eines von beiden.
- Fortschritts- und Denkschritte haben keine eigene Zeile; sie erscheinen als die eine Aktivitätszeile.
- Werkzeugschritte bleiben im Verlauf kompakt; ihre Einzelheiten öffnen sich in einem eigenen Tab.
- Ein dauerhaftes Ergebnis (abgeschlossen, abgebrochen, fehlgeschlagen) beendet den Lauf in der Ansicht auch mit
  kleinerer Revisionsnummer als die laufende Kopie (`NativeMessageSnapshotPolicy`).

## Fehlerbilder und ihre Ursachen

| Meldung | Bedeutung | Vorgehen |
| --- | --- | --- |
| `Sequence contains no elements`, `Unable to cast object of type …` | Der Smoke greift auf den Aufbau der Ansicht zu, der sich geändert hat | Helfer aus der Tabelle oben nehmen |
| `KeyNotFoundException` auf `_messageBlocks[...]` | Abschnitt nicht vorhanden oder Schlüssel umbenannt | `MessageBlockKeys` in die Meldung, Schlüssel prüfen |
| „Scroll-Testposition wurde nicht erreicht“ | Die Ansicht läuft mit dem Ende mit | erst Lesen beginnen (siehe oben) |
| „Keine installierten Komponenten gefunden“ | Ein Element wurde eingehängt, das noch ein Elternelement hat | die Freigabe der App nutzen (`ReleaseMessageProjection`), nicht einzelne Wörterbücher leeren |
| Erwartung über Reihenfolge schlägt fehl, obwohl der Aufbau stimmt | Möglicher Produktfehler | prüfen, ob die Regel im Code noch angewandt wird, bevor du den Smoke änderst |
| `smoke.ps1`: „… did not produce fresh evidence“, „Missing … preview“, Eigenschaft nicht gefunden | Beleg umbenannt, weggefallen oder Feld geändert | Beleg der Nachfolgefunktion in `smoke.ps1` prüfen lassen |
| Teil besteht allein, scheitert im ganzen Smoke | Ein früherer Teil hat seinen Zustand nicht zurückgestellt | dessen `finally` ergänzen |
| Teil scheitert nur, wenn der Nutzer am PC arbeitet | Er braucht Vordergrund oder echte Maus | gehört hinter `-PhysicalInput` |

Ein grüner ganzer Smoke im Debug-Build ersetzt den Lauf von `windows\smoke.ps1` nicht: erst der prüft die Belege.
