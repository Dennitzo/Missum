using Missum.Ai.Contracts;
using Missum.Core.Contracts;
using Missum.Core.Chat;
using Missum.Core.Coding;
using Missum.Core.Extensions;
using Missum.App.Services.Extensions;
using Missum.Core.Memory;
using Missum.Core.Models;
using System.Text.Json;

namespace Missum.App.Services;

public sealed partial class AssistantCoordinator(
    IChatRepository chats,
    IDocumentIngestor documents,
    IContextAssembler contextAssembler,
    IAssistantAttachmentRepository attachments,
    IChatArtifactRepository artifacts,
    IConversationSnapshotRepository conversationSnapshots,
    MissumAiAssistantService? missumAi,
    SettingsCoordinator settings,
    RecentActivityService recentActivity,
    AssistantRuntimeProfile? runtimeProfile = null,
    IExtensionActionCatalog? extensionActions = null,
    IExtensionRuntimeService? extensionRuntime = null,
    IProjectMemoryStore? projectMemory = null,
    IAssistantRunScheduler? runScheduler = null,
    NativeSessionCacheCleanupService? cacheCleanup = null,
    ScientificPublicationService? publicationService = null,
    ScientificPresentationCoordinator? presentation = null,
    ModelCapabilityRegistry? modelCapabilities = null,
    CompanyService? companies = null,
    UserMemoryService? userMemory = null)
{
    private AppSettings CurrentSettings => AssistantClientExecutionScope.Resolve(settings.Current);
    private Task UpdateViewSettingsAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default) =>
        AssistantClientExecutionScope.UpdateAsync(settings, update, cancellationToken);

    private const string DefaultSessionTitle = "Neue Sitzung";
    private sealed record QueuedChatInput(ChatSession Session, PromptTriggerMatch? Match);
    private const string DefaultSystemPrompt = "Du bist ein allgemeiner lokaler AI-Assistent. Unterstütze die konkrete Aufgabe des Nutzers, etwa beim Programmieren, Schreiben, Lernen, Analysieren oder Planen. Passe Sprache, Detailtiefe und Vorgehen an die Frage an. Unterscheide belegte Informationen von Annahmen, benenne relevante Unsicherheiten und erfinde keine Fakten, Quellen oder Ergebnisse.";
    internal static string? DerivePromptSessionTitle(string prompt)
    {
        var value = string.Join(' ', (prompt ?? string.Empty)
            .Replace("**", string.Empty, StringComparison.Ordinal)
            .Replace("__", string.Empty, StringComparison.Ordinal)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '#', '`');
        const int maximumLength = 160;
        if (value.Length > maximumLength)
        {
            var end = value.LastIndexOf(' ', maximumLength);
            if (end <= 0) end = maximumLength;
            if (char.IsHighSurrogate(value[end - 1])) end--;
            value = value[..end].TrimEnd();
        }
        return value.Length == 0 ? null : value;
    }
    private int _startupRunsHandled;

    private async Task<ChatSession> SaveSubmittedPromptTitleAsync(ChatSession session, string prompt,
        Func<string, object, string?, Task> emit, string requestId, CancellationToken cancellationToken)
    {
        var title = DerivePromptSessionTitle(prompt);
        if (title is null || string.Equals(session.Title, title, StringComparison.Ordinal)) return session;
        // The company's own prompts (start, automatic continuation) are not the user's words: they name no session.
        if (prompt is CompanyService.ContinuePrompt or CompanyService.StartPrompt) return session;
        // The fixed session of a company project keeps „Unternehmensname - Projektname“ whatever is asked in it.
        if (companies is not null && await companies.IsFixedSessionAsync(session.Id, cancellationToken).ConfigureAwait(false)) return session;
        await chats.RenameSessionAsync(session.Id, title, cancellationToken).ConfigureAwait(false);
        // Refresh only shared sidebar/tab metadata. A title change must not
        // reload a long conversation or disturb a concurrent client's draft.
        await emit("session.grouped", await BuildSessionSidebarSnapshotAsync(false, cancellationToken).ConfigureAwait(false),
            requestId).ConfigureAwait(false);
        return session with { Title = title };
    }
    private Task? _resumeTask;
    private readonly object _resumeLock = new();
    // Screen and system stay awake while a run streams (display power-down under GPU load crashed the driver).
    private static readonly RunWakeLock WakeLock = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, AssistantDisplayState> _displayStates = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, Task> _scheduledRunObservers = new();
    private readonly IExtensionActionCatalog _extensionActions = extensionActions ?? ExtensionActionCatalog.CreateWithBuiltIns();
    private readonly IAssistantRunScheduler? _runScheduler = runScheduler;
    private readonly NativeSessionCacheCleanupService? _cacheCleanup = cacheCleanup
        ?? (runtimeProfile is null ? null : new(runtimeProfile));

    internal sealed record AssistantDisplayState(Guid MessageId, string? ModelSelection, bool IsCoding,
        bool IsRunning, string? Status = null, string? Detail = null, string? Model = null,
        int? ContextUsed = null, int? ContextLimit = null, int? LoadedFiles = null, bool ContextWasCompacted = false,
        string? GenerationState = null, int? GeneratedTokens = null, DateTimeOffset? GenerationUpdatedAt = null,
        string? ContextSource = null, int? ProcessedPromptTokens = null, int? TotalPromptTokens = null,
        double? PromptProgress = null);

    private async Task ObserveDisplayStateAsync(MissumAiAssistantUpdate update)
    {
        if (update.Kind is not (MissumAiAssistantUpdateKind.Started or MissumAiAssistantUpdateKind.Status
            or MissumAiAssistantUpdateKind.Completed or MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed)) return;
        var isCoding = _displayStates.TryGetValue(update.Message.SessionId, out var previous)
            && previous.MessageId == update.Message.Id ? previous.IsCoding
                : IsCodingAgentSession((await chats.GetSessionAsync(update.Message.SessionId, CancellationToken.None).ConfigureAwait(false))?.ChatMode);
        var selection = CurrentSettings.SelectedModel;
        _displayStates.AddOrUpdate(update.Message.SessionId,
            _ => Merge(new(update.Message.Id, selection, isCoding, true)),
            (_, current) => Merge(current.MessageId == update.Message.Id ? current : new(update.Message.Id, selection, isCoding, true)));

        AssistantDisplayState Merge(AssistantDisplayState current)
        {
            var reasoningOnly = update.ToolStep?.Tool == "assistant.reasoning";
            var resumed = update.Kind == MissumAiAssistantUpdateKind.Started && current.IsRunning && current.Status is not null
                && update.ToolStep?.Tool != MissumAiAssistantService.ContinuationStepTool;
            // Staged Science streams internal text fragments through model
            // progress too. They must not replace the last real token pulse.
            var preserveGeneration = reasoningOnly || resumed || update.GenerationState is "reasoningDelta" or "contentDelta";
            return current with
            {
                IsRunning = update.Kind is not (MissumAiAssistantUpdateKind.Completed or MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed),
                Status = reasoningOnly || resumed ? current.Status : update.Status ?? current.Status,
                Detail = reasoningOnly || resumed ? current.Detail : update.Detail ?? current.Detail,
                Model = reasoningOnly ? current.Model : update.Model ?? current.Model,
                ContextUsed = update.ContextUsed ?? current.ContextUsed,
                ContextSource = update.ContextUsed.HasValue ? update.ContextSource ?? "estimated" : current.ContextSource,
                ContextLimit = update.ContextLimit ?? current.ContextLimit,
                LoadedFiles = update.LoadedFiles ?? current.LoadedFiles,
                ContextWasCompacted = update.ContextUsed.HasValue ? update.ContextWasCompacted : current.ContextWasCompacted,
                GenerationState = preserveGeneration ? current.GenerationState : update.GenerationState,
                GeneratedTokens = preserveGeneration ? current.GeneratedTokens : update.GeneratedTokens,
                GenerationUpdatedAt = preserveGeneration ? current.GenerationUpdatedAt : update.GenerationUpdatedAt,
                ProcessedPromptTokens = preserveGeneration ? current.ProcessedPromptTokens
                    : update.ProcessedPromptTokens ?? (update.GenerationState == current.GenerationState ? current.ProcessedPromptTokens : null),
                TotalPromptTokens = preserveGeneration ? current.TotalPromptTokens
                    : update.TotalPromptTokens ?? (update.GenerationState == current.GenerationState ? current.TotalPromptTokens : null),
                PromptProgress = preserveGeneration ? current.PromptProgress
                    : update.PromptProgress ?? (update.GenerationState == current.GenerationState
                        && update.ProcessedPromptTokens is not >= 0 && update.TotalPromptTokens is not >= 0 ? current.PromptProgress : null),
            };
        }
    }

    public async Task SaveDraftAsync(Guid sessionId, string draft, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(draft.Length, 100_000);
        await AssistantClientExecutionScope.SaveDraftAsync(sessionId, draft, settings.Current, cancellationToken).ConfigureAwait(false);
        if (!AssistantClientExecutionScope.IsFrozen)
            await chats.SaveDraftAsync(sessionId, draft, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetCodingWorkspacePathAsync(Guid sessionId, string path, CancellationToken cancellationToken = default)
    {
        EnsureContextCanChange(sessionId);
        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException("Der Workspace-Ordner existiert nicht.");
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die ausgewählte Sitzung wurde nicht gefunden.");
        await CodingWorkspaceGit.EnsureRepositoryAsync(fullPath, cancellationToken).ConfigureAwait(false);
        // A workspace is session context in every chat mode, not a tool selection.
        await chats.SetCodingWorkspacePathAsync(session.Id, fullPath, activateCoding: false, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PromptTriggerAction?> GetRequiredMediaCaptureAsync(
        JsonElement payload,
        CancellationToken cancellationToken = default)
    {
        var prompt = GetRequiredString(payload, "prompt", 100_000);
        var sessionId = GetOptionalGuid(payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die AI-Sitzung wurde nicht gefunden.");
        var explicitExtensionActionId = GetExplicitExtensionActionId(payload);
        var match = await ResolvePromptMatchAsync(
            session,
            prompt,
            explicitExtensionActionId,
            cancellationToken).ConfigureAwait(false);
        var action = match?.Trigger.Action;
        if (action is not (PromptTriggerAction.AudioAnalysis
            or PromptTriggerAction.VideoAnalysis
            or PromptTriggerAction.ImageAnalysis))
        {
            return null;
        }

        var hasDocuments = (await documents.ListAsync(sessionId, cancellationToken).ConfigureAwait(false)).Count > 0;
        var sessionAttachments = await attachments.ListAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return HasMediaAnalysisContext(action.Value, hasDocuments, sessionAttachments)
            ? null
            : action;
    }

    internal static bool HasMediaAnalysisContext(
        PromptTriggerAction action,
        bool hasDocuments,
        IReadOnlyList<AssistantAttachment> sessionAttachments) =>
        hasDocuments || sessionAttachments.Any(item => action switch
        {
            PromptTriggerAction.ImageAnalysis => item.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase),
            PromptTriggerAction.VideoAnalysis => item.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase),
            PromptTriggerAction.AudioAnalysis => item.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase),
            _ => false,
        });

    internal static string MediaActionName(PromptTriggerAction action) => action switch
    {
        PromptTriggerAction.AudioAnalysis => "audioAnalysis",
        PromptTriggerAction.VideoAnalysis => "videoAnalysis",
        PromptTriggerAction.ImageAnalysis => "imageAnalysis",
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public async Task CancelCurrentAsync(Guid? sessionId = null)
    {
        var snapshot = _runScheduler?.Snapshot;
        // Continuations and reattached SSE readers run outside the queue. Capture
        // their cancellation before cancelling a ticket, otherwise the linked
        // scheduler token can detach the reader and clear its server run ID first.
        var cancelActive = missumAi is not null
            && (!sessionId.HasValue || missumAi.ActiveSessionId == sessionId.Value)
                ? missumAi.CancelCurrentAndWaitAsync(sessionId, CancellationToken.None)
                : Task.CompletedTask;
        if (_runScheduler is not null && snapshot is not null)
        {
            if (snapshot.Active is { } active
                && (!sessionId.HasValue || active.SessionId == sessionId.Value))
            {
                _runScheduler.TryCancel(active.TicketId);
            }
            else
            {
                var queued = snapshot.Pending.FirstOrDefault(item => !sessionId.HasValue || item.SessionId == sessionId.Value);
                if (queued is not null) _runScheduler.TryCancel(queued.TicketId);
            }
        }

        await cancelActive.ConfigureAwait(false);
    }

    public Task<object> BuildSnapshotAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => BuildSnapshotCoreAsync(cancellationToken), cancellationToken);

    private async Task<object> BuildSnapshotCoreAsync(CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(contextAssembler); // Retain the constructor contract; UI never assembles model history.
        var activeSession = await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        var page = await conversationSnapshots.GetPageAsync(activeSession.Id, cancellationToken: cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die aktive Chat-Sitzung wurde nicht gefunden.");
        var conversation = page.Conversation;
        var auxiliary = await PrepareDisplayedPageAsync(page, cancellationToken).ConfigureAwait(false);
        var session = conversation.Session with { Draft = AssistantClientExecutionScope.Draft(conversation.Session.Id, conversation.Session.Draft, settings.Current) };
        var selectedChatMode = session.ChatMode;
        var sessions = await chats.ListSessionsAsync(selectedChatMode, cancellationToken: cancellationToken).ConfigureAwait(false);
        var messages = conversation.Messages;
        var artifactItems = conversation.Artifacts;
        var documentItems = await documents.ListAsync(session.Id, cancellationToken).ConfigureAwait(false);
        var attachmentItems = await attachments.ListAsync(session.Id, cancellationToken).ConfigureAwait(false);
        var sessionGroups = await chats.ListSessionGroupsAsync(selectedChatMode, cancellationToken).ConfigureAwait(false);
        var extensionWorkspaceRoot = ResolveSessionWorkspaceRoot(session, sessionGroups);
        // The fixed session of a company's project is a Codex chat, but it works behind the Missum lock.
        var companyOwned = session.ChatMode == ChatMode.Company
            || companies is not null && await companies.IsFixedSessionAsync(session.Id, cancellationToken).ConfigureAwait(false);
        var documentGroupStatus = BuildDocumentGroupStatus(documentItems, attachmentItems.Count);
        // A snapshot is local UI state. Never make sidebar/session interaction wait for
        // the native model runtime, which may be offline or loading a model.
        var isCodingSession = IsCodingAgentSession(session.ChatMode);
        var selectedModel = isCodingSession ? CurrentSettings.SelectedModel : CurrentSettings.SelectedModel;
        var contextLimit = ModelContextSelection.Resolve(settings.Current, selectedModel ?? "", ModelContextProfiles.ResolveMaximum(selectedModel, isCodingSession ? "coding" : "general"));
        // Opening a view must never assemble, truncate or warm the model context.
        // Only real generation metrics describe the server's complete context.
        var context = new ContextBuildResult([], 0, false, "Der Kontextverbrauch wird beim AI-Lauf ermittelt.");
        _displayStates.TryGetValue(session.Id, out var display);
        if (display is not null && (display.IsCoding != isCodingSession || display.ModelSelection != selectedModel
            && !(missumAi?.IsRunning == true && missumAi.ActiveSessionId == session.Id))) display = null;
        var displayMessage = display is null ? null : messages.FirstOrDefault(message => message.Id == display.MessageId);
        var isSessionRunning =
            missumAi?.IsRunning == true && missumAi.ActiveSessionId == session.Id
            || display?.IsRunning == true && displayMessage?.Status is MessageStatus.Pending or MessageStatus.Streaming;
        var runQueue = _runScheduler?.Snapshot;
        return new
        {
            sessionGroups = sessionGroups.Select(group => new
            {
                group.Id,
                group.Name,
                group.IsCollapsed,
                group.CreatedAt,
                group.WorkspacePath,
                chatMode = ChatModeName(group.ChatMode),
                sessionIds = sessions.Where(item => item.SessionGroupId == group.Id).Select(item => item.Id),
            }),
            sessions = sessions.Select(ToSessionDto),
            messages = messages.Select(message => ToMessageDto(
                message,
                artifactItems.TryGetValue(message.Id, out var messageArtifacts) ? messageArtifacts : null,
                page.ToolStepWindows?.GetValueOrDefault(message.Id))),
            subagents = ToSubagentDtos(ReadActivitySummaries(auxiliary)),
            auxiliaryMessages = auxiliary.Select(message => new { id = message.Id, toolSteps = message.ToolSteps }),
            historyPage = new { page.HasMore, page.Before, page.TotalMessages },
            toolStepWindows = page.ToolStepWindows,
            workingPlan = await BuildWorkingPlanAsync(session.Id, cancellationToken).ConfigureAwait(false),
            conversationRevision = session.ConversationRevision,
            documents = documentItems.Select(ToDocumentDto),
            submittedDocumentIds = await artifacts.ListSubmittedDocumentIdsAsync(session.Id, cancellationToken).ConfigureAwait(false),
            attachments = attachmentItems.Select(ToAttachmentDto),
            actionDescriptors = BuildActionDescriptors(selectedChatMode, page.TotalMessages, extensionWorkspaceRoot, companyOwned),
            actionGroups = BuildActionGroupDescriptors(selectedChatMode),
            // Live connection summary of program integrations (Blender and later editors), so the
            // composer chip can show which scene is open or that the connection is still missing.
            programIntegrations = ProgramIntegrationStatusReader.Read()
                .Select(static status => (object)new
                {
                    status.ActionId,
                    status.ExtensionId,
                    status.Connected,
                    status.SceneName,
                    status.ProjectName,
                    status.Detail,
                    chipSuffix = status.ChipSuffix,
                    menuNote = status.MenuNote,
                    updatedAt = status.UpdatedAt?.ToString("O"),
                }).ToArray(),
            documentGroupStatus,
            activeSessionId = session.Id,
            productName = runtimeProfile?.ProductName ?? "AI Assistent",
            assistantTitle = runtimeProfile?.ProductName ?? "AI Assistent",
            productIdentity = new { assistantTitle = runtimeProfile?.ProductName ?? "AI Assistent" },
            bridgeContract = AssistantProtocol.BuildProtocolContract(),
            publicationCapabilities = new { available = publicationService is not null },
            chatMode = ChatModeName(selectedChatMode),
            selectedChatMode = ChatModeName(selectedChatMode),
            draft = session.Draft,
            isRunning = isSessionRunning,
            isAiBusy = missumAi?.IsRunning == true
                || _displayStates.Values.Any(item => item.IsRunning)
                || runQueue?.IsIdle == false,
            activeRunSessionId = missumAi?.ActiveSessionId ?? runQueue?.Active?.SessionId,
            activeRunId = missumAi?.ActiveRunId,
            runQueue = runQueue is null ? null : ToRunQueueDto(runQueue),
            runMessageId = isSessionRunning ? display?.MessageId : null,
            runStatus = isSessionRunning ? display?.Status ?? "Denkt nach" : null,
            runDetail = isSessionRunning ? display?.Detail : null,
            generationState = isSessionRunning ? display?.GenerationState : null,
            generatedTokens = isSessionRunning ? display?.GeneratedTokens : null,
            generationUpdatedAt = isSessionRunning ? display?.GenerationUpdatedAt : null,
            processedPromptTokens = isSessionRunning ? display?.ProcessedPromptTokens : null,
            totalPromptTokens = isSessionRunning ? display?.TotalPromptTokens : null,
            promptProgress = isSessionRunning ? display?.PromptProgress : null,
            loadedFiles = display?.LoadedFiles,
            model = display?.Model ?? (isCodingSession ? selectedModel ?? "Lokaler AI-Server" : "Lokaler AI-Server"),
            provider = CurrentSettings.AiProvider.ToString(),
            contextUsed = display?.ContextUsed ?? context.EstimatedTokens,
            contextLimit = display?.ContextLimit ?? contextLimit,
            contextWasTruncated = display?.ContextUsed is not null ? display.ContextWasCompacted : context.WasTruncated,
            contextNotice = display?.ContextUsed is not null ? null : context.TruncationNotice,
            contextSource = display?.ContextUsed is not null ? display.ContextSource ?? "estimated" : "estimated",
            contextMessageId = display?.ContextUsed is not null ? display.MessageId : (Guid?)null,
            selectedExtensionActionId = ActivePersistentActionId(session),
            selectedToolAction = LegacyToolAliasFor(ActivePersistentActionId(session)),
            reasoningModelId = selectedModel,
            reasoningRole = isCodingSession ? "coding" : "general",
            workspacePath = session.CodingWorkspacePath,
            // Read alias for WebViews from the transition build.
            codingWorkspacePath = session.CodingWorkspacePath,
            codingWorkspaceRequired = isCodingSession
                && (string.IsNullOrWhiteSpace(session.CodingWorkspacePath)
                    || !Directory.Exists(session.CodingWorkspacePath)),
            changesSummary = missumAi is null ? null : await missumAi.GetChangesSummaryAsync(session.Id, messages, cancellationToken).ConfigureAwait(false),
            isSessionPaneOpen = CurrentSettings.IsAssistantSessionPaneOpen,
        };
    }

    internal object BuildRunQueueSnapshot() => _runScheduler is null
        ? new { active = (object?)null, pending = Array.Empty<object>(), queueDepth = 0, isIdle = true }
        : ToRunQueueDto(_runScheduler.Snapshot);

    private object[] BuildActionDescriptors(ChatMode chatMode, int messageCount, string? workspaceRoot, bool companyOwned = false)
    {
        var extensionMode = chatMode switch
        {
            ChatMode.General => ExtensionChatMode.General,
            ChatMode.Coding => ExtensionChatMode.Coding,
            ChatMode.ClaudeScience => ExtensionChatMode.ClaudeScience,
            ChatMode.ClaudeMeetings => ExtensionChatMode.ClaudeMeetings,
            ChatMode.ModelHub => ExtensionChatMode.ModelHub,
            ChatMode.Company => ExtensionChatMode.Company,
            _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
        };
        return _extensionActions.GetActions(extensionMode)
            // Self-improvement is not shown in anything a company started: it never changes, sees or builds Missum.
            .Where(action => !(companyOwned || chatMode == ChatMode.Company) || action.ActionId != BuiltInActionIds.SelfImprovement)
            .Select(action =>
        {
            var disabledReason = action.DisabledReason;
            if (action.ActionId == BuiltInActionIds.SelfImprovement && !SelfImprovementTool.Allows(workspaceRoot))
                disabledReason = "Nur im zugeordneten Missum-Projekt verfügbar.";
            if (string.Equals(action.ActionId, BuiltInActionIds.ExportChatPdf, StringComparison.Ordinal)
                && messageCount == 0)
                disabledReason = "Der Chat enthält noch keine Nachrichten.";
            if (string.Equals(action.ActionId, BuiltInActionIds.ComputerUse, StringComparison.Ordinal)
                && modelCapabilities?.SupportsComputerUse(CurrentSettings.SelectedModel) == false)
                disabledReason = "Das ausgewählte lokale Codex-Modell benötigt Bildverarbeitung und Werkzeugaufrufe. Wähle ein geeignetes Vision-Modell.";
            // Browser-Use drives the browser with the model loaded on this PC.
            if (string.Equals(action.ActionId, BuiltInActionIds.BrowserUse, StringComparison.Ordinal)
                && !ComputerLocalEndpoint.IsLocal(Uri.TryCreate(CurrentSettings.MissumAiServerUrl, UriKind.Absolute, out var browserGateway) ? browserGateway : null))
                disabledReason = "Browser-Use benötigt den lokalen AI-Server auf diesem PC.";
            // ChatGPT forwards no extension tools, so a package's model tools stay in Codex.
            if (chatMode == ChatMode.General && action.ActionKind == ExtensionActionKind.SelectableTool
                && !action.ActionId.StartsWith("builtin.", StringComparison.Ordinal))
                disabledReason ??= ChatGptExtensionToolsUnavailable;
            if (!action.ActionId.StartsWith("builtin.", StringComparison.Ordinal))
                disabledReason ??= extensionRuntime is null
                    ? "Der ExtensionHost ist für diese Aktion nicht verfügbar."
                    : extensionRuntime.GetDisabledReason(action.ActionId, workspaceRoot);
            // Groups come from the action catalog so a package can introduce its own group label.
            var groupLabel = GroupLabel(action.GroupId);
            return (object)new
            {
                action.ActionId,
                action.DisplayName,
                action.Description,
                action.IconKey,
                action.GroupId,
                groupLabel,
                action.GroupOrder,
                action.ItemOrder,
                supportedChatModes = action.SupportedChatModes.Select(static mode => mode switch
                {
                    ExtensionChatMode.General => "general",
                    ExtensionChatMode.Coding => "coding",
                    ExtensionChatMode.ClaudeScience => "claudescience",
                    ExtensionChatMode.ClaudeMeetings => "claudemeetings",
                    ExtensionChatMode.ModelHub => "modelhub",
                    ExtensionChatMode.Company => "company",
                    _ => throw new InvalidOperationException("Der Extension-Chatmodus ist ungültig."),
                }),
                actionKind = action.ActionKind switch
                {
                    ExtensionActionKind.Immediate => "immediate",
                    ExtensionActionKind.SelectableTool => "selectableTool",
                    _ => throw new InvalidOperationException("Die Extension-Aktionsart ist ungültig."),
                },
                selectionBehavior = action.SelectionBehavior switch
                {
                    ExtensionSelectionBehavior.None => "none",
                    ExtensionSelectionBehavior.Toggle => "toggle",
                    _ => throw new InvalidOperationException("Das Extension-Auswahlverhalten ist ungültig."),
                },
                disabledReason,
            };
        }).ToArray();
    }

    private string GroupLabel(string groupId) => _extensionActions.GetGroups().FirstOrDefault(
        group => string.Equals(group.GroupId, groupId, StringComparison.Ordinal))?.Label
        ?? BuiltInExtensionCatalog.GroupLabels.GetValueOrDefault(groupId)
        ?? "Erweiterungen";

    /// <summary>
    /// Group headings for the composer tool menu. A group is offered only when the current chat mode
    /// actually contains an entry for it, so empty headings never appear.
    /// </summary>
    private object[] BuildActionGroupDescriptors(ChatMode chatMode)
    {
        var extensionMode = chatMode switch
        {
            ChatMode.General => ExtensionChatMode.General,
            ChatMode.Coding => ExtensionChatMode.Coding,
            ChatMode.ClaudeScience => ExtensionChatMode.ClaudeScience,
            ChatMode.ClaudeMeetings => ExtensionChatMode.ClaudeMeetings,
            ChatMode.ModelHub => ExtensionChatMode.ModelHub,
            ChatMode.Company => ExtensionChatMode.Company,
            _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
        };
        var usedGroupIds = _extensionActions.GetActions(extensionMode)
            .Select(static action => action.GroupId)
            .ToHashSet(StringComparer.Ordinal);
        return _extensionActions.GetGroups()
            .Where(group => usedGroupIds.Contains(group.GroupId))
            .Select(group => (object)new { group.GroupId, group.Label, group.GroupOrder })
            .ToArray();
    }

    internal Task<object> BuildConversationForHostAsync(Guid sessionId, CancellationToken cancellationToken) => BuildConversationSnapshotAsync(sessionId, cancellationToken);

    private async Task<object> BuildConversationSnapshotAsync(
        Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var page = await Task.Run(() => conversationSnapshots.GetPageAsync(sessionId, cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Chat-Sitzung wurde nicht gefunden.");
        var conversation = page.Conversation;
        var auxiliary = await PrepareDisplayedPageAsync(page, cancellationToken).ConfigureAwait(false);
        var documentItems = await documents.ListAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var attachmentItems = await attachments.ListAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new
        {
            activeSessionId = sessionId,
            documents = documentItems.Select(ToDocumentDto),
            submittedDocumentIds = await artifacts.ListSubmittedDocumentIdsAsync(sessionId, cancellationToken).ConfigureAwait(false),
            attachments = attachmentItems.Select(ToAttachmentDto),
            documentGroupStatus = BuildDocumentGroupStatus(documentItems, attachmentItems.Count),
            subagents = ToSubagentDtos(ReadActivitySummaries(auxiliary)),
            auxiliaryMessages = auxiliary.Select(message => new { id = message.Id, toolSteps = message.ToolSteps }),
            historyPage = new { page.HasMore, page.Before, page.TotalMessages },
            toolStepWindows = page.ToolStepWindows,
            workingPlan = await BuildWorkingPlanAsync(sessionId, cancellationToken).ConfigureAwait(false),
            chatMode = ChatModeName(conversation.Session.ChatMode),
            conversationRevision = conversation.Session.ConversationRevision,
            changesSummary = missumAi is null ? null : await missumAi.GetChangesSummaryAsync(sessionId, conversation.Messages, cancellationToken).ConfigureAwait(false),
            messages = conversation.Messages.Select(message => ToMessageDto(
                message,
                conversation.Artifacts.TryGetValue(message.Id, out var messageArtifacts) ? messageArtifacts : null,
                page.ToolStepWindows?.GetValueOrDefault(message.Id))),
        };
    }

    private async Task EmitCommittedMessageAsync(
        Guid messageId,
        Func<string, object, string?, Task> emit,
        string requestId,
        IReadOnlyList<ChatArtifact>? knownArtifacts = null)
    {
        var messageReference = await chats.GetMessageAsync(
            messageId,
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (messageReference is null)
        {
            return;
        }
        var message = messageReference;
        var session = await chats.GetSessionAsync(message.SessionId, CancellationToken.None).ConfigureAwait(false);
        if (session is null) return;
        var messageArtifacts = knownArtifacts ?? await artifacts.ListForMessageAsync(messageId, CancellationToken.None).ConfigureAwait(false);
        await emit("conversation.messageCommitted", new
        {
            sessionId = message.SessionId,
            conversationRevision = session.ConversationRevision,
            session = ToSessionDto(session),
            message = ToMessageDto(message, messageArtifacts),
        }, requestId).ConfigureAwait(false);
    }

    public async Task HandleAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken = default)
    {
        WireCompanies(emit);
        if (await HandleDisplayReadAsync(envelope, emit, cancellationToken).ConfigureAwait(false)) return;
        EnsureActivityCommandIsSupported(envelope);
        switch (envelope.Type)
        {
            case "app.ready":
            {
                var isFirstReady = Interlocked.CompareExchange(ref _startupRunsHandled, 1, 0) == 0;
                if (isFirstReady && missumAi is not null)
                {
                    // Local history must be visible even while the gateway starts
                    // or an old cancellation/cache-cleanup request is pending.
                    await missumAi.PreparePersistedRunsAtStartupAsync(cancellationToken).ConfigureAwait(false);
                }
                await emit("state.snapshot", await BuildSnapshotAsync(cancellationToken), envelope.RequestId);
                if (CurrentSettings.AiProvider == AiProviderKind.MissumAiServer
                    && missumAi is not null)
                {
                    lock (_resumeLock)
                    {
                        // A new WebView can arrive while the previous cancelled reader is
                        // still releasing its run gate. Always attach this page afterwards.
                        _resumeTask = ResumePendingInBackgroundAsync(emit, envelope.RequestId, cancellationToken, _resumeTask);
                    }
                }
                break;
            }
            case "session.create":
            {
                var requestedMode = GetOptionalString(envelope.Payload, "chatMode", 16)
                    ?? GetOptionalString(envelope.Payload, "mode", 16);
                await CreateSessionAsync(
                    requestedMode is null ? null : ParseChatMode(requestedMode),
                    emit,
                    envelope.RequestId,
                    cancellationToken);
                break;
            }
            case "mode.switch":
                await SwitchModeAsync(
                    ParseChatMode(
                        GetOptionalString(envelope.Payload, "chatMode", 16)
                        ?? GetOptionalString(envelope.Payload, "mode", 16)),
                    emit,
                    envelope.RequestId,
                    cancellationToken).ConfigureAwait(false);
                break;
            case "session.projectCreate":
                await CreateWorkspaceSessionAsync(
                    GetRequiredString(envelope.Payload, "workspacePath", 32_768),
                    ParseChatMode(
                        GetOptionalString(envelope.Payload, "chatMode", 16)
                        ?? GetOptionalString(envelope.Payload, "mode", 16)
                        ?? ChatModeName(CurrentSettings.SelectedChatMode)),
                    emit,
                    envelope.RequestId,
                    cancellationToken).ConfigureAwait(false);
                break;
            case "session.workspaceMove":
                await MoveProjectFolderAsync(GetRequiredGuid(envelope.Payload, "sessionId"),
                    GetRequiredString(envelope.Payload, "workspacePath", 32_768), emit, envelope.RequestId, cancellationToken).ConfigureAwait(false);
                break;
            case "session.open":
                await OpenSessionAsync(GetRequiredGuid(envelope.Payload, "sessionId"), emit, envelope.RequestId, cancellationToken);
                break;
            case "conversation.refresh":
            {
                var requestedSessionId = GetOptionalGuid(envelope.Payload, "sessionId")
                    ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
                await emit(
                    "conversation.snapshot",
                    await BuildConversationSnapshotAsync(requestedSessionId, cancellationToken).ConfigureAwait(false),
                    envelope.RequestId).ConfigureAwait(false);
                break;
            }
            case "session.rename":
                await RenameSessionAsync(
                    GetRequiredGuid(envelope.Payload, "sessionId"),
                    GetRequiredString(envelope.Payload, "title", 160),
                    emit,
                    envelope.RequestId,
                    cancellationToken);
                break;
            case "session.delete":
                await DeleteSessionAsync(GetRequiredGuid(envelope.Payload, "sessionId"), emit, envelope.RequestId, cancellationToken);
                break;
            case "session.clear":
            {
                // The confirmation dialog belongs to the mode that was visible
                // when the user opened it. Capture that mode from the request so
                // a concurrent mode switch cannot redirect the destructive action.
                var requestedMode = GetOptionalString(envelope.Payload, "chatMode", 16)
                    ?? GetOptionalString(envelope.Payload, "mode", 16);
                var mode = requestedMode is null
                    ? CurrentSettings.SelectedChatMode
                    : ParseChatMode(requestedMode);
                await ClearSessionsAsync(mode, emit, envelope.RequestId, cancellationToken);
                break;
            }
            case "session.draft":
                await SaveDraftAsync(
                    GetRequiredGuid(envelope.Payload, "sessionId"),
                    GetOptionalString(envelope.Payload, "draft", 100_000) ?? string.Empty,
                    cancellationToken);
                await emit("draft.saved", new { }, envelope.RequestId);
                break;
            case "session.groupCollapse":
            {
                var groupId = GetRequiredGuid(envelope.Payload, "groupId");
                var collapsed = envelope.Payload.TryGetProperty("collapsed", out var collapsedElement)
                    && collapsedElement.ValueKind == JsonValueKind.True;
                await chats.SetSessionGroupCollapsedAsync(groupId, collapsed, cancellationToken).ConfigureAwait(false);
                await emit("session.grouped", await BuildSessionSidebarSnapshotAsync(false, cancellationToken), envelope.RequestId).ConfigureAwait(false);
                break;
            }
            case "company.settings":
                await ApplyCompanySettingsAsync(GetRequiredString(envelope.Payload, "workspace", 1024), GetRequiredString(envelope.Payload, "name", 200),
                    GetOptionalString(envelope.Payload, "goal", 20_000) ?? "", CompanyProjectChanges(envelope.Payload), emit, envelope.RequestId, cancellationToken).ConfigureAwait(false);
                break;
            case "company.reset":
                await ResetCompanyAsync(GetRequiredString(envelope.Payload, "workspace", 1024), emit, envelope.RequestId, cancellationToken).ConfigureAwait(false);
                break;
            case "session.groupDeleteEmpty":
                await chats.DeleteEmptySessionGroupAsync(GetRequiredGuid(envelope.Payload, "groupId"), cancellationToken).ConfigureAwait(false);
                await emit("session.grouped", await BuildSessionSidebarSnapshotAsync(false, cancellationToken), envelope.RequestId).ConfigureAwait(false);
                break;
            case "action.invoke":
                await InvokeActionAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "models.list":
                if (missumAi is null) throw new InvalidOperationException("AI-Verbindung ist nicht verfügbar.");
                await emit("models.snapshot", await missumAi.GetBrowserModelsAsync(cancellationToken).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
                break;
            case "models.select":
            {
                if (missumAi is null) throw new InvalidOperationException("AI-Verbindung ist nicht verfügbar.");
                var modelId = GetRequiredString(envelope.Payload, "modelId", 512);
                var catalog = await missumAi.GetBrowserModelsAsync(cancellationToken).ConfigureAwait(false);
                if (!catalog.Models.Any(model => model.Id == modelId && model.Downloaded && model.Role is "general" or "coding"))
                    throw new ArgumentException("Das ausgewählte Modell ist nicht installiert.");
                await UpdateViewSettingsAsync(current => current with { SelectedModel = modelId, SelectedCodingModel = modelId }, cancellationToken).ConfigureAwait(false);
                await emit("state.snapshot", await BuildSnapshotAsync(cancellationToken).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
                await emit("models.snapshot", catalog, envelope.RequestId).ConfigureAwait(false);
                break;
            }
            case "reasoning.get":
            case "reasoning.set":
            {
                if (missumAi is null) throw new InvalidOperationException("AI-Verbindung ist nicht verfügbar.");
                var role = GetOptionalString(envelope.Payload, "role", 16) ?? "general";
                if (role is not ("coding" or "general")) throw new ArgumentException("Unbekannte Modellrolle.");
                var modelId = GetOptionalString(envelope.Payload, "modelId", 512) ?? "";
                var selectedId = role == "coding" ? CurrentSettings.SelectedModel : CurrentSettings.SelectedModel;
                if (modelId != selectedId) throw new InvalidOperationException("Die Modellauswahl hat sich geändert. Öffne Reasoning erneut.");
                var options = await missumAi.GetReasoningOptionsAsync(modelId, role, cancellationToken).ConfigureAwait(false);
                if (envelope.Type == "reasoning.set")
                {
                    if (modelId != (role == "coding" ? CurrentSettings.SelectedModel : CurrentSettings.SelectedModel))
                        throw new InvalidOperationException("Das ausgewählte Modell hat sich während der Prüfung geändert.");
                    var effort = GetRequiredString(envelope.Payload, "effort", 32).Trim().ToLowerInvariant();
                    if (!options.Available || !options.Levels.Contains(effort))
                        throw new ArgumentException("Diese Reasoning-Stufe wird vom ausgewählten Modell nicht unterstützt.");
                    await missumAi.PersistSharedReasoningAsync(modelId, role, effort, cancellationToken).ConfigureAwait(false);
                    options = options with { Selected = effort };
                    // Reasoning is shared for future submissions. Accepted runs
                    // retain the preferences frozen when they entered the queue.
                }
                await emit("reasoning.snapshot", options, envelope.RequestId);
                break;
            }
            case "chat.send":
                await SendChatAsync(envelope, emit, cancellationToken);
                break;
            case "chat.compact":
                if (missumAi is null) throw new InvalidOperationException("AI-Verbindung ist nicht verfügbar.");
                if (_runScheduler?.Snapshot.IsIdle == false)
                    throw new InvalidOperationException("Beende den laufenden AI-Auftrag, bevor du den Kontext komprimierst.");
                await missumAi.CompactSessionContextAsync(GetRequiredGuid(envelope.Payload, "sessionId"),
                    update => EmitMissumAiUpdateAsync(update, emit, envelope.RequestId), cancellationToken).ConfigureAwait(false);
                break;
            case "chat.resume":
                if (missumAi is null) throw new InvalidOperationException("Der AI-Clientdienst ist nicht verfügbar.");
                if (_runScheduler?.Snapshot.IsIdle == false)
                    throw new InvalidOperationException("Es läuft bereits ein geplanter Auftrag. Der gestoppte Lauf wurde nicht nochmals gestartet.");
                // „Lauf fortsetzen“ in a company session (its chat or a project's fixed session) is the user's word that the
                // company shall run: this run goes on, and the orchestrator continues after it.
                var resumedSession = await chats.GetSessionAsync(GetRequiredGuid(envelope.Payload, "sessionId"), cancellationToken).ConfigureAwait(false);
                var resumedScope = companies is null || resumedSession is null ? null
                    : await companies.FindScopeAsync(resumedSession.Id, cancellationToken).ConfigureAwait(false);
                if (companies is not null && resumedScope is not null && Directory.Exists(resumedScope.Company.WorkspacePath))
                    await companies.SetRunningAsync(resumedScope.Company.WorkspacePath, true, cancellationToken).ConfigureAwait(false);
                var resumedTask = resumedScope is { Project: not null } && companies is not null
                    ? await companies.FindInterruptedTaskAsync(resumedScope.Company, resumedScope.SessionId, cancellationToken).ConfigureAwait(false) : null;
                // Only the run that carried the order out reports to it; a continued prompt of the user is the user's.
                if (resumedTask is not null
                    && await FindRunOfTaskAsync(resumedTask, GetRequiredGuid(envelope.Payload, "messageId")).ConfigureAwait(false) is null) resumedTask = null;
                if (resumedTask is not null) await companies!.MarkTaskRunningAsync(resumedTask.Id, envelope.RequestId, cancellationToken).ConfigureAwait(false);
                MessageStatus? resumedStatus = null;
                try
                {
                    var resumeStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    var resumed = await missumAi.ResumeMessageAsync(GetRequiredGuid(envelope.Payload, "sessionId"),
                        GetRequiredGuid(envelope.Payload, "messageId"),
                        update => EmitMissumAiUpdateAsync(update, emit, envelope.RequestId), cancellationToken).ConfigureAwait(false);
                    resumedStatus = resumed.Status;
                    if (resumedTask is not null) await FinishCompanyTaskAsync(resumedTask.Id, resumedTask.SessionId, resumed.Status).ConfigureAwait(false);
                    if (resumedScope is { Project: not null })
                        await ContinueCompanyAfterProjectRunAsync(resumedScope.Company, resumed.Status, System.Diagnostics.Stopwatch.GetElapsedTime(resumeStarted),
                            envelope.RequestId, emit).ConfigureAwait(false);
                    else if (resumedSession is not null)
                        await ContinueCompanyAsync(resumedSession, resumed.Status, System.Diagnostics.Stopwatch.GetElapsedTime(resumeStarted),
                            envelope.RequestId, emit).ConfigureAwait(false);
                }
                catch (MissumAiStreamDetachedException) { }
                catch (Exception exception) when (resumedStatus is null && resumedScope is not null
                    && exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    // The run could not be continued. Its order stays continuable, and the company, switched on above,
                    // goes on with its orchestrator instead of standing still while it claims to run.
                    if (resumedTask is not null) await FinishCompanyTaskAsync(resumedTask.Id, resumedTask.SessionId, null).ConfigureAwait(false);
                    if (resumedScope.Project is not null)
                        await ContinueCompanyAfterProjectRunAsync(resumedScope.Company, null, TimeSpan.Zero, envelope.RequestId, emit).ConfigureAwait(false);
                    else if (resumedSession is not null)
                        await ContinueCompanyAsync(resumedSession, MessageStatus.Failed, TimeSpan.Zero, envelope.RequestId, emit).ConfigureAwait(false);
                    throw;
                }
                break;
            case "chat.steer":
                if (missumAi is null) throw new InvalidOperationException("AI-Verbindung ist nicht verfügbar.");
                var steeringSessionId = GetRequiredGuid(envelope.Payload, "sessionId");
                var steeringPrompt = GetRequiredString(envelope.Payload, "prompt", 100_000);
                var steeringAccepted = await missumAi.SteerAsync(steeringSessionId,
                    steeringPrompt,
                    GetRequiredString(envelope.Payload, "inputId", 128),
                    GetOptionalString(envelope.Payload, "expectedRunId", 128),
                    GetSubmittedAttachmentIds(envelope.Payload), cancellationToken).ConfigureAwait(false);
                // A retry of an old acknowledgement must not replace the title
                // from a newer submission. Rejected steering keeps the old name.
                if (!steeringAccepted.Duplicate
                    && await chats.GetSessionAsync(steeringSessionId, CancellationToken.None).ConfigureAwait(false) is { } steeringSession)
                    await SaveSubmittedPromptTitleAsync(steeringSession, steeringPrompt, emit, envelope.RequestId,
                        CancellationToken.None).ConfigureAwait(false);
                await emit("conversation.snapshot", await BuildConversationSnapshotAsync(steeringSessionId,
                    CancellationToken.None).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
                await emit("chat.steer.accepted", new { inputId = steeringAccepted.InputId,
                    sessionId = steeringSessionId, runId = steeringAccepted.RunId, sequence = steeringAccepted.Sequence }, envelope.RequestId).ConfigureAwait(false);
                break;
            case "chat.cancel":
                // Stopping a run of a company (its chat, the overview or a project's fixed session) stops the company: its
                // continuous operation ends, and so do the orchestrator and every running and waiting order.
                if (companies is not null && GetOptionalGuid(envelope.Payload, "sessionId") is { } cancelledId
                    && await companies.FindScopeAsync(cancelledId, cancellationToken).ConfigureAwait(false) is { } cancelledScope)
                    await StopCompanyAsync(cancelledScope.Company).ConfigureAwait(false);
                else if (companies is not null && GetOptionalGuid(envelope.Payload, "sessionId") is { } plainId
                    && await chats.GetSessionAsync(plainId, cancellationToken).ConfigureAwait(false)
                        is { ChatMode: ChatMode.Company, CodingWorkspacePath: { Length: > 0 } cancelledFolder })
                    await companies.SetRunningAsync(cancelledFolder, false, CancellationToken.None).ConfigureAwait(false);
                await CancelCurrentAsync(GetOptionalGuid(envelope.Payload, "sessionId")).ConfigureAwait(false);
                if (_runScheduler is not null)
                {
                    await emit(
                        "queue.changed",
                        new { runQueue = ToRunQueueDto(_runScheduler.Snapshot) },
                        envelope.RequestId).ConfigureAwait(false);
                }
                break;
            case "document.remove":
                // A run consumes the frozen selection it snapshotted at send time and its own artifact
                // copies, so withdrawing an attachment never changes what the AI is already reading.
                await documents.RemoveAsync(GetRequiredGuid(envelope.Payload, "documentId"), cancellationToken);
                await emit("document.changed", await BuildSnapshotAsync(cancellationToken), envelope.RequestId);
                break;
            case "attachment.remove":
                // Blob deletion stays reference counted, therefore an in-flight prompt keeps its bytes.
                await attachments.RemoveAsync(GetRequiredGuid(envelope.Payload, "attachmentId"), cancellationToken);
                await emit("document.changed", await BuildSnapshotAsync(cancellationToken), envelope.RequestId);
                break;
            case "memory.list":
                await EmitProjectMemoryAsync(envelope, emit, "memory.snapshot", cancellationToken).ConfigureAwait(false);
                break;
            case "memory.create":
                await CreateProjectMemoryAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "memory.update":
                await UpdateProjectMemoryAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "memory.pin":
                await PinProjectMemoryAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "memory.confirm":
                await ConfirmProjectMemoryAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "memory.delete":
                await DeleteProjectMemoryAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "memory.autoCapture":
                await SetProjectMemoryAutoCaptureAsync(envelope, emit, cancellationToken).ConfigureAwait(false);
                break;
            case "publication.list":
                await EmitPublicationAsync(envelope, emit, selectedProjectId: null, cancellationToken).ConfigureAwait(false);
                break;
            case "publication.open":
                await EmitPublicationAsync(envelope, emit,
                    GetRequiredString(envelope.Payload, "projectId", 128), cancellationToken).ConfigureAwait(false);
                break;
            case "ui.sessionPane":
                await UpdateViewSettingsAsync(current => current with
                {
                    IsAssistantSessionPaneOpen = GetRequiredBoolean(envelope.Payload, "isOpen"),
                }, CancellationToken.None).ConfigureAwait(false);
                break;
        }
    }

    public async Task ImportDocumentAsync(
        Guid sessionId,
        string fileName,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        var result = await documents.ImportAsync(sessionId, fileName, content, cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            throw new InvalidOperationException(result.Error ?? "Das Dokument konnte nicht importiert werden.");
        }

        if (!result.HasExtractableText)
        {
            if (result.Document is { } emptyDocument)
            {
                await documents.RemoveAsync(emptyDocument.Id, CancellationToken.None).ConfigureAwait(false);
            }

            throw new InvalidOperationException("Das Dokument enthält keinen extrahierbaren Text. OCR ist in dieser Version nicht enthalten.");
        }

        if (result.Document is { } selectedDocument)
            await artifacts.RegisterDocumentSelectionAsync(sessionId, selectedDocument.Id, cancellationToken).ConfigureAwait(false);
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        await recentActivity.RecordAsync(
            $"Datei „{fileName}“ zur AI-Sitzung „{session.Title}“ hinzugefügt",
            CancellationToken.None).ConfigureAwait(false);
    }

    public IReadOnlySet<string> SupportedDocumentExtensions => documents.SupportedExtensions;

    public async Task ImportAttachmentAsync(
        Guid sessionId,
        string fileName,
        string contentType,
        Stream content,
        CancellationToken cancellationToken = default)
    {
        _ = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        _ = await attachments.ImportAsync(sessionId, fileName, contentType, content, cancellationToken).ConfigureAwait(false);
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        await recentActivity.RecordAsync(
            $"Datei „{fileName}“ zur AI-Sitzung „{session?.Title ?? DefaultSessionTitle}“ hinzugefügt",
            CancellationToken.None).ConfigureAwait(false);
    }

    private void EnsureContextCanChange(Guid? targetSessionId = null)
    {
        var selectedSessionId = targetSessionId
            ?? ActiveSessionIdFor(CurrentSettings, CurrentSettings.SelectedChatMode)
            ?? CurrentSettings.ActiveSessionId;
        var queue = _runScheduler?.Snapshot;
        var sessionIsBusy = selectedSessionId.HasValue && (
            missumAi?.ActiveSessionId == selectedSessionId.Value
            || queue?.Active?.SessionId == selectedSessionId.Value
            || queue?.Pending.Any(item => item.SessionId == selectedSessionId.Value) == true);
        if (sessionIsBusy)
        {
            throw new InvalidOperationException("Der Arbeitskontext kann während eines laufenden AI-Auftrags nicht geändert werden.");
        }
    }

    private async Task<ChatSession> EnsureActiveSessionAsync(CancellationToken cancellationToken)
    {
        // One-time settings migration: older builds persisted only one active ID.
        // Resolve its durable mode before choosing the surface to restore.
        if (CurrentSettings.ActiveGeneralSessionId is null
            && CurrentSettings.ActiveCodingSessionId is null
            && CurrentSettings.ActiveSessionId is { } legacyId
            && await chats.GetSessionAsync(legacyId, cancellationToken).ConfigureAwait(false) is { } legacy)
        {
            await ActivateSessionAsync(legacy, cancellationToken).ConfigureAwait(false);
        }

        var mode = CurrentSettings.SelectedChatMode;
        var activeId = ActiveSessionIdFor(CurrentSettings, mode);
        if (activeId is { } selectedId
            && await chats.GetSessionAsync(selectedId, cancellationToken).ConfigureAwait(false) is { } active
            && active.ChatMode == mode)
        {
            if (CurrentSettings.ActiveSessionId != active.Id)
            {
                await ActivateSessionAsync(active, cancellationToken).ConfigureAwait(false);
            }
            return active;
        }

        var existing = await chats.ListSessionsAsync(mode, cancellationToken: cancellationToken).ConfigureAwait(false);
        var session = existing.Count > 0
            ? existing[0]
            : await chats.CreateSessionAsync(DefaultSessionTitle, mode, cancellationToken).ConfigureAwait(false);
        await ActivateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        return session;
    }

    private Task ActivateSessionAsync(ChatSession session, CancellationToken cancellationToken) =>
        UpdateViewSettingsAsync(current => session.ChatMode switch
        {
            ChatMode.General => current with
            {
                SelectedChatMode = ChatMode.General,
                ActiveGeneralSessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            ChatMode.Coding => current with
            {
                SelectedChatMode = ChatMode.Coding,
                ActiveCodingSessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            ChatMode.ClaudeScience => current with
            {
                SelectedChatMode = ChatMode.ClaudeScience,
                ActiveClaudeScienceSessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            ChatMode.ClaudeMeetings => current with
            {
                SelectedChatMode = ChatMode.ClaudeMeetings,
                ActiveClaudeMeetingsSessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            ChatMode.ModelHub => current with
            {
                SelectedChatMode = ChatMode.ModelHub,
                ActiveModelHubSessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            ChatMode.Company => current with
            {
                SelectedChatMode = ChatMode.Company,
                ActiveCompanySessionId = session.Id,
                ActiveSessionId = session.Id,
            },
            _ => throw new InvalidOperationException("Die Sitzung enthält einen unbekannten Chatmodus."),
        }, cancellationToken);

    private static Guid? ActiveSessionIdFor(AppSettings settingsValue, ChatMode mode) => mode switch
    {
        ChatMode.General => settingsValue.ActiveGeneralSessionId,
        ChatMode.Coding => settingsValue.ActiveCodingSessionId,
        ChatMode.ClaudeScience => settingsValue.ActiveClaudeScienceSessionId,
        ChatMode.ClaudeMeetings => settingsValue.ActiveClaudeMeetingsSessionId,
        ChatMode.ModelHub => settingsValue.ActiveModelHubSessionId,
        ChatMode.Company => settingsValue.ActiveCompanySessionId,
        _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
    };

    private async Task SwitchModeAsync(
        ChatMode mode,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        await UpdateViewSettingsAsync(current => current with
        {
            SelectedChatMode = mode,
            ActiveSessionId = ActiveSessionIdFor(current, mode),
        }, cancellationToken).ConfigureAwait(false);
        _ = await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId).ConfigureAwait(false);
    }

    private async Task CreateSessionAsync(
        ChatMode? requestedMode,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        var session = await chats.CreateSessionAsync(
            DefaultSessionTitle,
            requestedMode ?? CurrentSettings.SelectedChatMode,
            cancellationToken).ConfigureAwait(false);
        await ActivateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        await recentActivity.RecordAsync(
            $"AI-Sitzung „{session.Title}“ erstellt",
            CancellationToken.None).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    public async Task CreateWorkspaceSessionAsync(
        string workspacePath,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken) =>
        await CreateWorkspaceSessionAsync(
            workspacePath,
            CurrentSettings.SelectedChatMode,
            emit,
            requestId,
            cancellationToken).ConfigureAwait(false);

    public async Task CreateWorkspaceSessionAsync(
        string workspacePath,
        ChatMode chatMode,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        EnsureContextCanChange();
        ArgumentException.ThrowIfNullOrWhiteSpace(workspacePath);
        if (!Enum.IsDefined(chatMode)) throw new ArgumentOutOfRangeException(nameof(chatMode));
        var fullPath = Path.GetFullPath(workspacePath.Trim());
        if (!Directory.Exists(fullPath)) throw new DirectoryNotFoundException("Der Projektordner existiert nicht.");
        await SciencePublicationScaffold.EnsureAsync(chatMode, fullPath, cancellationToken).ConfigureAwait(false);
        var session = await chats.CreateSessionAsync(DefaultSessionTitle, chatMode, cancellationToken).ConfigureAwait(false);
        try
        {
            // A workspace is shared session context in every mode. Assigning it
            // never changes the immutable mode selected by the user.
            await chats.SetCodingWorkspacePathAsync(session.Id, fullPath, activateCoding: false, cancellationToken).ConfigureAwait(false);
            session = await chats.GetSessionAsync(session.Id, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Die neue Workspace-Sitzung wurde nicht gespeichert.");
            if (session.SessionGroupId is not { } groupId)
                throw new InvalidOperationException("Die neue Workspace-Sitzung besitzt keine Projektgruppe.");
            await chats.SetSessionGroupCollapsedAsync(groupId, false, cancellationToken).ConfigureAwait(false);
            await ActivateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await chats.DeleteSessionAsync(session.Id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        await recentActivity.RecordAsync(
            $"Neue Sitzung im Projekt \"{WorkspaceLabel(fullPath)}\" gestartet",
            CancellationToken.None).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    private async Task SetSessionToolAsync(
        Guid sessionId,
        string? requestedAction,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        var extensionActionId = requestedAction?.Trim() switch
        {
            null or "" => null,
            "planMode" => BuiltInActionIds.PlanMode,
            _ => throw new InvalidOperationException("Die angeforderte persistente Tool-Aktion ist unbekannt."),
        };
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die ausgewählte Tool-Sitzung wurde nicht gefunden.");
        await chats.SetPersistentExtensionActionIdAsync(session.Id, extensionActionId, cancellationToken).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId).ConfigureAwait(false);
    }

    private async Task InvokeActionAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var actionId = GetRequiredString(envelope.Payload, "actionId", ExtensionIdentifiers.MaximumIdentifierLength);
        if (!_extensionActions.TryGetAction(actionId, out var descriptor) || descriptor is null)
            throw new InvalidOperationException($"Die Erweiterungsaktion '{actionId}' ist nicht registriert.");
        var sessionId = GetOptionalGuid(envelope.Payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung der Erweiterungsaktion wurde nicht gefunden.");
        var enabled = true;
        if (envelope.Payload.TryGetProperty("enabled", out var enabledElement))
        {
            if (enabledElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidOperationException("'enabled' muss ein boolescher Wert sein.");
            enabled = enabledElement.GetBoolean();
        }
        var extensionMode = ToExtensionChatMode(session.ChatMode);
        // Releasing a selection is always allowed: an older ChatGPT chat may still hold a
        // persistent tool mode that ChatGPT no longer offers.
        if (enabled && !descriptor.SupportedChatModes.Contains(extensionMode))
            throw new InvalidOperationException("Die Erweiterungsaktion unterstützt den aktuellen Chatmodus nicht.");
        if (enabled && session.ChatMode == ChatMode.General && descriptor.ActionKind == ExtensionActionKind.SelectableTool
            && !actionId.StartsWith("builtin.", StringComparison.Ordinal))
            throw new InvalidOperationException(ChatGptExtensionToolsUnavailable);
        if (!string.IsNullOrWhiteSpace(descriptor.DisabledReason))
            throw new InvalidOperationException(descriptor.DisabledReason);
        if (descriptor.ActionKind == ExtensionActionKind.SelectableTool) EnsureContextCanChange(sessionId);
        if (!actionId.StartsWith("builtin.", StringComparison.Ordinal))
        {
            if (extensionRuntime is null)
                throw new InvalidOperationException("Der ExtensionHost ist für Drittanbieter-Aktionen nicht verfügbar.");
            var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
            var workspaceRoot = ResolveSessionWorkspaceRoot(session, groups);
            var disabledReason = extensionRuntime.GetDisabledReason(actionId, workspaceRoot);
            if (enabled && disabledReason is not null) throw new InvalidOperationException(disabledReason);
            if (descriptor.ActionKind == ExtensionActionKind.SelectableTool)
            {
                // A program integration the user switches on belongs to the session until the user switches it off:
                // it is stored with the session, so the chip and the tool are back after a restart or a change of
                // session, and prompts nobody typed (a continuation) use it as well.
                var kept = enabled ? actionId
                    : string.Equals(session.PersistentExtensionActionId, actionId, StringComparison.Ordinal) ? null : session.PersistentExtensionActionId;
                if (!string.Equals(session.PersistentExtensionActionId, kept, StringComparison.Ordinal))
                    await chats.SetPersistentExtensionActionIdAsync(session.Id, kept, cancellationToken).ConfigureAwait(false);
                await emit("action.completed", new { actionId, enabled }, envelope.RequestId).ConfigureAwait(false);
                return;
            }
            var arguments = envelope.Payload.TryGetProperty("arguments", out var argumentsElement)
                ? argumentsElement
                : JsonSerializer.SerializeToElement(new { });
            var result = await extensionRuntime.InvokeAsync(
                actionId, arguments, workspaceRoot, null, cancellationToken).ConfigureAwait(false);
            await emit("action.completed", new { actionId, result }, envelope.RequestId).ConfigureAwait(false);
            return;
        }

        if (string.Equals(actionId, BuiltInActionIds.SelfImprovement, StringComparison.Ordinal))
        {
            if (enabled)
            {
                // Nothing a company started (its chat, a fixed session of one of its projects) reaches Missum itself.
                if (session.ChatMode == ChatMode.Company
                    || companies is not null && await companies.IsFixedSessionAsync(session.Id, cancellationToken).ConfigureAwait(false))
                    throw new InvalidOperationException("Selbstverbesserung ist in Unternehmensläufen nicht verfügbar.");
                var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
                if (!SelfImprovementTool.Allows(ResolveSessionWorkspaceRoot(session, groups)))
                    throw new InvalidOperationException("Selbstverbesserung ist nur im zugeordneten Missum-Projekt verfügbar.");
            }
            await emit("action.completed", new { actionId, enabled }, envelope.RequestId).ConfigureAwait(false);
            return;
        }

        if (string.Equals(actionId, BuiltInActionIds.ComputerUse, StringComparison.Ordinal)
            || string.Equals(actionId, BuiltInActionIds.BrowserUse, StringComparison.Ordinal))
        {
            await emit("action.completed", new { actionId, enabled }, envelope.RequestId).ConfigureAwait(false);
            return;
        }

        if (string.Equals(actionId, BuiltInActionIds.DeepResearch, StringComparison.Ordinal))
        {
            await emit("action.completed", new
            {
                actionId,
                toolToggle = "deepResearch",
                enabled,
            }, envelope.RequestId).ConfigureAwait(false);
            return;
        }

        if (!PromptActionExtensionIds.TryGetPromptAction(actionId, out var promptAction)
            || promptAction is PromptTriggerAction.Coding)
            throw new InvalidOperationException($"Die integrierte Aktion '{actionId}' muss vom nativen UI-Host ausgeführt werden.");

        var toolAction = PromptToolActionName(promptAction);
        if (promptAction is PromptTriggerAction.PlanMode)
        {
            await SetSessionToolAsync(
                session.Id,
                enabled ? toolAction : null,
                emit,
                envelope.RequestId,
                cancellationToken).ConfigureAwait(false);
        }
        await emit("action.completed", new
        {
            actionId,
            toolAction,
            enabled,
            captureAction = enabled && promptAction is (PromptTriggerAction.AudioAnalysis
                or PromptTriggerAction.VideoAnalysis
                or PromptTriggerAction.ImageAnalysis)
                    ? toolAction
                    : null,
        }, envelope.RequestId).ConfigureAwait(false);
    }

    private static string PromptToolActionName(PromptTriggerAction action) => action switch
    {
        PromptTriggerAction.AudioAnalysis => "audioAnalysis",
        PromptTriggerAction.VideoAnalysis => "videoAnalysis",
        PromptTriggerAction.ImageAnalysis => "imageAnalysis",
        PromptTriggerAction.ImageGeneration => "imageGeneration",
        PromptTriggerAction.DocumentCreate => "documentCreate",
        PromptTriggerAction.WebSearch => "webSearch",
        PromptTriggerAction.PlanMode => "planMode",
        PromptTriggerAction.Lean => "lean",
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Die Promptaktion ist nicht über das Werkzeugmenü auswählbar."),
    };

    private static string? GetExplicitExtensionActionId(JsonElement payload)
    {
        var extensionActionId = GetOptionalString(
            payload,
            "extensionActionId",
            ExtensionIdentifiers.MaximumIdentifierLength);
        if (!string.IsNullOrWhiteSpace(extensionActionId))
        {
            PromptActionExtensionIds.EnsureValid(extensionActionId);
            return extensionActionId;
        }

        // Read-only compatibility for pre-extension WebView assets and persisted retries.
        var legacyToolAction = GetOptionalString(payload, "toolAction", 40);
        return string.IsNullOrWhiteSpace(legacyToolAction)
            ? null
            : LegacyExtensionActionIdFor(legacyToolAction);
    }

    private static string LegacyExtensionActionIdFor(string toolAction) => toolAction switch
    {
        "audioAnalysis" => BuiltInActionIds.AudioAnalysis,
        "imageAnalysis" => BuiltInActionIds.ImageAnalysis,
        "imageGeneration" => BuiltInActionIds.GenerateImage,
        "coding" => PromptActionExtensionIds.CodingRun,
        "documentCreate" => BuiltInActionIds.CreateDocument,
        "videoAnalysis" => BuiltInActionIds.VideoAnalysis,
        "webSearch" => BuiltInActionIds.WebSearch,
        "lean" => BuiltInActionIds.Lean,
        _ => throw new ArgumentException("Die ausgewählte Tool-Aktion ist nicht bekannt.", nameof(toolAction)),
    };

    private async Task OpenSessionAsync(
        Guid sessionId,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        await ActivateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    private async Task RenameSessionAsync(
        Guid sessionId,
        string title,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        _ = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        await chats.RenameSessionAsync(sessionId, title, cancellationToken).ConfigureAwait(false);
        await recentActivity.RecordAsync(
            $"AI-Sitzung in „{title}“ umbenannt",
            CancellationToken.None).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    private async Task DeleteSessionAsync(
        Guid sessionId,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");

        await CancelScheduledSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);

        await chats.DeleteSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (session.ChatMode == ChatMode.Company) await StopCompanyWithoutSessionAsync(session.CodingWorkspacePath).ConfigureAwait(false);
        _displayStates.TryRemove(sessionId, out _);
        await CleanupDeletedCodingChangesAsync([sessionId], [session]).ConfigureAwait(false);
        if (CurrentSettings.ActiveSessionId == sessionId
            || ActiveSessionIdFor(CurrentSettings, session.ChatMode) == sessionId)
        {
            await UpdateViewSettingsAsync(current => session.ChatMode switch
            {
                ChatMode.General => current with
                {
                    ActiveGeneralSessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.General ? null : current.ActiveSessionId,
                },
                ChatMode.Coding => current with
                {
                    ActiveCodingSessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.Coding ? null : current.ActiveSessionId,
                },
                ChatMode.ClaudeScience => current with
                {
                    ActiveClaudeScienceSessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.ClaudeScience ? null : current.ActiveSessionId,
                },
                ChatMode.ClaudeMeetings => current with
                {
                    ActiveClaudeMeetingsSessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.ClaudeMeetings ? null : current.ActiveSessionId,
                },
                ChatMode.ModelHub => current with
                {
                    ActiveModelHubSessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.ModelHub ? null : current.ActiveSessionId,
                },
                ChatMode.Company => current with
                {
                    ActiveCompanySessionId = null,
                    ActiveSessionId = current.SelectedChatMode == ChatMode.Company ? null : current.ActiveSessionId,
                },
                _ => throw new InvalidOperationException("Die Sitzung enthält einen unbekannten Chatmodus."),
            }, cancellationToken).ConfigureAwait(false);
        }

        await recentActivity.RecordAsync(
            $"AI-Sitzung „{session.Title}“ gelöscht",
            CancellationToken.None).ConfigureAwait(false);
        _ = await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    private async Task CancelScheduledSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var cancelActive = missumAi?.ActiveSessionId == sessionId
            ? missumAi.CancelCurrentAndWaitAsync(sessionId, CancellationToken.None)
            : Task.CompletedTask;
        var ticketIds = Array.Empty<Guid>();
        if (_runScheduler is not null)
        {
            var snapshot = _runScheduler.Snapshot;
            ticketIds = snapshot.Pending
                .Where(item => item.SessionId == sessionId)
                .Select(static item => item.TicketId)
                .Concat(snapshot.Active is { } active && active.SessionId == sessionId
                    ? [active.TicketId]
                    : [])
                .Distinct()
                .ToArray();
            foreach (var ticketId in ticketIds)
            {
                _runScheduler.TryCancel(ticketId);
            }
        }

        await cancelActive.ConfigureAwait(false);

        var observers = ticketIds
            .Select(ticketId => _scheduledRunObservers.TryGetValue(ticketId, out var observer) ? observer : null)
            .Where(static observer => observer is not null)
            .Cast<Task>()
            .ToArray();
        if (observers.Length > 0)
        {
            await Task.WhenAll(observers)
                .WaitAsync(TimeSpan.FromSeconds(15), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task ClearSessionsAsync(
        ChatMode mode,
        Func<string, object, string?, Task> emit,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (missumAi?.IsRunning == true || _runScheduler?.Snapshot.IsIdle == false)
        {
            throw new InvalidOperationException("Die Sitzungen können während einer laufenden Antwort nicht gelöscht werden.");
        }

        var previousSessions = await chats.ListSessionsAsync(mode, cancellationToken: cancellationToken).ConfigureAwait(false);
        var deletedCount = await chats.DeleteSessionsAsync(mode, cancellationToken).ConfigureAwait(false);
        if (deletedCount > 0)
            await CleanupDeletedCodingChangesAsync(previousSessions.Select(static session => session.Id), previousSessions).ConfigureAwait(false);
        if (mode == ChatMode.Company)
            foreach (var folder in previousSessions.Select(static session => session.CodingWorkspacePath).Distinct(StringComparer.OrdinalIgnoreCase))
                await StopCompanyWithoutSessionAsync(folder).ConfigureAwait(false);

        await UpdateViewSettingsAsync(current => mode switch
        {
            ChatMode.General => current with
            {
                ActiveGeneralSessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.General ? null : current.ActiveSessionId,
            },
            ChatMode.Coding => current with
            {
                ActiveCodingSessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.Coding ? null : current.ActiveSessionId,
            },
            ChatMode.ClaudeScience => current with
            {
                ActiveClaudeScienceSessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.ClaudeScience ? null : current.ActiveSessionId,
            },
            ChatMode.ClaudeMeetings => current with
            {
                ActiveClaudeMeetingsSessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.ClaudeMeetings ? null : current.ActiveSessionId,
            },
            ChatMode.ModelHub => current with
            {
                ActiveModelHubSessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.ModelHub ? null : current.ActiveSessionId,
            },
            ChatMode.Company => current with
            {
                ActiveCompanySessionId = null,
                ActiveSessionId = current.SelectedChatMode == ChatMode.Company ? null : current.ActiveSessionId,
            },
            _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
        }, cancellationToken).ConfigureAwait(false);
        if (deletedCount > 0)
        {
            await recentActivity.RecordAsync(
                $"Alle AI-Sitzungen der Ansicht „{mode}“ gelöscht",
                CancellationToken.None).ConfigureAwait(false);
        }

        _ = await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false);
        await emit("session.changed", await BuildSnapshotAsync(cancellationToken), requestId);
    }

    private async Task CleanupDeletedCodingChangesAsync(IEnumerable<Guid> candidateSessionIds,
        IEnumerable<ChatSession>? deletedSessions = null)
    {
        // Re-read after the committed deletion so only removed sessions lose
        // their workspace baselines and evidence bundles.
        var remaining = (await chats.ListSessionsAsync(cancellationToken: CancellationToken.None).ConfigureAwait(false))
            .Select(static session => session.Id).ToHashSet();
        if (_cacheCleanup is not null && deletedSessions is not null)
        {
            try
            {
                await _cacheCleanup.DeleteSessionsAsync(deletedSessions.Where(session => !remaining.Contains(session.Id)),
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("Die Sitzung wurde gelöscht; die gezielte KV-Cache-Bereinigung konnte noch nicht abgeschlossen werden: {0}", exception.Message);
            }
        }
        foreach (var sessionId in candidateSessionIds.Where(id => !remaining.Contains(id)))
        {
            _displayStates.TryRemove(sessionId, out _);
            try { await CodingChangesMonitor.DeleteSessionStorageAsync(settings.DataDirectory, sessionId).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Die gelöschte Sitzung {0} hinterließ einen nicht löschbaren Änderungscache: {1}", sessionId, exception.Message);
            }
            try { await CodingRunEvidenceStore.DeleteSessionAsync(settings.DataDirectory, sessionId).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                System.Diagnostics.Trace.TraceWarning("Die gelöschte Sitzung {0} hinterließ nicht löschbare Werkzeugbelege: {1}", sessionId, exception.Message);
            }
        }
    }

    private async Task SendChatAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        if (_runScheduler is null)
        {
            await SendMissumAiChatAsync(envelope, emit, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        var runScope = AssistantClientExecutionScope.Capture(settings.Current);
        var sessionId = GetOptionalGuid(envelope.Payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        var prompt = GetRequiredString(envelope.Payload, "prompt", 100_000);
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die AI-Sitzung wurde nicht gefunden.");
        if (IsCodingAgentSession(session.ChatMode)
            && (string.IsNullOrWhiteSpace(session.CodingWorkspacePath)
                || !Directory.Exists(session.CodingWorkspacePath)))
        {
            throw new InvalidOperationException("Wähle für diese Coding-Sitzung zuerst ein vorhandenes Projekt oder einen Workspace aus.");
        }

        // Resolve tools when the user submits, not when a waiting run eventually
        // receives the model. A captured null is intentional and stays null.
        var match = await ResolveRequestedMatchAsync(session, prompt, envelope.Payload, cancellationToken).ConfigureAwait(false);
        var persistentActionId = PersistentExtensionActionIdFor(match?.Trigger.Action);
        if (persistentActionId is not null && session.PersistentExtensionActionId != persistentActionId)
        {
            await chats.SetPersistentExtensionActionIdAsync(sessionId, persistentActionId, cancellationToken).ConfigureAwait(false);
            session = session with { PersistentExtensionActionId = persistentActionId };
            await emit("session.changed", await BuildSnapshotAsync(cancellationToken).ConfigureAwait(false), envelope.RequestId).ConfigureAwait(false);
        }
        var queuedInput = new QueuedChatInput(session, match);
        var companyTaskId = GetOptionalGuid(envelope.Payload, "companyTaskId");
        // „Unternehmen“: a prompt starts (or redirects) the company; it then keeps running on its own. An automatic
        // continuation never switches it on: stopped meanwhile (chat tab or overview), the continuation is dropped.
        // A prompt of the user goes first: the running order is interrupted and waiting orders are dropped.
        if (session.ChatMode == ChatMode.Company && companies is not null)
        {
            if (envelope.Payload.TryGetProperty("companyContinuation", out var continuation) && continuation.ValueKind == JsonValueKind.True)
            {
                if ((await companies.FindAsync(session.CodingWorkspacePath!, cancellationToken).ConfigureAwait(false))?.IsRunning != true) return;
            }
            else
            {
                // „Unternehmen fortsetzen“ goes on where the company stopped: the run that was interrupted last (a prompt
                // of the user first) is continued, and the orchestrator follows it. Only without one it takes a new step.
                if (prompt == CompanyService.ContinuePrompt && missumAi is not null && _runScheduler.Snapshot.IsIdle
                    && await companies.FindAsync(session.CodingWorkspacePath!, cancellationToken).ConfigureAwait(false) is { } resuming
                    && await FindCompanyRunToResumeAsync(resuming, cancellationToken).ConfigureAwait(false) is { } interrupted)
                {
                    await companies.SetRunningAsync(resuming.WorkspacePath, true, cancellationToken).ConfigureAwait(false);
                    _companyOrchestrators[resuming.WorkspacePath] = sessionId;
                    await TryEmitAsync(emit, "company.resumed", new { sessionId, resumedSessionId = interrupted.SessionId, messageId = interrupted.Id },
                        envelope.RequestId).ConfigureAwait(false);
                    var resume = new WebBridgeEnvelope(1, "chat.resume", Guid.NewGuid().ToString("N"),
                        JsonSerializer.SerializeToElement(new { sessionId = interrupted.SessionId, messageId = interrupted.Id }));
                    _ = Task.Run(async () =>
                    {
                        try { await HandleAsync(resume, emit, CancellationToken.None).ConfigureAwait(false); }
                        catch (OperationCanceledException) { }
                        catch (Exception exception) when (exception is not OutOfMemoryException)
                        {
                            await TryEmitAsync(emit, "host.error", new { message = exception.Message }, resume.RequestId).ConfigureAwait(false);
                        }
                    }, CancellationToken.None);
                    return;
                }
                await companies.SetRunningAsync(session.CodingWorkspacePath!, true, cancellationToken).ConfigureAwait(false);
                if (await companies.FindAsync(session.CodingWorkspacePath!, cancellationToken).ConfigureAwait(false) is { } preempting)
                    await PreemptCompanyTasksAsync(preempting).ConfigureAwait(false);
            }
            if (session.CodingWorkspacePath is { Length: > 0 } companyFolder)
                _companyOrchestrators[CompanyService.Normalize(companyFolder)] = sessionId;
        }
        // A prompt of the user in the fixed session of a company project goes before everything the company does by
        // itself: it runs next, the company's running run gives way (it stays resumable) and the company goes on after it.
        var promptedCompany = companyTaskId is null && session.ChatMode != ChatMode.Company && companies is not null
            && await companies.FindScopeAsync(sessionId, cancellationToken).ConfigureAwait(false) is { Project: not null } promptedScope
                ? promptedScope.Company : null;
        var userPrompt = companyTaskId is null
            && !(envelope.Payload.TryGetProperty("companyContinuation", out var automatic) && automatic.ValueKind == JsonValueKind.True);
        // Like „Lauf fortsetzen“: a prompt of the user in a project's fixed session is the user's word that the company
        // shall run. A stopped company is switched on, so the orchestrator takes over when this run has ended.
        if (userPrompt && promptedCompany is not null && companies is not null && Directory.Exists(promptedCompany.WorkspacePath))
            await companies.SetRunningAsync(promptedCompany.WorkspacePath, true, cancellationToken).ConfigureAwait(false);
        // Only the user's own prompt takes the draft with it; an order or a continuation leaves what the user is typing.
        if (userPrompt) await SaveDraftAsync(sessionId, string.Empty, cancellationToken).ConfigureAwait(false);
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<object?>> scheduled =
            async scheduledCancellationToken =>
            {
                using var executionScope = runScope();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                MessageStatus? outcome = null;
                var ran = false;
                var faulted = false;
                // The company goes on after this run: after a prompt of the user in a project, or with its own session.
                Task ContinueAfterAsync(MessageStatus? ended) => promptedCompany is not null
                    ? ContinueCompanyAfterProjectRunAsync(promptedCompany, ended, System.Diagnostics.Stopwatch.GetElapsedTime(started), envelope.RequestId, emit)
                    : ContinueCompanyAsync(session, ended, System.Diagnostics.Stopwatch.GetElapsedTime(started), envelope.RequestId, emit);
                try
                {
                    await accepted.Task.WaitAsync(scheduledCancellationToken).ConfigureAwait(false);
                    await WaitForDetachedRunAsync(scheduledCancellationToken).ConfigureAwait(false);
                    await TryEmitAsync(
                        emit,
                        "queue.changed",
                        new { runQueue = ToRunQueueDto(_runScheduler.Snapshot) },
                        envelope.RequestId).ConfigureAwait(false);
                    started = System.Diagnostics.Stopwatch.GetTimestamp();
                    // Stopped or redirected while this run waited: an ended order and a continuation of a stopped company do not start.
                    if (companyTaskId is { } runningTask && companies is not null
                        && !await companies.MarkTaskRunningAsync(runningTask, envelope.RequestId, CancellationToken.None).ConfigureAwait(false)) return null;
                    if (!userPrompt && companyTaskId is null && session.ChatMode == ChatMode.Company && companies is not null
                        && (await companies.FindAsync(session.CodingWorkspacePath!, CancellationToken.None).ConfigureAwait(false))?.IsRunning != true) return null;
                    ran = true;
                    outcome = await SendMissumAiChatAsync(envelope, emit, queuedInput, scheduledCancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
                {
                    faulted = true;
                    throw;
                }
                finally
                {
                    // An order of the company reports back, however its run ended, also when it never started.
                    if (companyTaskId is { } finishedTask)
                    {
                        if (ran) await FinishCompanyTaskAsync(finishedTask, sessionId, faulted ? MessageStatus.Failed : outcome).ConfigureAwait(false);
                        else if (companies is not null)
                            await companies.FinishTaskAsync(finishedTask, Missum.Core.Company.CompanyTaskStatus.Cancelled, "", CancellationToken.None).ConfigureAwait(false);
                    }
                    // A run that failed before it began must not end the continuous operation without a word.
                    if (faulted) await ContinueAfterAsync(MessageStatus.Failed).ConfigureAwait(false);
                }
                await ContinueAfterAsync(outcome).ConfigureAwait(false);
                return null;
            };
        // Only the company's sessions jump the queue: its own runs never end, a prompt would wait behind them forever.
        var ticket = userPrompt && (promptedCompany is not null || session.ChatMode == ChatMode.Company)
            ? _runScheduler.EnqueueAhead(sessionId, envelope.RequestId, scheduled, CancellationToken.None)
            : _runScheduler.Enqueue(sessionId, envelope.RequestId, scheduled, CancellationToken.None);
        if (!userPrompt) TrackCompanyRun(ticket, companyTaskId);

        var observer = ObserveScheduledRunAsync(ticket, emit, envelope.RequestId);
        _scheduledRunObservers[ticket.TicketId] = observer;
        if (observer.IsCompleted)
        {
            _scheduledRunObservers.TryRemove(ticket.TicketId, out _);
        }

        try
        {
            // Commit at admission, before the model slot is available. Execution
            // of this older queued prompt must never rename the session again.
            await SaveSubmittedPromptTitleAsync(session, prompt, emit, envelope.RequestId,
                CancellationToken.None).ConfigureAwait(false);
            await emit("chat.queued", new
            {
                ticketId = ticket.TicketId,
                ticket.SessionId,
                ticket.RequestId,
                position = ticket.InitialPosition,
                runQueue = ToRunQueueDto(_runScheduler.Snapshot),
            }, envelope.RequestId).ConfigureAwait(false);
        }
        finally
        {
            accepted.TrySetResult();
        }
        if (promptedCompany is not null) await YieldCompanyRunAsync(promptedCompany, sessionId).ConfigureAwait(false);
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, int> _companyFailures = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _companyContinuations = new(StringComparer.OrdinalIgnoreCase);
    internal const int CompanyFailureLimit = 5;

    /// <summary>
    /// How long a running company waits before its next run, by how the last one ended; null means no next run now.
    /// Only the user stops a company (that clears its running state before this is asked). A stopped run therefore
    /// waits for the next start of the app or a continuation, and a failure is repeated with growing pauses.
    /// </summary>
    internal static TimeSpan? CompanyPause(MessageStatus? outcome, int failures, TimeSpan duration) => outcome switch
    {
        MessageStatus.Cancelled => null,
        MessageStatus.Failed or MessageStatus.Interrupted => failures >= CompanyFailureLimit ? null
            : TimeSpan.FromMinutes(failures switch { <= 1 => 1, 2 => 2, 3 => 5, _ => 10 }),
        // A run that ends at once has nothing to do right now; wait instead of filling the chat.
        MessageStatus.Completed when duration < TimeSpan.FromSeconds(20) => TimeSpan.FromSeconds(45),
        _ => TimeSpan.FromSeconds(2),
    };

    /// <summary>
    /// „Unternehmen“ runs continuously: after every run of its session the next one starts by itself, however that
    /// run began (a prompt, „Lauf fortsetzen“, a run picked up again after a restart), unless the user stopped the
    /// company or a prompt of the user is already waiting (it goes first and continues the company afterwards).
    /// </summary>
    private async Task ContinueCompanyAsync(ChatSession session, MessageStatus? outcome, TimeSpan duration,
        string requestId, Func<string, object, string?, Task> emit)
    {
        if (companies is null || _runScheduler is null || session.ChatMode != ChatMode.Company
            || session.CodingWorkspacePath is not { Length: > 0 } folder || !Directory.Exists(folder)) return;
        TimeSpan pause;
        try
        {
            if (outcome is not null) await companies.MarkFolderSeenAsync(folder, CancellationToken.None).ConfigureAwait(false);
            if ((await companies.FindAsync(folder).ConfigureAwait(false))?.IsRunning != true) return;
            var failures = outcome is MessageStatus.Failed or MessageStatus.Interrupted
                ? _companyFailures.AddOrUpdate(session.Id, 1, static (_, count) => count + 1)
                : outcome == MessageStatus.Completed && _companyFailures.TryRemove(session.Id, out _) ? 0
                : _companyFailures.GetValueOrDefault(session.Id);
            if (CompanyPause(outcome, failures, duration) is not { } next)
            {
                if (outcome == MessageStatus.Cancelled) return;
                // Repeating the same failure forever helps nobody; the user starts the company again.
                _companyFailures.TryRemove(session.Id, out _);
                await companies.SetRunningAsync(folder, false, CancellationToken.None).ConfigureAwait(false);
                await TryEmitAsync(emit, "host.error", new { message = $"Das Unternehmen wurde angehalten, weil {CompanyFailureLimit} Läufe nacheinander fehlgeschlagen sind." },
                    requestId).ConfigureAwait(false);
                return;
            }
            pause = next;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await TryEmitAsync(emit, "host.error", new { message = exception.Message }, requestId).ConfigureAwait(false);
            return;
        }
        // One waiting continuation per company folder, whichever of the paths above asked for it and whichever of the
        // folder's sessions ran: two sessions of one company never run two loops side by side.
        var loop = CompanyService.Normalize(folder);
        if (!_companyContinuations.TryAdd(loop, 0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(pause).ConfigureAwait(false);
                var queue = _runScheduler.Snapshot;
                var own = (await companies.ListOrchestratorSessionsAsync(folder).ConfigureAwait(false)).Select(static item => item.Id).ToHashSet();
                if (queue.Active is { } active && own.Contains(active.SessionId) && active.RequestId != requestId
                    || queue.Pending.Any(item => own.Contains(item.SessionId))
                    || (await companies.FindAsync(folder).ConfigureAwait(false))?.IsRunning != true
                    || !own.Contains(session.Id)) return;
                _companyContinuations.TryRemove(loop, out _);
                // The session that ran last carries the orchestrator, also when another one asked for this continuation.
                var target = _companyOrchestrators.TryGetValue(loop, out var last) && own.Contains(last) ? last : session.Id;
                var next = new WebBridgeEnvelope(1, "chat.send", Guid.NewGuid().ToString("N"),
                    JsonSerializer.SerializeToElement(new { sessionId = target, prompt = CompanyService.ContinuePrompt, companyContinuation = true }));
                await SendChatAsync(next, emit, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                await TryEmitAsync(emit, "host.error", new { message = exception.Message }, requestId).ConfigureAwait(false);
            }
            finally { _companyContinuations.TryRemove(loop, out _); }
        });
    }

    /// <summary>
    /// After the app has picked its stored runs up again: a company the user never stopped goes on, also when the
    /// app was closed in the middle of a run or between two runs.
    /// </summary>
    private async Task ContinueRunningCompaniesAsync(Func<string, object, string?, Task> emit, string requestId)
    {
        if (companies is null || _runScheduler is null) return;
        try
        {
            // The most recently used session of a folder carries its company; open orders go first.
            await ContinueRunningCompaniesCoreAsync(emit, requestId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            await TryEmitAsync(emit, "host.error", new { message = exception.Message }, requestId).ConfigureAwait(false);
        }
    }

    private async Task WaitForDetachedRunAsync(CancellationToken cancellationToken)
    {
        while (missumAi?.IsRunning == true)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ObserveScheduledRunAsync(
        AssistantRunTicket<object?> ticket,
        Func<string, object, string?, Task> emit,
        string requestId)
    {
        try
        {
            await ticket.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await TryEmitAsync(emit, "chat.cancelled", new
            {
                sessionId = ticket.SessionId,
                queued = true,
                runStatus = "Aus Warteschlange entfernt",
            }, requestId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The session goes along: a queued run (company orders, for example) may belong to another session than the open one.
            await TryEmitAsync(emit, "host.error", new { message = exception.Message, sessionId = ticket.SessionId }, requestId).ConfigureAwait(false);
        }
        finally
        {
            _scheduledRunObservers.TryRemove(ticket.TicketId, out _);
            if (_runScheduler is not null)
            {
                await TryEmitAsync(
                    emit,
                    "queue.changed",
                    new { runQueue = ToRunQueueDto(_runScheduler.Snapshot) },
                    requestId).ConfigureAwait(false);
            }
        }
    }

    private static async Task TryEmitAsync(
        Func<string, object, string?, Task> emit,
        string type,
        object payload,
        string? requestId)
    {
        try
        {
            await emit(type, payload, requestId).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // A closed/reloading WebView must not fail a queued model run or session cleanup.
        }
    }

    private async Task<MessageStatus?> SendMissumAiChatAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        QueuedChatInput? queuedInput,
        CancellationToken cancellationToken)
    {
        var prompt = GetRequiredString(envelope.Payload, "prompt", 100_000);
        var sessionId = queuedInput?.Session.Id ?? GetOptionalGuid(envelope.Payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die AI-Sitzung wurde nicht gefunden.");
        if (queuedInput is not null)
            session = session with
            {
                ChatMode = queuedInput.Session.ChatMode,
                CodingWorkspacePath = queuedInput.Session.CodingWorkspacePath,
                PersistentExtensionActionId = queuedInput.Session.PersistentExtensionActionId,
            };
        if (IsCodingAgentSession(session.ChatMode)
            && (string.IsNullOrWhiteSpace(session.CodingWorkspacePath)
                || !Directory.Exists(session.CodingWorkspacePath)))
        {
            throw new InvalidOperationException("Wähle für diese Coding-Sitzung zuerst ein vorhandenes Projekt oder einen Workspace aus.");
        }
        if (queuedInput is null)
            session = await SaveSubmittedPromptTitleAsync(session, prompt, emit, envelope.RequestId,
                cancellationToken).ConfigureAwait(false);
        await SaveDraftAsync(sessionId, string.Empty, cancellationToken).ConfigureAwait(false);
        var match = queuedInput is not null ? queuedInput.Match
            : await ResolveRequestedMatchAsync(session, prompt, envelope.Payload, cancellationToken).ConfigureAwait(false);
        await ActivateSessionAsync(session, cancellationToken).ConfigureAwait(false);
        var requestedPersistentActionId = PersistentExtensionActionIdFor(match?.Trigger.Action);
        if (queuedInput is null && requestedPersistentActionId is { } persistentActionId
            && !string.Equals(session.PersistentExtensionActionId, persistentActionId, StringComparison.Ordinal))
        {
            await chats.SetPersistentExtensionActionIdAsync(
                session.Id,
                persistentActionId,
                cancellationToken).ConfigureAwait(false);
            await emit(
                "session.changed",
                await BuildSnapshotAsync(cancellationToken).ConfigureAwait(false),
                envelope.RequestId).ConfigureAwait(false);
        }
        try
        {
            var serverAssistant = missumAi
                ?? throw new InvalidOperationException("Der Missum-AI-Clientdienst ist nicht verfügbar.");
            return (await serverAssistant.SendAsync(
                sessionId,
                prompt,
                match,
                update => EmitMissumAiUpdateAsync(update, emit, envelope.RequestId),
                submittedSession: queuedInput?.Session,
                cancellationToken: cancellationToken,
                submittedAttachmentIds: GetSubmittedAttachmentIds(envelope.Payload)).ConfigureAwait(false)).Status;
        }
        catch (MissumAiStreamDetachedException)
        {
            // Navigating away only detaches the local SSE reader. The run is resumed from SQLite later.
            return null;
        }
    }

    private async Task<PromptTriggerMatch?> ResolveRequestedMatchAsync(ChatSession session, string prompt,
        JsonElement payload, CancellationToken cancellationToken)
    {
        var match = await ResolvePromptMatchAsync(session, prompt, GetExplicitExtensionActionId(payload), cancellationToken).ConfigureAwait(false);
        if (payload.TryGetProperty("deepResearch", out var research) && research.ValueKind == JsonValueKind.True)
        {
            if (match is not null && match.Trigger.Action is not (PromptTriggerAction.Coding or PromptTriggerAction.WebSearch))
                throw new ArgumentException("Wähle andere einmalige Werkzeuge ab, bevor du Deep Research startest.");
            var profile = GetOptionalString(payload, "deepResearchProfile", 64)?.Trim() ?? "auto";
            if (!DeepResearchProfiles.IsValid(profile)) throw new ArgumentException("Das ausgewählte Deep-Research-Profil ist unbekannt.");
            match = (match ?? CreateToolMatch("webSearch", prompt)) with { DeepResearch = true, DeepResearchProfile = profile };
        }
        return match;
    }

    private async Task ResumePendingInBackgroundAsync(Func<string, object, string?, Task> emit,
        string requestId, CancellationToken cancellationToken, Task? previous = null)
    {
        try
        {
            if (previous is not null) await previous.WaitAsync(cancellationToken).ConfigureAwait(false);
            await missumAi!.StopPersistedRunsAtStartupAsync(cancellationToken).ConfigureAwait(false);
            await missumAi!.ResumePendingAsync(update => EmitMissumAiUpdateAsync(update, emit, requestId), cancellationToken).ConfigureAwait(false);
            await ContinueRunningCompaniesAsync(emit, requestId).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (MissumAiStreamDetachedException) { }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            try { await emit("host.error", new { message = exception.Message }, requestId).ConfigureAwait(false); }
            catch (Exception bridgeException) when (bridgeException is not OutOfMemoryException) { }
        }
    }

    internal async Task<object> BuildSessionSidebarSnapshotAsync(bool groupingCompleted, CancellationToken cancellationToken = default)
    {
        var mode = CurrentSettings.SelectedChatMode;
        var sessions = await chats.ListSessionsAsync(mode, cancellationToken: cancellationToken).ConfigureAwait(false);
        var groups = await chats.ListSessionGroupsAsync(mode, cancellationToken).ConfigureAwait(false);
        // Grouping never owns the active conversation. The user may switch sessions,
        // type a draft or continue an AI run before this independent request finishes.
        return new
        {
            groupingCompleted,
            productName = runtimeProfile?.ProductName ?? "AI Assistent",
            assistantTitle = runtimeProfile?.ProductName ?? "AI Assistent",
            productIdentity = new { assistantTitle = runtimeProfile?.ProductName ?? "AI Assistent" },
            chatMode = ChatModeName(mode),
            selectedChatMode = ChatModeName(mode),
            sessions = sessions.Select(ToSessionDto),
            sessionGroups = groups.Select(group => new
            {
                group.Id,
                group.Name,
                group.IsCollapsed,
                group.CreatedAt,
                group.WorkspacePath,
                chatMode = ChatModeName(group.ChatMode),
                sessionIds = sessions.Where(session => session.SessionGroupId == group.Id).Select(session => session.Id),
            }),
        };
    }

    internal static PromptTriggerMatch CreateToolMatch(string toolAction, string prompt) =>
        CreateExtensionMatch(LegacyExtensionActionIdFor(toolAction), prompt);

    internal static PromptTriggerMatch CreateExtensionMatch(string extensionActionId, string prompt)
    {
        PromptActionExtensionIds.EnsureValid(extensionActionId);
        var action = PromptActionExtensionIds.TryGetPromptAction(extensionActionId, out var builtInAction)
            ? builtInAction
            : PromptTriggerAction.Extension;
        var now = DateTimeOffset.UtcNow;
        var trigger = new PromptTrigger(
            Guid.Empty,
            action,
            extensionActionId,
            "Einmalig über das Prompt-Tools-Menü ausgewählt.",
            PromptTriggerMatchMode.Exact,
            true,
            int.MaxValue,
            0,
            now,
            now,
            extensionActionId);
        return new PromptTriggerMatch(trigger, prompt, prompt.Trim());
    }

    internal async Task<PromptTriggerMatch?> ResolvePromptMatchAsync(
        ChatSession session,
        string prompt,
        string? explicitExtensionActionId,
        CancellationToken cancellationToken)
    {
        // A prompt that names no tool (a continuation, a prompt of another client, the first one after a restart
        // before the chip is back) uses the program integration the user switched on for this session.
        if (string.IsNullOrWhiteSpace(explicitExtensionActionId))
            explicitExtensionActionId = await SessionIntegrationActionIdAsync(session, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(explicitExtensionActionId))
        {
            if (!_extensionActions.TryGetAction(explicitExtensionActionId, out var descriptor) || descriptor is null
                || descriptor.ActionKind != ExtensionActionKind.SelectableTool)
                throw new InvalidOperationException("Die ausgewählte Erweiterungsaktion ist nicht als Modellwerkzeug verfügbar.");
            var mode = ToExtensionChatMode(session.ChatMode);
            if (!descriptor.SupportedChatModes.Contains(mode))
                throw new InvalidOperationException("Die ausgewählte Erweiterungsaktion unterstützt diesen Chatmodus nicht.");
            if (session.ChatMode == ChatMode.General && !explicitExtensionActionId.StartsWith("builtin.", StringComparison.Ordinal))
                throw new InvalidOperationException(ChatGptExtensionToolsUnavailable);
            if (!string.IsNullOrWhiteSpace(descriptor.DisabledReason))
                throw new InvalidOperationException(descriptor.DisabledReason);
            if (!explicitExtensionActionId.StartsWith("builtin.", StringComparison.Ordinal))
            {
                if (extensionRuntime is null)
                    throw new InvalidOperationException("Der ExtensionHost ist für das ausgewählte Modellwerkzeug nicht verfügbar.");
                var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
                var disabledReason = extensionRuntime.GetDisabledReason(
                    explicitExtensionActionId,
                    ResolveSessionWorkspaceRoot(session, groups));
                if (disabledReason is not null) throw new InvalidOperationException(disabledReason);
            }
            var match = CreateExtensionMatch(explicitExtensionActionId, prompt);
            if (explicitExtensionActionId == BuiltInActionIds.DeepResearch)
                return match with
                {
                    Trigger = match.Trigger with
                    {
                        Action = session.ChatMode == ChatMode.General ? PromptTriggerAction.WebSearch : PromptTriggerAction.Coding,
                    },
                    DeepResearch = true,
                    DeepResearchProfile = DeepResearchProfiles.Auto,
                };
            var computerUse = string.Equals(match.Trigger.ExtensionActionId, BuiltInActionIds.ComputerUse, StringComparison.Ordinal);
            // ChatGPT never controls the computer; the catalog already hides the action there.
            if (computerUse && session.ChatMode == ChatMode.General)
                throw new InvalidOperationException("Computer-Use ist im ChatGPT-Modus nicht verfügbar. Wechsle für Desktop-Aufgaben zu Codex.");
            // Computer-Use always runs as a Codex run (the gateway's desktop loop) in the modes offering it.
            if ((session.ChatMode is ChatMode.Coding or ChatMode.Company || computerUse)
                && match.Trigger.Action == PromptTriggerAction.Extension)
                match = match with { Trigger = match.Trigger with { Action = PromptTriggerAction.Coding } };
            return match;
        }

        // Typed and dictated prompts both reach this path as ordinary text.
        // Words alone never activate a previously configured trigger.
        var persistentActionId = ActivePersistentActionId(session);
        if (string.Equals(
            persistentActionId,
            BuiltInActionIds.PlanMode,
            StringComparison.Ordinal))
        {
            return CreateExtensionMatch(BuiltInActionIds.PlanMode, prompt);
        }
        return IsCodingAgentSession(session.ChatMode)
            ? CreateToolMatch("coding", prompt)
            : null;
    }

    /// <summary>
    /// The program integration stored with the session, when it can be used right now. One that is not (its program
    /// or extension is missing, the mode lost it) stays stored and is left out without an error: nobody chose it for
    /// this very prompt.
    /// </summary>
    private async Task<string?> SessionIntegrationActionIdAsync(ChatSession session, CancellationToken cancellationToken)
    {
        if (ActivePersistentActionId(session) is not { Length: > 0 } actionId || actionId.StartsWith("builtin.", StringComparison.Ordinal)
            || session.ChatMode == ChatMode.General || extensionRuntime is null
            || !_extensionActions.TryGetAction(actionId, out var descriptor) || descriptor is null
            || descriptor.ActionKind != ExtensionActionKind.SelectableTool || !string.IsNullOrWhiteSpace(descriptor.DisabledReason)
            || !descriptor.SupportedChatModes.Contains(ToExtensionChatMode(session.ChatMode))) return null;
        var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
        return extensionRuntime.GetDisabledReason(actionId, ResolveSessionWorkspaceRoot(session, groups)) is null ? actionId : null;
    }

    private static string? PersistentExtensionActionIdFor(PromptTriggerAction? action) => action switch
    {
        PromptTriggerAction.PlanMode => BuiltInActionIds.PlanMode,
        _ => null,
    };

    private static string? LegacyToolAliasFor(string? extensionActionId) => extensionActionId switch
    {
        BuiltInActionIds.PlanMode => "planMode",
        _ => null,
    };

    internal static bool IsCodingAgentSession(ChatMode? mode) => mode is ChatMode.Coding or ChatMode.ClaudeScience or ChatMode.Company;

    internal const string ChatGptExtensionToolsUnavailable =
        "Im ChatGPT-Modus nicht verfügbar. Programmintegrationen und Erweiterungswerkzeuge laufen in Codex.";

    /// <summary>
    /// The session's persistent tool mode, unless the chat mode no longer offers it (an older
    /// chat may still carry a tool its mode has lost). The stored value stays untouched.
    /// </summary>
    private string? ActivePersistentActionId(ChatSession session) =>
        !string.IsNullOrWhiteSpace(session.PersistentExtensionActionId)
        && _extensionActions.TryGetAction(session.PersistentExtensionActionId, out var descriptor) && descriptor is not null
        && !descriptor.SupportedChatModes.Contains(ToExtensionChatMode(session.ChatMode))
            ? null
            : session.PersistentExtensionActionId;

    private static ExtensionChatMode ToExtensionChatMode(ChatMode mode) => mode switch
    {
        ChatMode.General => ExtensionChatMode.General,
        ChatMode.Coding => ExtensionChatMode.Coding,
        ChatMode.ClaudeScience => ExtensionChatMode.ClaudeScience,
        ChatMode.ClaudeMeetings => ExtensionChatMode.ClaudeMeetings,
        ChatMode.ModelHub => ExtensionChatMode.ModelHub,
        ChatMode.Company => ExtensionChatMode.Company,
        _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
    };

    private static string ChatModeName(ChatMode mode) => mode switch
    {
        ChatMode.General => "general",
        ChatMode.Coding => "coding",
        ChatMode.ClaudeScience => "claudescience",
        ChatMode.ClaudeMeetings => "claudemeetings",
        ChatMode.ModelHub => "modelhub",
        ChatMode.Company => "company",
        _ => throw new InvalidOperationException("Der Chatmodus ist ungültig."),
    };

    internal static ChatMode ParseChatMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "general" => ChatMode.General,
        "coding" => ChatMode.Coding,
        "claudescience" or "claude-science" or "science" => ChatMode.ClaudeScience,
        "claudemeetings" or "claude-meetings" or "meetings" => ChatMode.ClaudeMeetings,
        "modelhub" or "model-hub" or "models" or "hub" => ChatMode.ModelHub,
        "company" or "unternehmen" => ChatMode.Company,
        _ => throw new ArgumentException("Die angeforderte Chatansicht ist unbekannt."),
    };

    internal async Task EmitMissumAiUpdateAsync(
        MissumAiAssistantUpdate update,
        Func<string, object, string?, Task> emit,
        string requestId)
    {
        // The UI can request an expanded step reentrantly from emit, before
        // write-behind acknowledges this event. Publish its full source first.
        WakeLock.Observe(update);
        ObserveLiveToolStep(update);
        if (update.ToolStep is { } planStep && NativeWorkingPlanProjection.IsSuccessfulUpdate(planStep))
            await emit("workingPlan.changed", new { sessionId = update.Message.SessionId, workingPlan = WorkingPlanDto(planStep) },
                requestId).ConfigureAwait(false);
        if (update.Kind == MissumAiAssistantUpdateKind.SubagentChanged && update.Subagent is { } subagent)
        {
            await emit("subagent.snapshot", ToSubagentDto(subagent with { ParentMessageId = update.Message.Id }), requestId).ConfigureAwait(false);
            await emit("chat.delta", ProjectStreamDelta(update), requestId).ConfigureAwait(false);
            return;
        }
        await ObserveDisplayStateAsync(update).ConfigureAwait(false);
        if (update.Kind == MissumAiAssistantUpdateKind.FileChangesChanged)
        {
            if (update.ChangesSummary is { } summary)
                await emit("coding.changes", summary, requestId).ConfigureAwait(false);
            return;
        }
        missumAi?.ObserveAutomaticSpeech(update,
            speech => emit("speech.status", new
            {
                sessionId = speech.SessionId,
                sourceMessageId = speech.SourceMessageId,
                playbackId = speech.PlaybackId,
                automatic = speech.IsAutomatic,
                ownerClientId = "desktop",
                active = speech.IsActive,
                status = speech.Status,
                detail = speech.Detail,
                model = speech.Model,
                error = speech.Error,
                cacheHit = speech.CacheHit,
            }, requestId),
            playback => emit("speech.progress", SpeechPlaybackProgressBridge.ToPayload(playback), requestId));
        _displayStates.TryGetValue(update.Message.SessionId, out var generationDisplay);
        IReadOnlyList<ChatArtifact>? terminalArtifacts = null;
        if (update.Kind is MissumAiAssistantUpdateKind.Completed or MissumAiAssistantUpdateKind.Cancelled or MissumAiAssistantUpdateKind.Failed)
            terminalArtifacts = update.Artifacts ?? await artifacts.ListForMessageAsync(update.Message.Id, CancellationToken.None).ConfigureAwait(false);
        switch (update.Kind)
        {
            case MissumAiAssistantUpdateKind.Started:
                ResetStreamProjection(update.Message);
                var sessionMessages = (await conversationSnapshots.GetPageAsync(update.Message.SessionId,
                    cancellationToken: CancellationToken.None).ConfigureAwait(false))?.Conversation.Messages ?? [];
                var currentSession = await chats.GetSessionAsync(
                    update.Message.SessionId,
                    CancellationToken.None).ConfigureAwait(false);
                var pendingAttachments = await attachments.ListAsync(
                    update.Message.SessionId,
                    CancellationToken.None).ConfigureAwait(false);
                var precedingUserMessage = sessionMessages
                    .TakeWhile(message => message.Id != update.Message.Id)
                    .LastOrDefault(message => message.Role == ChatRole.User);
                var precedingUserArtifacts = precedingUserMessage is null
                    ? null
                    : await artifacts.ListForMessageAsync(precedingUserMessage.Id, CancellationToken.None).ConfigureAwait(false);
                await emit(
                    "conversation.snapshot",
                    await BuildConversationSnapshotAsync(update.Message.SessionId, CancellationToken.None).ConfigureAwait(false),
                    requestId).ConfigureAwait(false);
                await emit("chat.started", new
                {
                    sessionId = update.Message.SessionId,
                    streamGeneration = StreamGeneration(update.Message.Id),
                    conversationRevision = currentSession?.ConversationRevision,
                    session = currentSession is null ? null : ToSessionDto(currentSession),
                    userMessage = precedingUserMessage is null
                        ? null
                        : ToMessageDto(precedingUserMessage, precedingUserArtifacts),
                    message = ToMessageDto(update.Message, update.Artifacts
                        ?? await artifacts.ListForMessageAsync(update.Message.Id, CancellationToken.None).ConfigureAwait(false)),
                    runId = missumAi?.ActiveRunId,
                    changesRunId = update.LocalRunId,
                    contextUsed = update.ContextUsed,
                    contextSource = update.ContextSource,
                    contextLimit = update.ContextLimit,
                    contextWasTruncated = update.ContextWasCompacted,
                    runStatus = update.Status,
                    runDetail = update.Detail,
                    generationState = generationDisplay?.GenerationState,
                    generatedTokens = generationDisplay?.GeneratedTokens,
                    generationUpdatedAt = generationDisplay?.GenerationUpdatedAt,
                    processedPromptTokens = generationDisplay?.ProcessedPromptTokens,
                    totalPromptTokens = generationDisplay?.TotalPromptTokens,
                    promptProgress = generationDisplay?.PromptProgress,
                    model = update.Model,
                    loadedFiles = update.LoadedFiles,
                    attachments = pendingAttachments.Select(ToAttachmentDto),
                }, requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.Delta:
                // The service owns persistence of this update. The UI accepts the
                // live projection; rereading the entire conversation per fragment
                // duplicates delivery and makes streaming cost grow with history.
                await emit("chat.delta", ProjectStreamDelta(update), requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.Status:
                await emit("status.changed", new
                {
                    messageId = update.Message.Id,
                    sessionId = update.Message.SessionId,
                    runStatus = update.Status,
                    runDetail = update.Detail,
                    generationState = generationDisplay?.GenerationState,
                    generatedTokens = generationDisplay?.GeneratedTokens,
                    generationUpdatedAt = generationDisplay?.GenerationUpdatedAt,
                    processedPromptTokens = generationDisplay?.ProcessedPromptTokens,
                    totalPromptTokens = generationDisplay?.TotalPromptTokens,
                    promptProgress = generationDisplay?.PromptProgress,
                    model = update.Model,
                    contextUsed = update.ContextUsed,
                    contextSource = update.ContextSource,
                    toolStep = LiveDisplayToolStep(update.ToolStep),
                    sourceUpdates = LiveSourcesFor(update.ToolStep),
                    toolStepOrdinal = StreamStepOrdinal(update), toolStepCount = update.Message.ToolSteps?.Count,
                    revision = NextStreamRevision(update.Message.Id),
                    streamGeneration = StreamGeneration(update.Message.Id),
                    runId = missumAi?.ActiveRunId,
                    contextLimit = update.ContextLimit,
                    contextWasTruncated = update.ContextUsed.HasValue ? update.ContextWasCompacted : (bool?)null,
                    loadedFiles = update.LoadedFiles,
                }, requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.ArtifactsChanged:
                await EmitCommittedMessageAsync(update.Message.Id, emit, requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.DocumentsChanged:
                await emit("session.changed", await BuildSnapshotAsync(CancellationToken.None), requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.Completed:

                await EmitCommittedMessageAsync(update.Message.Id, emit, requestId, terminalArtifacts).ConfigureAwait(false);
                await emit("chat.completed", new
                {
                    sessionId = update.Message.SessionId,
                    message = ToMessageDto(update.Message, terminalArtifacts),
                    session = update.Session is null ? null : ToSessionDto(update.Session),
                    runStatus = update.Status,
                    runDetail = update.Detail,
                }, requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.Cancelled:
                await EmitCommittedMessageAsync(update.Message.Id, emit, requestId, terminalArtifacts).ConfigureAwait(false);
                await emit("chat.cancelled", new
                {
                    sessionId = update.Message.SessionId,
                    message = ToMessageDto(update.Message, terminalArtifacts),
                    runStatus = update.Status,
                }, requestId).ConfigureAwait(false);
                break;
            case MissumAiAssistantUpdateKind.Failed:
                await EmitCommittedMessageAsync(update.Message.Id, emit, requestId, terminalArtifacts).ConfigureAwait(false);
                await emit("chat.failed", new
                {
                    sessionId = update.Message.SessionId,
                    message = ToMessageDto(update.Message, terminalArtifacts),
                    error = update.Error,
                    runStatus = update.Status,
                }, requestId).ConfigureAwait(false);
                break;
        }
    }

    private async Task EmitPublicationAsync(WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit, string? selectedProjectId, CancellationToken cancellationToken)
    {
        var sessionId = GetOptionalGuid(envelope.Payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        var projectId = "research-" + sessionId.ToString("N");
        if (selectedProjectId is not null && selectedProjectId != projectId)
            throw new UnauthorizedAccessException("Die Publikation gehört nicht zu dieser Sitzung.");
        var workspace = session.CodingWorkspacePath;
        if (string.IsNullOrWhiteSpace(workspace) && session.SessionGroupId is { } groupId)
            workspace = (await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault(group => group.Id == groupId)?.WorkspacePath;
        var available = publicationService is not null && !string.IsNullOrWhiteSpace(workspace) && Directory.Exists(workspace);
        object[] projects = [];
        object? detail = null;
        if (available)
        {
            presentation?.RegisterWorkspace(projectId, workspace!, session.Title);
            var markdown = await publicationService!.EnsureWorkspaceDocumentAsync(projectId, workspace!, session.Title, cancellationToken).ConfigureAwait(false);
            var project = new { id = projectId, title = session.Title, workspacePath = workspace, markdownPath = markdown };
            projects = [project];
            if (selectedProjectId is not null) { detail = new { project }; presentation?.Queue(projectId); }
        }
        await emit("publication.snapshot", new { available, sessionId, projects, selectedProjectId, detail,
            disabledReason = available ? null : "Wähle einen vorhandenen Projektordner für die Publikation." }, envelope.RequestId).ConfigureAwait(false);
    }

    private async Task EmitProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        string messageType,
        CancellationToken cancellationToken)
    {
        var session = await ResolveProjectMemorySessionAsync(envelope, cancellationToken).ConfigureAwait(false);
        var search = string.Equals(envelope.Type, "memory.list", StringComparison.Ordinal)
            ? GetOptionalString(envelope.Payload, "search", 200)
            : null;
        await emit(
            messageType,
            await BuildProjectMemoryPayloadAsync(session, search, cancellationToken).ConfigureAwait(false),
            envelope.RequestId).ConfigureAwait(false);
    }

    private async Task CreateProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        _ = await store.CreateAsync(new(
            resolved.Scope,
            ParseProjectMemoryKind(GetRequiredString(envelope.Payload, "kind", 40)),
            GetRequiredString(envelope.Payload, "content", 100_000),
            GetOptionalString(envelope.Payload, "source", 2_000)?.Trim() ?? "manual"),
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task UpdateProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        var entry = await GetScopedProjectMemoryEntryAsync(
            store, resolved.Scope, GetRequiredGuid(envelope.Payload, "entryId"), cancellationToken).ConfigureAwait(false);
        _ = await store.UpdateAsync(
            entry.Id,
            GetRequiredInt64(envelope.Payload, "version"),
            new(
                ParseProjectMemoryKind(GetRequiredString(envelope.Payload, "kind", 40)),
                GetRequiredString(envelope.Payload, "content", 100_000),
                GetOptionalString(envelope.Payload, "source", 2_000)?.Trim() ?? entry.Source,
                entry.LastConfirmedAt),
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task PinProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        var entry = await GetScopedProjectMemoryEntryAsync(
            store, resolved.Scope, GetRequiredGuid(envelope.Payload, "entryId"), cancellationToken).ConfigureAwait(false);
        _ = await store.SetPinnedAsync(
            entry.Id,
            GetRequiredInt64(envelope.Payload, "version"),
            GetRequiredBoolean(envelope.Payload, "isPinned"),
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task ConfirmProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        var entry = await GetScopedProjectMemoryEntryAsync(
            store, resolved.Scope, GetRequiredGuid(envelope.Payload, "entryId"), cancellationToken).ConfigureAwait(false);
        _ = await store.ConfirmAsync(
            entry.Id,
            GetRequiredInt64(envelope.Payload, "version"),
            DateTimeOffset.UtcNow,
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task DeleteProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        var entry = await GetScopedProjectMemoryEntryAsync(
            store, resolved.Scope, GetRequiredGuid(envelope.Payload, "entryId"), cancellationToken).ConfigureAwait(false);
        await store.DeleteAsync(
            entry.Id,
            GetRequiredInt64(envelope.Payload, "version"),
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task SetProjectMemoryAutoCaptureAsync(
        WebBridgeEnvelope envelope,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken)
    {
        var (store, session, resolved) = await RequireProjectMemoryAsync(envelope, cancellationToken).ConfigureAwait(false);
        _ = await store.SetAutoCaptureAsync(
            resolved.Scope,
            GetRequiredBoolean(envelope.Payload, "enabled"),
            cancellationToken).ConfigureAwait(false);
        await EmitProjectMemoryChangedAsync(session, envelope.RequestId, emit, cancellationToken).ConfigureAwait(false);
    }

    private async Task EmitProjectMemoryChangedAsync(
        ChatSession session,
        string requestId,
        Func<string, object, string?, Task> emit,
        CancellationToken cancellationToken) =>
        await emit(
            "memory.changed",
            await BuildProjectMemoryPayloadAsync(session, null, cancellationToken).ConfigureAwait(false),
            requestId).ConfigureAwait(false);

    private async Task<object> BuildProjectMemoryPayloadAsync(
        ChatSession session,
        string? search,
        CancellationToken cancellationToken)
    {
        if (projectMemory is null)
            return UnavailableProjectMemoryPayload(
                session.Id,
                "Das Projektgedächtnis ist in dieser Installation nicht verfügbar.");

        var resolved = await ResolveProjectMemoryScopeAsync(session, cancellationToken).ConfigureAwait(false);
        if (resolved is null)
            return UnavailableProjectMemoryPayload(session.Id, "Öffne zuerst ein Projekt oder einen Workspace.");

        var settingsValue = await projectMemory.GetSettingsAsync(resolved.Scope, cancellationToken).ConfigureAwait(false);
        var entries = await projectMemory.ListAsync(resolved.Scope, search, cancellationToken).ConfigureAwait(false);
        return new
        {
            sessionId = session.Id,
            available = true,
            projectKey = resolved.Scope.ProjectKey,
            projectId = resolved.Scope.ProjectId,
            projectLabel = resolved.Label,
            autoCaptureEnabled = settingsValue.AutoCaptureEnabled,
            entries = entries.Select(ToProjectMemoryEntryDto),
            disabledReason = (string?)null,
        };
    }

    private static object UnavailableProjectMemoryPayload(Guid sessionId, string disabledReason) => new
    {
        sessionId,
        available = false,
        projectKey = (string?)null,
        projectId = (string?)null,
        projectLabel = "Projektgedächtnis",
        autoCaptureEnabled = false,
        entries = Array.Empty<object>(),
        disabledReason,
    };

    private async Task<ChatSession> ResolveProjectMemorySessionAsync(
        WebBridgeEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var sessionId = GetOptionalGuid(envelope.Payload, "sessionId")
            ?? (await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id;
        return await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung des Projektgedächtnisses wurde nicht gefunden.");
    }

    private async Task<(IProjectMemoryStore Store, ChatSession Session, ResolvedProjectMemory Resolved)> RequireProjectMemoryAsync(
        WebBridgeEnvelope envelope,
        CancellationToken cancellationToken)
    {
        var store = projectMemory
            ?? throw new InvalidOperationException("Das Projektgedächtnis ist in dieser Installation nicht verfügbar.");
        var session = await ResolveProjectMemorySessionAsync(envelope, cancellationToken).ConfigureAwait(false);
        var resolved = await ResolveProjectMemoryScopeAsync(session, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Öffne zuerst ein Projekt oder einen Workspace.");
        return (store, session, resolved);
    }

    private async Task<ResolvedProjectMemory?> ResolveProjectMemoryScopeAsync(
        ChatSession session,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(session.CodingWorkspacePath))
        {
            var fullPath = Path.GetFullPath(session.CodingWorkspacePath);
            return new(
                ProjectMemoryScope.FromWorkspace(fullPath),
                WorkspaceLabel(fullPath));
        }

        if (session.SessionGroupId is not { } groupId) return null;
        var group = (await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.Id == groupId);
        if (group is null) return null;
        return !string.IsNullOrWhiteSpace(group.WorkspacePath)
            ? new(
                ProjectMemoryScope.FromWorkspace(group.WorkspacePath, group.Id.ToString("D")),
                group.Name)
            : new(ProjectMemoryScope.FromProjectId(group.Id.ToString("D")), group.Name);
    }

    private static async Task<ProjectMemoryEntry> GetScopedProjectMemoryEntryAsync(
        IProjectMemoryStore store,
        ProjectMemoryScope scope,
        Guid entryId,
        CancellationToken cancellationToken)
    {
        var entry = await store.GetAsync(entryId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Der Gedächtniseintrag wurde nicht gefunden.");
        if (!string.Equals(entry.ProjectKey, scope.ProjectKey, StringComparison.Ordinal))
            throw new InvalidOperationException("Der Gedächtniseintrag gehört nicht zum aktuellen Projekt.");
        return entry;
    }

    private static object ToProjectMemoryEntryDto(ProjectMemoryEntry entry) => new
    {
        id = entry.Id,
        projectKey = entry.ProjectKey,
        projectId = entry.ProjectId,
        kind = ProjectMemoryKindName(entry.Kind),
        entry.Content,
        entry.Source,
        entry.Version,
        entry.CreatedAt,
        entry.UpdatedAt,
        entry.LastConfirmedAt,
        entry.IsPinned,
    };

    private static ProjectMemoryKind ParseProjectMemoryKind(string value) =>
        value.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim().ToLowerInvariant() switch
        {
            "requirement" => ProjectMemoryKind.Requirement,
            "decision" => ProjectMemoryKind.Decision,
            "milestone" => ProjectMemoryKind.Milestone,
            "errorresolution" => ProjectMemoryKind.ErrorResolution,
            "verification" => ProjectMemoryKind.Verification,
            "rejectedapproach" => ProjectMemoryKind.RejectedApproach,
            _ => throw new InvalidOperationException("Die Art des Gedächtniseintrags ist unbekannt."),
        };

    private static string ProjectMemoryKindName(ProjectMemoryKind kind) => kind switch
    {
        ProjectMemoryKind.Requirement => "requirement",
        ProjectMemoryKind.Decision => "decision",
        ProjectMemoryKind.Milestone => "milestone",
        ProjectMemoryKind.ErrorResolution => "errorResolution",
        ProjectMemoryKind.Verification => "verification",
        ProjectMemoryKind.RejectedApproach => "rejectedApproach",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Die Art des Gedächtniseintrags ist unbekannt."),
    };

    private static string WorkspaceLabel(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        return Path.GetFileName(trimmed) is { Length: > 0 } name ? name : trimmed;
    }

    private static string? ResolveSessionWorkspaceRoot(
        ChatSession session,
        IReadOnlyList<ChatSessionGroup> groups)
    {
        if (!string.IsNullOrWhiteSpace(session.CodingWorkspacePath))
            return Path.GetFullPath(session.CodingWorkspacePath);
        if (session.SessionGroupId is not { } groupId) return null;
        var workspace = groups.FirstOrDefault(group => group.Id == groupId)?.WorkspacePath;
        return string.IsNullOrWhiteSpace(workspace) ? null : Path.GetFullPath(workspace);
    }

    private sealed record ResolvedProjectMemory(ProjectMemoryScope Scope, string Label);

    private static object ToSessionDto(ChatSession session) => new
    {
        id = session.Id,
        session.Title,
        session.CreatedAt,
        session.UpdatedAt,
        chatMode = ChatModeName(session.ChatMode),
        workspacePath = session.CodingWorkspacePath,
        persistentExtensionActionId = session.PersistentExtensionActionId,
        sessionGroupId = session.SessionGroupId,
        session.ConversationRevision,
    };

    private static object ToRunQueueDto(AssistantRunScheduleSnapshot snapshot) => new
    {
        active = snapshot.Active is null ? null : ToScheduledRunDto(snapshot.Active),
        pending = snapshot.Pending.Select(ToScheduledRunDto),
        snapshot.QueueDepth,
        snapshot.IsIdle,
    };

    private static object ToScheduledRunDto(AssistantScheduledRun run) => new
    {
        run.TicketId,
        run.SessionId,
        run.RequestId,
        state = run.State.ToString().ToLowerInvariant(),
        run.Position,
        run.EnqueuedAt,
        run.StartedAt,
    };

    private static object ToMessageDto(ChatMessage message, IReadOnlyList<ChatArtifact>? messageArtifacts = null,
        ConversationToolStepWindow? toolWindow = null)
    {
        return new
        {
            id = message.Id,
            sessionId = message.SessionId,
            role = message.Role.ToString().ToLowerInvariant(),
            message.Content,
            status = message.Status.ToString().ToLowerInvariant(),
            message.CreatedAt,
            message.UpdatedAt,
            message.Error,
            message.ContextSummary,
            contentProfile = message.ContentProfile.ToString().ToLowerInvariant(),
            message.Revision,
            tool = message.ToolExecution,
            toolSteps = (message.ToolSteps ?? []).TakeLast(64).Select(DisplayToolStep),
            toolStepWindow = toolWindow ?? new ConversationToolStepWindow(message.ToolSteps?.Count ?? 0,
                message.ToolSteps?.Count > 64, message.ToolSteps?.Count > 64 ? message.ToolSteps.Count - 64 : null),
            artifacts = AssistantArtifactOriginalResolver.DisplayArtifacts(messageArtifacts ?? [], message.ToolSteps)
                .Select(artifact => ToArtifactDtoWithPosition(
                    artifact with { FileName = AssistantArtifactOriginalResolver.DisplayFileName(artifact, message.ToolSteps) },
                    message.ToolSteps?.FirstOrDefault(step => step.Id == artifact.StepId)?.ContentOffset)),
        };
    }

    /// <summary>"Denkprozess anzeigen" (applied at start and after every save): the main agent's reasoning text is displayed.</summary>
    internal static bool ReasoningVisible { get; set; }

    internal static void ApplySettings(AppSettings settings) => ReasoningVisible = settings.IsReasoningVisible;

    private static bool ShowsReasoningText(AssistantToolStep step) =>
        ReasoningVisible && step.Tool == "assistant.reasoning" && step.AgentId is null;

    private static AssistantToolStep DisplayToolStep(AssistantToolStep step) => step with
    {
        DisplayHeader = AssistantToolStepHeaders.Create(step),
        // Reasoning bodies stay out of the display unless "Denkprozess anzeigen" is on (main agent only): they can be
        // long (runs before 2026-10-22 stored them) and subagents keep theirs private.
        Detail = step.Tool is "assistant.narration" or "assistant.progress" or "assistant.steering" || ShowsReasoningText(step) ? step.Detail : null,
        InputJson = null, PreviewHtml = null,
        OutputJson = step.Tool is "assistant.continuation" or "subagent" or "subagent.completed"
            && step.OutputJson?.Length <= 32768 ? step.OutputJson : null,
        Explanation = step.Explanation is { Length: > 400 } explanation ? explanation[..400] : step.Explanation,
        DetailsDeferred = step.Tool is not ("assistant.narration" or "assistant.progress" or "assistant.steering") && !ShowsReasoningText(step),
    };

    private static object ToArtifactDto(ChatArtifact artifact) => ToArtifactDtoWithPosition(artifact, null);

    private static object ToArtifactDtoWithPosition(ChatArtifact artifact, int? offset) => new
    {
        id = artifact.Id,
        artifact.FileName,
        contentType = artifact.ContentType,
        artifact.Length,
        artifact.Provider,
        artifact.CreatedAt,
        artifact.Metadata,
        stepId = artifact.StepId,
        contentOffset = offset ?? (int.TryParse(artifact.Metadata?.GetValueOrDefault("sourceContentOffset"),
            System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var position) ? (int?)position : null),
    };

    private static object ToDocumentDto(StoredDocument document) => new
    {
        id = document.Id,
        document.FileName,
        document.ContentType,
        document.Length,
        document.PageCount,
        document.CreatedAt,
        preparationStatus = document.PreparationStatus.ToString().ToLowerInvariant(),
        preparationProgress = document.PreparationProgress,
        cacheHit = document.WasReused,
        preparationError = document.PreparationError,
    };

    private static object BuildDocumentGroupStatus(IReadOnlyList<StoredDocument> documents, int readyAttachments)
    {
        var ready = documents.Count(static item => item.PreparationStatus == DocumentPreparationStatus.Ready) + readyAttachments;
        var failed = documents.Count(static item => item.PreparationStatus == DocumentPreparationStatus.Failed);
        var processing = documents.Count - (ready - readyAttachments) - failed;
        return new
        {
            total = documents.Count + readyAttachments,
            ready,
            processing,
            failed,
            status = failed > 0 ? "failed" : processing > 0 ? "processing" : "ready",
        };
    }

    private static object ToAttachmentDto(AssistantAttachment attachment) => new
    {
        id = attachment.Id,
        attachment.FileName,
        contentType = attachment.ContentType,
        attachment.Length,
        attachment.CreatedAt,
    };

    private static HashSet<Guid>? GetSubmittedAttachmentIds(JsonElement payload)
    {
        if (!payload.TryGetProperty("attachmentIds", out var ids)) return null;
        if (ids.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Ungültige Auswahl für Dateianhänge.");
        var result = new HashSet<Guid>();
        foreach (var id in ids.EnumerateArray())
        {
            if (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var parsed))
                throw new ArgumentException("Ungültige Kennung für einen Dateianhang.");
            result.Add(parsed);
        }
        return result;
    }

    private static Guid GetRequiredGuid(JsonElement payload, string name)
    {
        return GetOptionalGuid(payload, name)
            ?? throw new InvalidOperationException($"'{name}' fehlt oder ist ungültig.");
    }

    private static Guid? GetOptionalGuid(JsonElement payload, string name)
    {
        if (!payload.TryGetProperty(name, out var property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String
               && Guid.TryParse(property.GetString(), out var result)
            ? result
            : null;
    }

    private static string GetRequiredString(JsonElement payload, string name, int maximumLength)
    {
        var value = GetOptionalString(payload, name, maximumLength);
        return string.IsNullOrWhiteSpace(value)
            ? throw new InvalidOperationException($"'{name}' darf nicht leer sein.")
            : value.Trim();
    }

    private static string? GetOptionalString(JsonElement payload, string name, int maximumLength)
    {
        if (!payload.TryGetProperty(name, out var property)
            || property.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"'{name}' muss Text sein.");
        }

        var value = property.GetString() ?? string.Empty;
        return value.Length <= maximumLength
            ? value
            : throw new InvalidOperationException($"'{name}' ist zu lang.");
    }

    private static long GetRequiredInt64(JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var property) && property.TryGetInt64(out var value)
            ? value
            : throw new InvalidOperationException($"'{name}' fehlt oder ist ungültig.");
    }

    private static bool GetRequiredBoolean(JsonElement payload, string name)
    {
        return payload.TryGetProperty(name, out var property)
            && property.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? property.GetBoolean()
                : throw new InvalidOperationException($"'{name}' fehlt oder ist ungültig.");
    }

    private static string GetRequiredJsonString(JsonElement payload, string name)
    {
        var json = GetRequiredString(payload, name, 1_000_000);
        using var _ = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64,
        });
        return json;
    }

    private static string[] GetStringArray(
        JsonElement payload,
        string name,
        int maximumItems,
        int maximumItemLength)
    {
        if (!payload.TryGetProperty(name, out var property) || property.ValueKind is JsonValueKind.Null)
        {
            return Array.Empty<string>();
        }

        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"'{name}' muss eine Liste sein.");
        }

        var values = property.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()?.Trim() : null)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (values.Length > maximumItems || values.Any(item => item.Length > maximumItemLength))
        {
            throw new InvalidOperationException($"'{name}' überschreitet das Größenlimit.");
        }

        return values;
    }
}
