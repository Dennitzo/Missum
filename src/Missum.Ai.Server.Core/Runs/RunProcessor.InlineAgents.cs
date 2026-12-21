using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>
    /// agent.run: the main agent hands a task to an inline agent and waits for its report. The agent is a child run
    /// on the same model instance (its turns take the shared GPU lease while the main agent waits in this tool), with
    /// its own session and therefore its own native cache snapshot: its context only grows at the end from step to
    /// step, and the main agent's snapshot is restored unchanged afterwards. Its events reach the app as subagent
    /// events, so the app shows its steps and answers in an agent tab with the task as its prompt.
    /// </summary>
    internal async Task<AgentToolExecutionResult> ExecuteInlineAgentAsync(JsonElement arguments, string parentRunId,
        string operationId, RunRequest parentRequest, ModelSelection selection, CancellationToken cancellationToken)
    {
        if (parentRequest.Subagent is not null)
            return SubagentFailure("agent.recursion_denied", "Ein Agent erledigt seinen Auftrag selbst und startet keine weiteren Agenten.");
        var agent = InlineAgentCatalog.Find(arguments.GetProperty("agent").GetString());
        if (agent is null || !InlineAgentCatalog.Available(parentRequest).Contains(agent))
            return SubagentFailure("agent.unavailable", "Dieser Agent ist für diesen Lauf nicht ausgewählt.");
        var task = arguments.GetProperty("task").GetString()!;
        RunSnapshot child;
        RunRequest childRequest;
        await _subagentSpawnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // The same call after a gateway restart continues its agent instead of starting it again.
            if (await _repository.FindSubagentByOperationAsync(operationId, cancellationToken).ConfigureAwait(false) is { } previous)
            {
                child = previous;
                childRequest = await _repository.GetRequestAsync(previous.RunId, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Der Agentenauftrag fehlt.");
            }
            else
            {
                var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(operationId))).ToLowerInvariant();
                var agentId = agent.Id + "-" + identity[..16];
                var childSessionId = new Guid(Convert.FromHexString(identity[..32])).ToString();
                childRequest = InlineAgentCatalog.CreateChildRequest(parentRequest, agent, task, parentRunId, agentId,
                    childSessionId, selection.ModelId, operationId);
                var messages = InlineAgentCatalog.CreateInitialMessages(agent, task, childRequest);
                AgentNarrationPolicy.EnsureInstructions(messages);
                // The prefix is complete from the first round on; nothing in front of the task changes afterwards.
                var checkpoint = new AgentRunCheckpoint(messages, 0, 0, 0, 0, PreserveSessionPromptPrefix: true,
                    SelectedModelId: selection.ModelId, SelectedReasoningEffort: childRequest.ReasoningEffort,
                    PlanFormatVersion: CodingPlanFormat.CurrentVersion);
                child = await _repository.CreateSubagentAsync(childRequest, checkpoint, operationId, cancellationToken).ConfigureAwait(false);
            }
            await EnsureSubagentStartedAsync(child, childRequest, cancellationToken).ConfigureAwait(false);
        }
        finally { _subagentSpawnGate.Release(); }

        if (!IsTerminalSubagentState(child.State))
            await StartSubagentRunner(child.RunId, childRequest).WaitAsync(cancellationToken).ConfigureAwait(false);
        var final = await _repository.GetAsync(child.RunId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Der Agentenlauf fehlt.");
        var report = await ReadInlineAgentReportAsync(child.RunId, cancellationToken).ConfigureAwait(false);
        // The checkpoint of a finished run is gone: count the agent's tool calls from its journal.
        var steps = (await _repository.GetEventsAfterAsync(child.RunId, 0, cancellationToken).ConfigureAwait(false))
            .Count(static item => item.Type is RunEventTypes.ClientToolProposed or RunEventTypes.ServerToolStarted);
        var completed = final.State == RunState.Completed;
        return new(JsonSerializer.SerializeToElement(new
        {
            status = completed ? "completed" : "failed",
            agent = agent.Id, agentId = childRequest.Subagent!.AgentId, runId = child.RunId, steps,
            result = report, errorCode = final.ErrorCode,
            instruction = completed
                ? "Der Agent ist fertig. Verwende seinen Bericht direkt; wiederhole seine Schritte nicht selbst."
                : "Der Agent hat den Auftrag nicht abgeschlossen. Nutze seinen Bericht und entscheide, ob ein neuer, genauerer Auftrag nötig ist.",
        }, MissumAiProtocol.CreateJsonOptions()), [], Succeeded: completed,
            ErrorCode: completed ? null : final.ErrorCode ?? "agent.failed",
            ErrorMessage: completed ? null : "Der Agent " + agent.DisplayName + " hat den Auftrag nicht abgeschlossen.");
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
