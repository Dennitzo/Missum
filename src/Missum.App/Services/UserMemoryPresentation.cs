using Missum.Core.Contracts;
using Missum.Core.Memory;

namespace Missum.App.Services;

/// <summary>One project's own memories on the memory page.</summary>
public sealed record UserMemoryProjectSection(UserMemoryScopeContext Scope, IReadOnlyList<UserMemoryEntry> Entries);

/// <summary>A suggested memory and, for a project rule, the project it belongs to.</summary>
public sealed record UserMemorySuggestion(UserMemoryEntry Entry, string? ProjectLabel);

/// <summary>The knowledge of one project or of the ChatGPT room: pitfalls, rejected approaches, decisions, results.</summary>
public sealed record ProjectKnowledgeSection(UserMemoryScopeContext Scope, IReadOnlyList<ProjectMemoryEntry> Entries);

/// <summary>
/// What the memory page shows, limited to what Missum recorded itself from chats: the global
/// entries every mode receives, each project's own rules, the suggestions that are not active yet
/// and the knowledge agent runs left in each project.
/// </summary>
public sealed record UserMemoryOverview(
    IReadOnlyList<UserMemoryEntry> Global,
    IReadOnlyList<UserMemoryProjectSection> Projects,
    IReadOnlyList<UserMemorySuggestion> Suggestions)
{
    public IReadOnlyList<ProjectKnowledgeSection> Knowledge { get; init; } = [];
}

/// <summary>Loads the memory page. Projects come from Missum's own session assignment, so they match what a chat of that project uses.</summary>
public static class UserMemoryPresentation
{
    /// <summary>Origin of entries the former settings editor wrote by hand; the page shows only Missum's own.</summary>
    public const string HandWrittenOrigin = "settings";

    public static bool IsRecordedByMissum(UserMemoryEntry entry) =>
        !string.Equals(entry?.Origin, HandWrittenOrigin, StringComparison.Ordinal);

    public static async Task<UserMemoryOverview> LoadAsync(IUserMemoryStore store, IChatRepository chats, CancellationToken cancellationToken,
        IProjectMemoryStore? projectMemory = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(chats);
        var global = (await store.ListAsync(new UserMemoryQuery(Status: UserMemoryStatus.Active, IncludeGlobal: true, Limit: 400), cancellationToken)
                .ConfigureAwait(false))
            .Where(static e => e.Scope == UserMemoryScopeKind.Global && e.IsEffective && IsRecordedByMissum(e))
            .OrderByDescending(static e => e.UpdatedAt)
            .ToList();
        var suggestions = (await store.ListAsync(new UserMemoryQuery(Status: UserMemoryStatus.Suggested, IncludeGlobal: true, Limit: 200), cancellationToken)
                .ConfigureAwait(false))
            .Where(IsRecordedByMissum)
            .Select(static entry => new UserMemorySuggestion(entry, null))
            .ToList();

        var groups = (await chats.ListSessionGroupsAsync(cancellationToken).ConfigureAwait(false)).ToDictionary(static group => group.Id);
        var scopes = new Dictionary<string, UserMemoryScopeContext>(StringComparer.Ordinal);
        void Add(UserMemoryScopeContext scope)
        {
            if (scope.ProjectKey is { } key && (!scopes.TryGetValue(key, out var known) || known.Label is null)) scopes[key] = scope;
        }
        foreach (var session in await chats.ListSessionsAsync(search: null, cancellationToken).ConfigureAwait(false))
        {
            var group = session.SessionGroupId is { } id && groups.TryGetValue(id, out var found) ? found : null;
            Add(UserMemoryScopeResolver.Resolve(session.CodingWorkspacePath, group?.WorkspacePath, group?.Id.ToString("D"), group?.Name));
        }
        foreach (var group in groups.Values)
            Add(UserMemoryScopeResolver.Resolve(null, group.WorkspacePath, group.Id.ToString("D"), group.Name));
        // A project whose chats were deleted keeps its entries; list it so they can still be seen and forgotten.
        foreach (var entry in await store.ListAsync(new UserMemoryQuery(IncludeGlobal: false, Limit: 2_000, AllProjects: true), cancellationToken)
                     .ConfigureAwait(false))
        {
            if (entry.ProjectKey is { Length: > 0 } key && !scopes.ContainsKey(key))
                scopes[key] = new UserMemoryScopeContext(key, entry.ProjectId, OrphanLabel(key));
        }

        var projects = new List<UserMemoryProjectSection>();
        var knowledge = new List<ProjectKnowledgeSection>();
        foreach (var scope in scopes.Values)
        {
            if (projectMemory is not null)
            {
                var approaches = (await projectMemory.ListAsync(ProjectMemoryScope.Parse(scope.ProjectKey!, scope.ProjectId),
                        cancellationToken: cancellationToken).ConfigureAwait(false))
                    .ToList();
                if (approaches.Count > 0) knowledge.Add(new ProjectKnowledgeSection(scope, approaches));
            }

            var entries = (await store.ListAsync(new UserMemoryQuery(ProjectKey: scope.ProjectKey, IncludeGlobal: false, Limit: 400), cancellationToken)
                .ConfigureAwait(false)).Where(IsRecordedByMissum).ToList();
            suggestions.AddRange(entries.Where(static e => e.Status == UserMemoryStatus.Suggested).Select(e => new UserMemorySuggestion(e, scope.Label)));
            var active = entries.Where(static e => e.IsEffective).OrderByDescending(static e => e.UpdatedAt).ToList();
            if (active.Count > 0) projects.Add(new UserMemoryProjectSection(scope, active));
        }
        if (projectMemory is not null)
        {
            var room = await projectMemory.ListAsync(UserMemoryService.ChatGptRoom, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (room.Count > 0)
                knowledge.Add(new ProjectKnowledgeSection(new UserMemoryScopeContext(UserMemoryService.ChatGptRoom.ProjectKey, null, "ChatGPT"), room));
        }
        return new UserMemoryOverview(global,
            projects.OrderBy(static p => p.Scope.Label ?? p.Scope.ProjectKey, StringComparer.CurrentCultureIgnoreCase).ToList(),
            suggestions.OrderByDescending(static s => s.Entry.UpdatedAt).ToList())
        {
            Knowledge = knowledge.OrderBy(static k => k.Scope.ProjectKey == UserMemoryService.ChatGptRoom.ProjectKey ? 0 : 1)
                .ThenBy(static k => k.Scope.Label ?? k.Scope.ProjectKey, StringComparer.CurrentCultureIgnoreCase).ToList(),
        };
    }

    /// <summary>"workspace:git:C:/…/Kaspa-AppStore/.git" → "Kaspa-AppStore (ohne Chat)".</summary>
    internal static string OrphanLabel(string projectKey)
    {
        var name = projectKey;
        foreach (var prefix in new[] { "workspace:", "project:", "git:" })
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) name = name[prefix.Length..];
        name = name.Split('|')[0].Replace('\\', '/').TrimEnd('/');
        if (name.EndsWith("/.git", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
        var separator = name.LastIndexOf('/');
        if (separator >= 0) name = name[(separator + 1)..];
        return (name.Length == 0 ? projectKey : name) + " (ohne Chat)";
    }
}
