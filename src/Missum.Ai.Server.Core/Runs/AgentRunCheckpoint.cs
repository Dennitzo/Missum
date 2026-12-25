using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Coding;

namespace Missum.Ai.Server.Core.Runs;

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Skip)]
public sealed record AgentRunCheckpoint(
    IReadOnlyList<LmChatMessage> Messages,
    long RoundCount,
    long ToolCallCount,
    long InputTokens,
    long OutputTokens,
    IReadOnlyList<LmToolCall>? ActiveToolCalls = null,
    int NextToolIndex = 0,
    string? PendingProposalId = null,
    string? PendingToolCallId = null,
    string? SelectedToolName = null,
    int RequiredToolCallRetryCount = 0,
    bool BudgetWarningIssued = false,
    bool HtmlRenderUsed = false,
    long CompactionCount = 0,
    int? VisibleTextLength = null,
    long? StreamingTurnStartEventId = null,
    CodingWorkingState? WorkingState = null,
    long? ActiveCallRound = null,
    bool ActiveCallsReadOnly = false,
    int EmptyResponseRetryCount = 0,
    int IncompleteResponseRetryCount = 0,
    bool PreserveSessionPromptPrefix = false,
    bool WorkingStatePromptIncluded = false,
    long AppliedSteeringSequence = 0,
    bool DeepResearchCompleted = false,
    int InvalidToolTurnCount = 0,
    string? SelectedModelId = null,
    string? SelectedReasoningEffort = null,
    long AppliedModelSelectionEventId = 0,
    bool UseStableSubagentToolCatalog = false,
    bool ResearchManagedByAgent = false,
    bool EarlySubagentDelegationPending = false,
    int EarlySubagentDelegationRetryCount = 0,
    bool CanonicalStateReadRequired = false,
    ScientificStateRunProgress? ScientificStateProgress = null,
    string? ContextProfileVersion = null,
    string? ToolCatalogSignature = null,
    IReadOnlyList<LmToolDefinition>? ContextTools = null,
    string? ResearchStateStamp = null,
    string ContextScope = "session-v3",
    bool SciencePlanInitialized = false,
    IReadOnlyList<LmToolDefinition>? LastModelTools = null,
    CommandMonitoringCheckpoint? CommandMonitoring = null,
    int PlanFormatVersion = 0,
    bool ComputerObservationRequired = false,
    int ComputerObservationRetries = 0,
    IReadOnlyList<BackgroundProcessCheckpoint>? BackgroundProcesses = null,
    DateTimeOffset? PendingDetachAt = null,
    bool WaitingForBackground = false,
    // The rules and tools these messages were evaluated with (SessionPrompt); null on a checkpoint of an older version.
    string? PromptSignature = null,
    // Running processes the model was told about when it wanted to finish; a further finish ends the run.
    IReadOnlyList<string>? BackgroundFinishNoticeIds = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? RetiredReviewMainContent { get; init; }
}

public sealed record CommandMonitoringCheckpoint(string? ProposalId, long LastProgressRevision,
    DateTimeOffset? LastAttemptAt, IReadOnlyList<string> ClosedToolCallIds);
