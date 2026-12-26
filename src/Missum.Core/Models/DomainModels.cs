namespace Missum.Core.Models;

public enum ChatRole { System, User, Assistant }
public enum MessageStatus { Pending, Streaming, Completed, Cancelled, Failed, Interrupted }
/// <summary>
/// Chat modes. The numbers are stored (settings, client state); 3 belonged to the removed Claude Meetings mode,
/// 4 to the removed Claude Design mode, 6 to the removed management mode and 7 to the removed company mode.
/// They stay unused so ModelHub keeps its value.
/// </summary>
public enum ChatMode { General = 0, Coding = 1, ClaudeScience = 2, ModelHub = 5 }
// Stored profiles; 'audiobook' belonged to the removed audiobook tool (migration 64 converts it to 'general').
public enum MessageContentProfile { General }
public enum SessionContextProfile { General }
public enum ProjectStatus { Active, Archived }
public enum AssetCategory { Pdf, Drawing, Image, Meeting, Other, Cpdb, Ifc }
public enum AppTheme { System, Light, Dark }
public enum WindowDisplayState { Normal, Maximized }
public sealed record ChatSession(
    Guid Id,
    string Title,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    ChatMode ChatMode,
    string Draft = "",
    string? PersistentExtensionActionId = null,
    long ConversationRevision = 0,
    string? CodingWorkspacePath = null,
    Guid? SessionGroupId = null,
    // Every tool the user switched on for the session (ToolSelectionIds); PersistentExtensionActionId is its
    // single-tool predecessor and stays filled for the one tool older code paths read.
    string? ToolSelection = null)
{
    public IReadOnlyList<string> SelectedActionIds =>
        Missum.Core.Extensions.ToolSelectionIds.Parse(ToolSelection ?? PersistentExtensionActionId);
}

/// <summary>
/// What migration 70 left to clean up outside the database after removing „Claude Meetings“ and „Unternehmen“:
/// a removed session (Kind "session"), a folder whose project memory is forgotten ("projectMemory") or the old
/// meetings folder ("meetingsFolder").
/// </summary>
public sealed record RemovedModeCleanup(string Kind, Guid? SessionId, string? WorkspacePath);

public sealed record ChatSessionGroup(
    Guid Id,
    string Name,
    bool IsCollapsed = false,
    DateTimeOffset CreatedAt = default,
    string? WorkspacePath = null,
    ChatMode ChatMode = ChatMode.General);

public sealed record SessionGroupAssignment(
    Guid? Id,
    string Name,
    IReadOnlyList<Guid> SessionIds);

public sealed record ChatMessage(
    Guid Id,
    Guid SessionId,
    ChatRole Role,
    string Content,
    MessageStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Error = null,
    ToolExecutionInfo? ToolExecution = null,
    string? ContextSummary = null,
    MessageContentProfile ContentProfile = MessageContentProfile.General,
    long Revision = 1,
    IReadOnlyList<AssistantToolStep>? ToolSteps = null);

public sealed record AssistantToolStep(
    string Id,
    string Tool,
    string Status,
    string? Detail = null,
    string? PreviewHtml = null,
    string? InputJson = null,
    string? OutputJson = null,
    string? Explanation = null,
    int? ContentOffset = null,
    DateTimeOffset? StartedAt = null,
    DateTimeOffset? CompletedAt = null,
    DateTimeOffset? UpdatedAt = null,
    string? AgentId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool DetailsDeferred = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] ToolStepDisplayHeader? DisplayHeader = null)
{
    // Display/storage limit only. Tool collection and model-context budgets are independent.
    // Complete command and process outputs (64 MiB) must fit, so the persisted receipt is never cut.
    public const int MaximumDetailCharacters = 64 * 1024 * 1024;
    public const int MaximumStructuredJsonCharacters = 64 * 1024 * 1024;
    public const int MaximumExplanationCharacters = 2_000;

    public static AssistantToolStep Merge(AssistantToolStep? previous, AssistantToolStep incoming)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        if (previous is null) return incoming;
        if (incoming.Status == "running" && previous.Status != "running"
            && incoming.Tool is not ("assistant.reasoning" or "assistant.narration" or "assistant.progress")) return previous;
        if (previous.UpdatedAt is { } previousAt
            && (incoming.UpdatedAt is { } incomingAt && incomingAt < previousAt
                || incoming.UpdatedAt is null)) return previous;
        return incoming with
        {
            InputJson = previous.InputJson ?? incoming.InputJson,
            OutputJson = incoming.OutputJson ?? previous.OutputJson,
            Explanation = incoming.Tool is "context.compact"
                ? incoming.Explanation ?? previous.Explanation : previous.Explanation ?? incoming.Explanation,
            ContentOffset = incoming.ContentOffset ?? previous.ContentOffset,
            StartedAt = previous.StartedAt ?? incoming.StartedAt,
            CompletedAt = incoming.Status == "running" ? null : incoming.CompletedAt ?? previous.CompletedAt,
            UpdatedAt = incoming.UpdatedAt ?? previous.UpdatedAt,
            Detail = incoming.Detail ?? previous.Detail,
            PreviewHtml = incoming.PreviewHtml ?? previous.PreviewHtml,
            AgentId = previous.AgentId ?? incoming.AgentId,
        };
    }
}

public sealed record ChatTurn(ChatMessage UserMessage, ChatMessage AssistantMessage);

public sealed record ConversationSnapshot(
    ChatSession Session,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyDictionary<Guid, IReadOnlyList<ChatArtifact>> Artifacts);

/// <summary>Display-only pagination; never used to assemble a model request or cache prefix.</summary>
public sealed record ConversationCursor(DateTimeOffset CreatedAt, Guid Id);
public sealed record ConversationPrompt(Guid Id, DateTimeOffset CreatedAt, string Preview,
    Guid? ParentMessageId = null, string? StepId = null, int? ContentOffset = null, long? StepOrdinal = null,
    DateTimeOffset? ParentCreatedAt = null, long? SteeringSequence = null);
public sealed record ConversationPage(ConversationSnapshot Conversation, bool HasMore,
    ConversationCursor? Before, int TotalMessages,
    IReadOnlyDictionary<Guid, ConversationToolStepWindow>? ToolStepWindows = null,
    ConversationPrompt? TargetPrompt = null);

public sealed record SessionContextPreparation(
    string CacheKey,
    Guid SessionId,
    string HistoryRevision,
    string ModelId,
    int ContextBudget,
    Guid ThroughMessageId,
    int MessageCount,
    string PreparedText,
    DateTimeOffset CreatedAt,
    SessionContextProfile Profile = SessionContextProfile.General);

public sealed record ToolExecutionInfo(
    string Tool,
    string Context,
    string Status,
    string? Detail = null,
    string? Provider = null);

public sealed record Project(
    Guid Id,
    string Name,
    string ConstructionProject,
    string Description,
    string Notes,
    ProjectStatus Status,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ChecklistItem(
    Guid Id,
    Guid ProjectId,
    string Text,
    bool IsCompleted,
    int SortOrder,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ProjectAsset(
    Guid Id,
    Guid ProjectId,
    Guid BlobId,
    string FileName,
    string ContentType,
    AssetCategory Category,
    string? SourcePath,
    string Sha256,
    long Length,
    int SortOrder,
    long Revision,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? Title = null);

public sealed record AssetThumbnail(
    Guid AssetId,
    Guid BlobId,
    string ContentType,
    int Width,
    int Height,
    DateTimeOffset CreatedAt);

public sealed record BinaryObjectDescriptor(
    Guid Id,
    string Sha256,
    long Length,
    string ContentType,
    int ChunkCount,
    DateTimeOffset CreatedAt);

public sealed record StoredDocument(
    Guid Id,
    Guid SessionId,
    Guid BlobId,
    string FileName,
    string ContentType,
    string Sha256,
    long Length,
    int PageCount,
    DateTimeOffset CreatedAt,
    DocumentPreparationStatus PreparationStatus = DocumentPreparationStatus.Ready,
    int PreparationProgress = 100,
    bool WasReused = false,
    string? PreparationError = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ComposerSelectionId = null);

public enum DocumentPreparationStatus
{
    Extracting,
    Preparing,
    Ready,
    Failed,
}

public sealed record DocumentContextHit(
    Guid DocumentId,
    string Sha256,
    string FileName,
    int PageNumber,
    string Text,
    double Score,
    string? ChunkId = null);

public sealed record DocumentIndexChunk(
    string Id,
    Guid DocumentId,
    string Sha256,
    string FileName,
    int PageNumber,
    string Text,
    IReadOnlyList<double>? Embedding = null);

public sealed record DocumentChunkEmbedding(
    string ChunkId,
    string ModelId,
    IReadOnlyList<double> Values);

public sealed record DocumentContextPreparation(
    string CacheKey,
    Guid SessionId,
    string CorpusRevision,
    string PromptFingerprint,
    string ModelId,
    int ContextBudget,
    string PreparedText,
    IReadOnlyList<DocumentContextHit> Evidence,
    DateTimeOffset CreatedAt);

public sealed record DocumentPage(Guid DocumentId, int PageNumber, string Text, string? FileName = null);

public sealed record DocumentIngestResult(
    StoredDocument? Document,
    bool Success,
    string? Error,
    bool HasExtractableText);

public sealed record LocalAiModel(
    string Id,
    string? DisplayName = null,
    int? ContextLength = null,
    bool SupportsTools = false,
    bool SupportsVision = false,
    IReadOnlyList<string>? ReasoningEfforts = null,
    string? DefaultReasoningEffort = null);

public sealed record LocalChatMessage(ChatRole Role, string Content);

public sealed record ContextBuildRequest(
    string SystemPrompt,
    string UserPrompt,
    IReadOnlyList<ChatMessage> History,
    IReadOnlyList<DocumentPage> DocumentPages,
    int ContextLength);

public sealed record ContextBuildResult(
    IReadOnlyList<LocalChatMessage> Messages,
    int EstimatedTokens,
    bool WasTruncated,
    string? TruncationNotice,
    string? RequestEnvelopeJson = null,
    IReadOnlyList<string>? PolicyReferences = null,
    int MaxOutputTokens = 1_024);

public sealed record WindowPlacement(
    double X = 120,
    double Y = 80,
    double Width = 1280,
    double Height = 820,
    string? MonitorId = null,
    double SavedDpi = 96,
    WindowDisplayState State = WindowDisplayState.Normal);

public sealed record AppSettings
{
    public string? LocalAiModelDirectory { get; init; }
    public const int CurrentVersion = 21;
    public const string DefaultSelectedModel = "gpt-oss-120b";
    public const string DefaultAccentColor = "#B0B0B0";
    public const string DefaultLanguage = "en-US";
    public const string CyberpunkAccentColor = "#FCEE0A";
    public const string LegacyCyberpunkMintAccentColor = "#00FF9C";
    public const string DefaultBackgroundColor = "#181818";
    public const int MaximumRecentActivityTextLength = 180;

    public int Version { get; init; } = CurrentVersion;
    // Independent of navigation/window state; used by desktop and LAN preference editors.
    public long PreferencesRevision { get; init; }
    public bool IsAutomaticSpeechEnabled { get; init; }
    /// <summary>"Denkprozess anzeigen": the model's reasoning streams as greyer answer text instead of "Denke nach".</summary>
    public bool IsReasoningVisible { get; init; }
    public AiProviderKind AiProvider { get; init; } = AiProviderKind.MissumAiServer;
    public string MissumAiServerUrl { get; init; } = "http://127.0.0.1:8080";
    public string MissumAiProtocolVersion { get; init; } = "1.0";
    public string LiveCaptionLanguage { get; init; } = "auto";
    public string? SelectedModel { get; init; } = DefaultSelectedModel;
    [System.Text.Json.Serialization.JsonIgnore]
    public string? SelectedCodingModel { get; init; }
    /// <summary>The text-to-image model "Bild erstellen" draws with; null takes the first one that is complete.</summary>
    public string? SelectedImageModel { get; init; }
    /// <summary>The text-to-video model "Video erstellen" draws with; null takes the first one that is complete.</summary>
    public string? SelectedVideoModel { get; init; }
    public string? CodingWorkspacePath { get; init; }
    public bool AssistantOutputsVisible { get; init; } = true;
    // Legacy JSON field retained for backward-compatible deserialization. "auto"
    // uses the gateway's highest supported model-specific reasoning default.
    public string ReasoningEffort { get; init; } = "auto";
    public Dictionary<string, string> ReasoningEffortsByModel { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, int> ContextLimitsByModel { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public AppTheme Theme { get; init; } = AppTheme.Dark;
    public string AccentColor { get; init; } = DefaultAccentColor;
    public string BackgroundColor { get; init; } = DefaultBackgroundColor;
    /// <summary>Optional translucent "Liquid Glass" window material; off keeps the opaque classic look.</summary>
    public bool IsLiquidGlassEnabled { get; init; }
    public string Language { get; init; } = DefaultLanguage;
    public WindowPlacement Window { get; init; } = new();
    public double NavigationPaneWidth { get; init; } = 320;
    public bool IsNavigationPaneOpen { get; init; } = true;
    public bool IsAssistantSessionPaneOpen { get; init; } = true;
    public string LastRoute { get; init; } = "assistant";
    public ChatMode SelectedChatMode { get; init; } = ChatMode.General;
    public Guid? ActiveGeneralSessionId { get; init; }
    public Guid? ActiveCodingSessionId { get; init; }
    public Guid? ActiveClaudeScienceSessionId { get; init; }
    public Guid? ActiveModelHubSessionId { get; init; }
    /// <summary>Model Hub download folder; null means %USERPROFILE%\.cache\huggingface.</summary>
    public string? ModelHubDownloadDirectory { get; init; }
    // Compatibility alias for call sites that have not yet moved to the two
    // mode-specific pointers. The coordinator keeps it synchronized.
    public Guid? ActiveSessionId { get; init; }
    public Guid? ActiveProjectId { get; init; }
    public string? LastActivityText { get; init; }
    public DateTimeOffset? LastActivityAt { get; init; }
}

public sealed record SessionLogEntry(
    long Sequence,
    DateTimeOffset Timestamp,
    string Level,
    string Category,
    string Message,
    int EventId,
    string? Exception,
    IReadOnlyDictionary<string, string?> Properties);

public sealed record BackupResult(string Path, string Sha256, DateTimeOffset CreatedAt);

public sealed class RevisionConflictException(string entity, Guid id)
    : InvalidOperationException($"{entity} '{id}' wurde zwischenzeitlich geändert.");

public sealed class UnsupportedDocumentException(string message) : NotSupportedException(message);



