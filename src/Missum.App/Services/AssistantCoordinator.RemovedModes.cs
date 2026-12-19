using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class AssistantCoordinator
{
    /// <summary>
    /// Works through what migration 70 left after removing „Claude Meetings“ and „Unternehmen“, once: the KV cache,
    /// change storage and evidence of the removed sessions, the old meetings folder in the data folder and the project
    /// memory of the companies' folders. Files in project folders stay untouched. The list is emptied only when every
    /// step ran, so an interrupted cleanup repeats at the next start.
    /// </summary>
    public async Task CleanupRemovedModesAsync(CancellationToken cancellationToken = default)
    {
        var items = await chats.ListRemovedModeCleanupAsync(cancellationToken).ConfigureAwait(false);
        if (items.Count == 0) return;
        var sessions = items.Where(static item => item.Kind == "session" && item.SessionId is not null)
            .Select(static item => new ChatSession(item.SessionId!.Value, string.Empty, DateTimeOffset.MinValue,
                DateTimeOffset.MinValue, ChatMode.Coding, CodingWorkspacePath: item.WorkspacePath))
            .ToArray();
        if (sessions.Length > 0)
            await CleanupDeletedCodingChangesAsync(sessions.Select(static session => session.Id), sessions).ConfigureAwait(false);
        if (items.Any(static item => item.Kind == "meetingsFolder"))
        {
            var meetings = Path.Combine(settings.DataDirectory, "Meetings");
            if (Directory.Exists(meetings) && !new DirectoryInfo(meetings).Attributes.HasFlag(FileAttributes.ReparsePoint))
                Directory.Delete(meetings, recursive: true);
        }
        if (projectMemory is not null)
            foreach (var folder in items.Where(static item => item.Kind == "projectMemory" && !string.IsNullOrWhiteSpace(item.WorkspacePath))
                         .Select(static item => item.WorkspacePath!).Distinct(StringComparer.OrdinalIgnoreCase))
                // Found by the stored path: the key of a folder depends on its repository, and the folder may be gone.
                foreach (var key in await projectMemory.ListProjectKeysUnderAsync(folder, cancellationToken).ConfigureAwait(false))
                {
                    foreach (var entry in await projectMemory.ListAsync(new Missum.Core.Memory.ProjectMemoryScope(key, null), null, cancellationToken).ConfigureAwait(false))
                        await projectMemory.DeleteAsync(entry.Id, entry.Version, cancellationToken).ConfigureAwait(false);
                    if (userMemory is not null) await userMemory.ForgetProjectAsync(key, cancellationToken).ConfigureAwait(false);
                }
        await chats.CompleteRemovedModeCleanupAsync(cancellationToken).ConfigureAwait(false);
    }
}
