using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.Ai.Contracts;

namespace Missum.Core.Models;

/// <summary>Small display-only facts. Large tool inputs, outputs and code remain independently deferred.</summary>
/// <param name="MediaNames">The files a media step looks at, one per line; null only for steps of other tools.</param>
/// <param name="LoadsMedia">The step only loads files for a media.analyze step, which the chat shows for both.</param>
public sealed record ToolStepDisplayHeader(int Version = 1, string Summary = "", string FilePath = "",
    long? AddedLines = null, long? RemovedLines = null, string? PlanReceiptKind = null, long? SteeringSequence = null,
    string? Agent = null, string? Access = null, string? Mode = null, string? MediaNames = null, bool? LoadsMedia = null);

public static class AssistantToolStepHeaders
{
    public const int CurrentVersion = 1;
    public const int MaximumSummaryCharacters = 320;
    public const int MaximumFilePathCharacters = 1024;
    private static readonly ConditionalWeakTable<AssistantToolStep, ToolStepDisplayHeader> Headers = new();
    private static readonly string[] PlanArrayFields =
        ["storedSteps", "storedAcceptanceCriteria", "steps", "acceptanceCriteria", "plan", "updatedSteps", "updatedAcceptanceCriteria"];

    /// <summary>Projects current complete data without modifying the durable step or its model-context payload.</summary>
    public static ToolStepDisplayHeader Create(AssistantToolStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (step.Tool == "assistant.steering" && step.InputJson is null && step.DisplayHeader is { Version: CurrentVersion } steeringHeader) return steeringHeader;
        if (step.DetailsDeferred && step.DisplayHeader is { Version: CurrentVersion } saved) return saved;
        // Repeated display ticks retain the same immutable receipt objects. A new
        // streaming record gets its own projection, without retaining old payloads.
        return Headers.GetValue(step, CreateComplete);
    }

    private static ToolStepDisplayHeader CreateComplete(AssistantToolStep step)
    {
        if (step.Tool is "assistant.reasoning" or "assistant.narration" or "assistant.progress")
            return new(CurrentVersion);
        using var inputDocument = ReadObject(step.InputJson);
        using var outputDocument = ReadObject(step.OutputJson);
        var input = inputDocument?.RootElement ?? default;
        var output = outputDocument?.RootElement ?? default;
        if (step.Tool == "assistant.steering")
            return new(CurrentVersion, SteeringSequence: input.ValueKind == JsonValueKind.Object
                && input.TryGetProperty("sequence", out var sequence) && sequence.ValueKind == JsonValueKind.Number && sequence.TryGetInt64(out var parsedSequence) ? parsedSequence : null);
        var detail = step.Detail ?? step.Explanation ?? "";
        var diff = ReadDiff(detail, output);
        var path = ReadDetailPath(detail);
        if (path.Length == 0) path = Text(output, "path", Text(output, "file"));
        if (path.Length == 0) path = Text(input, "path");
        if (path.Length == 0 && diff.Length > 0) path = DiffPath(diff);

        (long Added, long Removed)? counts = null;
        if (step.Tool is "coding.write" or "coding.edit" or "coding.undo"
            && diff.Length > 0 && !Flag(output, "diffTruncated") && !Flag(output, "isBinary"))
            counts = UnifiedDiffCounts(diff);
        // The chat shows media steps that follow each other as one receipt, made from these headers alone.
        if (IsMediaTool(step.Tool))
            return new(CurrentVersion, Summary(step.Tool, input, output), MediaNames: string.Join('\n', MediaNames(input, output)),
                LoadsMedia: step.Tool == WorkspaceTools.ImageInput && Text(input, "operation") == MediaFiles.LoadOperation ? true : null);
        return new(CurrentVersion, Summary(step.Tool, input, output, path),
            OneLine(path, MaximumFilePathCharacters), counts?.Added, counts?.Removed,
            step.Tool == "coding.updatePlan" ? GetPlanReceiptKind(step.Status, output, input) : null,
            Agent: AgentFact("agent"), Access: AgentFact("access"), Mode: AgentFact("mode"));

        // Which agent a call starts, what it may do and where it works. The view names these values in its language.
        string? AgentFact(string name) => step.Tool is "subagent.spawn" or "agent.run"
            && OneLine(Text(output, name, Text(input, name)), 32) is { Length: > 0 } fact ? fact : null;
    }

    /// <summary>The tools that look at pictures, videos and recordings; image.input is how files were loaded for them.</summary>
    public static bool IsMediaTool(string tool) => tool is MediaFiles.ToolName or "media.inspect" or WorkspaceTools.ImageInput;

    /// <summary>"haus.jpg", or for several files "6 Dateien: haus.jpg, weg.jpg, wald.jpg …".</summary>
    public static string DescribeMedia(IReadOnlyCollection<string> names)
    {
        // An id tells a reader nothing; the result brings the name.
        var readable = names.Where(static name => !MediaFiles.IsId(name))
            .Select(static name => MediaFiles.WindowOf(name) is null ? name.Replace('\\', '/').TrimEnd('/').Split('/')[^1] : MediaFiles.Describe(name)).ToArray();
        return names.Count <= 1 ? string.Concat(readable) : names.Count.ToString(CultureInfo.CurrentCulture) + " Dateien" + (readable.Length == 0 ? ""
            : ": " + string.Join(", ", readable.Take(3)) + (names.Count > 3 ? " …" : ""));
    }

    /// <summary>The files as the call names them, so that a step reads the same before and after its result.</summary>
    private static string[] MediaNames(JsonElement input, JsonElement output)
    {
        var names = Property(output, MediaFiles.Batch) is { ValueKind: JsonValueKind.Array } files
            ? files.EnumerateArray().Select(static file => Text(file, "file", Text(file, "path")) is { Length: > 0 } asked && !MediaFiles.IsId(asked)
                ? asked : Text(file, "name", Text(file, "uploadId")))
            : Text(Property(output, "primaryUpload"), "fileName") is { Length: > 0 } single ? [single]
            : MediaFiles.Orders(input).Select(static order => order.File);
        return [.. names.Select(static name => OneLine(name, 200)).Where(static name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    public static string GetPlanReceiptKind(string status, JsonElement output, JsonElement input = default) =>
        status is "failed" or "denied" or "cancelled" or "interrupted" || Property(output, "success").ValueKind == JsonValueKind.False
            ? "failed" : HasPlanContent(output, input) ? "update" : "receipt";

    /// <summary>A receipt with stored=false (plan mode) saved nothing, whatever its request contains.</summary>
    public static bool HasPlanContent(JsonElement output, JsonElement input = default) =>
        Property(output, "stored").ValueKind != JsonValueKind.False
        && (PlanArrayFields.Any(key => Property(output, key).ValueKind == JsonValueKind.Array)
            || Property(input, "steps").ValueKind == JsonValueKind.Array
            || Property(input, "acceptanceCriteria").ValueKind == JsonValueKind.Array);

    public static string Summary(string tool, JsonElement input, JsonElement output, string? fallbackPath = null) =>
        OneLine(BuildSummary(tool, input, output, fallbackPath), MaximumSummaryCharacters);

    private static string BuildSummary(string tool, JsonElement input, JsonElement output, string? fallbackPath)
    {
        // Plan receipts have their own concise native labels.
        // IDs and validation messages belong to the detail tab, never the chat row.
        if (tool == "coding.updatePlan") return "";
        if (tool == "research.update" && Property(input, "changes") is { ValueKind: JsonValueKind.Array } changes)
        {
            var count = 0;
            var first = "";
            foreach (var change in changes.EnumerateArray())
            {
                var data = Property(change, "data");
                var title = data.ValueKind != JsonValueKind.Undefined
                    ? Text(data, "title", Text(change, "id")) : Text(change, "id");
                if (title.Length == 0) continue;
                if (count++ == 0) first = title;
            }
            return count == 1 ? OneLine(first, 100) : count.ToString(CultureInfo.CurrentCulture) + " Forschungsobjekte";
        }
        if (tool == "research.read") return "Hypothesen, offene Prüfungen und Publikationsstand";
        if (tool == "web.deepResearch") return OneLine(Text(input, "task"), 100);
        if (ComputerUseTools.Contains(tool)) return ComputerStepDescriptions.Describe(tool, input, output);
        if (tool is "subagent" or "subagent.spawn" or "subagent.wait")
            return OneLine(Text(output, "title", Text(input, "title", FirstLine(Text(input, "task", Text(output, "task"))))), 80);

        if (tool == Coding.BackgroundProcessTools.ImageTool
            && (Text(input, "prompt").Length > 0 || Property(input, "images").ValueKind == JsonValueKind.Array))
            return ImageSettings.DescribeOrder(input);
        if (tool == Coding.BackgroundProcessTools.VideoTool && VideoSettings.DescribeOrder(input) is { Length: > 0 } video)
            return video;

        var path = Text(output, "path", Text(output, "file", Text(input, "path")));
        if (path.Length == 0) path = fallbackPath ?? "";
        var target = IsMediaTool(tool) ? DescribeMedia(MediaNames(input, output))
            : path.Length > 0 ? path.Replace('\\', '/') : Text(input, "query", Text(input, "url"));
        // Document envelopes name the document instead of carrying a filesystem path.
        if (target.Length == 0) target = Text(output, "fileName");
        if (tool is "coding.command" or "research.code.execute" or "research.code.test" or "research.code.benchmark")
        {
            // Command-shaped receipts use either executable/arguments or a single command string.
            var executable = Text(input, "executable");
            // Arguments with spaces are quoted, exactly like the command block of the receipt.
            var command = new StringBuilder(executable.Length > 0 ? OneLine(Coding.BackgroundProcessTools.QuoteArgument(executable), 200) : "");
            if (Property(input, "arguments") is { ValueKind: JsonValueKind.Array } arguments)
                foreach (var argument in arguments.EnumerateArray())
                {
                    if (command.Length >= 200) { command.Append('…'); break; }
                    if (command.Length > 0) command.Append(' ');
                    command.Append(OneLine(Coding.BackgroundProcessTools.QuoteArgument(Scalar(argument)), 200 - Math.Min(command.Length, 200)));
                }
            target = command.Length > 0 ? command.ToString() : Text(input, "command");
        }
        var facts = new List<string>();
        if (target.Length > 0) facts.Add(OneLine(target, 200));
        if (tool == "coding.read" && Property(output, "content") is { ValueKind: JsonValueKind.String } content)
        {
            var count = CountLines(content.GetString() ?? "");
            var start = long.TryParse(Text(output, "startLine", Text(input, "startLine")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var first)
                && first > 0 && first <= long.MaxValue - count ? first : 1;
            facts.Add($"{count:N0} Zeilen gelesen" + (count > 0 ? $" ({start:N0}–{start + count - 1:N0})" : ""));
        }
        // Document tools answer with their own envelope arrays; only they count those keys so an
        // unrelated tool payload can never gain a misleading "Seiten" or "Dokumente" fact.
        var documentTool = tool is "document.read" or "documents.list" or "documents.search" or "documents.readPages";
        foreach (var (key, label) in documentTool
            ? new[] { ("evidence", "Treffer"), ("results", "Treffer"), ("pages", "Seiten"), ("units", "Einheiten"), ("documents", "Dokumente") }
            : new[] { ("entries", "Einträge"), ("matches", "Treffer"), ("results", "Treffer"), ("sources", "Quellen") })
            if (Property(output, key) is { ValueKind: JsonValueKind.Array } array) facts.Add($"{array.GetArrayLength():N0} {label}");
        if (Text(output, "exitCode") is { Length: > 0 } exit) facts.Add("Exitcode " + OneLine(exit, 20));
        var error = Text(output, "error");
        if (error.Length == 0) error = Text(output, "errorCode");
        if (error.Length > 0) facts.Add(OneLine(error, 100));
        if (Flag(output, "truncated")) facts.Add("Ausgabe gekürzt");
        return string.Join(" · ", facts);
    }

    // The first line of a task is its title; everything after it belongs to the detail tab.
    private static string FirstLine(string value) => value.TrimStart().Split('\n', 2)[0];

    private static int CountLines(string value)
    {
        var count = 0;
        var endsWithNewline = false;
        for (var index = 0; index < value.Length; index++)
        {
            endsWithNewline = value[index] is '\r' or '\n' or '\f' or '\u0085' or '\u2028' or '\u2029';
            if (!endsWithNewline) continue;
            count++;
            if (value[index] == '\r' && index + 1 < value.Length && value[index + 1] == '\n') index++;
        }
        return count + (value.Length > 0 && !endsWithNewline ? 1 : 0);
    }

    private static string ReadDiff(string detail, JsonElement output)
    {
        var matches = Regex.Matches(detail, @"```diff\s*\n(?<diff>[\s\S]*?)(?:```|\z)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        if (matches.Count > 0 && matches[^1].Groups["diff"].Value is { Length: > 0 } last) return last;
        var diff = Property(output, "diff");
        return diff.ValueKind == JsonValueKind.String ? diff.GetString() ?? "" : Text(diff, "stdout");
    }

    private static string ReadDetailPath(string detail)
    {
        using var lines = new StringReader(detail);
        while (lines.ReadLine() is { } line)
            if (line.StartsWith("Datei:", StringComparison.Ordinal)) return line[6..].Trim();
        return "";
    }

    private static string DiffPath(string diff)
    {
        foreach (var prefix in new[] { "+++ ", "--- " })
        {
            using var lines = new StringReader(diff);
            while (lines.ReadLine() is { } line)
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var path = line[prefix.Length..].Split('\t', 2)[0].Trim('"');
                if (path == "/dev/null") continue;
                return path.StartsWith("a/", StringComparison.Ordinal) || path.StartsWith("b/", StringComparison.Ordinal) ? path[2..] : path;
            }
        }
        return "";
    }

    private static (long Added, long Removed)? UnifiedDiffCounts(string diff)
    {
        long added = 0, removed = 0, oldRemaining = 0, newRemaining = 0;
        var hasHunk = false;
        using var lines = new StringReader(diff);
        while (lines.ReadLine() is { } line)
        {
            var hunk = Regex.Match(line, @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
            if (hunk.Success)
            {
                if (oldRemaining != 0 || newRemaining != 0) return null;
                if (!long.TryParse(hunk.Groups[2].Success ? hunk.Groups[2].Value : "1", NumberStyles.None, CultureInfo.InvariantCulture, out oldRemaining)
                    || !long.TryParse(hunk.Groups[4].Success ? hunk.Groups[4].Value : "1", NumberStyles.None, CultureInfo.InvariantCulture, out newRemaining)) return null;
                hasHunk = true;
                continue;
            }
            if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.StartsWith("GIT binary patch", StringComparison.Ordinal)) return null;
            if (line.StartsWith("\\ No newline", StringComparison.Ordinal)) continue;
            if (oldRemaining == 0 && newRemaining == 0) continue;
            if (line.StartsWith('+')) { if (newRemaining == 0) return null; added++; newRemaining--; }
            else if (line.StartsWith('-')) { if (oldRemaining == 0) return null; removed++; oldRemaining--; }
            else if (line.StartsWith(' '))
            {
                if (oldRemaining == 0 || newRemaining == 0) return null;
                oldRemaining--; newRemaining--;
            }
            else return null;
        }
        return hasHunk && oldRemaining == 0 && newRemaining == 0 ? (added, removed) : null;
    }

    private static JsonDocument? ReadObject(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var document = JsonDocument.Parse(value);
            if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
            document.Dispose();
        }
        catch (JsonException) { }
        return null;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string Text(JsonElement value, string name, string fallback = "")
    {
        var property = Property(value, name);
        return property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined ? fallback : Scalar(property);
    }

    private static string Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.ToString(),
        _ => "",
    };

    private static bool Flag(JsonElement value, string name) => Property(value, name).ValueKind == JsonValueKind.True;

    private static string OneLine(string value, int maximum)
    {
        if (maximum < 1) return "";
        var result = new StringBuilder(Math.Min(value.Length, maximum));
        var space = false;
        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character) || char.IsControl(character)) { space = result.Length > 0; continue; }
            if (space) { result.Append(' '); space = false; }
            result.Append(character);
            if (result.Length <= maximum) continue;
            result.Length = maximum - 1;
            if (result.Length > 0 && char.IsHighSurrogate(result[^1])) result.Length--;
            result.Append('…');
            break;
        }
        return result.ToString();
    }
}
