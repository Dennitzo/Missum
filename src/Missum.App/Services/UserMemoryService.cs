using Missum.Core.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;

namespace Missum.App.Services;

/// <summary>
/// Application side of the long term user memory: it decides which memories are in effect for a
/// session, renders the compact profile that every new request carries, and applies the changes
/// a user asks for in chat. Storage and rendering stay model independent; only recognition of new
/// statements needs an AI.
/// </summary>
public sealed class UserMemoryService(IUserMemoryStore memories, IChatRepository chats)
{
    public const string DisabledEnvironmentVariable = "MISSUM_USER_MEMORY_DISABLED";
    public const int ProfileTokenBudget = UserProfileFormatter.DefaultTokenBudget;
    /// <summary>A suggestion nobody kept leaves the memory page after this time instead of waiting forever.</summary>
    public static readonly TimeSpan SuggestionLifetime = TimeSpan.FromDays(30);

    // Profile each chat started with. A running chat keeps it, so its native prompt prefix and KV cache
    // key stay valid, also after a restart (stored per chat); a memory change made in that chat replaces it.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, UserProfileMemory> _sessionProfiles = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _changedInSession = new();

    /// <summary>Escape hatch for operators and acceptance runs, read per request.</summary>
    public static bool EnvironmentDisabled
        => Environment.GetEnvironmentVariable(DisabledEnvironmentVariable)?.Trim().ToLowerInvariant()
            is "1" or "true" or "yes" or "on";

    /// <summary>The memory is always on; only the operator variable turns it off (nothing is recognised, stored or loaded).</summary>
    public static bool Disabled => EnvironmentDisabled;

    /// <summary>The user changed the memory in this chat; its next request takes the current profile.</summary>
    public void MarkChangedInSession(Guid sessionId) => _changedInSession[sessionId] = 0;

    /// <summary>
    /// Start-up care: a statement that sounds like a permission is never active (it returns to the
    /// suggestions), and suggestions nobody kept expire. Returns the number of changed entries.
    /// </summary>
    public async Task<int> MaintainAsync(CancellationToken cancellationToken)
    {
        var changed = 0;
        // Every scope: a project rule from a chat that no longer exists still has to be found.
        var active = await memories.ListAsync(new UserMemoryQuery(Status: UserMemoryStatus.Active, Limit: 2_000, AllProjects: true),
            cancellationToken).ConfigureAwait(false);
        var projectKeys = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var entry in active.Where(static entry => UserMemoryPermissionGuard.SoundsLikePermission(entry.Content)))
        {
            try
            {
                await memories.SetStatusAsync(entry.Id, entry.Revision, UserMemoryStatus.Suggested, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                projectKeys.Add(entry.ProjectKey);
                changed++;
            }
            catch (ProjectMemoryVersionConflictException)
            {
                // Changed meanwhile; the next start looks again.
            }
        }

        var expiredBefore = DateTimeOffset.UtcNow - SuggestionLifetime;
        var suggestions = await memories.ListAsync(new UserMemoryQuery(Status: UserMemoryStatus.Suggested, Limit: 2_000, AllProjects: true),
            cancellationToken).ConfigureAwait(false);
        foreach (var entry in suggestions.Where(entry => entry.UpdatedAt < expiredBefore))
        {
            try
            {
                await memories.ForgetAsync(entry.Id, entry.Revision, cancellationToken).ConfigureAwait(false);
                changed++;
            }
            catch (ProjectMemoryVersionConflictException)
            {
                // Changed meanwhile; the next start looks again.
            }
        }

        foreach (var projectKey in projectKeys) await RefreshAfterChangeAsync(projectKey, cancellationToken).ConfigureAwait(false);
        return changed;
    }

    /// <summary>Knowledge room of ChatGPT: one room across all projects, never part of a project.</summary>
    public static readonly ProjectMemoryScope ChatGptRoom = ProjectMemoryScope.Parse("room:chatgpt");

    /// <summary>
    /// Where the knowledge of a chat lives: ChatGPT in its cross-project room, every other mode in
    /// the project of the chat. Null when a project chat has no project.
    /// </summary>
    public async Task<(ProjectMemoryScope Scope, string Label)?> KnowledgeScopeAsync(ChatSession session, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.ChatMode == ChatMode.General) return (ChatGptRoom, "ChatGPT");
        if (session.ChatMode == ChatMode.ModelHub) return null;
        var resolved = await ResolveScopeAsync(session, cancellationToken).ConfigureAwait(false);
        return resolved.ProjectKey is { Length: > 0 } key
            ? (ProjectMemoryScope.Parse(key, resolved.ProjectId), resolved.Label ?? "Projekt")
            : null;
    }

    public async Task<UserMemoryScopeContext> ResolveScopeAsync(
        ChatSession session,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var groupId = session.SessionGroupId?.ToString("D");
        string? groupWorkspace = null;
        string? groupLabel = null;
        if (session.SessionGroupId is { } id)
        {
            var groups = await chats.ListSessionGroupsAsync(session.ChatMode, cancellationToken).ConfigureAwait(false);
            var group = groups.FirstOrDefault(candidate => candidate.Id == id);
            if (group is not null)
            {
                groupWorkspace = group.WorkspacePath;
                groupLabel = group.Name;
            }
        }

        return UserMemoryScopeResolver.Resolve(session.CodingWorkspacePath, groupWorkspace, groupId, groupLabel);
    }

    /// <summary>
    /// The profile of one chat. It is frozen at the chat's first request and kept for later turns,
    /// unless the user changed the memory in this chat or the chat moved to another project.
    /// </summary>
    public async Task<UserProfileMemory> ProfileForSessionAsync(
        ChatSession session,
        CancellationToken cancellationToken)
    {
        if (Disabled) return UserProfileMemory.Empty(string.Empty);
        var scope = await ResolveScopeAsync(session, cancellationToken).ConfigureAwait(false);
        var scopeKey = scope.ProjectKey ?? string.Empty;
        var changed = _changedInSession.TryRemove(session.Id, out _);
        if (!changed)
        {
            if (_sessionProfiles.TryGetValue(session.Id, out var frozen) && frozen.ScopeKey == scopeKey) return frozen;
            // After a restart of Missum the chat keeps the profile its KV cache was built with.
            if (await memories.GetSessionProfileAsync(session.Id.ToString("D"), cancellationToken).ConfigureAwait(false) is { } stored
                && stored.ScopeKey == scopeKey)
            {
                _sessionProfiles[session.Id] = stored;
                return stored;
            }
        }
        var current = await ProfileForProjectAsync(scope.ProjectKey, cancellationToken).ConfigureAwait(false);
        _sessionProfiles[session.Id] = current;
        await memories.SaveSessionProfileAsync(session.Id.ToString("D"), current, cancellationToken).ConfigureAwait(false);
        return current;
    }

    public Task<UserProfileMemory> ProfileForSessionAsync(
        Guid sessionId,
        CancellationToken cancellationToken) => ProfileBySessionCoreAsync(sessionId, cancellationToken);

    /// <summary>
    /// Resolves and persists the effective profile for one project view. An unchanged set of
    /// memories returns the stored revision untouched, so the prompt prefix keeps its cache.
    /// </summary>
    public async Task<UserProfileMemory> ProfileForProjectAsync(
        string? projectKey,
        CancellationToken cancellationToken)
    {
        var scopeKey = projectKey ?? string.Empty;
        if (Disabled) return UserProfileMemory.Empty(scopeKey);

        while (true)
        {
            var stored = await memories.GetProfileAsync(scopeKey, cancellationToken).ConfigureAwait(false);
            var entries = await memories.ListAsync(
                new UserMemoryQuery(Status: UserMemoryStatus.Active, ProjectKey: projectKey, Limit: 400, PreferRecent: true),
                cancellationToken).ConfigureAwait(false);
            var built = UserProfileFormatter.Build(entries, projectKey, ProfileTokenBudget);
            if (stored.Fingerprint == built.Fingerprint) return stored;

            var next = new UserProfileMemory(
                scopeKey,
                built.Text,
                stored.Revision + 1,
                built.Fingerprint,
                built.EstimatedTokens,
                DateTimeOffset.UtcNow,
                built.Included.Select(entry => entry.Id).ToArray());
            if (await memories.SaveProfileAsync(next, cancellationToken).ConfigureAwait(false)) return next;
        }
    }

    public async Task<UserMemorySaveResult> RememberAsync(
        UserMemoryDraft draft,
        CancellationToken cancellationToken)
    {
        var result = await memories.SaveAsync(draft, cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(draft.ProjectKey, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public async Task<UserMemoryEntry> ReviseAsync(
        Guid supersededId,
        long expectedRevision,
        UserMemoryDraft replacement,
        CancellationToken cancellationToken)
    {
        var updated = await memories.ReviseAsync(supersededId, expectedRevision, replacement, cancellationToken)
            .ConfigureAwait(false);
        await RefreshAfterChangeAsync(updated.ProjectKey, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<UserMemoryEntry> ConfirmAsync(
        Guid id,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        var entry = await memories.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Vorgabe wurde nicht gefunden.");
        var updated = await memories.SetStatusAsync(id, expectedRevision, UserMemoryStatus.Active,
            DateTimeOffset.UtcNow, cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(entry.ProjectKey, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<UserMemoryEntry> MakeProjectScopedAsync(
        Guid id,
        long expectedRevision,
        UserMemoryScopeContext project,
        CancellationToken cancellationToken)
    {
        var entry = await memories.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Vorgabe wurde nicht gefunden.");
        var updated = await memories.SetScopeAsync(id, expectedRevision, UserMemoryScopeKind.Project,
            project.ProjectKey, project.ProjectId, cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(entry.ProjectKey, cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(project.ProjectKey, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<UserMemoryEntry> MakeGlobalAsync(
        Guid id,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        var entry = await memories.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Vorgabe wurde nicht gefunden.");
        var updated = await memories.SetScopeAsync(id, expectedRevision, UserMemoryScopeKind.Global,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(entry.ProjectKey, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<UserMemoryEntry> ForgetAsync(
        Guid id,
        long expectedRevision,
        CancellationToken cancellationToken)
    {
        var entry = await memories.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Vorgabe wurde nicht gefunden.");
        var updated = await memories.ForgetAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        await RefreshAfterChangeAsync(entry.ProjectKey, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    /// <summary>A project's folder moved: what the user asked for there is read from its new key from now on.</summary>
    public async Task ProjectMovedAsync(IEnumerable<string> projectKeys, CancellationToken cancellationToken)
    {
        foreach (var key in projectKeys) await RefreshAfterChangeAsync(key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets everything remembered for one project (rules, corrections, facts); what holds everywhere stays.</summary>
    public async Task<int> ForgetProjectAsync(string projectKey, CancellationToken cancellationToken)
    {
        var entries = await memories.ListAsync(
            new UserMemoryQuery(ProjectKey: projectKey, IncludeGlobal: false, Limit: 10000), cancellationToken).ConfigureAwait(false);
        var forgotten = 0;
        foreach (var entry in entries.Where(entry => entry.Scope == UserMemoryScopeKind.Project
                     && string.Equals(entry.ProjectKey, projectKey, StringComparison.Ordinal)))
        {
            await memories.ForgetAsync(entry.Id, entry.Revision, cancellationToken).ConfigureAwait(false);
            forgotten++;
        }
        if (forgotten > 0) await RefreshAfterChangeAsync(projectKey, cancellationToken).ConfigureAwait(false);
        return forgotten;
    }

    /// <summary>What the user asked for, as stored: content, scope, source and revision.</summary>
    public async Task<IReadOnlyList<UserMemoryEntry>> ListVisibleAsync(
        ChatSession session,
        CancellationToken cancellationToken)
    {
        var scope = await ResolveScopeAsync(session, cancellationToken).ConfigureAwait(false);
        return await memories.ListAsync(
            new UserMemoryQuery(ProjectKey: scope.ProjectKey, IncludeGlobal: true, Limit: 100),
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<UserMemoryEntry>> SearchAsync(
        string query,
        int limit = 8,
        CancellationToken cancellationToken = default)
        => memories.SearchAsync(query, Math.Clamp(limit, 1, 32), cancellationToken);

    public Task<UserProfileMemory> StoredProfileAsync(string? projectKey, CancellationToken cancellationToken)
        => memories.GetProfileAsync(projectKey ?? string.Empty, cancellationToken);

    /// <summary>
    /// A profile change has to be visible in the next request of any other chat as well, so the
    /// affected project view and the global view are both rebuilt here.
    /// </summary>
    private async Task RefreshAfterChangeAsync(string? projectKey, CancellationToken cancellationToken)
    {
        await ProfileForProjectAsync(projectKey, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(projectKey))
        {
            await ProfileForProjectAsync(null, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<UserProfileMemory> ProfileBySessionCoreAsync(
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die AI-Sitzung wurde nicht gefunden.");
        return await ProfileForSessionAsync(session, cancellationToken).ConfigureAwait(false);
    }
}
