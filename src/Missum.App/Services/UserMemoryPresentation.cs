using Missum.Core.Contracts;
using Missum.Core.Memory;

namespace Missum.App.Services;

/// <summary>One project's own memories on the memory page.</summary>
public sealed record UserMemoryProjectSection(UserMemoryScopeContext Scope, IReadOnlyList<UserMemoryEntry> Entries);

/// <summary>A suggested memory and, for a project rule, the project it belongs to.</summary>
public sealed record UserMemorySuggestion(UserMemoryEntry Entry, string? ProjectLabel);

/// <summary>
/// What the read-only memory page shows, limited to what Missum recorded itself from chats:
/// the global entries every mode receives, each project's own rules and the suggestions that are
/// not active yet.
/// </summary>
public sealed record UserMemoryOverview(
    IReadOnlyList<UserMemoryEntry> Global,
    IReadOnlyList<UserMemoryProjectSection> Projects,
    IReadOnlyList<UserMemorySuggestion> Suggestions);

/// <summary>Loads the memory page. Projects come from Missum's own session assignment, so they match what a chat of that project uses.</summary>
public static class UserMemoryPresentation
{
    /// <summary>Origin of entries the former settings editor wrote by hand; the page shows only Missum's own.</summary>
    public const string HandWrittenOrigin = "settings";

    public static bool IsRecordedByMissum(UserMemoryEntry entry) =>
        !string.Equals(entry?.Origin, HandWrittenOrigin, StringComparison.Ordinal);

    public static async Task<UserMemoryOverview> LoadAsync(IUserMemoryStore store, IChatRepository chats, CancellationToken cancellationToken)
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

        var projects = new List<UserMemoryProjectSection>();
        foreach (var scope in scopes.Values)
        {
            var entries = (await store.ListAsync(new UserMemoryQuery(ProjectKey: scope.ProjectKey, IncludeGlobal: false, Limit: 400), cancellationToken)
                .ConfigureAwait(false)).Where(IsRecordedByMissum).ToList();
            suggestions.AddRange(entries.Where(static e => e.Status == UserMemoryStatus.Suggested).Select(e => new UserMemorySuggestion(e, scope.Label)));
            var active = entries.Where(static e => e.IsEffective).OrderByDescending(static e => e.UpdatedAt).ToList();
            if (active.Count > 0) projects.Add(new UserMemoryProjectSection(scope, active));
        }
        return new UserMemoryOverview(global,
            projects.OrderBy(static p => p.Scope.Label ?? p.Scope.ProjectKey, StringComparer.CurrentCultureIgnoreCase).ToList(),
            suggestions.OrderByDescending(static s => s.Entry.UpdatedAt).ToList());
    }
}
