using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>
    /// agent.run: the main agent hands a task to an agent with its own tools and waits for its report. The agent is a
    /// child run like every other subagent (own session, own native cache, placed on the copy or on the main instance);
    /// its events reach the app as subagent events, so the app shows its steps and answers in an agent tab.
    /// </summary>
    internal Task<AgentToolExecutionResult> ExecuteInlineAgentAsync(JsonElement arguments, string parentRunId,
        string operationId, RunRequest parentRequest, ModelSelection selection, CancellationToken cancellationToken) =>
        parentRequest.Subagent is not null
            ? Task.FromResult(SubagentFailure("agent.recursion_denied", "Ein Agent erledigt seinen Auftrag selbst und startet keine weiteren Agenten."))
            : StartSubagentAsync(arguments, parentRunId, operationId, parentRequest, selection, alwaysWait: true, cancellationToken);

    /// <summary>Creates the child of an agent with its own tools. The caller owns _subagentSpawnGate.</summary>
    private async Task<SubagentStart> CreateInlineAgentAsync(InlineAgentDefinition agent, string task, string parentRunId,
        string operationId, RunRequest parentRequest, ModelSelection selection, bool reattach, CancellationToken cancellationToken)
    {
        // A main agent without subagent.wait repeats agent.run after a pause. That is the same work, not a second agent,
        // also when it ended meanwhile; only a result the main agent already has makes the same task a new one.
        if (reattach)
            foreach (var (previous, previousRequest) in await _repository.GetSubagentRunsAsync(parentRunId,
                cancellationToken: cancellationToken).ConfigureAwait(false))
                if (previousRequest.Subagent is { } relation && relation.Specialization == agent.Id
                    && string.Equals(relation.AssignedTask.Trim(), task.Trim(), StringComparison.Ordinal)
                    && !await _repository.HasConsumedSubagentResultAsync(parentRunId, previous.RunId, cancellationToken).ConfigureAwait(false))
                    return new(previous, previousRequest);
        var (agentId, childSessionId) = SubagentSession.Identify(operationId, agent.Id);
        var childRequest = InlineAgentCatalog.CreateChildRequest(parentRequest, agent, task, parentRunId, agentId,
            childSessionId, selection.ModelId, operationId);
        // The prefix is complete from the first round on; nothing in front of the task changes afterwards.
        var checkpoint = new AgentRunCheckpoint(CreateInitialMessages(childRequest, selection.Role, agent.ToolNames), 0, 0, 0, 0,
            PreserveSessionPromptPrefix: true, SelectedModelId: selection.ModelId, SelectedReasoningEffort: childRequest.ReasoningEffort,
            PlanFormatVersion: CodingPlanFormat.CurrentVersion, PromptSignature: SessionPrompt.Signature(childRequest, selection.Role,
                _toolCatalog.GetAvailableTools(childRequest), childRequest.ContextProfileVersion, researchManagedByAgent: true));
        return new(await _repository.CreateSubagentAsync(childRequest, checkpoint, operationId, cancellationToken).ConfigureAwait(false), childRequest);
    }

    private async Task<AgentToolExecutionResult> ReadInlineAgentResultAsync(RunSnapshot child, SubagentRunContext relation,
        InlineAgentDefinition agent, CancellationToken cancellationToken)
    {
        var report = await ReadInlineAgentReportAsync(child.RunId, cancellationToken).ConfigureAwait(false);
        // The checkpoint of a finished run is gone: count the agent's tool calls from its journal.
        var steps = (await _repository.GetEventsAfterAsync(child.RunId, 0, cancellationToken).ConfigureAwait(false))
            .Count(static item => item.Type is RunEventTypes.ClientToolProposed or RunEventTypes.ServerToolStarted);
        var completed = child.State == RunState.Completed;
        var stoppedByUser = child.ErrorCode == SubagentStoppedByUserCode;
        return new(JsonSerializer.SerializeToElement(new
        {
            status = completed ? "completed" : stoppedByUser ? "cancelled" : "failed",
            agent = agent.Id, mode = SubagentMode(relation), agentId = relation.AgentId, runId = child.RunId, steps,
            result = report, errorCode = child.ErrorCode, isRunning = false,
            instruction = completed
                ? "Der Agent ist fertig. Verwende seinen Bericht direkt; wiederhole seine Schritte nicht selbst."
                : child.ErrorCode == SubagentModelSwitchCode ? SubagentModelSwitchInstruction
                : stoppedByUser ? agent.Id == InlineAgents.ComputerUse ? ComputerUseStoppedByUserInstruction : SubagentStoppedByUserInstruction
                : "Der Agent hat den Auftrag nicht abgeschlossen. Nutze seinen Bericht und entscheide, ob ein neuer, genauerer Auftrag nötig ist.",
        }, MissumAiProtocol.CreateJsonOptions()), [], Succeeded: completed,
            ErrorCode: completed ? null : child.ErrorCode ?? "agent.failed",
            ErrorMessage: completed ? null : stoppedByUser ? "Der Nutzer hat den Agenten " + agent.DisplayName + " gestoppt."
                : "Der Agent " + agent.DisplayName + " hat den Auftrag nicht abgeschlossen.");
    }

    /// <summary>The agent's closing answer; its short notes between the steps stay in its tab.</summary>
    private async Task<string> ReadInlineAgentReportAsync(string childRunId, CancellationToken cancellationToken)
    {
        var checkpoint = await _repository.GetCheckpointAsync(childRunId, cancellationToken).ConfigureAwait(false);
        var closing = checkpoint?.Messages.LastOrDefault(static message => message.Role == "assistant"
            && message.ToolCalls is not { Count: > 0 } && !string.IsNullOrWhiteSpace(message.Content))?.Content;
        if (!string.IsNullOrWhiteSpace(closing)) return closing.Trim();
        return CodingTextReconciler.Project(await _repository.GetVisibleTextEventsAsync(childRunId,
            cancellationToken: cancellationToken).ConfigureAwait(false)).Trim();
    }
}
