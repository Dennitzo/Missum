using Missum.Core.Contracts;
using Missum.Core.Memory;

namespace Missum.App.Services;

/// <summary>
/// Everything that applies to one project (or to the ChatGPT room), as one memory: the rules the owner set for it,
/// the knowledge the AI keeps there (pitfalls, rejected approaches, decisions, verified results) and the project's
/// suggestions that are not active yet. Chats and runs of the project receive the rules and the knowledge.
/// </summary>
public sealed record ProjectMemorySection(
    UserMemoryScopeContext Scope,
    IReadOnlyList<UserMemoryEntry> Rules,
    IReadOnlyList<ProjectMemoryEntry> Knowledge,
    IReadOnlyList<UserMemoryEntry> Suggestions)
{
    public int Count => Rules.Count + Knowledge.Count + Suggestions.Count;
}

/// <summary>A suggested memory and, for a project rule, the project it belongs to.</summary>
public sealed record UserMemorySuggestion(UserMemoryEntry Entry, string? ProjectLabel);

/// <summary>
/// What the memory page shows, limited to what Missum recorded itself: the global entries every mode receives,
/// one memory per project (rules, knowledge, suggestions together) and all suggestions that are not active yet.
/// </summary>
public sealed record UserMemoryOverview(
    IReadOnlyList<UserMemoryEntry> Global,
    IReadOnlyList<ProjectMemorySection> Projects,
    IReadOnlyList<UserMemorySuggestion> Suggestions);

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
        // A project whose chats were deleted keeps its entries under its own name: it is the same project, not a
        // separate one, and its memory joins the project of that name below.
        var withoutChats = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in await store.ListAsync(new UserMemoryQuery(IncludeGlobal: false, Limit: 2_000, AllProjects: true), cancellationToken)
                     .ConfigureAwait(false))
        {
            if (entry.ProjectKey is { Length: > 0 } key && !scopes.ContainsKey(key))
            {
                scopes[key] = new UserMemoryScopeContext(key, entry.ProjectId, ProjectNameFromKey(key));
                withoutChats.Add(key);
            }
        }

        // One memory per project: the owner's rules and the AI's knowledge share the project key, so they are one section.
        var projects = new List<ProjectMemorySection>();
        foreach (var scope in scopes.Values)
        {
            var knowledge = projectMemory is null ? new List<ProjectMemoryEntry>() : (await projectMemory.ListAsync(ProjectMemoryScope.Parse(scope.ProjectKey!, scope.ProjectId),
                    cancellationToken: cancellationToken).ConfigureAwait(false)).ToList();
            var entries = (await store.ListAsync(new UserMemoryQuery(ProjectKey: scope.ProjectKey, IncludeGlobal: false, Limit: 400), cancellationToken)
                .ConfigureAwait(false)).Where(IsRecordedByMissum).ToList();
            var open = entries.Where(static e => e.Status == UserMemoryStatus.Suggested).OrderByDescending(static e => e.UpdatedAt).ToList();
            suggestions.AddRange(open.Select(e => new UserMemorySuggestion(e, scope.Label)));
            var rules = entries.Where(static e => e.IsEffective).OrderByDescending(static e => e.UpdatedAt).ToList();
            var section = new ProjectMemorySection(scope, rules, knowledge, open);
            if (section.Count > 0) projects.Add(section);
        }
        if (projectMemory is not null)
        {
            var room = await projectMemory.ListAsync(UserMemoryService.ChatGptRoom, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (room.Count > 0)
                projects.Add(new ProjectMemorySection(new UserMemoryScopeContext(UserMemoryService.ChatGptRoom.ProjectKey, null, "ChatGPT"), [], room.ToList(), []));
            // What every project and mode recalls: corrected reasoning errors and refuted assumptions.
            var lessons = await projectMemory.ListAsync(ProjectMemoryLessons.Room, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (lessons.Count > 0)
                projects.Add(new ProjectMemorySection(new UserMemoryScopeContext(ProjectMemoryLessons.Room.ProjectKey, null, ProjectMemoryLessons.RoomLabel), [], lessons.ToList(), []));
        }
        // One memory per project name: entries recorded under another key of the same project (e.g. before its chats
        // were deleted or the folder moved) join it. The section of a project with chats keeps its scope and label.
        var merged = projects
            .GroupBy(static p => p.Scope.Label ?? p.Scope.ProjectKey ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .Select(group =>
            {
                var sections = group.ToList();
                if (sections.Count == 1) return sections[0];
                var primary = sections.OrderBy(p => withoutChats.Contains(p.Scope.ProjectKey ?? string.Empty) ? 1 : 0).First();
                return new ProjectMemorySection(primary.Scope,
                    sections.SelectMany(static p => p.Rules).OrderByDescending(static e => e.UpdatedAt).ToList(),
                    sections.SelectMany(static p => p.Knowledge).ToList(),
                    sections.SelectMany(static p => p.Suggestions).OrderByDescending(static e => e.UpdatedAt).ToList());
            });
        return new UserMemoryOverview(global,
            merged.OrderBy(static p => p.Scope.ProjectKey == ProjectMemoryLessons.Room.ProjectKey ? 0 : p.Scope.ProjectKey == UserMemoryService.ChatGptRoom.ProjectKey ? 1 : 2)
                .ThenBy(static p => p.Scope.Label ?? p.Scope.ProjectKey, StringComparer.CurrentCultureIgnoreCase).ToList(),
            suggestions.OrderByDescending(static s => s.Entry.UpdatedAt).ToList());
    }

    /// <summary>
    /// The project's name from its key: "workspace:git:C:/…/Kaspa-AppStore/.git" → "Kaspa-AppStore". Keys are stored
    /// upper case on Windows; an existing folder gives the name its real spelling.
    /// </summary>
    internal static string ProjectNameFromKey(string projectKey)
    {
        var path = projectKey;
        foreach (var prefix in new[] { "workspace:", "project:", "git:" })
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) path = path[prefix.Length..];
        path = path.Split('|')[0].Replace('\\', '/').TrimEnd('/');
        if (path.EndsWith("/.git", StringComparison.OrdinalIgnoreCase)) path = path[..^5];
        var separator = path.LastIndexOf('/');
        var name = separator >= 0 ? path[(separator + 1)..] : path;
        if (name.Length == 0) return projectKey;
        try
        {
            var parent = separator > 0 ? path[..separator] : null;
            if (parent is not null && Directory.Exists(parent)
                && Directory.EnumerateDirectories(parent, name).FirstOrDefault() is { } actual)
                return Path.GetFileName(actual);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
        return name;
    }
}
