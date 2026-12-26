using System.Text.Json;

namespace Missum.App.Services;

/// <summary>Projects chronological output; only the unfinished tail can show a thinking placeholder.</summary>
internal static class NativeActivityProjection
{
    internal sealed record Entry(string Key, JsonElement Step, int? Offset, int? EndOffset = null, string? ReplacesKey = null);
    private static readonly JsonElement Active = JsonSerializer.SerializeToElement(new { tool = "assistant.activity", status = "running" });
    private static readonly JsonElement Answer = JsonSerializer.SerializeToElement(new { tool = "assistant.answer" });
    private static string Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object
        && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() ?? "" : "";

    /// <param name="showReasoning">"Denkprozess anzeigen": reasoning steps with text are output of their own (rendered
    /// as muted streaming text) instead of a reason to show the thinking placeholder.</param>
    internal static IReadOnlyList<Entry> Build(IEnumerable<JsonElement> steps, bool active, int contentLength, bool waitingForModel = false,
        bool showReasoning = false)
    {
        var result = new List<Entry>();
        var slot = "activity:start";
        var cursor = 0;
        var thinking = false;
        var thinkingOffset = 0;
        var completedTool = false;
        void AnswerUntil(int end)
        {
            end = Math.Clamp(end, cursor, contentLength);
            if (end == cursor) return;
            var start = cursor;
            var replaced = thinking && thinkingOffset > start ? "activity:after:text:" + start : slot;
            result.Add(new("source:" + start, Answer, start, end, replaced));
            slot = "activity:after:text:" + start;
            cursor = end;
            thinking = completedTool = false;
        }
        foreach (var step in steps)
        {
            var tool = Text(step, "tool");
            var id = Text(step, "id");
            var offset = step.TryGetProperty("contentOffset", out var position) && position.ValueKind == JsonValueKind.Number
                && position.TryGetInt32(out var value) && value >= 0 ? Math.Clamp(value, cursor, contentLength) : cursor;
            if (showReasoning && tool == "assistant.reasoning" && !string.IsNullOrWhiteSpace(Text(step, "detail")))
            {
                AnswerUntil(offset);
                result.Add(new("reasoning:" + id, step, offset, ReplacesKey: slot));
                slot = "activity:after:" + id;
                thinking = completedTool = false;
                continue;
            }
            if (tool is "assistant.reasoning" or "assistant.progress")
            {
                thinking = true;
                thinkingOffset = offset;
                completedTool = false;
                continue;
            }
            AnswerUntil(offset);
            // A prompt sent meanwhile and the end of a subagent come in beside the main agent's own work: their row
            // leaves the thinking placeholder as it is.
            if (tool is "assistant.steering" or SubagentChatState.CompletionTool)
            {
                result.Add(new("tool:" + id, step, offset));
                continue;
            }
            // A visible AI message consumes the placeholder just like a tool.
            if (tool == "assistant.narration" && string.IsNullOrWhiteSpace(Text(step, "detail"))) continue;
            result.Add(new((tool == "assistant.narration" ? "narration:" : "tool:") + id, step, offset, ReplacesKey: slot));
            slot = "activity:after:" + id;
            thinking = false;
            completedTool = tool != "assistant.narration" && Text(step, "status") is not ("running" or "pending");
            // The Computer-Use receipt shows the text between its steps itself.
            if (ComputerStepBundling.ContentEnd(step) is { } end) cursor = Math.Clamp(end, cursor, contentLength);
        }
        var thinkingAtTail = thinking && thinkingOffset >= contentLength;
        var completedAtTail = completedTool && cursor >= contentLength;
        AnswerUntil(contentLength);
        // What the main agent does right now stands in its own last row, also when a subagent has ended since.
        var last = result.LastOrDefault(entry => Text(entry.Step, "tool") != SubagentChatState.CompletionTool);
        // A durable running compaction already describes the current work.
        // Do not append a second transient thinking row for its model phase.
        var compactingAtTail = last is not null && Text(last.Step, "tool") == "context.compact"
            && Text(last.Step, "status") is "running" or "pending";
        // Visible reasoning that still streams at the tail is the model's current output: no "Denke nach" row
        // beside it. Once it is sealed (the model prepares a tool call or its answer) the row returns.
        var visibleReasoningAtTail = showReasoning && last?.Key.StartsWith("reasoning:", StringComparison.Ordinal) == true;
        var reasoningStreaming = visibleReasoningAtTail && Text(last!.Step, "status") is "running" or "pending" or "";
        var reasoningSealedAtTail = visibleReasoningAtTail && !reasoningStreaming;
        // No completed/historical thinking rows, and never a placeholder before an answer.
        if (active && !compactingAtTail && !reasoningStreaming
            && (waitingForModel || thinkingAtTail || completedAtTail || reasoningSealedAtTail || last is null))
            result.Add(new(slot, Active, cursor));
        return result;
    }
}
