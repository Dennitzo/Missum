using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Policies;
using System.Text.Json;

namespace Missum.Ai.Server.Core.Runs;

public sealed partial class RunProcessor
{
    /// <summary>Starts a new owned attempt from an authorized child's own durable history.</summary>
    private async Task<SubagentStart> ResumeSubagentAsync(JsonElement arguments, string parentRunId,
        string operationId, RunRequest parentRequest, ModelSelection selection, InlineAgentDefinition? requestedAgent, bool parallel, CancellationToken token)
    {
        // The caller owns _subagentSpawnGate. Authorization is derived from
        // the parent's committed continuation state, never from model-supplied ownership.
        var sourceRunId = arguments.GetProperty("resumeRunId").GetString()!;
        var authorized = await _repository.GetAuthorizedSubagentContinuationAsync(parentRunId, sourceRunId, token).ConfigureAwait(false);
        if (authorized is not { } source || source.Request.Subagent is not { } sourceRelation)
            return SubagentFailure("subagent.invalid_continuation_owner",
                "Dieser frühere Subagent ist für die Fortsetzung des aktuellen Hauptlaufs nicht freigegeben.");
        if (sourceRelation.Specialization == "deepResearch")
            return SubagentFailure("web.deepResearch.tool_only",
                "Gespeicherte Recherche-Subagenten werden nicht fortgesetzt. Ihre Ergebnisse bleiben lesbar; neue Recherche erfolgt mit web.deepResearch als Werkzeug.");
        // The stored specialization decides; "general" is also what a call without agent means.
        if (requestedAgent is not null && requestedAgent.Id != sourceRelation.Specialization)
            return SubagentFailure("subagent.continuation_agent_changed",
                $"Dieser frühere Subagent ist kein {requestedAgent.DisplayName}-Agent. Setze ihn ohne agent fort; für {requestedAgent.DisplayName} ist ein eigener spawn ohne resumeRunId nötig.");
        // Plan mode only inspects; a resumed subagent keeps the access level it was started with.
        if (parentRequest.ConversationProfile == ConversationProfile.PlanMode
            && sourceRelation.Specialization != InlineAgents.ComputerUse
            && SubagentAccess.Effective(sourceRelation.Access) != SubagentAccess.Read)
            return SubagentFailure("subagent.plan_mode_read_only",
                "Im Planmodus werden nur lesende Subagenten fortgesetzt. Dieser arbeitete mit access=\"" + SubagentAccess.Effective(sourceRelation.Access)
                + "\"; setze ihn nach der Freigabe des Plans fort. Sein Stand bleibt gespeichert. Für eine Analyse beauftrage jetzt einen neuen Subagenten ohne resumeRunId.");
        if (!arguments.TryGetProperty("task", out var requestedTask) || requestedTask.ValueKind != JsonValueKind.String
            || !string.Equals(requestedTask.GetString()?.Trim(), sourceRelation.AssignedTask.Trim(), StringComparison.Ordinal))
            return SubagentFailure("subagent.continuation_task_changed",
                "Beim Fortsetzen bleibt die ursprüngliche Teilaufgabe unverändert. Übernimm task exakt aus dem gespeicherten Subagentenstand; eine neue Teilaufgabe benötigt einen eigenen spawn ohne resumeRunId.");

        var continuationOperation = "resume:" + parentRunId + ":" + sourceRunId;
        if (await _repository.FindSubagentByOperationAsync(continuationOperation, token).ConfigureAwait(false) is { } previous)
        {
            var previousRequest = await _repository.GetRequestAsync(previous.RunId, token).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Der gespeicherte Subagenten-Fortsetzungsauftrag fehlt.");
            if (previousRequest.Subagent?.ParentRunId != parentRunId
                || previousRequest.Subagent.AgentId != sourceRelation.AgentId)
                return SubagentFailure("subagent.invalid_continuation_owner", "Der gespeicherte Fortsetzungsversuch gehört zu einem anderen Hauptlauf.");
            return new(previous, previousRequest, ResumedFrom: sourceRunId);
        }
        if (source.Snapshot.State == RunState.Completed)
            return new(source.Snapshot, source.Request, ResumedFrom: sourceRunId);
        if (source.Snapshot.State is not (RunState.Cancelled or RunState.Interrupted or RunState.Failed))
            return SubagentFailure("subagent.source_still_running",
                "Der ursprüngliche Subagent ist noch aktiv. Warte auf seinen tatsächlichen Endzustand; es wurde kein paralleler Fortsetzungsversuch gestartet.");
        var inlineAgent = InlineAgentCatalog.Find(sourceRelation.Specialization);
        if (inlineAgent is not null && !InlineAgentCatalog.Available(parentRequest).Contains(inlineAgent))
            return SubagentFailure("agent.unavailable", "Dieser Agent ist für diesen Lauf nicht ausgewählt. Sein Stand bleibt gespeichert.");
        if (parallel && _subagents.IsQueueFull) return SubagentQueueFull();
        var sourceCheckpoint = await _repository.GetSubagentContinuationCheckpointAsync(sourceRunId, token).ConfigureAwait(false);
        if (sourceCheckpoint is null || sourceCheckpoint.Messages.Count == 0)
            return SubagentFailure("subagent.continuation_checkpoint_missing",
                "Für diesen Subagenten fehlt ein gespeicherter Arbeitskontext. Kein Wiederaufnahmezustand wurde erfunden; ein neuer expliziter Auftrag bleibt möglich.");

        var recovered = await RecoverSubagentToolReceiptsAsync(sourceRunId, sourceCheckpoint, token).ConfigureAwait(false);
        var childMessages = CloseInterruptedSubagentToolCalls(sourceCheckpoint.Messages, recovered).ToList();
        // Keep the evaluated child prefix and completed receipts intact. Do not
        // fork today's parent transcript over this branch's own progressed work.
        childMessages.Add(new("user", "MISSUM_SUBAGENT_FORTSETZUNG\n" + JsonSerializer.Serialize(new
        {
            sourceRunId, previousState = source.Snapshot.State, source.Snapshot.ErrorCode,
            agentId = sourceRelation.AgentId, task = sourceRelation.AssignedTask,
        }, MissumAiProtocol.CreateJsonOptions())
            + "\nSetze ausschließlich deine ursprüngliche Teilaufgabe mit diesem gespeicherten Arbeitsstand fort. "
            + "Übernimm abgeschlossene Schritte und echte Werkzeugbelege. Prüfe unbekannte Werkzeugausgänge vor einer erneuten Mutation; "
            + "eine Unterbrechung ist kein erfolgreicher Abschluss. Wiederhole keine erledigten Aufgaben oder vollständigen Texte. "
            + "Nutze die aktuell angebotenen Werkzeuge und Rechte. Liefere die noch offenen Ergebnisse an den aktuellen Hauptagenten."));

        var childRequest = (inlineAgent is null
            ? SubagentSession.CreateRequest(parentRequest, sourceRelation.AssignedTask, SubagentAccess.Effective(sourceRelation.Access),
                parentRunId, sourceRelation.AgentId, source.Request.SessionId!, selection.ModelId, operationId)
            : InlineAgentCatalog.CreateChildRequest(parentRequest, inlineAgent, sourceRelation.AssignedTask, parentRunId,
                sourceRelation.AgentId, source.Request.SessionId!, selection.ModelId, operationId)) with
        {
            // Logical task history belongs to the child, not to the new parent. Its evaluated prompt keeps its profile,
            // its stored access level and the step that started it.
            Messages = source.Request.Messages,
            ContextProfileVersion = sourceCheckpoint.ContextProfileVersion,
            Subagent = sourceRelation with
            {
                ParentRunId = parentRunId, ParentSessionId = parentRequest.SessionId,
                // Placed again when it starts; its instance may be another one than before.
                RuntimeInstanceId = null, GpuIndex = null, ParentSessionCacheKey = null, Placement = null,
            },
        };
        sourceCheckpoint = OpenProjectWorkflow.UpgradeLegacyCheckpoint(sourceCheckpoint with { Messages = childMessages },
            childRequest, selection.Role, selection.ModelId, _toolCatalog.GetAvailableTools(childRequest));
        childMessages = UserProfileContext.Refresh(sourceCheckpoint.Messages, UserProfileContext.CreateMessage(childRequest.UserProfile)).ToList();
        var childTools = sourceCheckpoint.ContextTools?.ToArray()
            ?? CreateModelToolDefinitions(_toolCatalog.GetAvailableTools(childRequest),
            selectedToolName: null, directTools: true, sourceCheckpoint.ContextProfileVersion);
        var childCacheKey = BuildRunSessionCacheKey(childRequest, sourceRelation.AgentId, selection.Role);
        childMessages = ModelRuntimeClient.PrepareLanguageBoundMessages(childMessages).ToList();
        var checkpoint = sourceCheckpoint with
        {
            Messages = childMessages,
            // The new run owns its accounting/budget; the old totals remain in
            // its immutable journal and the continuation provenance below.
            RoundCount = 0, ToolCallCount = 0, InputTokens = 0, OutputTokens = 0, BudgetWarningIssued = false,
            ActiveToolCalls = null, NextToolIndex = 0, PendingProposalId = null, PendingToolCallId = null,
            ActiveCallRound = null, ActiveCallsReadOnly = false, SelectedToolName = null,
            StreamingTurnStartEventId = null, VisibleTextLength = 0,
            RequiredToolCallRetryCount = 0, EmptyResponseRetryCount = 0, IncompleteResponseRetryCount = 0,
            InvalidToolTurnCount = 0, AppliedSteeringSequence = 0, AppliedModelSelectionEventId = 0,
            EarlySubagentDelegationPending = false, EarlySubagentDelegationRetryCount = 0,
            SelectedModelId = selection.ModelId, SelectedReasoningEffort = childRequest.ReasoningEffort,
            PreserveSessionPromptPrefix = true, UseStableSubagentToolCatalog = true,
            CanonicalStateReadRequired = false,
            ContextTools = childTools,
            ToolCatalogSignature = sourceCheckpoint.ContextProfileVersion is null ? null
                : ToolContextProfiles.Signature(childTools, selection.ModelId),
        };
        var child = await _repository.CreateSubagentAsync(childRequest, checkpoint, continuationOperation, token).ConfigureAwait(false);
        await _repository.AppendEventAsync(child.RunId, "subagent.contextResumed", new
        {
            sourceRunId, parentRunId, operationId, agentId = sourceRelation.AgentId,
            previousState = source.Snapshot.State, source.Snapshot.ErrorCode,
            childCacheKey, messageCount = childMessages.Count, recoveredToolResults = recovered.Count,
            previousRoundCount = sourceCheckpoint.RoundCount, previousToolCallCount = sourceCheckpoint.ToolCallCount,
            previousInputTokens = sourceCheckpoint.InputTokens, previousOutputTokens = sourceCheckpoint.OutputTokens,
        }, token).ConfigureAwait(false);
        return new(child, childRequest, ResumedFrom: sourceRunId);
    }

    private async Task<Dictionary<string, string>> RecoverSubagentToolReceiptsAsync(string sourceRunId,
        AgentRunCheckpoint checkpoint, CancellationToken token)
    {
        var recovered = new Dictionary<string, string>(StringComparer.Ordinal);
        var calls = checkpoint.ActiveToolCalls ?? [];
        if (checkpoint.PendingProposalId is { } proposal && checkpoint.PendingToolCallId is { } pendingCall
            && calls.Skip(checkpoint.NextToolIndex).Any(call => call.Id == pendingCall)
            && await _repository.GetToolProposalAsync(proposal, sourceRunId, token).ConfigureAwait(false) is { } ownedProposal
            && calls.Skip(checkpoint.NextToolIndex).Any(call => call.Id == pendingCall && call.Name == ownedProposal.Name
                && call.Arguments.GetRawText() == ownedProposal.Arguments.GetRawText())
            && await _repository.GetClientToolResultAsync(proposal, token).ConfigureAwait(false) is { } clientResult)
            recovered[pendingCall] = LeanResultProjection.Apply(SerializeClientToolResult(clientResult), ownedProposal.Name);
        var completed = await _repository.GetServerToolCompletedEventsAsync(sourceRunId, cancellationToken: token).ConfigureAwait(false);
        for (var index = checkpoint.NextToolIndex; index < calls.Count; index++)
        {
            var call = calls[index];
            if (recovered.ContainsKey(call.Id)) continue;
            var identity = CreateServerToolOperationId(sourceRunId, "main", checkpoint.ActiveCallRound ?? checkpoint.RoundCount,
                index, call.Id);
            var receipt = completed.LastOrDefault(item => item.RunId == sourceRunId
                && item.Data.ValueKind == JsonValueKind.Object
                && LegacyResearchContext.Text(item.Data, "toolCallId") == identity
                && LegacyResearchContext.Text(item.Data, "tool") == call.Name
                && item.Data.TryGetProperty("result", out _));
            if (receipt is not null) recovered[call.Id] = receipt.Data.GetProperty("result").GetRawText();
        }
        return recovered;
    }

    /// <summary>Closes only outstanding provider calls; a missing receipt is never replay permission.</summary>
    internal static IReadOnlyList<LmChatMessage> CloseInterruptedSubagentToolCalls(IReadOnlyList<LmChatMessage> source,
        IReadOnlyDictionary<string, string> recovered)
    {
        var messages = new List<LmChatMessage>();
        var pending = new Dictionary<string, LmToolCall>(StringComparer.Ordinal);
        foreach (var message in source)
        {
            if (message.Role != "tool") ClosePending(useRecovered: false);
            messages.Add(message);
            foreach (var call in message.ToolCalls ?? []) pending[call.Id] = call;
            if (message.Role == "tool" && message.ToolCallId is { } id) pending.Remove(id);
        }
        ClosePending(useRecovered: true);
        return messages;

        void ClosePending(bool useRecovered)
        {
            foreach (var call in pending.Values)
                messages.Add(new("tool", useRecovered && recovered.TryGetValue(call.Id, out var receipt) ? receipt
                    : "{\"status\":\"interrupted\",\"outcomeUnknown\":true,\"message\":\"Für diesen unterbrochenen Aufruf liegt kein zugeordneter dauerhafter Werkzeugausgang vor. Prüfe den tatsächlichen Zustand vor einer erneuten Änderung; nicht automatisch wiederholen.\"}",
                    ToolCallId: call.Id));
            pending.Clear();
        }
    }
}
