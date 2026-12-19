using System.Collections.Concurrent;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Every run of the main agent receives its reasoning, but while "Denkprozess anzeigen" is off the window needs only
/// the start and the end of a reasoning step, not one update per piece the model writes: its text is not sent anyway.
/// Switched on, every update passes again and carries the whole text written so far.
/// </summary>
internal sealed class HiddenReasoningUpdates
{
    private readonly ConcurrentDictionary<string, byte> _started = new(StringComparer.Ordinal);

    internal bool Skips(Guid messageId, AssistantToolStep? step, bool reasoningVisible)
    {
        if (step is not { Tool: MissumAiAssistantService.ReasoningStepTool, AgentId: null }) return false;
        var key = messageId.ToString("N") + "/" + step.Id;
        if (step.Status != "running") { _started.TryRemove(key, out _); return false; }
        return !_started.TryAdd(key, 0) && !reasoningVisible;
    }
}
