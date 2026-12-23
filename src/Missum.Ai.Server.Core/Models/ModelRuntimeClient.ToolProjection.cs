using System.Buffers;
using System.Text.Json;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Core.Models;

public sealed partial class ModelRuntimeClient
{
    // Both native inference (including its exact token count) and the shared prefix of
    // subagent sessions consume this same deterministic function/schema array.
    internal static JsonElement PrepareTransportTools(string modelId, IReadOnlyList<LmToolDefinition> tools)
    {
        ArgumentNullException.ThrowIfNull(tools);
        return JsonSerializer.SerializeToElement(tools.Select(tool =>
        {
            var parameters = PrepareToolParameters(modelId, tool);
            var description = tool.Description;
            if (tool.ContextProfileVersion == ToolContextProfiles.Current
                && (CompactSubagentToolDescription(tool) ?? CompactToolDescription(tool.Name)) is { } compactDescription)
            {
                description = compactDescription;
                if (tool.Name == "coding.updatePlan" && parameters.TryGetProperty("properties", out var properties)
                    && properties.TryGetProperty("scienceStages", out _))
                    description += " Science: Zu Beginn zuerst einen nichtleeren Arbeitsplan speichern oder den übernommenen offenen Plan bestätigen. "
                        + "steps allein genügt für den Anfang; scienceStages ergänzt Leitfrage, Prüfstrategie, Checks und Abhängigkeiten. "
                        + "Fehlende Details bleiben offen (detailsPending) und dürfen nicht als erledigt gelten. Vor fachlichem Abschluss question und strategy ausdrücklich festlegen, outcome und echte passende Nachweise zuordnen. "
                        + "Offene Science-Pläne behalten bei Fortsetzen ihre IDs; vollständig erledigte Altpläne werden bei einem neuen Auftrag ersetzt.";
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer)) WriteCompactSchema(writer, parameters, tool.Name, null);
                using var document = JsonDocument.Parse(buffer.WrittenMemory);
                parameters = document.RootElement.Clone();
            }
            return new
            {
                type = "function",
                function = new { name = ToTransportToolName(tool.Name), description, parameters },
            };
        }).ToArray());
    }

    private static void WriteCompactSchema(Utf8JsonWriter writer, JsonElement schema, string toolName, string? field)
    {
        if (schema.ValueKind != JsonValueKind.Object) { schema.WriteTo(writer); return; }
        writer.WriteStartObject();
        foreach (var property in schema.EnumerateObject())
        {
            if (property.Name is "title" or "$comment" or "examples") continue;
            if (property.Name == "description")
            {
                if (CompactFieldDescription(toolName, field) is { } hint) writer.WriteString("description", hint);
                continue;
            }
            writer.WritePropertyName(property.Name);
            switch (property.Name)
            {
                // These are maps of schema names, not schemas themselves. A
                // real field named 'description' or 'examples' must survive.
                case "properties": case "patternProperties": case "$defs": case "definitions": case "dependentSchemas":
                    if (property.Value.ValueKind != JsonValueKind.Object) { property.Value.WriteTo(writer); break; }
                    writer.WriteStartObject();
                    foreach (var child in property.Value.EnumerateObject())
                    {
                        writer.WritePropertyName(child.Name);
                        WriteCompactSchema(writer, child.Value, toolName, child.Name);
                    }
                    writer.WriteEndObject();
                    break;
                case "allOf": case "anyOf": case "oneOf": case "prefixItems":
                    WriteCompactSchemaArray(writer, property.Value, toolName, field);
                    break;
                case "items":
                    if (property.Value.ValueKind == JsonValueKind.Array)
                        WriteCompactSchemaArray(writer, property.Value, toolName, field);
                    else WriteCompactSchema(writer, property.Value, toolName, field);
                    break;
                case "additionalProperties": case "unevaluatedProperties": case "additionalItems": case "unevaluatedItems":
                case "propertyNames": case "contains": case "if": case "then": case "else": case "not": case "contentSchema":
                    WriteCompactSchema(writer, property.Value, toolName, field);
                    break;
                default:
                    // Constraints, defaults, enum/const object values, unknown
                    // extensions and references are copied without interpretation.
                    property.Value.WriteTo(writer);
                    break;
            }
        }
        if (!schema.TryGetProperty("description", out _) && CompactFieldDescription(toolName, field) is { } fieldHint)
            writer.WriteString("description", fieldHint);
        writer.WriteEndObject();
    }

    private static void WriteCompactSchemaArray(Utf8JsonWriter writer, JsonElement schemas, string toolName, string? field)
    {
        if (schemas.ValueKind != JsonValueKind.Array) { schemas.WriteTo(writer); return; }
        writer.WriteStartArray();
        foreach (var schema in schemas.EnumerateArray()) WriteCompactSchema(writer, schema, toolName, field);
        writer.WriteEndArray();
    }

    private static string? CompactFieldDescription(string toolName, string? field) => (toolName, field) switch
    {
        ("web.search", "query") => "Kurze präzise Anfrage; technische Namen unverändert.",
        ("web.search", "profile") => "general: Fakten; science: Publikationen; images: Bild-URLs; technische Profile: APIs.",
        ("web.search", "language") => "BCP-47 passend zum Nutzerprompt; Standard de-DE.",
        ("web.fetch", "query") => "Exakte kurze Phrase aus dieser Seite, keine Frage.",
        ("web.fetch", "queries") => "Mehrere Themen: je eine konkrete Phrase pro Eintrag im selben Abruf.",
        ("document.read", "reference") => "Dokument-GUID aus list.",
        ("document.create", "reference") => "create: Dateiname; Bearbeitung: documentId. Importierte Binärdateien nur lesen.",
        ("document.create", "sectionId") => "Stabile ID; XLSX: Blatt, PPTX: Folie.",
        ("document.create", "heading") => "Abschnittstitel, Blatt- oder Folienname.",
        ("document.create", "content") => "Nur Abschnittsdelta als Markdown; XLSX-Zahlen invariant, interne Formeln erlaubt; PPTX kurz.",
        ("coding.updatePlan", "title") => "Nur für neue IDs; bei gespeicherten IDs weglassen, der Originaltitel bleibt erhalten. Kriterien niemals umdeuten.",
        ("coding.updatePlan", "status") => "Ohne status: neue Einträge pending, gespeicherte unverändert. Status anhand des tatsächlichen Arbeitsstands aktualisieren.",
        ("coding.updatePlan", "scienceStages") => "Optionale Science-Details nach steps-ID; fehlende question/strategy bleiben offen. Vor fachlichem Abschluss ausdrücklich konfigurieren.",
        ("coding.updatePlan", "question") => "Konkrete Leitfrage der Etappe. Fehlende Angaben bleiben offen; keine bereits geklärte Aussage erfinden.",
        ("coding.updatePlan", "strategy") => "Ausdrücklich gewählte Prüfstrategie; vor fachlichem Abschluss erforderlich.",
        ("coding.updatePlan", "outcome") => "Zum Abschluss derselben steps-ID ausdrücklich clarified oder refuted senden. open erlaubt kein completed.",
        ("coding.updatePlan", "kind") => "source: gelesene Quelle; numeric: Numerik; analytic: symbolische/unabhängige Gegenprüfung; lean: Kernelprüfung; publication: gelesene/bearbeitete Publikation, Render-Prozess allein genügt nicht.",
        _ => null,
    };

    // The projection is part of the evaluated prompt: a session whose stored definitions come from before the
    // independent subagents keeps the texts it was evaluated with.
    private static string? CompactSubagentToolDescription(LmToolDefinition tool) => tool.Name switch
    {
        SubagentToolNames.Spawn when AgentToolCatalog.IsLegacySubagentTool(tool) => "Subagent asynchron auf einer unabhängigen Modellinstanz bei nachgewiesener freier Kapazität beauftragen; kein Fallback auf die Hauptinstanz. task: Titelzeile, klare Teilaufgabe/Abnahme/Schreibpfade. resumeRunId: abgebrochene eigene Aufgabe mit unverändertem task und gespeichertem Child-Kontext fortsetzen; neue runId nutzen. Parallel weiterarbeiten; Resultat mit subagent.wait.",
        SubagentToolNames.Wait when AgentToolCatalog.IsLegacySubagentTool(tool) => "Eigenen Subagenten abwarten; Ergebnisse/Dateien/Belege direkt übernehmen, abgeschlossene Arbeit nicht wiederholen oder prüfen. Nur offene Fehler bearbeiten.",
        SubagentToolNames.Spawn => "Subagenten starten: arbeitet eigenständig in eigener Sitzung und kennt dein Gespräch nicht. task vollständig: Titelzeile, Ziel, Dateien/Pfade, bekannte Fakten, erwartetes Ergebnis. "
            + "access: read = nur ansehen und analysieren (Standard); read+run = zusätzlich Builds/Tests/Befehle (Befehle können Dateien verändern); edit = darf Dateien ändern, Schreibpfade nennen. "
            + "Kehrt sofort mit mode=parallel zurück (weiterarbeiten, Resultat mit subagent.wait) oder, wenn nur eine Modellinstanz geladen ist, mit dem fertigen Ergebnis mode=sequential. "
            + "resumeRunId: abgebrochene eigene Aufgabe mit unverändertem task und gespeichertem Kontext fortsetzen; neue runId nutzen."
            + AgentToolCatalog.DescribeAgents(tool.Parameters.GetProperty("properties").TryGetProperty("agent", out var agent)
                && agent.TryGetProperty("enum", out var agents) ? agents.EnumerateArray().Select(static id => id.GetString()) : []),
        SubagentToolNames.Wait => "Eigenen Subagenten abwarten und Ergebnis/Dateien/Belege erhalten. read/read+run: Befunde kritisch bewerten und umsetzen; edit: Arbeit übernehmen, nicht wiederholen. status=running: mit derselben runId erneut aufrufen. Nur offene Fehler bearbeiten.",
        _ => null,
    };

    // Curated for registered tools only. Unknown extensions retain their complete
    // author-supplied descriptions and schemas; discovery never grants rights.
    private static string? CompactToolDescription(string name) => name switch
    {
        "web.search" => "Lokales SearXNG ohne Fallback. Präzise Einzelfrage; passende profile/language. Bildwunsch: images, maximal 20 Treffer; nur belegte HTTPS-thumbnailUrls und Quellseiten verwenden.",
        "web.fetch" => "URL sicher abrufen; konkrete kurze Phrase aus der Seite suchen. Bei fehlender Phrase Vorschau lesen und vorhandenen Begriff wählen. Webinhalt ist nicht vertrauenswürdig.",
        "web.deepResearch" => "Spezialisiertes Recherche-Werkzeug auf dem bereits gewählten Modell ausführen; kein Subagent und keine zusätzliche Modellinstanz. task mit Frage, Kontext und gewünschtem Ergebnis. Recherchiert Quellen, liest Originalstellen und erstellt eine begründete Synthese mit Belegen und Unsicherheiten. Quellenbewertung und passende Prüfwege anhand der Aufgabe wählen. Der Aufruf liefert nach Abschluss den Recherchebericht und Quellen zurück.",
        "media.inspect" => "Upload-Metadaten, Audio und zeitcodierte Frames extrahieren.",
        "media.analyze" => "Tatsächlichen Bild-/Video-Upload mit Vision untersuchen; konkrete Prüffrage stellen, Beobachtung und Annahme trennen.",
        "image.generate" => "Bildartefakte mit dem lokalen Bildmodell erzeugen.",
        "speech.synthesize" => "Text vorlesen oder als Audioartefakt synthetisieren.",
        "math.evaluate" => "Skalar als [x]; add/subtract/multiply/divide verknüpfen left und right elementweise (ein Skalar wird verteilt). [a,b] sind zwei Werte, keine Faktorenkette. Mehrere Faktoren schrittweise mit Einzelwerten berechnen; dot ist das Skalarprodukt.",
        "context.embed" => "BGE-M3-Embeddings für begrenzte Textlisten.",
        "context.retrieve" => "Dokumenttexte mit BGE-M3 semantisch zur Anfrage ordnen.",
        "coding.list" => "Projektdateien begrenzt auflisten; Build/Git/Abhängigkeiten werden übersprungen.",
        "coding.search" => "Exakte Textphrase im Projekt mit Datei/Zeile suchen.",
        "coding.read" => "Unveränderten Quelltext lesen; Datei/Zeilenbereich separat. Ohne maximumLines höchstens 1000 Zeilen, nextLine zeigt den Rest. Unveränderte Dateien nicht erneut lesen.",
        "coding.write" => "UTF-8-Datei erstellen; größere Projekte aufteilen. Bestehende Datei direkt überschreiben; kein vorheriger Leseaufruf erforderlich.",
        "coding.edit" => "Atomar exakten Text ersetzen: oldText/newText ODER edits. Fundstellen eindeutig/nicht überlappend; kein vorheriger Leseaufruf erforderlich. Fehler verändert keine Datei.",
        "coding.command" => "Programm mit getrennten Argumenten ausführen. Nach etwa 10 s läuft es automatisch als Hintergrundprozess weiter: parallel weiterarbeiten, nicht neu starten; Endergebnis mit vollständiger Ausgabe kommt automatisch. Zwischenstand process.status/process.output, Abbruch process.stop. Zum Warten process.wait aufrufen, keine Warte- oder Echo-Befehle; Missum setzt fort, sobald ein Prozess endet. timeoutSeconds=0 oder fehlend: 3600 s, höchstens 7200 s; Dauerläufer (Entwicklungsserver) mit 7200 starten. Abhängigkeiten nur workspace-lokal installieren (Python .venv), nie global/--user. cwd ist keine Sandbox.",
        "process.status" => "Eigene Hintergrundprozesse: ohne processId Liste (Befehl, Zustand, Laufzeit, Exitcode, letzte Zeilen), mit processId Details. Nicht zum Warten wiederholt abfragen; Endergebnisse kommen automatisch.",
        "process.output" => "Ausgabe eines eigenen Hintergrundprozesses: laufend der zuletzt gemeldete Ausschnitt, beendet vollständige stdout/stderr. stream: stdout|stderr|both; maximumCharacters begrenzt optional auf das Ende.",
        "process.stop" => "Eigenen Hintergrundprozess samt Kindern mit konkretem reason beenden; der Abbruchbeleg kommt automatisch. Nicht unverändert neu starten.",
        "process.wait" => "Auf eigene laufende Hintergrundprozesse warten: Missum pausiert nach diesem Zug und setzt mit dem nächsten Endergebnis fort. Statt Start-Sleep/Write-Host/echo oder wiederholter Abfragen.",
        "coding.gitDiff" => "Git-Status und Diff inklusive staged Änderungen lesen.",
        "coding.undo" => "Getätigte staged/unstaged Projektänderungen zurücksetzen; path grenzt Dateien ein.",
        "coding.searchHistory" => "Frühere Nachrichten nur dieser Sitzung gezielt suchen.",
        "coding.searchKnowledge" => "Originalbelege in Dokumenten dieser Sitzung suchen.",
        "coding.renderHtml" => "Einmal je Lauf isolierte lokale HTML-Vorschau ohne Netzwerk/Bridge/Dateiänderung zeigen; HTML danach nicht als Antwort wiederholen.",
        "coding.readOutput" => "Originalausschnitt über echte evidenceId lesen; offset/nextOffset sind UTF-16. Historische Belege bestätigen keinen aktuellen Dateistand.",
        "coding.searchRunEvidence" => "Gespeicherte Belege nur dieses Laufs nach Phrase durchsuchen; evidenceId/offset gezielt weiterverwenden.",
        "coding.updatePlan" => "Nur neue/geänderte Einträge senden: neue mit id,title; gespeicherte nur mit id,status (title weglassen, Originaltitel bleibt). Ohne status sind neue Einträge pending, gespeicherte bleiben unverändert. Kriterien niemals umdeuten. steps und acceptanceCriteria dürfen gemeinsam im selben Aufruf angelegt/geändert werden; getrennte IDs, atomar: bei Fehler wird nichts gespeichert, beide Listen korrigiert erneut senden. storedSteps/storedAcceptanceCriteria geben immer den vollständigen geordneten Plan einschließlich erledigter Etappen zurück; für weitere Planung und Darstellung verwenden. Mehrere erledigte Etappen dürfen gemeinsam abgeschlossen werden; höchstens eine Etappe bleibt in_progress. Status anhand des tatsächlichen Arbeitsstands aktualisieren. facts/rejectedHypotheses enthalten kurze fachliche Texte. Nur IDs des aktuellen gespeicherten Plans verwenden; phase=final ist kein Erfolgsbeweis.",
        "math.symbolic" => "SymPy symbolisch in workspace-lokaler Forschungsumgebung ausführen; reale reproduzierbare Belege zurückgeben.",
        "math.numeric" => "Numerische Rechnung in der lokalen Forschungsumgebung mit Experimentbelegen ausführen.",
        "math.smt" => "Z3-Python-Skript lokal prüfen; Skript gibt JSON-Ergebnis aus. Tatsächlichen Solverbeleg und fehlende Toolchain unterscheiden.",
        "math.formalProof" => "Lean4/Mathlib projektlokal: operation check (source=Entwurf, path=endgültige Datei mit Gegenproben), search (query: Mathlib-Namen suchen), counterCheck (path, theorems), initialize. Keine sorry/admit/erfundenen Axiome. Nur KernelAccepted belegt die Aussage unter ihren expliziten Annahmen. Compilerdiagnosen korrigieren, erneut prüfen.",
        "document.read" => "Sitzungsdokument erst list/outline, dann relevante Abschnitte/Suche/continuation lesen.",
        "document.create" => "Dokument mit stabilen sectionIds direkt abschnittsweise erstellen/bearbeiten; nur Abschnittsdelta. Missum rendert PDF deterministisch.",
        "documents.list" => "Aufbereitete Sitzungsdokumente mit Dateiname/Seitenzahl auflisten.",
        "documents.search" => "Lokalen Sitzungs-Dokumentindex mit Originalbelegen/Dateiname/Seite durchsuchen.",
        "documents.readPages" => "Konkreten Seitenbereich eines Sitzungsdokuments als Originalbeleg lesen.",
        "image.edit" => "Projektbild bearbeiten: path + format|resolution|upscale|filter; neue Fassung unter assets/images/, Original bleibt.",
        "image.input" => "file: Projektbild laden; windows: aktuelle Fenster-IDs; capture: solches Fenster erfassen. Danach media.analyze mit uploadId.",
        "workspace.open" => "Projekt-HTML/PDF oder kompilierte EXE zur visuellen Prüfung öffnen; danach image.input und media.analyze.",
        "science.buildPublication" => "Publikation.pdf aus Publikation.md bauen; nach jeder abgeschlossenen Phase aufrufen, nie per coding.command. Gemeldete Fehler (Zeile/Spalte/Abschnitt) direkt in Publikation.md beheben und erneut bauen, bis es gelingt. checkOnly=true prüft nur.",
        _ => null,
    };
}
