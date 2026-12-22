using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    internal static string? ResolveNewContextProfile(RunRequest request)
    {
        // Missing profile means the established representation. The client opts in
        // only after capability negotiation; an existing checkpoint wins on resume.
        if (request.ContextProfileVersion != ToolContextProfiles.Current
            || request.ConversationProfile is ConversationProfile.ContextPreparation)
            return null;
        return ToolContextProfiles.Current;
    }

    internal static bool HaveEquivalentContextTools(IReadOnlyList<LmToolDefinition> saved,
        IReadOnlyList<LmToolDefinition> current)
    {
        if (saved.Count != current.Count) return false;
        var candidates = new Dictionary<string, LmToolDefinition>(StringComparer.Ordinal);
        foreach (var tool in current)
            if (!candidates.TryAdd(tool.Name, tool)) return false;
        foreach (var tool in saved)
            if (!candidates.Remove(tool.Name, out var candidate)
                || tool.Description != candidate.Description
                || tool.ContextProfileVersion != candidate.ContextProfileVersion
                || !JsonElement.DeepEquals(tool.Parameters, candidate.Parameters)) return false;
        return true;
    }

    private static object? RejectedToolHelp(string name, IReadOnlyList<AgentToolSpec> tools) =>
        tools.FirstOrDefault(tool => tool.Name == name) is { } tool
            ? new { tool.Name, tool.Description, parameters = tool.Schema } : null;

    internal static void AppendRuntimeContext(List<LmChatMessage> messages, RunRequest request, bool beforeLatestUser = false)
    {
        // A session from before the independent subagents delegates only when the run data names an admission. Its
        // policy is evaluated and stays; the answer is constant now, so it is never announced again.
        bool? legacyAdmission = messages.Any(static message => message.Role == "system"
            && CompactAgentContextPolicy.ExpectsSubagentAdmission(message.Content)) ? AgentToolCatalog.OffersSubagents(request) : null;
        var runtime = CompactAgentContextPolicy.RuntimeData(request, legacyAdmission);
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
