using System.Security.Cryptography;
using System.Text;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;

namespace Missum.Ai.Server.Core.Runs;

/// <summary>
/// The own session of a subagent. It starts fresh: the child sees its fixed policy, its tools and the assigned task,
/// never the main agent's conversation. Everything that differs between two children of the same kind follows after
/// their common prefix, so the native runtime can evaluate that prefix once and share it.
/// </summary>
internal static class SubagentSession
{
    /// <summary>Stable names of the child of one spawn operation; the same call after a restart finds its child again.</summary>
    internal static (string AgentId, string SessionId) Identify(string operationId, string agent = "subagent")
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationId))).ToLowerInvariant();
        return (agent + "-" + identity[..16], new Guid(Convert.FromHexString(identity[..32])).ToString());
    }

    /// <summary>
    /// The child request: the main run's model, workspace, profile, documents, uploads and permissions, limited by the
    /// access level. The main agent's conversation, its research workload and the tools that start agents stay out.
    /// </summary>
    internal static RunRequest CreateRequest(RunRequest parent, string task, string access, string parentRunId,
        string agentId, string sessionId, string modelId, string operationId) => parent with
    {
        Messages = [new("user", [new("text", Text: task)])],
        SessionId = sessionId,
        PreferredGeneralModelId = modelId,
        PreferredCodingModelId = modelId,
        ClientCapabilities = (parent.ClientCapabilities ?? [])
            .Where(static capability => !string.Equals(capability, "subagents", StringComparison.OrdinalIgnoreCase)).ToArray(),
        ClientTools = parent.ClientTools?.Where(static tool => InlineAgents.OwnerOf(tool.Name) is null).ToArray(),
        // These describe text inside the main agent's prompt. The documents themselves stay readable with the tools.
        DocumentContext = null,
        SessionContext = null,
        CodingOptions = parent.CodingOptions is { } options ? options with { ResumeWorkingPlan = false } : null,
        Workload = null,
        // Delegated work uses the ordinary tool loop; a second staged research would change its scope.
        DeepResearch = false,
        ResearchOptions = null,
        // The compact profile keeps the date and the other run data out of the system text. A fresh session has no
        // older representation to continue, whatever profile the main agent's session uses.
        ContextProfileVersion = ToolContextProfiles.Current,
        Subagent = new(parentRunId, agentId, task, parent.SessionId, OriginToolStepId: operationId,
            Access: SubagentAccess.Effective(access)),
    };

    /// <summary>
    /// The complete start of a child: policy, skills and user profile, then the run data and the task. Tools open the
    /// native prompt; they come from the access-filtered catalog and stay fixed for the child's lifetime.
    /// </summary>
    internal static AgentRunCheckpoint CreateCheckpoint(RunRequest request, ModelSelection selection, AgentToolCatalog catalog)
    {
        var relation = AgentToolCatalog.IndependentSubagent(request)
            ?? throw new ArgumentException("A subagent session needs the relation to its main agent.", nameof(request));
        var available = catalog.GetAvailableTools(request);
        var messages = RunProcessor.CreateInitialMessages(request, selection.Role,
            available.Select(static tool => tool.Name).ToArray(), request.ContextProfileVersion);
        AgentNarrationPolicy.EnsureInstructions(messages);
        RunProcessor.AppendRuntimeContext(messages, request, beforeLatestUser: true);
        var workingState = request.Mode == RunMode.Coding ? CodingWorkingState.Create(relation.AssignedTask) : null;
        var tools = RunProcessor.CreateModelToolDefinitions(available, null, directTools: true, request.ContextProfileVersion);
        return new(RunProcessor.WithWorkingState(messages, workingState), 0, 0, 0, 0,
            WorkingState: workingState, WorkingStatePromptIncluded: workingState is not null,
            // The prefix is complete from the first round on; nothing in front of the task changes afterwards.
            PreserveSessionPromptPrefix: true, SelectedModelId: selection.ModelId,
            SelectedReasoningEffort: request.ReasoningEffort, UseStableSubagentToolCatalog: true, ResearchManagedByAgent: true,
            ContextProfileVersion: request.ContextProfileVersion, ContextTools: tools,
            ToolCatalogSignature: ToolContextProfiles.Signature(tools, selection.ModelId),
            PlanFormatVersion: CodingPlanFormat.CurrentVersion, SubagentToolsetVersion: SessionToolCatalog.SubagentToolsetVersion);
    }
}
