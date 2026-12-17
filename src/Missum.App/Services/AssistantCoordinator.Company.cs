using System.Text.Json;
using Missum.Core.Chat;
using Missum.Core.Company;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// „Unternehmen“ steers the other modes. Its orchestrator run gives orders (company.delegate); each order runs in the
/// fixed session of its project like a prompt of the user, through the same run queue. A prompt in the company's chat
/// tab goes first: the running order is interrupted (it can be continued), waiting orders are dropped. Stopping the
/// company anywhere ends its continuous operation and every run of it; continuing one of its sessions switches it on.
/// </summary>
public sealed partial class AssistantCoordinator
{
    private Func<string, object, string?, Task>? _companyEmit;
    // The queued and running runs the company started itself (orders, continuations). Only these give way to the user.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _companyRuns = new();
    // Per company folder: the session of the mode whose run was sent last. It carries the orchestrator.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> _companyOrchestrators = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Remembers a run of the company until it ends. An order whose run was removed from the queue before it started
    /// is closed as cancelled, so it never stays „wartet“.
    /// </summary>
    internal void TrackCompanyRun(AssistantRunTicket<object?> ticket, Guid? taskId)
    {
        _companyRuns[ticket.TicketId] = 0;
        _ = ticket.Completion.ContinueWith(async completed =>
        {
            _companyRuns.TryRemove(ticket.TicketId, out _);
            if (!completed.IsCanceled || taskId is not { } task || companies is null) return;
            try { await companies.FinishTaskAsync(task, CompanyTaskStatus.Cancelled, "", CancellationToken.None).ConfigureAwait(false); }
            catch (Exception exception) when (exception is not OutOfMemoryException) { }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
    private int _companyWired;

    /// <summary>Connects the company service once: orders go into the run queue, new fixed sessions refresh the sidebar.</summary>
    private void WireCompanies(Func<string, object, string?, Task> emit)
    {
        _companyEmit = emit;
        if (companies is null || Interlocked.Exchange(ref _companyWired, 1) == 1) return;
        companies.Delegator = DelegateCompanyTaskAsync;
        companies.SessionsChanged += () => _ = EmitCompanySessionsChangedAsync();
    }

    private async Task EmitCompanySessionsChangedAsync()
    {
        if (_companyEmit is not { } emit) return;
        try
        {
            await TryEmitAsync(emit, "session.grouped", await BuildSessionSidebarSnapshotAsync(false, CancellationToken.None).ConfigureAwait(false), null)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    /// <summary>An order of the company: queued in the project's fixed session like a prompt of the user, or resumed there.</summary>
    private async Task<object> DelegateCompanyTaskAsync(CompanyDelegation delegation, CancellationToken cancellationToken)
    {
        var emit = _companyEmit ?? throw new InvalidOperationException("Aufträge an Projekte sind gerade nicht möglich.");
        if (_runScheduler is null) throw new InvalidOperationException("Die Warteschlange für AI-Läufe ist nicht verfügbar.");
        var requestId = Guid.NewGuid().ToString("N");
        if (delegation.Resume && missumAi is not null
            && await FindResumableMessageAsync(delegation.Task.SessionId, cancellationToken).ConfigureAwait(false) is { } messageId)
        {
            EnqueueCompanyResume(delegation.Task.Id, delegation.Task.SessionId, messageId, emit, requestId);
            return new { fortgesetzt = true, wartendeLaeufe = _runScheduler.Snapshot.Pending.Count };
        }
        var prompt = delegation.Task.Prompt == "(Fortsetzen)" ? ResumeOrderPrompt : delegation.Task.Prompt;
        await SendChatAsync(new WebBridgeEnvelope(1, "chat.send", requestId, JsonSerializer.SerializeToElement(new
        {
            sessionId = delegation.Task.SessionId, prompt, companyTaskId = delegation.Task.Id,
        })), emit, CancellationToken.None).ConfigureAwait(false);
        return new { fortgesetzt = false, wartendeLaeufe = _runScheduler.Snapshot.Pending.Count };
    }

    private const string ResumeOrderPrompt = "Setze den unterbrochenen Auftrag fort und bringe ihn zu Ende.";

    /// <summary>
    /// The answer of the run that carried out an order: the assistant message (the newest one, or
    /// <paramref name="messageId"/>) whose prompt was the order's. Null when that run belongs to something else, for
    /// example to a prompt the user sent in the project's session afterwards.
    /// </summary>
    internal async Task<ChatMessage?> FindRunOfTaskAsync(CompanyTask task, Guid? messageId)
    {
        var messages = await chats.ListMessagesAsync(task.SessionId, CancellationToken.None).ConfigureAwait(false);
        var index = messages.Count - 1;
        while (index >= 0 && (messages[index].Role != ChatRole.Assistant || messageId is { } wanted && messages[index].Id != wanted)) index--;
        if (index < 1) return null;
        var answer = messages[index];
        while (--index >= 0 && messages[index].Role != ChatRole.User) { }
        if (index < 0) return null;
        var asked = messages[index].Content.Trim();
        var order = task.Prompt.Trim();
        return asked.Equals(order, StringComparison.Ordinal) || asked.EndsWith(order, StringComparison.Ordinal)
            || order == "(Fortsetzen)" && asked.Equals(ResumeOrderPrompt, StringComparison.Ordinal) ? answer : null;
    }

    /// <summary>
    /// The run „Unternehmen fortsetzen“ goes on with: a run of the company's sessions (its chat, the fixed sessions of its
    /// projects) that stopped before its end. A prompt of the user goes first (the newest one); otherwise only the run
    /// the company carried out last counts, so an old dropped order is never taken up again.
    /// </summary>
    internal async Task<ChatMessage?> FindCompanyRunToResumeAsync(CompanyProfile company, CancellationToken cancellationToken)
    {
        if (companies is null) return null;
        var sessions = (await companies.ListOrchestratorSessionsAsync(company.WorkspacePath, cancellationToken).ConfigureAwait(false))
            .Select(static session => (session.Id, Fixed: false))
            .Concat((await companies.ListFixedSessionsAsync(company, cancellationToken).ConfigureAwait(false)).Select(static id => (Id: id, Fixed: true)));
        ChatMessage? newest = null, ownPrompt = null;
        foreach (var (id, isFixed) in sessions)
        {
            var messages = await chats.ListMessagesAsync(id, cancellationToken).ConfigureAwait(false);
            var index = messages.Count - 1;
            while (index >= 0 && messages[index].Role != ChatRole.Assistant) index--;
            if (index < 0) continue;
            var last = messages[index];
            if (newest is null || last.UpdatedAt > newest.UpdatedAt) newest = last;
            if (last.Status is not (MessageStatus.Interrupted or MessageStatus.Cancelled or MessageStatus.Failed)) continue;
            bool users;
            if (isFixed)
                users = await companies.FindInterruptedTaskAsync(company, id, cancellationToken).ConfigureAwait(false) is not { } order
                    || await FindRunOfTaskAsync(order, last.Id).ConfigureAwait(false) is null;
            else
            {
                while (--index >= 0 && messages[index].Role != ChatRole.User) { }
                users = index >= 0 && messages[index].Content.Trim() is not (CompanyService.ContinuePrompt or CompanyService.StartPrompt);
            }
            if (users && (ownPrompt is null || last.UpdatedAt > ownPrompt.UpdatedAt)) ownPrompt = last;
        }
        return ownPrompt ?? (newest is { Status: MessageStatus.Interrupted or MessageStatus.Cancelled or MessageStatus.Failed } ? newest : null);
    }

    /// <summary>The company's folder has no session of the mode any more: its continuous operation ends with it.</summary>
    private async Task StopCompanyWithoutSessionAsync(string? folder)
    {
        if (companies is null || string.IsNullOrWhiteSpace(folder)) return;
        try
        {
            if (await companies.FindAsync(folder).ConfigureAwait(false) is not { } company
                || (await companies.ListOrchestratorSessionsAsync(company.WorkspacePath).ConfigureAwait(false)).Count > 0) return;
            await StopCompanyAsync(company).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    /// <summary>The session that carries the company's orchestrator: the one that ran last, otherwise the most recently used.</summary>
    private async Task<ChatSession?> FindCompanyOrchestratorAsync(CompanyProfile company)
    {
        if (companies is null) return null;
        if (_companyOrchestrators.TryGetValue(company.WorkspacePath, out var last)
            && await chats.GetSessionAsync(last).ConfigureAwait(false) is { ChatMode: ChatMode.Company, CodingWorkspacePath: { Length: > 0 } folder } session
            && string.Equals(CompanyService.Normalize(folder), company.WorkspacePath, StringComparison.OrdinalIgnoreCase)) return session;
        return await companies.FindOrchestratorSessionAsync(company).ConfigureAwait(false);
    }

    /// <summary>The newest assistant message of a session that stopped before its end and can be resumed.</summary>
    private async Task<Guid?> FindResumableMessageAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var last = (await chats.ListMessagesAsync(sessionId, cancellationToken).ConfigureAwait(false))
            .LastOrDefault(static message => message.Role == ChatRole.Assistant);
        return last is { Status: MessageStatus.Interrupted or MessageStatus.Cancelled or MessageStatus.Failed } ? last.Id : null;
    }

    private void EnqueueCompanyResume(Guid taskId, Guid sessionId, Guid messageId, Func<string, object, string?, Task> emit, string requestId)
    {
        var runScope = AssistantClientExecutionScope.Capture(settings.Current);
        var ticket = _runScheduler!.Enqueue<object?>(sessionId, requestId, async scheduledCancellationToken =>
        {
            using var executionScope = runScope();
            await WaitForDetachedRunAsync(scheduledCancellationToken).ConfigureAwait(false);
            if (companies is not null) await companies.MarkTaskRunningAsync(taskId, requestId, CancellationToken.None).ConfigureAwait(false);
            MessageStatus? status = null;
            try
            {
                status = (await missumAi!.ResumeMessageAsync(sessionId, messageId,
                    update => EmitMissumAiUpdateAsync(update, emit, requestId), scheduledCancellationToken).ConfigureAwait(false)).Status;
            }
            catch (MissumAiStreamDetachedException) { }
            finally { await FinishCompanyTaskAsync(taskId, sessionId, status).ConfigureAwait(false); }
            return null;
        }, CancellationToken.None);
        TrackCompanyRun(ticket, taskId);
        var observer = ObserveScheduledRunAsync(ticket, emit, requestId);
        _scheduledRunObservers[ticket.TicketId] = observer;
        if (observer.IsCompleted) _scheduledRunObservers.TryRemove(ticket.TicketId, out _);
    }

    /// <summary>An order's run ended: its status and shortened final answer go to the company.</summary>
    private async Task FinishCompanyTaskAsync(Guid taskId, Guid sessionId, MessageStatus? outcome)
    {
        if (companies is null) return;
        try
        {
            var answer = "";
            if (outcome == MessageStatus.Completed)
                answer = (await chats.ListMessagesAsync(sessionId, CancellationToken.None).ConfigureAwait(false))
                    .LastOrDefault(static message => message.Role == ChatRole.Assistant)?.Content ?? "";
            await companies.FinishTaskAsync(taskId, outcome switch
            {
                MessageStatus.Completed => CompanyTaskStatus.Completed,
                MessageStatus.Failed => CompanyTaskStatus.Failed,
                _ => CompanyTaskStatus.Interrupted,
            }, answer, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    /// <summary>
    /// A prompt in the company's chat tab goes first: the running order is interrupted and stays resumable, waiting
    /// orders are dropped, so the orchestrator runs at once.
    /// </summary>
    private async Task PreemptCompanyTasksAsync(CompanyProfile company)
    {
        if (companies is null || _runScheduler is null) return;
        var fixedSessions = (await companies.ListFixedSessionsAsync(company).ConfigureAwait(false)).ToHashSet();
        if (fixedSessions.Count == 0) return;
        await companies.EndOpenTasksAsync(company, CompanyTaskStatus.Interrupted, CompanyTaskStatus.Discarded).ConfigureAwait(false);
        var snapshot = _runScheduler.Snapshot;
        // Only the company's own orders give way; a prompt the user sent in a project keeps its place.
        foreach (var pending in snapshot.Pending.Where(item => fixedSessions.Contains(item.SessionId) && _companyRuns.ContainsKey(item.TicketId)))
            _runScheduler.TryCancel(pending.TicketId);
        if (snapshot.Active is { } active && fixedSessions.Contains(active.SessionId) && _companyRuns.ContainsKey(active.TicketId))
            await CancelCurrentAsync(active.SessionId).ConfigureAwait(false);
    }

    /// <summary>
    /// A prompt of the user waits in a project's fixed session: the company's run in another session (the orchestrator
    /// or an order) is interrupted and stays resumable. Waiting orders keep their place behind the prompt.
    /// </summary>
    private async Task YieldCompanyRunAsync(CompanyProfile company, Guid promptedSession)
    {
        // A run the user started (a prompt in another project or in the company's chat) is never interrupted.
        if (companies is null || _runScheduler?.Snapshot.Active is not { } active || active.SessionId == promptedSession
            || !_companyRuns.ContainsKey(active.TicketId)) return;
        try
        {
            if ((await companies.FindScopeAsync(active.SessionId).ConfigureAwait(false))?.Company.Id != company.Id) return;
            await CancelCurrentAsync(active.SessionId).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException) { }
    }

    /// <summary>„Unternehmen anhalten“ / „Lauf stoppen“: continuous operation off, every run of the company ends.</summary>
    /// <summary>
    /// „Projekt löschen“ in the mode „Unternehmen“: the company of the folder is forgotten. Its runs stop, its
    /// record (overview, goals, projects, orders, process) and every session it worked in are deleted, and what was
    /// remembered for its folders is forgotten. The files stay; the folder added again is a new company without history.
    /// </summary>
    /// <summary>
    /// Saves name and general goal from the settings tab and hands a change at once to the run that works for the
    /// company right now: the company's own run, or the project run it gave an order to. The company's process log
    /// records the change, so it is seen in the Datenbank tab, and the receiving chat shows it as a steering prompt.
    /// </summary>
    private async Task ApplyCompanySettingsAsync(string workspace, string name, string goal,
        List<(ChatMode Mode, string Path, bool Approved)> projects, Func<string, object, string?, Task> emit,
        string requestId, CancellationToken cancellationToken)
    {
        if (companies is null) throw new InvalidOperationException("Der Modus Unternehmen ist nicht verfügbar.");
        var before = await companies.FindAsync(workspace, cancellationToken).ConfigureAwait(false);
        var saved = await companies.UpdateSettingsAsync(workspace, name, goal, cancellationToken).ConfigureAwait(false);
        // Project ticks are applied together with name and goal: only „Speichern“ changes what the company may use.
        var projectChanges = new List<string>();
        if (projects.Count > 0)
        {
            var known = await companies.ListProjectChoicesAsync(saved.WorkspacePath, cancellationToken).ConfigureAwait(false);
            var real = projects.Where(change => known.Any(choice => choice.Mode == change.Mode && !choice.IsOwned && choice.IsApproved != change.Approved
                && string.Equals(CompanyService.Normalize(choice.WorkspacePath), CompanyService.Normalize(change.Path), StringComparison.OrdinalIgnoreCase))).ToArray();
            if (real.Length > 0)
            {
                await companies.SaveProjectChoicesAsync(saved.WorkspacePath, real, cancellationToken).ConfigureAwait(false);
                foreach (var change in real)
                {
                    var choice = known.First(item => item.Mode == change.Mode
                        && string.Equals(CompanyService.Normalize(item.WorkspacePath), CompanyService.Normalize(change.Path), StringComparison.OrdinalIgnoreCase));
                    projectChanges.Add($"{(change.Approved ? "freigegeben" : "nicht mehr freigegeben")}: {CompanyService.ModeName(change.Mode)} „{choice.Name}“ ({choice.WorkspacePath})");
                }
            }
        }
        var changed = before is null || !string.Equals(before.Name, saved.Name, StringComparison.Ordinal) || !string.Equals(before.Goal, saved.Goal, StringComparison.Ordinal)
            || projectChanges.Count > 0;
        Guid? deliveredSession = null;
        string? deliveredTo = null;
        string? deliveryError = null;
        if (changed && missumAi is { IsRunning: true, ActiveSessionId: { } active }
            && await companies.FindScopeAsync(active, cancellationToken).ConfigureAwait(false) is { } scope && scope.Company.Id == saved.Id)
        {
            try
            {
                await missumAi.SteerAsync(active, CompanyService.SettingsChangedPrompt(saved, scope.Project, projectChanges), Guid.NewGuid().ToString("N"), null, cancellationToken)
                    .ConfigureAwait(false);
                deliveredSession = active;
                deliveredTo = scope.Project?.Name;
            }
            catch (InvalidOperationException exception) { deliveryError = exception.Message; }
        }
        if (changed) await companies.LogSettingsChangeAsync(before, saved, projectChanges, deliveredSession is null ? null : deliveredTo ?? saved.Name, cancellationToken).ConfigureAwait(false);
        await emit("company.settingsApplied", new
        {
            workspace = saved.WorkspacePath, changed, delivered = deliveredSession is not null, sessionId = deliveredSession,
            project = deliveredTo, error = deliveryError,
        }, requestId).ConfigureAwait(false);
    }

    /// <summary>The project ticks sent with „Speichern“: [{ mode, path, approved }].</summary>
    private static List<(ChatMode Mode, string Path, bool Approved)> CompanyProjectChanges(JsonElement payload)
    {
        var result = new List<(ChatMode Mode, string Path, bool Approved)>();
        if (!payload.TryGetProperty("projects", out var projects) || projects.ValueKind != JsonValueKind.Array) return result;
        foreach (var item in projects.EnumerateArray().Take(500))
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("mode", out var mode) || !Enum.TryParse<ChatMode>(mode.GetString(), out var parsed)
                || !item.TryGetProperty("path", out var path) || path.GetString() is not { Length: > 0 and <= 1024 } folder
                || !item.TryGetProperty("approved", out var approved) || approved.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) continue;
            result.Add((parsed, folder, approved.GetBoolean()));
        }
        return result;
    }

    private async Task ResetCompanyAsync(string workspace, Func<string, object, string?, Task> emit, string requestId, CancellationToken cancellationToken)
    {
        if (companies is null) return;
        var root = CompanyService.Normalize(workspace);
        // Without a stored company (a reset that was interrupted) what is remembered for the folder is still forgotten.
        if (await companies.FindAsync(root, cancellationToken).ConfigureAwait(false) is { } company)
        {
            await StopCompanyAsync(company).ConfigureAwait(false);
            var orchestrators = await companies.ListOrchestratorSessionsAsync(company.WorkspacePath, cancellationToken).ConfigureAwait(false);
            if (await companies.ResetAsync(company.WorkspacePath, cancellationToken).ConfigureAwait(false) is { } reset)
            {
                _companyOrchestrators.TryRemove(company.WorkspacePath, out _);
                foreach (var sessionId in orchestrators.Select(static session => session.Id).Concat(reset.FixedSessions).Distinct())
                    if (await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not null)
                        await DeleteSessionAsync(sessionId, emit, requestId, cancellationToken).ConfigureAwait(false);
            }
            await recentActivity.RecordAsync($"Unternehmen „{company.Name}“ zurückgesetzt", CancellationToken.None).ConfigureAwait(false);
        }
        // Everything remembered for the company's folder and the folders inside it, found by the stored path: the key
        // of a folder depends on its repository, and the folder may be gone by now. A project the owner brought in
        // from elsewhere lies outside and keeps what the owner's own sessions know.
        if (projectMemory is not null)
            foreach (var key in await projectMemory.ListProjectKeysUnderAsync(root, cancellationToken).ConfigureAwait(false))
            {
                foreach (var entry in await projectMemory.ListAsync(new Missum.Core.Memory.ProjectMemoryScope(key, null), null, cancellationToken).ConfigureAwait(false))
                    await projectMemory.DeleteAsync(entry.Id, entry.Version, cancellationToken).ConfigureAwait(false);
                if (userMemory is not null) await userMemory.ForgetProjectAsync(key, cancellationToken).ConfigureAwait(false);
            }
        await emit("session.grouped", await BuildSessionSidebarSnapshotAsync(false, cancellationToken).ConfigureAwait(false), requestId).ConfigureAwait(false);
    }

    private async Task StopCompanyAsync(CompanyProfile company)
    {
        if (companies is null) return;
        await companies.SetRunningAsync(company.WorkspacePath, false, CancellationToken.None).ConfigureAwait(false);
        await companies.EndOpenTasksAsync(company, CompanyTaskStatus.Interrupted, CompanyTaskStatus.Cancelled).ConfigureAwait(false);
        if (_runScheduler is null) return;
        var sessions = (await companies.ListFixedSessionsAsync(company).ConfigureAwait(false)).ToHashSet();
        foreach (var session in await chats.ListSessionsAsync(ChatMode.Company, null, CancellationToken.None).ConfigureAwait(false))
            if (session.CodingWorkspacePath is { Length: > 0 } folder
                && string.Equals(CompanyService.Normalize(folder), company.WorkspacePath, StringComparison.OrdinalIgnoreCase))
                sessions.Add(session.Id);
        var snapshot = _runScheduler.Snapshot;
        foreach (var pending in snapshot.Pending.Where(item => sessions.Contains(item.SessionId)))
            _runScheduler.TryCancel(pending.TicketId);
        if (snapshot.Active is { } active && sessions.Contains(active.SessionId))
            await CancelCurrentAsync(active.SessionId).ConfigureAwait(false);
        else if (missumAi?.ActiveSessionId is { } detached && sessions.Contains(detached))
            await CancelCurrentAsync(detached).ConfigureAwait(false);
    }

    /// <summary>
    /// After a company session continued (or ran) one of its runs: the orchestrator takes over again, unless the company
    /// was stopped meanwhile.
    /// </summary>
    private async Task ContinueCompanyAfterProjectRunAsync(CompanyProfile company, MessageStatus? outcome, TimeSpan duration,
        string requestId, Func<string, object, string?, Task> emit)
    {
        if (companies is null || await FindCompanyOrchestratorAsync(company).ConfigureAwait(false) is not { } orchestrator) return;
        await ContinueCompanyAsync(orchestrator, outcome == MessageStatus.Completed ? MessageStatus.Completed : null, duration, requestId, emit)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// App start: every company in continuous operation goes on where it was. An order that ran when the app closed is
    /// resumed, one that waited is queued again, then the orchestrator follows.
    /// </summary>
    private async Task ContinueRunningCompaniesCoreAsync(Func<string, object, string?, Task> emit, string requestId)
    {
        if (companies is null || _runScheduler is null) return;
        WireCompanies(emit);
        foreach (var company in await companies.ListAsync().ConfigureAwait(false))
        {
            if (!company.IsRunning || !Directory.Exists(company.WorkspacePath)) continue;
            if (await companies.FindOrchestratorSessionAsync(company).ConfigureAwait(false) is not { } orchestrator)
            {
                // Its session was deleted: nothing can go on, and a new session must not claim it is running.
                await StopCompanyAsync(company).ConfigureAwait(false);
                continue;
            }
            foreach (var task in (await companies.ListOpenTasksAsync(company).ConfigureAwait(false)).OrderBy(static task => task.CreatedAt))
            {
                if (task.Status == CompanyTaskStatus.Running && missumAi is not null
                    && await FindResumableMessageAsync(task.SessionId, CancellationToken.None).ConfigureAwait(false) is { } messageId)
                {
                    EnqueueCompanyResume(task.Id, task.SessionId, messageId, emit, Guid.NewGuid().ToString("N"));
                    continue;
                }
                if (await chats.GetSessionAsync(task.SessionId).ConfigureAwait(false) is null)
                {
                    await companies.FinishTaskAsync(task.Id, CompanyTaskStatus.Cancelled, "", CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                // Its run was picked up again when the app started and went to its end: the order is done, not sent again.
                if (task.Status == CompanyTaskStatus.Running && await FindRunOfTaskAsync(task, null).ConfigureAwait(false) is { Status: MessageStatus.Completed } done)
                {
                    await companies.FinishTaskAsync(task.Id, CompanyTaskStatus.Completed, done.Content, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }
                await SendChatAsync(new WebBridgeEnvelope(1, "chat.send", Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(new
                {
                    sessionId = task.SessionId, prompt = task.Prompt == "(Fortsetzen)" ? ResumeOrderPrompt : task.Prompt,
                    companyTaskId = task.Id,
                })), emit, CancellationToken.None).ConfigureAwait(false);
            }
            await ContinueCompanyAsync(orchestrator, null, TimeSpan.Zero, requestId, emit).ConfigureAwait(false);
        }
    }
}
