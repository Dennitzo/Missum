using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    internal static string? ResolveNewContextProfile(RunRequest request)
    {
        // Missing profile means the established representation. The client opts in only after
        // capability negotiation; a continued chat adopts the profile of its new request.
        if (request.ContextProfileVersion != ToolContextProfiles.Current
            || request.ConversationProfile is ConversationProfile.ContextPreparation)
            return null;
        return ToolContextProfiles.Current;
    }

    private static object? RejectedToolHelp(string name, IReadOnlyList<AgentToolSpec> tools) =>
        tools.FirstOrDefault(tool => tool.Name == name) is { } tool
            ? new { tool.Name, tool.Description, parameters = tool.Schema } : null;

    internal static void AppendRuntimeContext(List<LmChatMessage> messages, RunRequest request, bool beforeLatestUser = false)
    {
        var runtime = CompactAgentContextPolicy.RuntimeData(request);
        if (messages.LastOrDefault(message => message.Role == "user"
            && message.Content?.StartsWith(CompactAgentContextPolicy.RuntimeMarker, StringComparison.Ordinal) == true)?.Content == runtime)
            return;
        var index = beforeLatestUser ? messages.FindLastIndex(message => message.Role == "user"
            && message.ComputerObservationId is null
            && !ModelRuntimeClient.IsLanguageReminder(message)
            && !ContextPlanner.IsNativeRuntimeInstruction(message)
            && message.Content?.StartsWith(CompactAgentContextPolicy.RuntimeMarker, StringComparison.Ordinal) != true) : -1;
        var data = new LmChatMessage("user", runtime);
        if (index >= 0) messages.Insert(index, data);
        else messages.Add(data);
    }

}
