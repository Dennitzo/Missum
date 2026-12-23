using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// A subagent's update carries its whole state. While the model reasons nothing but that text (and the token count)
/// changes, several times a second: hidden, a further piece is not sent at all; visible, the pieces are gathered and
/// the newest state follows after a pause that grows with the text, so a long run costs no more per second than a
/// short one. Every other change is sent at once.
/// </summary>
internal sealed class SubagentReasoningUpdates
{
    private sealed class Entry
    {
        internal required SubagentChatState Seen;
        internal SubagentChatState? Waiting;
        internal long SentAt;
        internal bool Scheduled;
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>True when the update must not be sent now. With a delay the caller sends <see cref="Take"/> after it.</summary>
    internal bool Holds(SubagentChatState child, bool reasoningVisible, out TimeSpan? sendAfter)
    {
        sendAfter = null;
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (!child.IsRunning) { _entries.Remove(child.AgentId); return false; }
            if (!_entries.TryGetValue(child.AgentId, out var entry))
            {
                _entries[child.AgentId] = new() { Seen = child, SentAt = now };
                return false;
            }
            var reasoningOnly = OnlyReasoningChanged(entry.Seen, child, out var textChanged);
            entry.Seen = child;
            if (reasoningOnly && !reasoningVisible && textChanged) return true;
            if (reasoningOnly && reasoningVisible)
            {
                var wait = PauseFor(child) - (now - entry.SentAt);
                if (wait > 0 || entry.Scheduled)
                {
                    entry.Waiting = child;
                    if (entry.Scheduled) return true;
                    entry.Scheduled = true;
                    sendAfter = TimeSpan.FromMilliseconds(wait);
                    return true;
                }
            }
            entry.Waiting = null;
            entry.SentAt = now;
            return false;
        }
    }

    /// <summary>The newest state that waited, or null when a later update has already been sent.</summary>
    internal SubagentChatState? Take(string agentId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(agentId, out var entry)) return null;
            entry.Scheduled = false;
            var waiting = entry.Waiting;
            entry.Waiting = null;
            if (waiting is not null) entry.SentAt = Environment.TickCount64;
            return waiting;
        }
    }

    /// <summary>250 ms for a short text, one second more per 500,000 characters, at most two seconds.</summary>
    internal static long PauseFor(SubagentChatState child) => Math.Min(2_000, 250
        + (child.PreviousMessages ?? []).Append(child.AssistantMessage).SelectMany(message => message.ToolSteps ?? [])
            .Where(step => step.Tool == MissumAiAssistantService.ReasoningStepTool).Sum(step => (long)(step.Detail?.Length ?? 0)) / 500);

    private static bool OnlyReasoningChanged(SubagentChatState before, SubagentChatState after, out bool textChanged)
    {
        textChanged = false;
        if (before.RunId != after.RunId || before.Status != after.Status || !ReferenceEquals(before.Artifacts, after.Artifacts)
            || !ReferenceEquals(before.AssistantMessage.Content, after.AssistantMessage.Content)
            || before.AssistantMessage.ToolSteps is not { Count: > 0 } old || after.AssistantMessage.ToolSteps is not { } steps
            || old.Count != steps.Count
            || steps[^1] is not { Tool: MissumAiAssistantService.ReasoningStepTool, Status: "running" } current
            || old[^1] is not { Status: "running" } previous || previous.Id != current.Id) return false;
        for (var index = 0; index < steps.Count - 1; index++)
            if (!ReferenceEquals(old[index], steps[index])) return false;
        textChanged = !ReferenceEquals(previous.Detail, current.Detail);
        return true;
    }
}
