using System.Text.Json;
using System.Text.RegularExpressions;

namespace Missum.App.Services;

internal static partial class NativeToolResultFormatter
{
    // This is a display projection only. Durable receipts and the model's tool
    // results retain all evidence; closed details still load on demand.
    internal static IEnumerable<Block> Receipt(string tool, JsonElement input, JsonElement output,
        string status, string path = "", string diff = "", string detail = "")
    {
        path = First(Text(output, "path"), Text(output, "file"), Text(input, "path"), path);
        var language = First(System.IO.Path.GetExtension(path).TrimStart('.'), "text");
        var failed = status is "failed" or "denied" or "cancelled" or "interrupted"
            || Property(output, "success").ValueKind == JsonValueKind.False;
        if (Missum.Ai.Contracts.ComputerUseTools.Contains(tool))
        {
            foreach (var block in ComputerReceipt(tool, input, output, status)) yield return block;
            yield break;
        }
        if (tool is "media.analyze" or "media.inspect")
        {
            if (Property(output, "files") is { ValueKind: JsonValueKind.Array } files)
            {
                foreach (var block in MediaFileBlocks(output, files)) yield return block;
                yield break;
            }
            var analysis = MediaAnalysis(output);
            if (analysis.Length == 0) analysis = MediaAnalysis(JsonSerializer.SerializeToElement(detail));
            if (analysis.Length > 0)
            {
                // One of several results of a step in the chat: the file says which.
                yield return new(First(Text(Property(output, "primaryUpload"), "fileName"), "Medienanalyse"), analysis, "prose");
                if (failed)
                    foreach (var block in Essentials(output, errorsOnly: true)) yield return block;
                yield break;
            }
        }
        if (tool == Missum.Core.Coding.BackgroundProcessTools.ImageTool && status is "running" or "pending")
        {
            yield return new("Status", First(Text(output, "progress"), "Bild wird erstellt."), "text");
            if (Property(input, "images") is { ValueKind: JsonValueKind.Array } images)
            {
                var number = 0;
                foreach (var image in images.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Object))
                    yield return new(First(Text(image, "name"), "Bild " + ++number), Text(image, "prompt"), "text");
            }
            else if (Text(input, "prompt") is { Length: > 0 } prompt) yield return new("Bildbeschreibung", prompt, "text");
            yield break;
        }
        if (tool == Missum.Core.Coding.BackgroundProcessTools.VideoTool)
        {
            foreach (var block in VideoReceipt(input, output, status, failed)) yield return block;
            yield break;
        }
        if (Missum.Core.Coding.BackgroundProcessTools.IsDetachable(tool))
        {
            // Commands and other local processes: command, facts, readable output. Never the step's JSON detail.
            foreach (var block in ProcessReceipt(tool, input, output, status, failed, path)) yield return block;
            yield break;
        }
        if (failed && tool is "coding.read" or "coding.write" or "coding.edit" or "coding.undo" or "coding.gitDiff" or "research.update" or "coding.list" or "files.list" or "research.code.write")
            foreach (var block in Essentials(output, errorsOnly: true)) yield return block;
        if (tool == "coding.read")
        {
            var content = Text(output, "content");
            var start = int.TryParse(First(Text(output, "startLine"), Text(input, "startLine")), out var line) ? line : 1;
            var lines = content.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
            if (Text(output, "contentFormat") != "source" && content.Length > 0
                && lines.Select((text, index) => text.StartsWith((start + index) + ": ", StringComparison.Ordinal)).All(value => value))
                content = string.Join("\n", lines.Select((text, index) => text[((start + index).ToString(System.Globalization.CultureInfo.InvariantCulture).Length + 2)..]))
                    + (content.EndsWith('\n') ? "\n" : "");
            yield return Code("Gelesen", content, language, path, start);
        }
        else if (tool is "coding.write" or "coding.edit" or "coding.undo" or "coding.gitDiff")
        {
            diff = First(diff, Text(output, "diff"), Text(Property(output, "diff"), "stdout"));
            if (diff.Length > 0)
            {
                var ranges = Regex.Matches(diff, @"(?m)^@@[^\r\n]*@@").Select(match => match.Value);
                yield return new((failed ? "Nicht angewendete Änderung" : status == "completed" ? "Änderung" : "Vorbereitete Änderung")
                    + " · Zeilen " + string.Join("; ", ranges), diff, "diff", path);
            }
            else if (Text(input, "content") is { Length: > 0 } content)
                yield return Code(failed ? "Nicht gespeicherter Inhalt" : "Dateiinhalt", content, language, path, 1);
            else
            {
                var edits = Property(input, "edits");
                var items = edits.ValueKind == JsonValueKind.Array ? edits.EnumerateArray().ToArray() : [input];
                foreach (var edit in items)
                {
                    if (Text(edit, "oldText") is { Length: > 0 } old) yield return new("Vorher · Zeilenposition nicht übermittelt", old, language, path);
                    if (Text(edit, "newText") is { Length: > 0 } next) yield return new("Nachher · Zeilenposition nicht übermittelt", next, language, path);
                }
            }
        }
        else if (tool == "research.update")
        {
            foreach (var change in Array(input, "changes"))
            {
                var data = Property(change, "data");
                var title = First(Text(data, "title"), Text(change, "id"), "Forschungsstand");
                var text = First(Text(data, "contentMarkdown"), Text(data, "statement"), Text(data, "description"));
                if (text.Length > 0) yield return new(title + (failed ? " · nicht übernommen" : ""), text, "markdown");
                else foreach (var block in Essentials(data)) yield return block with { Title = title + " · " + block.Title };
            }
        }
        else if (tool is "coding.list" or "files.list")
        {
            var names = Array(output, "entries").Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()!
                : First(Text(item, "path"), Text(item, "name"))).Where(name => name.Length > 0);
            yield return new("Dateien und Ordner", string.Join("\n", names), "text", path);
        }
        else if (tool == "research.code.write")
            yield return Code(failed ? "Nicht gespeicherter Python-Code" : "Python-Code", First(Text(input, "code"), Text(input, "content")), "python", path, 1);
        else if (tool == "coding.updatePlan")
        {
            if (failed)
                foreach (var block in PlanValidationIssues(output)) yield return block;
            var plan = NativeWorkingPlanProjection.Read(output, failed ? default : input);
            if (!failed && plan.Steps.Count == 0 && plan.AcceptanceCriteria.Count == 0)
                yield return new("Arbeitsplan", "Dieser Werkzeugaufruf enthält keine gespeicherten Arbeitsschritte.", "text");
            foreach (var (title, items) in new[] { ("Arbeitsschritte", plan.Steps), ("Abnahmekriterien", plan.AcceptanceCriteria) })
                if (items.Count > 0)
                    yield return new((failed ? "Gespeicherte " : "") + title, string.Join("\n", items.Select(item =>
                        (item.Status == "completed" ? "✓ " : item.Status == "in_progress" ? "◌ " : "○ ") + item.Title)), "text");
        }
        else if (tool == Missum.Ai.Contracts.SubagentTools.Spawn)
        {
            foreach (var block in SubagentStartReceipt(input, output)) yield return block;
            foreach (var block in Essentials(output, errorsOnly: failed && Text(output, "result").Length == 0)) yield return block;
        }
        else if (!failed && tool is "document.read" or "document.search" or "documents.list" or "documents.search" or "documents.readPages")
        {
            foreach (var block in DocumentReceipt(tool, input, output)) yield return block;
        }
        else
        {
            using var blocks = Essentials(output).GetEnumerator();
            if (blocks.MoveNext()) { do { yield return blocks.Current; } while (blocks.MoveNext()); }
            else
            {
                var text = First(Text(input, "command"), Text(input, "query"), Text(input, "task"), Text(input, "url"), detail);
                // Do not fall back to dumping the raw machine receipt as JSON, not even when the
                // stored detail line still carries the envelope inside a fenced code block.
                var decoded = FencedJson(text);
                var machineBlocks = decoded is { } machine
                    ? Essentials(machine, errorsOnly: failed).ToArray()
                    : System.Array.Empty<Block>();
                if (machineBlocks.Length > 0)
                {
                    foreach (var block in machineBlocks) yield return block;
                    yield break;
                }
                if (decoded is not null || text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('[')) text = "";
                yield return new("Ergebnis", text.Length > 0 ? text : failed ? "Werkzeug fehlgeschlagen." : "Keine weitere Textausgabe.", "text");
            }
        }
        if (Property(output, "truncated").ValueKind == JsonValueKind.True || Property(output, "diffTruncated").ValueKind == JsonValueKind.True)
            yield return new("Hinweis", "Die Werkzeugausgabe ist gekürzt.", "text");
    }

    /// <summary>What video.generate was asked for and, when it is ready, what became of every video; the files stand below the step.</summary>
    private static IEnumerable<Block> VideoReceipt(JsonElement input, JsonElement output, string status, bool failed)
    {
        if (status is "running" or "pending") yield return new("Status", First(Text(output, "progress"), "Video wird erstellt."), "text");
        else if (First(failed ? Text(output, "message") : "", Text(output, "summary")) is { Length: > 0 } summary)
            yield return new(failed ? "Fehler" : "Ergebnis", summary, "text");
        var results = Array(output, "videos").ToArray();
        var number = 0;
        foreach (var order in Missum.Ai.Contracts.VideoSettings.Orders(input))
        {
            var result = number < results.Length ? results[number] : default;
            var facts = new List<string>();
            if (Property(result, "success").ValueKind == JsonValueKind.True)
                facts.Add(string.Join(" · ", new[] { Text(result, "seconds") + " s", Text(result, "width") + " × " + Text(result, "height"), Text(result, "projectFile") }
                    .Where(static part => part.Length > 3)));
            facts.AddRange(new[] { Text(result, "error"), Text(result, "note"), Text(order, "prompt") }.Where(static part => part.Length > 0));
            yield return new(First(Text(order, "name"), "Video " + (number + 1)), string.Join("\n", facts), "text");
            number++;
        }
        if (Property(output, "film") is { ValueKind: JsonValueKind.Object } film)
            yield return new("Film · " + Text(film, "name"), First(Text(film, "error"), string.Join(" · ", new[] { Text(film, "seconds") + " s", Text(film, "projectFile") }
                .Where(static part => part.Length > 2))), "text");
    }

    /// <summary>What a subagent.spawn call ordered: the complete task, then what the agent may do and where it works.</summary>
    private static IEnumerable<Block> SubagentStartReceipt(JsonElement input, JsonElement output)
    {
        if (First(Text(input, "task"), Text(output, "task")) is { Length: > 0 } task)
            yield return new(NativeText.Get("Auftrag"), task, "text");
        var agent = First(Text(output, "agent"), Text(input, "agent"));
        var access = Missum.Ai.Contracts.FormerAgents.Contains(agent) ? null
            : SubagentPresentation.AccessLabel(First(Text(output, "access"), Text(input, "access")));
        var facts = new List<string>();
        if (access is not null) facts.Add(NativeText.Get("Zugriff") + ": " + access);
        if (SubagentPresentation.ModeLabel(Text(output, "mode")) is { } mode) facts.Add(NativeText.Get("Ausführung") + ": " + mode);
        if (Text(output, "queuedBehind") is { Length: > 0 } ahead)
            facts.Add(NativeText.Format("Wartet hinter {0} anderen Subagenten", "Waiting behind {0} other subagents", ahead));
        if (facts.Count > 0) yield return new(SubagentPresentation.KindLabel(agent), string.Join("\n", facts), "text");
    }

    /// <summary>
    /// Document tools answer the model with bounded JSON envelopes. The receipt renders the same
    /// information as readable text, so a tool tab never shows raw envelope structure for a document.
    /// </summary>
    private static IEnumerable<Block> DocumentReceipt(string tool, JsonElement input, JsonElement output)
    {
        var body = DocumentBody(output);
        var fileName = Text(body, "fileName");
        if (tool == "documents.list" || Text(input, "mode") == "list")
        {
            var items = Array(body, "documents").ToArray();
            yield return new("Sitzungsdokumente \u00b7 " + items.Length + (items.Length == 1 ? " Dokument" : " Dokumente"),
                items.Length == 0
                    ? "Diese Sitzung enth\u00e4lt keine aufbereiteten Dokumente."
                    : string.Join("\n", items.Select((item, index) => (index + 1) + ". " + string.Join(" \u00b7 ", new[]
                    {
                        First(Text(item, "fileName"), "Dokument"),
                        Text(item, "pageCount") is { Length: > 0 } pages ? pages + " Seiten" : "",
                        Text(item, "format") is { Length: > 0 } format ? format.ToUpperInvariant() : "",
                        Text(item, "revision") is { Length: > 0 } revision ? "Fassung " + revision : "",
                        SourceWord(item), StatusWord(item),
                    }.Where(part => part.Length > 0)))), "text");
            yield break;
        }
        if (tool is "document.search" or "documents.search" || tool == "document.read" && Text(input, "mode") == "search")
        {
            var hits = Array(body, "evidence").Concat(Array(body, "results")).ToArray();
            var query = First(Text(input, "query"), Text(body, "query"));
            yield return new("Fundstellen" + (fileName.Length > 0 ? " \u00b7 " + fileName : "") + " \u00b7 " + hits.Length
                + " Treffer"
                + (Text(body, "searchMode").Length > 0 ? " \u00b7 " + Text(body, "searchMode") : ""),
                hits.Length == 0
                    ? "Keine passende Stelle in den Sitzungsdokumenten."
                    : "Suchbegriff: " + query + "\nReihenfolge nach Trefferst\u00e4rke.", "text");
            foreach (var hit in hits)
                if (First(Text(hit, "text"), Text(hit, "snippet")) is { Length: > 0 } snippet)
                    yield return new(PlaceLabel(hit, fileName) + ScoreSuffix(hit), snippet, "plain");
            yield break;
        }
        if (tool == "documents.readPages")
        {
            var pages = Array(body, "pages").ToArray();
            if (pages.Length == 0)
            {
                yield return new("Gelesene Seiten", "Der angeforderte Seitenbereich enth\u00e4lt keinen Text.", "text");
                yield break;
            }
            if (pages.Length > 1) yield return new("Gelesene Seiten \u00b7 " + First(fileName, "Dokument"),
                string.Join("\n", pages.Select(page => "- " + PlaceLabel(page, ""))), "text");
            foreach (var page in pages)
                if (Text(page, "text") is { Length: > 0 } pageText) yield return new(PlaceLabel(page, fileName), pageText, "plain");
            yield break;
        }
        var units = Array(body, "units").ToArray();
        if (Text(input, "mode") == "outline" || units.Any(item => Property(item, "preview").ValueKind == JsonValueKind.String))
        {
            yield return new("Gliederung \u00b7 " + First(fileName, "Dokument") + " \u00b7 "
                + First(Text(body, "unitCount"), units.Length.ToString(System.Globalization.CultureInfo.CurrentCulture)) + " Einheiten",
                units.Length == 0
                    ? "Das Dokument enth\u00e4lt keine Einheiten."
                    : string.Join("\n", units.Select(item => "- " + PlaceLabel(item, "")
                        + (Text(item, "characters") is { Length: > 0 } characters ? " \u00b7 " + characters + " Zeichen" : "")
                        + (Text(item, "preview") is { Length: > 0 } preview ? " \u00b7 " + preview : ""))), "text");
            yield break;
        }
        if (units.Length == 0)
        {
            yield return new("Gelesener Text \u00b7 " + First(fileName, "Dokument"),
                "Der angeforderte Bereich enth\u00e4lt keinen Text.", "text");
            yield break;
        }
        if (units.Length > 1) yield return new("Gelesene Einheiten \u00b7 " + First(fileName, "Dokument"),
            string.Join("\n", units.Select(item => "- " + PlaceLabel(item, ""))), "text");
        foreach (var unit in units)
            if (Text(unit, "text") is { Length: > 0 } text) yield return new(PlaceLabel(unit, fileName), text, "plain");
        if (Property(body, "complete").ValueKind == JsonValueKind.False)
        {
            var next = Text(Property(body, "continuation"), "startUnit");
            yield return new("Fortsetzung", next.Length > 0
                ? "Der Text geht bei Einheit " + next + " weiter."
                : "Der Text ist in diesem Fenster noch nicht vollständig.", "text");
        }
    }

    /// <summary>Accepts both the bare tool payload and the envelope the client hands to the model.</summary>
    private static JsonElement DocumentBody(JsonElement output)
    {
        string[] markers = ["pages", "evidence", "documents", "units", "results", "searchMode", "fileName"];
        if (markers.Any(key => Property(output, key).ValueKind != JsonValueKind.Undefined)) return output;
        var inner = Property(output, "result");
        return inner.ValueKind == JsonValueKind.Object
            && markers.Any(key => Property(inner, key).ValueKind != JsonValueKind.Undefined) ? inner : output;
    }

    private static string PlaceLabel(JsonElement item, string fileName)
    {
        var page = Text(item, "pageNumber");
        var label = page.Length > 0 ? "Seite " + page
            : First(Text(item, "label"), Text(item, "sectionId"),
                Text(item, "unit").Length > 0 ? "Einheit " + Text(item, "unit") : "Fundstelle");
        return string.Join(" \u00b7 ", new[] { First(fileName, Text(item, "fileName")), label }.Where(part => part.Length > 0));
    }

    private static string ScoreSuffix(JsonElement item) =>
        Text(item, "score") is { Length: > 0 } score ? " \u00b7 Trefferst\u00e4rke " + score : "";

    private static string SourceWord(JsonElement item) => Text(item, "source") switch
    {
        "attached" => "Anhang",
        "generated" => "erstellt",
        "artifact" => "Artefakt",
        var other => other,
    };

    private static string StatusWord(JsonElement item) => Text(item, "status") switch
    {
        "ready" => "bereit",
        "preparing" => "wird aufbereitet",
        "failed" => "fehlgeschlagen",
        var other => other,
    };

    private static JsonElement? FencedJson(string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal)) return null;
        var breakAt = trimmed.IndexOf('\n');
        if (breakAt > 0) trimmed = trimmed[(breakAt + 1)..];
        if (trimmed.EndsWith("```", StringComparison.Ordinal)) trimmed = trimmed[..^3];
        trimmed = trimmed.Trim();
        if (!trimmed.StartsWith('{') && !trimmed.StartsWith('[')) return null;
        try { return JsonSerializer.Deserialize<JsonElement>(trimmed); }
        catch (JsonException) { return null; }
    }

    /// <summary>One line per file, the transcripts, and what was found when another request looked at the pictures.</summary>
    private static IEnumerable<Block> MediaFileBlocks(JsonElement output, JsonElement files)
    {
        var lines = new List<string>();
        foreach (var file in files.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Object))
        {
            var facts = new[]
            {
                Text(file, "kind") switch { "image" => "Bild", "video" => "Video", "audio" => "Ton", _ => "" }, Text(file, "duration"),
                Text(file, "section") is { Length: > 0 } section ? "Abschnitt " + section : "",
                Property(file, "reference").ValueKind == JsonValueKind.True ? "Referenz" : "",
                Text(file, "alreadyShownAs").Length > 0 ? "schon im Gespräch" : "",
                Text(file, "status") switch { "failed" => "nicht ausgewertet: " + Text(file, "error"), "postponed" => "in diesem Aufruf nicht mehr angesehen", _ => Text(file, "note") },
            }.Where(static fact => fact.Length > 0);
            lines.Add(string.Join(" · ", facts.Prepend(MediaName(file))));
        }
        if (lines.Count > 0) yield return new("Dateien", string.Join('\n', lines), "text");
        if (MediaAnalysis(output) is { Length: > 0 } analysis) yield return new("Medienanalyse", analysis, "prose");
        foreach (var file in files.EnumerateArray().Where(static item => Text(item, "transcript").Length > 0))
            yield return new("Transkript · " + MediaName(file), Text(file, "transcript"), "text");
    }

    private static string MediaName(JsonElement file) => First(Text(file, "name"), Text(file, "file"), Text(file, "uploadId"));

    private static string MediaAnalysis(JsonElement value, int depth = 0)
    {
        if (depth > 4) return "";
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!.Trim();
            if (text.StartsWith("```json", StringComparison.OrdinalIgnoreCase) && text.EndsWith("```", StringComparison.Ordinal))
                text = text[7..^3].Trim();
            if (!text.StartsWith('{')) return "";
            try
            {
                using var document = JsonDocument.Parse(text);
                return MediaAnalysis(document.RootElement, depth + 1);
            }
            catch (JsonException) { return ""; }
        }
        if (value.ValueKind != JsonValueKind.Object) return "";
        if (Property(value, "analysis") is { ValueKind: JsonValueKind.String } analysis)
            return analysis.GetString() ?? "";
        foreach (var key in new[] { "result", "data" })
            if (MediaAnalysis(Property(value, key), depth + 1) is { Length: > 0 } nested) return nested;
        return "";
    }

    private static Block Code(string title, string text, string language, string path, int start)
    {
        var count = text.Length == 0 ? 0 : text.Count(character => character == '\n') + (text.EndsWith('\n') ? 0 : 1);
        return new(title + (count > 0 ? $" · Zeilen {start}–{start + count - 1}" : " · keine Zeilen"), text, language, path);
    }

    private static IEnumerable<Block> PlanValidationIssues(JsonElement output)
    {
        var issues = Array(output, "validationIssues").Where(item => item.ValueKind == JsonValueKind.Object).ToArray();
        if (issues.Length == 0)
        {
            yield return new("Arbeitsplan konnte nicht aktualisiert werden",
                First(Text(output, "error"), Text(output, "message"), "Die Änderung wurde nicht übernommen."), "text");
        }
        foreach (var issue in issues)
        {
            var stageId = Text(issue, "stageId");
            var stage = Array(output, "scienceStages").FirstOrDefault(item => Text(item, "id") == stageId);
            var stageTitle = Text(Array(output, "storedSteps").FirstOrDefault(item => Text(item, "id") == stageId), "title");
            var title = "Planprüfung" + (stageTitle.Length > 0 ? " · " + stageTitle : "");
            var lines = new List<string>();
            if (Text(stage, "question") is { Length: > 0 } question) lines.Add("Leitfrage: " + question);
            lines.Add(First(Text(issue, "message"), Text(issue, "reason"), Text(output, "error"), "Die Prüfung konnte nicht bestätigt werden."));
            var paths = Array(issue, "paths").Select(Scalar).Where(path => path.Length > 0).ToArray();
            if (paths.Length > 0) lines.Add("Betroffene Dateien:\n" + string.Join("\n", paths));
            yield return new(title, string.Join("\n\n", lines), "text");
        }
        if (First(Text(output, "retryNote"), Text(output, "retry")) is { Length: > 0 } retry)
            yield return new("Nächster Schritt", retry, "text");
    }

    private static IEnumerable<Block> Essentials(JsonElement value, bool errorsOnly = false, bool descend = true, int depth = 0)
    {
        if (depth > 6) yield break;
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) yield return new("Ergebnis", item.GetString()!, "text");
                else foreach (var block in Essentials(item, errorsOnly, true, depth + 1)) yield return block;
            yield break;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in errorsOnly ? new[] { "error", "message", "diagnostics", "stderr", "standardError", "failures" }
            : new[] { "content", "contentMarkdown", "text", "summary", "result", "stdout", "standardOutput", "stderr", "standardError", "error", "message", "diagnostics", "snippet", "statement", "failures" })
        {
            var item = Property(value, key);
            if (item.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in item.EnumerateArray())
                    if (entry.ValueKind == JsonValueKind.String) yield return new(Label(key), entry.GetString()!, "text");
                    else foreach (var block in Essentials(entry, errorsOnly, true, depth + 1)) yield return block;
            }
            else if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } text && seen.Add(text))
            {
                if (text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('['))
                {
                    JsonElement parsed;
                    try { parsed = JsonSerializer.Deserialize<JsonElement>(text); }
                    catch (JsonException) { parsed = default; }
                    if (parsed.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    { foreach (var block in Essentials(parsed, errorsOnly, true, depth + 1)) yield return block; continue; }
                }
                yield return new(First(Text(value, "title"), Text(value, "path"), Label(key)), text, key == "contentMarkdown" ? "markdown" : "text");
            }
        }
        if (!descend) yield break;
        foreach (var key in new[] { "results", "matches", "runs", "verification", "data", "result", "sections", "claims", "sources", "items" })
        {
            var item = Property(value, key);
            if (item.ValueKind == JsonValueKind.Object)
                foreach (var block in Essentials(item, errorsOnly, true, depth + 1)) yield return block;
            else if (item.ValueKind == JsonValueKind.Array)
                foreach (var entry in item.EnumerateArray())
                    foreach (var block in Essentials(entry, errorsOnly, true, depth + 1)) yield return block;
        }
    }
    private static JsonElement Property(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) ? found : default;
    private static string Text(JsonElement value, string key) => Property(value, key) is { ValueKind: JsonValueKind.Object or JsonValueKind.Array } ? "" : Scalar(Property(value, key));
    private static string First(params string[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    private static IEnumerable<JsonElement> Array(JsonElement value, string key)
    {
        if (Property(value, key) is { ValueKind: JsonValueKind.Array } array)
            foreach (var item in array.EnumerateArray()) yield return item;
    }
}
