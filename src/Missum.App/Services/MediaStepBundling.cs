using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Shows media steps that follow each other as one step with all its files, so that a model that names its files one by one
/// does not fill the chat. Steps that only load files for another one have no row of their own. Every step stays stored as
/// it is; the common one is made from the headers and keeps the steps it stands for.
/// </summary>
internal static class MediaStepBundling
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <param name="showReasoning">"Denkprozess anzeigen": a thought between two steps is then a text the reader sees.</param>
    internal static IEnumerable<JsonElement> Bundle(IEnumerable<JsonElement> steps, string content, bool showReasoning = false)
    {
        var run = new List<JsonElement>();
        // Unseen thoughts after a media step; they stand for the model's current work once no media step follows.
        var thoughts = new List<JsonElement>();
        foreach (var step in steps)
        {
            var tool = Text(step, "tool");
            if (AssistantToolStepHeaders.IsMediaTool(tool))
            {
                if (Header(step).LoadsMedia == true) continue;
                if (run.Count > 0 && HasTextBetween(run[^1], step, content))
                    foreach (var item in Finish()) yield return item;
                thoughts.Clear();
                run.Add(step);
                continue;
            }
            if (run.Count > 0 && tool is "assistant.reasoning" or "assistant.progress" or "assistant.narration"
                && (string.IsNullOrWhiteSpace(Text(step, "detail")) || tool == "assistant.progress" || tool == "assistant.reasoning" && !showReasoning))
            {
                thoughts.Add(step);
                continue;
            }
            foreach (var item in Finish()) yield return item;
            yield return step;
        }
        foreach (var item in Finish()) yield return item;

        JsonElement[] Finish()
        {
            // Without an analysis there is nothing the other steps belong to: older chats only loaded some files.
            JsonElement[] finished = run.Count > 1 && run.Any(static step => !Loads(step)) ? [Join(run), .. thoughts] : [.. run, .. thoughts];
            run.Clear();
            thoughts.Clear();
            return finished;
        }
    }

    /// <summary>The stored steps a step of the chat stands for: several for a common one, otherwise itself.</summary>
    internal static JsonElement[] Parts(JsonElement step) =>
        step.ValueKind == JsonValueKind.Object && step.TryGetProperty("steps", out var parts) && parts.ValueKind == JsonValueKind.Array
            ? [.. parts.EnumerateArray()] : [step];

    internal static bool IsJoined(JsonElement step) => step.ValueKind == JsonValueKind.Object && step.TryGetProperty("steps", out _);

    /// <summary>The steps whose details are still to be loaded for this one.</summary>
    internal static string[] MissingDetails(JsonElement step) =>
        [.. Parts(step).Where(part => !IsJoined(step) || IsDeferred(part)).Select(static part => Text(part, "id"))];

    /// <summary>The common step with the loaded details of one of its steps; undefined when it has no such step.</summary>
    internal static JsonElement WithDetails(JsonElement step, JsonElement loaded)
    {
        if (!IsJoined(step)) return default;
        var parts = Parts(step);
        var index = Array.FindIndex(parts, part => Text(part, "id") == Text(loaded, "id"));
        if (index < 0) return default;
        parts[index] = loaded;
        return Join(parts);
    }

    /// <summary>What the details of a step show: the analyses, and loading only where it failed.</summary>
    internal static IEnumerable<JsonElement> Shown(JsonElement step) =>
        Parts(step).Where(part => !IsJoined(step) || !Loads(part) || Text(part, "status") == "failed");

    private static JsonElement Join(IReadOnlyList<JsonElement> parts)
    {
        var analyses = parts.Where(static step => !Loads(step)).ToArray();
        var states = analyses.Select(static step => Text(step, "status")).ToArray();
        var running = parts.Any(static step => Text(step, "status") is "running" or "pending");
        var failed = states.Count(static state => state is "failed" or "denied");
        var names = analyses.SelectMany(static step => (Header(step).MediaNames ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var completed = states.Contains("completed");
        var summary = AssistantToolStepHeaders.DescribeMedia(names) + (completed && failed > 0
            ? NativeText.Format(" · {0} fehlgeschlagen", " · {0} failed", failed) : "");
        return JsonSerializer.SerializeToElement(new
        {
            // The first analysis opens the row, and the row stays the same one while further steps join it.
            id = Text(analyses[0], "id"),
            tool = MediaFiles.ToolName,
            status = running ? "running" : completed ? "completed" : states[^1],
            contentOffset = Offset(parts[0]),
            updatedAt = parts.Select(static step => Text(step, "updatedAt")).MaxBy(static at => DateTimeOffset.TryParse(at, out var time) ? time : default),
            detailsDeferred = parts.Any(IsDeferred),
            displayHeader = new ToolStepDisplayHeader(AssistantToolStepHeaders.CurrentVersion, summary),
            summary,
            steps = parts,
        }, Json);
    }

    private static bool Loads(JsonElement step) => Text(step, "tool") == WorkspaceTools.ImageInput;

    private static bool HasTextBetween(JsonElement previous, JsonElement next, string content) =>
        Offset(previous) is { } start && Offset(next) is { } end && Math.Min(end, content.Length) > start
        && !string.IsNullOrWhiteSpace(content[start..Math.Min(end, content.Length)]);

    private static ToolStepDisplayHeader Header(JsonElement step)
    {
        try { return step.Deserialize<AssistantToolStep>(Json) is { } receipt ? AssistantToolStepHeaders.Create(receipt) : new(); }
        catch (JsonException) { return new(); }
    }

    private static bool IsDeferred(JsonElement step) =>
        step.TryGetProperty("detailsDeferred", out var deferred) && deferred.ValueKind == JsonValueKind.True;

    private static int? Offset(JsonElement step) =>
        step.TryGetProperty("contentOffset", out var position) && position.ValueKind == JsonValueKind.Number
            && position.TryGetInt32(out var value) && value >= 0 ? value : null;

    private static string Text(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() ?? "" : "";
}
