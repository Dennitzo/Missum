using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class MissumAiAssistantService
{
    internal const string ReasoningStepTool = "assistant.reasoning";

    /// <summary>The event whose text a reasoning step received last.</summary>
    internal static long? ReasoningEventId(AssistantToolStep? step)
    {
        if (step?.OutputJson is not { } saved) return null;
        try
        {
            using var metadata = JsonDocument.Parse(saved);
            return metadata.RootElement.ValueKind == JsonValueKind.Object
                && metadata.RootElement.TryGetProperty("lastEventId", out var cursor)
                && cursor.ValueKind == JsonValueKind.Number && cursor.TryGetInt64(out var id) ? id : null;
        }
        catch (JsonException) { return null; /* A damaged old display receipt must not abort model execution. */ }
    }

    // Reasoning is a separate display receipt, never assistant answer content or
    // an executable tool. Its durable event cursor makes reconnect replay idempotent.
    internal static AssistantToolStep? ApplyReasoningDelta(AssistantToolStep? previous,
        ReasoningDeltaEvent update, string id, long eventId, int contentOffset, DateTimeOffset now)
    {
        if (ReasoningEventId(previous) is { } lastEventId && eventId <= lastEventId) return null;

        var prior = previous?.Detail ?? string.Empty;
        var offset = update.ReplaceFrom is { } replace ? Math.Clamp(replace, 0, prior.Length) : prior.Length;
        var text = prior[..offset] + (update.Delta ?? string.Empty);
        if (previous is null && text.Length == 0) return null;
        // Match the durable receipt limit without silently dropping the overflow.
        if (text.Length > AssistantToolStep.MaximumDetailCharacters)
        {
            const string marker = "\n[Reasoning-Anzeige hat ihre Speichergrenze erreicht.]";
            var end = AssistantToolStep.MaximumDetailCharacters - marker.Length;
            if (char.IsHighSurrogate(text[end - 1])) end--;
            text = text[..end] + marker;
        }
        var status = update.State == "steered" ? "interrupted"
            : update.State is "completed" or "failed" or "cancelled" or "interrupted" ? update.State : "running";
        return new AssistantToolStep(id, ReasoningStepTool, status, text,
            InputJson: JsonSerializer.Serialize(new { round = update.Round, phase = update.Phase }, JsonOptions),
            OutputJson: JsonSerializer.Serialize(new { lastEventId = eventId, state = update.State }, JsonOptions),
            ContentOffset: previous?.ContentOffset ?? contentOffset,
            StartedAt: previous?.StartedAt ?? now,
            CompletedAt: status == "running" ? null : now,
            UpdatedAt: now,
            AgentId: update.AgentId ?? previous?.AgentId);
    }
}
