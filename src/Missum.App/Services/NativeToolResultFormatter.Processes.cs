using System.Text;
using System.Globalization;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Coding;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Readable receipts of local processes (coding.command and the other background process tools): the
/// command first, one facts line, then the process output as plain text. Never a JSON envelope.
/// </summary>
internal static partial class NativeToolResultFormatter
{
    internal const string NoOutputText = "Keine Ausgabe.";
    internal const string NoOutputYetText = "Noch keine Ausgabe.";
    internal const string LiveTailText = "Live-Ausschnitt während der Ausführung: die letzten 65.536 Zeichen je Ausgabekanal. Die vollständige Ausgabe folgt nach Abschluss.";
    internal const string TruncatedOutputText = "Die Werkzeugausgabe ist gekürzt.";

    private static string LeanErrorReport(JsonElement lean)
    {
        if (Property(lean, "errors") is not { ValueKind: JsonValueKind.Array } errors) return "";
        var text = new StringBuilder();
        foreach (var error in errors.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Object))
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append("Zeile ").Append(Property(error, "line").ValueKind == JsonValueKind.Number ? Property(error, "line").GetRawText() : "?");
            if (Text(error, "theorem") is { Length: > 0 } theorem) text.Append(" · ").Append(theorem);
            if (Text(error, "source") is { Length: > 0 } source) text.Append("\n  ").Append(source);
            text.Append('\n').Append(Text(error, "message"));
        }
        if (Property(lean, "errorCount").ValueKind == JsonValueKind.Number && Property(lean, "errorCount").GetInt32() > errors.GetArrayLength())
            text.Append("\n\n… insgesamt ").Append(Property(lean, "errorCount").GetInt32()).Append(" Fehler; die übrigen stehen im Beleg.");
        return text.ToString();
    }

    /// <summary>The findings of the counter checks (skill „Lean-Beweis“) of a checked file or of operation=counterCheck.</summary>
    private static string LeanProbeReport(JsonElement findings)
    {
        if (findings.ValueKind != JsonValueKind.Array) return "";
        var text = new StringBuilder();
        foreach (var finding in findings.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Object))
        {
            var outcome = Text(finding, "ergebnis");
            if (outcome == "ohne Befund") continue;
            if (text.Length > 0) text.Append('\n');
            text.Append(Text(finding, "satz")).Append(": ").Append(Text(finding, "probe"));
            if (Text(finding, "hypothese") is { Length: > 0 } hypothesis) text.Append(' ').Append(hypothesis);
            if (outcome.Length > 0 && outcome != "befund") text.Append(" – ").Append(outcome);
            if (First(Text(finding, "bedeutung"), Text(finding, "grund")) is { Length: > 0 } meaning) text.Append(" – ").Append(meaning);
        }
        return text.ToString();
    }

    /// <summary>The Mathlib names found by operation=search, each with its signature.</summary>
    private static string LeanSearchReport(JsonElement hits)
    {
        if (hits.ValueKind != JsonValueKind.Array) return "";
        var text = new StringBuilder();
        foreach (var hit in hits.EnumerateArray().Where(static item => item.ValueKind == JsonValueKind.Object))
        {
            if (text.Length > 0) text.Append("\n\n");
            text.Append(Text(hit, "frage"));
            var names = Property(hit, "namen") is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToArray() : [];
            foreach (var name in names) text.Append("\n  ").Append(Text(name, "signatur"));
            if (names.Length == 0) text.Append("\n  nichts gefunden");
        }
        return text.ToString();
    }

    private static IEnumerable<Block> LeanHelperReceipt(string operation, JsonElement input, JsonElement output, bool running, bool failed)
    {
        var search = operation == "search";
        yield return new((search ? "Mathlib-Suche" : "Gegenproben") + (running ? " · läuft" : failed ? " · ohne Ergebnis" : ""),
            search ? string.Join("\n", Property(input, "query") is { ValueKind: JsonValueKind.Array } query ? query.EnumerateArray().Select(static item => item.ToString()) : [])
                : First(Text(output, "path"), Text(input, "path")), "text");
        if (running) yield break;
        var report = search ? LeanSearchReport(Property(output, "treffer")) : LeanProbeReport(Property(output, "counterChecks"));
        var message = First(Text(output, "verdict"), Text(output, "message"), Text(output, "fehler"));
        if (message.Length > 0) yield return new("Ergebnis", message, "text");
        if (report.Length > 0) yield return new(search ? "Treffer" : "Befunde", report, "text");
        else if (message.Length == 0) yield return new("Ergebnis", NoOutputText, "text");
    }

    private static IEnumerable<Block> ProcessReceipt(string tool, JsonElement input, JsonElement output, string status, bool failed, string path)
    {
        var running = status is "running" or "pending";
        var command = tool == ClientToolNames.CodingCommand;
        var runs = ProcessRuns(output);
        var lean = Property(output, "lean");
        if (lean.ValueKind != JsonValueKind.Object) lean = output;
        if (tool == ClientToolNames.MathFormalProof && Text(input, "operation") is "search" or "counterCheck")
        {
            foreach (var block in LeanHelperReceipt(Text(input, "operation"), input, output, running, failed)) yield return block;
            yield break;
        }
        var accepted = !failed && First(Text(output, "formalVerification"), Text(lean, "formalVerification")) == "KernelAccepted";
        if (tool == ClientToolNames.MathFormalProof)
        {
            // The checked proof (with its file) is the subject of this process.
            var draft = Property(lean, "draft").ValueKind == JsonValueKind.True;
            var state = accepted ? draft ? "Entwurf kompiliert" : "Erfolgreich" : running ? "Prüfung läuft" : failed || status == "completed" ? "Fehlgeschlagen / nicht bestätigt" : "Prüfung läuft";
            var source = First(Text(input, "source"), Text(lean, "sourceText"));
            yield return new("Lean-Beweis · " + state, source.Length > 0 ? source : "Beweisquelltext ist in diesem Beleg nicht enthalten.", "lean",
                First(path, Text(input, "path"), Text(lean, "source")));
        }
        else if (ProcessCommandLine(tool, input, output, runs) is { Length: > 0 } line)
            yield return new("Befehl", line, "shell");

        if (ProcessFacts(tool, input, output, runs, status, failed, accepted) is { Length: > 0 } facts)
            yield return new("Status", facts, "text");

        if (tool == ClientToolNames.MathFormalProof && accepted && Property(lean, "gegenproben") is { ValueKind: JsonValueKind.Object } probes)
        {
            var report = LeanProbeReport(Property(probes, "befunde"));
            yield return new("Gegenproben", report.Length > 0 ? report : First(Text(probes, "fazit"), NoOutputText), "text");
        }
        if (tool == ClientToolNames.MathFormalProof && !accepted && !running)
        {
            // The error report (line, source line, theorem, message with goal) replaces the raw compiler lines.
            var report = LeanErrorReport(lean);
            if (report.Length > 0) yield return new("Lean-Fehler", report, "text");
            foreach (var block in Essentials(lean, errorsOnly: true))
                if (report.Length == 0 || block.Title != Label("diagnostics")) yield return block;
            if (!lean.Equals(output))
                foreach (var block in Essentials(output, errorsOnly: true, descend: false)) yield return block;
        }
        else if ((Property(output, "supervisionStopped").ValueKind == JsonValueKind.True
                || failed && !(runs.Count > 0 ? runs : new List<JsonElement> { output }).Any(run => Property(run, "exitCode").ValueKind == JsonValueKind.Number))
            && First(Text(output, "reason"), Text(output, "message"), Text(output, "error")) is { Length: > 0 } message)
            // A process that ran reports through its exit code and streams; only a stop or a tool
            // failure without a process result needs its diagnostic message.
            yield return new("Meldung", message, "text");

        if (command)
        {
            // A command always shows both streams, explicitly when one is empty.
            var run = runs.Count > 0 ? runs[0] : output;
            yield return new("Ausgabe", StreamText(run, "stdout", "standardOutput") is { Length: > 0 } stdout ? stdout
                : running ? NoOutputYetText : NoOutputText, "text");
            yield return new("Fehlerausgabe", StreamText(run, "stderr", "standardError") is { Length: > 0 } stderr ? stderr
                : running ? NoOutputYetText : NoOutputText, "text");
        }
        else
        {
            var shown = false;
            for (var index = 0; index < runs.Count; index++)
            {
                var suffix = runs.Count > 1 ? " · Lauf " + (index + 1).ToString(CultureInfo.CurrentCulture) : "";
                foreach (var block in ProcessStreams(tool, runs[index], suffix, running, failed, accepted))
                {
                    shown = true;
                    yield return block;
                }
            }
            if (!shown && tool == ClientToolNames.SciencePublicationBuild && output.ValueKind == JsonValueKind.Object)
            {
                // The renderer reports structured findings (locations, reasons) instead of raw streams.
                foreach (var property in output.EnumerateObject())
                {
                    if (property.Name is "success" or "status" or "exitCode" or "seconds" or "elapsedSeconds" or "toolStatus" or "partial" or "errorCode" or "message")
                        continue;
                    foreach (var block in Format(JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [property.Name] = property.Value }), "", false))
                    {
                        shown = true;
                        yield return block;
                    }
                }
            }
            if (!shown && (running || tool != ClientToolNames.MathFormalProof))
                yield return new("Ausgabe", running ? NoOutputYetText : NoOutputText, "text");
        }

        if (Property(output, "storageTruncated").ValueKind == JsonValueKind.True)
            yield return new("Hinweis", ToolStepStorage.StorageNotice, "text");
        else if (Property(output, "truncated").ValueKind == JsonValueKind.True
            || runs.Any(run => Property(run, "truncated").ValueKind == JsonValueKind.True))
            yield return new("Hinweis", running || Text(output, "phase") == "running" ? LiveTailText : TruncatedOutputText, "text");
    }

    private static List<JsonElement> ProcessRuns(JsonElement output)
    {
        var runs = new List<JsonElement>();
        if (Property(output, "runs") is { ValueKind: JsonValueKind.Array } array)
            foreach (var run in array.EnumerateArray())
                if (run.ValueKind == JsonValueKind.Object) runs.Add(run);
        if (runs.Count == 0 && output.ValueKind == JsonValueKind.Object
            && (Property(output, "stdout").ValueKind == JsonValueKind.String || Property(output, "stderr").ValueKind == JsonValueKind.String
                || Property(output, "standardOutput").ValueKind == JsonValueKind.String || Property(output, "standardError").ValueKind == JsonValueKind.String))
            runs.Add(output);
        return runs;
    }

    private static string StreamText(JsonElement run, string name, string alternative) =>
        Property(run, name).ValueKind == JsonValueKind.String ? Property(run, name).GetString() ?? ""
            : Property(run, alternative).ValueKind == JsonValueKind.String ? Property(run, alternative).GetString() ?? "" : "";

    private static string ProcessCommandLine(string tool, JsonElement input, JsonElement output, List<JsonElement> runs)
    {
        if (BackgroundProcessTools.FormatCommandLine(input) is { Length: > 0 } requested) return requested;
        if (tool is ClientToolNames.MathSymbolic or ClientToolNames.MathNumeric or ClientToolNames.MathSmt
            && Text(output, "generatedSource") is { Length: > 0 } generated)
            return BackgroundProcessTools.FormatCommandLine(First(Text(output, "toolchain"), runs.Count > 0 ? Text(runs[0], "executable") : "", "python"), [generated]);
        if (runs.Count > 0 && First(Text(runs[0], "command")) is { Length: > 0 } recorded) return recorded;
        return runs.Count > 0 ? First(Text(runs[0], "executable"), Text(output, "executable")) : Text(output, "executable");
    }

    private static string ProcessFacts(string tool, JsonElement input, JsonElement output, List<JsonElement> runs,
        string status, bool failed, bool accepted)
    {
        var facts = new List<string>();
        var running = status is "running" or "pending";
        var culture = CultureInfo.CurrentCulture;
        if (running) facts.Add("läuft …");
        else
        {
            var codes = (runs.Count > 0 ? runs : new List<JsonElement> { output }).Select(run => Property(run, "exitCode"))
                .Where(code => code.ValueKind == JsonValueKind.Number).Select(code => code.GetRawText()).ToArray();
            if (codes.Length == 0 && Property(output, "exitCode").ValueKind == JsonValueKind.Number) codes = [Property(output, "exitCode").GetRawText()];
            if (codes.Length == 1) facts.Add("Exit-Code: " + codes[0]);
            else if (codes.Length > 1) facts.Add("Exit-Codes: " + string.Join(", ", codes));
        }
        if (ProcessDuration(output, runs) is { } duration)
            facts.Add((running ? "bisher " : "Dauer: ") + BackgroundProcessTools.FormatDuration(duration, culture));
        if (Property(input, "timeoutSeconds") is { ValueKind: JsonValueKind.Number } timeout && timeout.TryGetInt64(out var seconds) && seconds > 0)
            facts.Add("Zeitlimit: " + seconds.ToString(culture) + " s");
        if (Property(output, "timedOut").ValueKind == JsonValueKind.True || runs.Any(run => Property(run, "timedOut").ValueKind == JsonValueKind.True))
            facts.Add("Zeitlimit erreicht");
        if (Property(output, "supervisionStopped").ValueKind == JsonValueKind.True) facts.Add(
            Property(output, "stoppedByUser").ValueKind == JsonValueKind.True ? "von dir gestoppt" : "von der Prozessüberwachung gestoppt");
        if (tool == ClientToolNames.MathFormalProof && !running) facts.Add(accepted ? "vom Lean-Kernel bestätigt" : "nicht vom Lean-Kernel bestätigt");
        if (!running)
        {
            var word = status switch
            {
                "interrupted" => "unterbrochen, kein abschließender Prozessstatus",
                "cancelled" => "abgebrochen",
                "denied" => "abgelehnt",
                _ when failed && facts.Count == 0 => "fehlgeschlagen",
                _ => "",
            };
            if (word.Length > 0) facts.Add(word);
        }
        if (Text(input, "workingDirectory") is { Length: > 0 } directory && directory != ".") facts.Add("Arbeitsordner: " + directory);
        return string.Join(" · ", facts);
    }

    private static long? ProcessDuration(JsonElement output, List<JsonElement> runs)
    {
        if (Property(output, "elapsedMilliseconds") is { ValueKind: JsonValueKind.Number } elapsed && elapsed.TryGetInt64(out var total)) return total;
        long sum = 0;
        var known = false;
        foreach (var run in runs)
        {
            if (Property(run, "elapsedMilliseconds") is { ValueKind: JsonValueKind.Number } runElapsed && runElapsed.TryGetInt64(out var value))
            { sum += value; known = true; }
            else if (DateTimeOffset.TryParse(Text(run, "startedAt"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var started)
                && DateTimeOffset.TryParse(Text(run, "completedAt"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var completed))
            { sum += (long)Math.Max(0, (completed - started).TotalMilliseconds); known = true; }
        }
        if (known) return sum;
        return Property(output, "seconds") is { ValueKind: JsonValueKind.Number } secondsValue && secondsValue.TryGetDouble(out var seconds)
            ? (long)(seconds * 1000) : null;
    }

    private static IEnumerable<Block> ProcessStreams(string tool, JsonElement run, string suffix, bool running, bool failed, bool accepted)
    {
        var stdout = StreamText(run, "stdout", "standardOutput");
        var stderr = StreamText(run, "stderr", "standardError");
        var trimmed = stdout.TrimStart();
        if (stdout.Length > 0 && (trimmed.StartsWith('{') || trimmed.StartsWith('[')) && TryParse(stdout) is { } receipt)
        {
            // Harness receipts (math tools) are machine JSON: show their readable essentials only. The Lean
            // receipt is already represented by the proof block, the facts line and its diagnostics.
            if (tool != ClientToolNames.MathFormalProof)
                foreach (var block in Essentials(receipt))
                    yield return block with { Title = block.Title + suffix };
        }
        else if (stdout.Length > 0 && !(tool == ClientToolNames.MathFormalProof && accepted && !running))
            yield return new("Ausgabe" + suffix, stdout, "text");
        if (stderr.Length > 0 && (running || failed || tool != ClientToolNames.MathFormalProof || !accepted))
            yield return new("Fehlerausgabe" + suffix, stderr, "text");
    }

    private static JsonElement? TryParse(string text)
    {
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(text);
            return value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? value : null;
        }
        catch (JsonException) { return null; }
    }
}
