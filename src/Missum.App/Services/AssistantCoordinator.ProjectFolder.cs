using Missum.Core.Coding;
using Missum.Core.Models;

namespace Missum.App.Services;

public sealed partial class AssistantCoordinator
{
    /// <summary>
    /// The project folder of a session was moved or renamed outside Missum: the user names where it is now, and
    /// everything that belonged to the old place follows — the sessions with their history, the project in the
    /// sidebar, what is remembered for it, a company and its projects. Git is made usable in the new place.
    /// Nothing in the folder itself is moved, copied or deleted.
    /// </summary>
    private async Task MoveProjectFolderAsync(Guid sessionId, string workspacePath, Func<string, object, string?, Task> emit, string requestId, CancellationToken cancellationToken)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Die Sitzung wurde nicht gefunden.");
        if (string.IsNullOrWhiteSpace(session.CodingWorkspacePath)) throw new InvalidOperationException("Diese Sitzung hat keinen Projektordner.");
        var from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.CodingWorkspacePath));
        var to = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspacePath.Trim()));
        if (!Directory.Exists(to)) throw new DirectoryNotFoundException("Der neue Projektordner existiert nicht.");
        // Only a folder that is gone is replaced: with both in place the user would have two projects, not a moved one.
        if (Directory.Exists(from)) throw new InvalidOperationException("Der bisherige Projektordner ist noch vorhanden.");

        var sessions = await chats.MoveWorkspaceAsync(from, to, cancellationToken).ConfigureAwait(false);
        if (_companyOrchestrators.TryRemove(from, out var orchestrator)) _companyOrchestrators[to] = orchestrator;
        if (projectMemory is not null)
        {
            var keys = await projectMemory.MoveProjectKeysAsync(from, to, cancellationToken).ConfigureAwait(false);
            if (userMemory is not null) await userMemory.ProjectMovedAsync(keys, cancellationToken).ConfigureAwait(false);
        }
        companies?.FolderMoved(to);
        // Coding works on a repository and creates one when it is missing; the other modes only use one that is there.
        var git = await CodingWorkspaceGit.RepairMovedAsync(to, initialize: session.ChatMode == ChatMode.Coding, cancellationToken).ConfigureAwait(false);
        await recentActivity.RecordAsync($"Projektordner „{Path.GetFileName(to)}“ neu zugeordnet", CancellationToken.None).ConfigureAwait(false);

        if ((await EnsureActiveSessionAsync(cancellationToken).ConfigureAwait(false)).Id == sessionId)
            await emit("session.changed", await BuildSnapshotAsync(cancellationToken).ConfigureAwait(false), requestId).ConfigureAwait(false);
        await emit("session.grouped", await BuildSessionSidebarSnapshotAsync(false, cancellationToken).ConfigureAwait(false), requestId).ConfigureAwait(false);
        await emit("session.workspaceMoved", new
        {
            sessionId = sessionId.ToString("D"),
            workspacePath = to,
            message = (sessions == 1 ? "Der Projektordner wurde neu zugeordnet. " : $"Der Projektordner wurde für {sessions} Sitzungen neu zugeordnet. ") + git,
        }, requestId).ConfigureAwait(false);
    }
}
