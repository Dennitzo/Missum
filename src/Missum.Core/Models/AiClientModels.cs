namespace Missum.Core.Models;

public enum AiProviderKind
{
    MissumAiServer,
}

public enum PromptTriggerAction
{
    // Stored by name (prompt_triggers.action, missum_ai_runs.action). Translation, TextToSpeech, LiveCaptions,
    // LiveTranslation and Audiobook were removed; migration 64 clears their stored rows.
    ImageGeneration,
    Transcription,
    AudioAnalysis,
    VideoAnalysis,
    ImageAnalysis,
    WebSearch,
    VoiceInput,
    Coding,
    DocumentCreate,
    Extension,
    PlanMode,
    Lean,
}

public enum PromptTriggerMatchMode
{
    Prefix,
    Contains,
    Exact,
}

public sealed record PromptTrigger(
    Guid Id,
    PromptTriggerAction Action,
    string Phrase,
    string Description,
    PromptTriggerMatchMode MatchMode,
    bool IsEnabled,
    int Priority,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ExtensionActionId = null);

public sealed record PromptTriggerMatch(
    PromptTrigger Trigger,
    string OriginalPrompt,
    string RemainingPrompt,
    bool DeepResearch = false,
    string DeepResearchProfile = "auto",
    // Tools selected next to the trigger's own action; they add their tools and hints to the same run.
    IReadOnlyList<string>? AdditionalActionIds = null)
{
    /// <summary>Every selected tool of this prompt: the trigger's own action first.</summary>
    public IReadOnlyList<string> SelectedActionIds =>
        [.. new[] { Trigger.ExtensionActionId }.Concat(AdditionalActionIds ?? []).Where(static id => !string.IsNullOrWhiteSpace(id)).Select(static id => id!).Distinct(StringComparer.Ordinal)];

    public bool Selects(string actionId) => SelectedActionIds.Contains(actionId, StringComparer.Ordinal);
}

public static class DeepResearchProfiles
{
    public const string Auto = "auto";
    public const string Web = "web";
    public const string ScientificEvidence = "scientificEvidence";
    public const string SystematicReview = "systematicReview";
    public const string ScopingReview = "scopingReview";
    public const string LiteratureUpdate = "literatureUpdate";
    public const string ReplicationAudit = "replicationAudit";
    public const string OpenProblem = "openProblem";
    public const string MathematicalInvestigation = "mathematicalInvestigation";

    public static bool IsValid(string? value) => value is
        Auto or Web or ScientificEvidence or SystematicReview or ScopingReview
        or LiteratureUpdate or ReplicationAudit or OpenProblem or MathematicalInvestigation;
}

public sealed record AssistantAttachment(
    Guid Id,
    Guid SessionId,
    Guid BlobId,
    string FileName,
    string ContentType,
    string Sha256,
    long Length,
    DateTimeOffset CreatedAt);

public sealed record ChatArtifact(
    Guid Id,
    Guid MessageId,
    Guid BlobId,
    string ServerArtifactId,
    string FileName,
    string ContentType,
    string Sha256,
    long Length,
    string Provider,
    DateTimeOffset CreatedAt,
    IReadOnlyDictionary<string, string>? Metadata = null,
    string? StepId = null);

public sealed record GeneratedDocument(
    Guid Id,
    Guid SessionId,
    string FileName,
    string Format,
    string SourceMarkdown,
    string Sha256,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record MissumAiRunRecord(
    Guid Id,
    Guid SessionId,
    Guid AssistantMessageId,
    PromptTriggerAction? Action,
    string IdempotencyKey,
    string? ServerRunId,
    long LastEventId,
    string State,
    string? SelectedModel,
    string? ErrorCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? WorkspacePath = null,
    string? ExtensionActionId = null,
    // Further tools of the run next to ExtensionActionId (ToolSelectionIds).
    string? AdditionalActionIds = null)
{
    public bool Selects(string actionId) => string.Equals(ExtensionActionId, actionId, StringComparison.Ordinal)
        || Missum.Core.Extensions.ToolSelectionIds.Contains(AdditionalActionIds, actionId);
}

public sealed record ClientToolExecutionRecord(
    string ProposalId,
    Guid LocalRunId,
    string ServerRunId,
    long EventId,
    string ToolName,
    string State,
    string? ResultJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
