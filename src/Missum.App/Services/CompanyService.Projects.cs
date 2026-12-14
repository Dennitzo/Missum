using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Core.Security;

namespace Missum.App.Services;

/// <summary>A project as the settings list it: one of the user's (tick to release it) or one of the company's own.</summary>
public sealed record CompanyProjectChoice(ChatMode Mode, string WorkspacePath, string Name, bool IsApproved, bool IsOwned, Guid? ProjectId, Guid? SessionId);

/// <summary>The company a session belongs to: its orchestrator session (no project) or the fixed session of a project.</summary>
public sealed record CompanyScope(CompanyProfile Company, CompanyProject? Project, Guid SessionId)
{
    public bool IsOrchestrator => Project is null;
    public string Folder => Project?.WorkspacePath ?? Company.WorkspacePath;
}

/// <summary>An order for the run queue: the fixed session runs the task's prompt like a prompt of the user, or resumes.</summary>
public sealed record CompanyDelegation(CompanyProfile Company, CompanyProject Project, CompanyTask Task, bool Resume);

public sealed partial class CompanyService
{
    /// <summary>The modes a company steers, in the order of its folders and sidebar groups.</summary>
    public static readonly ChatMode[] ProjectModes = [ChatMode.General, ChatMode.Coding, ChatMode.ClaudeScience];

    private const string ProjectGitIgnore = """
        # Erzeugt oder lokal, gehört nicht in die Versionierung.
        .publication-renderer/
        node_modules/
        .venv/
        venv/
        __pycache__/
        .pytest_cache/
        .cache/
        bin/
        obj/
        dist/
        .next/
        *.log

        """;

    private readonly SemaphoreSlim _projectGate = new(1, 1);
    private readonly ConcurrentDictionary<Guid, Guid> _fixedSessions = new();
    private volatile bool _fixedSessionsLoaded;

    /// <summary>Set by the coordinator: puts an order into the run queue and answers what the model is told.</summary>
    public Func<CompanyDelegation, CancellationToken, Task<object>>? Delegator { get; set; }

    /// <summary>Raised when the company created, renamed or recreated sessions (the sidebar shows them).</summary>
    public event Action? SessionsChanged;

    /// <summary>What a reset company leaves to clean up: the sessions of its projects and the folders with its knowledge.</summary>
    public sealed record CompanyReset(CompanyProfile Company, IReadOnlyList<Guid> FixedSessions, IReadOnlyList<string> KnowledgeFolders);

    private static HarnessGuard Guard => HarnessGuard.Default;

    private IChatRepository Chats => chats ?? throw new InvalidOperationException("Die Sitzungsverwaltung ist für Unternehmensprojekte nicht verfügbar.");

    /// <summary>The folder and group name of a mode: ChatGPT, Codex, Claude Science.</summary>
    public static string ModeName(ChatMode mode) => mode switch
    {
        ChatMode.General => "ChatGPT",
        ChatMode.Coding => "Codex",
        ChatMode.ClaudeScience => "Claude Science",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), "Unternehmensprojekte gibt es nur in ChatGPT, Codex und Claude Science."),
    };

    public static ChatMode? ParseMode(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "chatgpt" or "general" => ChatMode.General,
        "codex" or "coding" => ChatMode.Coding,
        "claude science" or "claudescience" or "claude-science" or "science" => ChatMode.ClaudeScience,
        _ => null,
    };

    /// <summary>The fixed title of a project's session; it changes only with the company's name.</summary>
    public static string SessionTitle(string company, string project) => $"{company} - {project}";

    /// <summary>Every company (each project folder of the mode „Unternehmen“ has one).</summary>
    public Task<IReadOnlyList<CompanyProfile>> ListAsync(CancellationToken cancellationToken = default) => repository.ListAsync(cancellationToken);

    // ---- Which sessions belong to a company ----

    /// <summary>Whether the session is the fixed session of a company project (its title never follows prompts).</summary>
    public async Task<bool> IsFixedSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        await LoadFixedSessionsAsync(cancellationToken).ConfigureAwait(false);
        return _fixedSessions.ContainsKey(sessionId);
    }

    /// <summary>
    /// The rule in front of every prompt of a project's fixed session. Commands there run in the normal environment
    /// of the mode; this rule and the path check of the tools keep them inside the project and away from Missum.
    /// </summary>
    public const string ProjectSessionRule =
        "[UNTERNEHMENSPROJEKT]\n"
        + "Diese Sitzung gehört zu einem Unternehmen. Du arbeitest in der normalen Umgebung dieses Modus: Programme, "
        + "Python, PowerShell und Git stehen wie gewohnt zur Verfügung.\n"
        + "- Arbeite nur im Projektordner dieser Sitzung. Lies, ändere und lösche außerhalb davon nichts.\n"
        + "- Missum ist gesperrt: seine Programm-, Daten- und Quellordner, seine Prozesse, Dienste, Einstellungen, "
        + "Datenbanken und andere Sitzungen. Suche sie nicht, lies sie nicht, ändere sie nicht und starte, beende "
        + "oder steuere sie nicht, auch nicht über Befehle, Skripte oder Umwege. Meldet ein Werkzeug „Pfad nicht "
        + "verfügbar“, ist das diese Sperre: nimm einen anderen Weg innerhalb des Projekts.\n"
        + "- Installiere Programme und Pakete nur im Projekt (zum Beispiel in einer .venv) und ändere keine "
        + "Systemeinstellungen.\n"
        + "- Nur lokal: Veröffentliche nichts, lege keine Konten an, verschicke nichts und gib kein Geld aus.";

    /// <summary>
    /// The company a session belongs to: a session of the mode „Unternehmen“ (the orchestrator), or the fixed session
    /// of a project. Null for every other session, the user's own Missum sessions included.
    /// </summary>
    public async Task<CompanyScope?> FindScopeAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (chats is null || await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false) is not { } session) return null;
        if (session.ChatMode == ChatMode.Company)
            return session.CodingWorkspacePath is { Length: > 0 } folder && await FindAsync(folder, cancellationToken).ConfigureAwait(false) is { } owner
                ? new CompanyScope(owner, null, sessionId) : null;
        await LoadFixedSessionsAsync(cancellationToken).ConfigureAwait(false);
        if (!_fixedSessions.TryGetValue(sessionId, out var projectId)) return null;
        var project = (await repository.ListProjectsAsync(null, cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => item.Id == projectId);
        if (project is null || await repository.GetAsync(project.CompanyId, cancellationToken).ConfigureAwait(false) is not { } company) return null;
        return new CompanyScope(company, project, sessionId);
    }

    /// <summary>The newest session of the mode „Unternehmen“ in the company's folder: it carries the orchestrator.</summary>
    public async Task<ChatSession?> FindOrchestratorSessionAsync(CompanyProfile company, CancellationToken cancellationToken = default) =>
        chats is null ? null : (await chats.ListSessionsAsync(ChatMode.Company, null, cancellationToken).ConfigureAwait(false))
            .Where(session => session.CodingWorkspacePath is { Length: > 0 } folder && PathEquals(folder, company.WorkspacePath))
            .OrderByDescending(static session => session.UpdatedAt).FirstOrDefault();

    /// <summary>Every session of the mode „Unternehmen“ in the company's folder, the most recently used first.</summary>
    public async Task<IReadOnlyList<ChatSession>> ListOrchestratorSessionsAsync(string workspace, CancellationToken cancellationToken = default) =>
        chats is null ? [] : (await chats.ListSessionsAsync(ChatMode.Company, null, cancellationToken).ConfigureAwait(false))
            .Where(session => session.CodingWorkspacePath is { Length: > 0 } folder && PathEquals(folder, workspace))
            .OrderByDescending(static session => session.UpdatedAt).ToArray();

    /// <summary>The fixed sessions of a company (orchestrator excluded).</summary>
    public async Task<IReadOnlyList<Guid>> ListFixedSessionsAsync(CompanyProfile company, CancellationToken cancellationToken = default) =>
        (await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false))
            .Where(static project => project.SessionId is not null).Select(static project => project.SessionId!.Value).ToArray();

    private async Task LoadFixedSessionsAsync(CancellationToken cancellationToken)
    {
        if (_fixedSessionsLoaded) return;
        foreach (var project in await repository.ListProjectsAsync(null, cancellationToken).ConfigureAwait(false))
            if (project.SessionId is { } session) _fixedSessions[session] = project.Id;
        _fixedSessionsLoaded = true;
    }

    private async Task<CompanyProject> SaveProjectAsync(CompanyProject project, CancellationToken cancellationToken)
    {
        var saved = await repository.SaveProjectAsync(project, cancellationToken).ConfigureAwait(false);
        foreach (var stale in _fixedSessions.Where(entry => entry.Value == saved.Id && entry.Key != saved.SessionId).Select(static entry => entry.Key).ToArray())
            _fixedSessions.TryRemove(stale, out _);
        if (saved.SessionId is { } session) _fixedSessions[session] = saved.Id;
        return saved;
    }

    // ---- Projects: the user's releases and the company's own ----

    /// <summary>
    /// The projects of the three modes the settings offer: the company's own (always released) and every project of
    /// the user with a folder. Projects inside or around a blocked folder (Missum) are not listed at all.
    /// </summary>
    public async Task<IReadOnlyList<CompanyProjectChoice>> ListProjectChoicesAsync(string workspace, CancellationToken cancellationToken = default)
    {
        // The setup dialog lists before the company exists; listing never creates it.
        var root = Normalize(workspace);
        var company = await FindAsync(root, cancellationToken).ConfigureAwait(false);
        var stored = company is null ? [] : await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false);
        var result = new List<CompanyProjectChoice>();
        foreach (var mode in ProjectModes)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var own in stored.Where(project => project.Mode == mode && project.IsOwned).OrderBy(static project => project.Name, StringComparer.CurrentCultureIgnoreCase))
                if (seen.Add(own.WorkspacePath)) result.Add(Choice(own));
            var groups = chats is null ? [] : await chats.ListSessionGroupsAsync(mode, cancellationToken).ConfigureAwait(false);
            var candidates = groups.Where(static group => group.WorkspacePath is { Length: > 0 })
                .Select(group => (Path: Normalize(group.WorkspacePath!), group.Name))
                .Concat(stored.Where(project => project.Mode == mode && !project.IsOwned && project.IsApproved).Select(static project => (Path: project.WorkspacePath, project.Name)));
            // The same check as releasing: a project in Missum or holding a copy of it is not offered at all. The
            // guard caches its scans, so the settings list stays quick after the first look.
            var listed = await Task.Run(() => candidates.Where(candidate => !seen.Contains(candidate.Path) && !PathEquals(candidate.Path, root)).ToArray()
                .AsParallel().AsOrdered().WithDegreeOfParallelism(4).WithCancellation(cancellationToken)
                .Where(candidate => Directory.Exists(candidate.Path) && Guard.IsUsableFolder(candidate.Path))
                .ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var (path, name) in listed.OrderBy(static candidate => candidate.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                if (!seen.Add(path)) continue;
                var record = stored.FirstOrDefault(project => project.Mode == mode && PathEquals(project.WorkspacePath, path));
                result.Add(record is not null ? Choice(record) : new CompanyProjectChoice(mode, path, name, false, false, null, null));
            }
        }
        return result;
    }

    private static CompanyProjectChoice Choice(CompanyProject project) =>
        new(project.Mode, project.WorkspacePath, project.Name, project.IsApproved || project.IsOwned, project.IsOwned, project.Id, project.SessionId);

    /// <summary>The released and own projects of the company in <paramref name="workspace"/> (none when it has no company yet).</summary>
    public async Task<IReadOnlyList<CompanyProject>> ListProjectsForAsync(string workspace, CancellationToken cancellationToken = default) =>
        await FindAsync(workspace, cancellationToken).ConfigureAwait(false) is { } company
            ? await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false) : [];

    /// <summary>The fixed session of a project of the company in <paramref name="workspace"/>, created again when it was deleted.</summary>
    public async Task<Guid> EnsureProjectSessionForAsync(string workspace, Guid projectId, CancellationToken cancellationToken = default)
    {
        var company = await FindAsync(workspace, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Das Unternehmen wurde nicht gefunden.");
        var project = (await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false)).FirstOrDefault(item => item.Id == projectId)
            ?? throw new InvalidOperationException("Das Projekt ist für das Unternehmen nicht mehr freigegeben.");
        if (!await Task.Run(() => Guard.IsUsableFolder(project.WorkspacePath), cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
        return (await EnsureProjectSessionAsync(company, project, cancellationToken).ConfigureAwait(false)).SessionId;
    }

    /// <summary>The company's released projects (its own included), per mode in the order of <see cref="ProjectModes"/>.</summary>
    public async Task<IReadOnlyList<CompanyProject>> ListProjectsAsync(CompanyProfile company, CancellationToken cancellationToken = default) =>
        (await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false))
            .Where(static project => project.IsApproved || project.IsOwned)
            .OrderBy(static project => Array.IndexOf(ProjectModes, project.Mode)).ThenBy(static project => project.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();

    /// <summary>
    /// Saves which of the user's projects the company may use. A released project gets its fixed session at once; one
    /// no longer released keeps its record and session but the company cannot order anything there any more.
    /// </summary>
    public async Task SaveProjectChoicesAsync(string workspace, IReadOnlyCollection<(ChatMode Mode, string Path, bool Approved)> choices,
        CancellationToken cancellationToken = default)
    {
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        var stored = await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false);
        var groups = new List<ChatSessionGroup>();
        if (chats is not null)
            foreach (var mode in ProjectModes) groups.AddRange(await chats.ListSessionGroupsAsync(mode, cancellationToken).ConfigureAwait(false));
        var now = DateTimeOffset.UtcNow;
        foreach (var (mode, rawPath, approved) in choices)
        {
            if (!ProjectModes.Contains(mode) || string.IsNullOrWhiteSpace(rawPath)) continue;
            var path = Normalize(rawPath);
            var record = stored.FirstOrDefault(project => project.Mode == mode && PathEquals(project.WorkspacePath, path));
            if (record is { IsOwned: true }) continue;
            if (approved)
            {
                if (!await Task.Run(() => Guard.IsUsableFolder(path), cancellationToken).ConfigureAwait(false) || PathEquals(path, company.WorkspacePath))
                    throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
                var name = groups.FirstOrDefault(group => group.ChatMode == mode && group.WorkspacePath is { } folder && PathEquals(folder, path))?.Name
                    ?? Path.GetFileName(path);
                record = record is null
                    ? new CompanyProject(Guid.NewGuid(), company.Id, mode, path, CleanLine(name, 80), true, false, null, "", now, now)
                    : record with { IsApproved = true };
                record = await SaveProjectAsync(record, cancellationToken).ConfigureAwait(false);
                await EnsureProjectSessionAsync(company, record, cancellationToken).ConfigureAwait(false);
            }
            else if (record is { IsApproved: true })
                await SaveProjectAsync(record with { IsApproved = false }, cancellationToken).ConfigureAwait(false);
        }
        Changed?.Invoke(company.WorkspacePath);
    }

    /// <summary>
    /// The fixed session of a released project: reused while it exists, exactly one new one when the user deleted it.
    /// It is a normal session of the project's group; its title stays „Unternehmensname - Projektname“.
    /// </summary>
    public async Task<(CompanyProject Project, Guid SessionId)> EnsureProjectSessionAsync(CompanyProfile company, CompanyProject project,
        CancellationToken cancellationToken = default)
    {
        await _projectGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var title = SessionTitle(company.Name, project.Name);
            if (project.SessionId is { } existingId && await Chats.GetSessionAsync(existingId, cancellationToken).ConfigureAwait(false) is { } existing
                && existing.ChatMode == project.Mode)
            {
                if (!string.Equals(existing.Title, title, StringComparison.Ordinal))
                {
                    await Chats.RenameSessionAsync(existingId, title, cancellationToken).ConfigureAwait(false);
                    SessionsChanged?.Invoke();
                }
                if (existing.CodingWorkspacePath is not { } folder || !PathEquals(folder, project.WorkspacePath))
                    await Chats.SetCodingWorkspacePathAsync(existingId, project.WorkspacePath, activateCoding: false, cancellationToken).ConfigureAwait(false);
                return (project, existingId);
            }
            if (!Directory.Exists(project.WorkspacePath)) throw new DirectoryNotFoundException($"Der Projektordner von „{project.Name}“ existiert nicht mehr.");
            // The same path as a project the user creates: Claude Science gets its publication scaffold.
            await SciencePublicationScaffold.EnsureAsync(project.Mode, project.WorkspacePath, cancellationToken).ConfigureAwait(false);
            var session = await Chats.CreateSessionAsync(title, project.Mode, cancellationToken).ConfigureAwait(false);
            await Chats.SetCodingWorkspacePathAsync(session.Id, project.WorkspacePath, activateCoding: false, cancellationToken).ConfigureAwait(false);
            var saved = await SaveProjectAsync(project with { SessionId = session.Id }, cancellationToken).ConfigureAwait(false);
            SessionsChanged?.Invoke();
            return (saved, session.Id);
        }
        finally { _projectGate.Release(); }
    }

    /// <summary>The company was renamed: the titles of its fixed sessions follow.</summary>
    private async Task RenameProjectSessionsAsync(CompanyProfile company, CancellationToken cancellationToken)
    {
        if (chats is null) return;
        var renamed = false;
        foreach (var project in await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false))
            if (project.SessionId is { } id && await chats.GetSessionAsync(id, cancellationToken).ConfigureAwait(false) is { } session
                && !string.Equals(session.Title, SessionTitle(company.Name, project.Name), StringComparison.Ordinal))
            {
                await chats.RenameSessionAsync(id, SessionTitle(company.Name, project.Name), cancellationToken).ConfigureAwait(false);
                renamed = true;
            }
        if (renamed) SessionsChanged?.Invoke();
    }

    /// <summary>
    /// The company's folder layout: ChatGPT/, Codex/ and Claude Science/, each with a README.md so Git keeps it even
    /// while it is empty. Restored before every company run; the folder becomes a repository first, so a project never
    /// gets a nested, empty repository of its own. Earlier content (a website/ folder, for example) stays where it is.
    /// Returns the files it wrote, relative with forward slashes.
    /// </summary>
    public static async Task<IReadOnlyList<string>> EnsureStructureAsync(CompanyProfile company, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(company.WorkspacePath)) return [];
        var created = new List<string>();
        foreach (var mode in ProjectModes)
        {
            var folder = Path.Combine(company.WorkspacePath, ModeName(mode));
            Directory.CreateDirectory(folder);
            var readme = Path.Combine(folder, "README.md");
            if (File.Exists(readme)) continue;
            await File.WriteAllTextAsync(readme, $"# {ModeName(mode)}\n\nProjekte des Unternehmens im Modus {ModeName(mode)}. "
                + "Jedes Projekt hat hier einen eigenen Ordner mit README.md. Neue Projekte legt das Unternehmen mit company.createproject an.\n",
                cancellationToken).ConfigureAwait(false);
            created.Add(ModeName(mode) + "/README.md");
        }
        if (created.Count == 0) return created;
        await CommitPathsAsync(company.WorkspacePath, created, created.Count == ProjectModes.Length ? "Ordnerstruktur angelegt" : "Ordnerstruktur wiederhergestellt",
            cancellationToken).ConfigureAwait(false);
        return created;
    }

    private readonly SemaphoreSlim _adoptGate = new(1, 1);

    /// <summary>
    /// Folders the owner put into ChatGPT/, Codex/ or Claude Science/ by hand become projects of the company: each gets
    /// its record (named like the folder, as an own project) and its fixed session, exactly like one the company
    /// created. Folders already known, hidden or technical ones and anything behind the Missum lock are left alone.
    /// Nothing is written into the folder itself. Returns the projects it took over.
    /// </summary>
    public async Task<IReadOnlyList<CompanyProject>> AdoptManualProjectsAsync(CompanyProfile company, CancellationToken cancellationToken = default)
    {
        if (chats is null || !Directory.Exists(company.WorkspacePath)) return [];
        await _adoptGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // First what is already there: a known project whose folder was moved into a mode folder keeps its record,
            // session and orders. Only folders that match no known project become new ones.
            await ReconcileMovedProjectsAsync(company, cancellationToken).ConfigureAwait(false);
            var stored = await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false);
            var found = await Task.Run(() =>
            {
                var result = new List<(ChatMode Mode, string Path)>();
                foreach (var mode in ProjectModes)
                {
                    var modeFolder = Path.Combine(company.WorkspacePath, ModeName(mode));
                    if (!Directory.Exists(modeFolder)) continue;
                    IEnumerable<string> folders;
                    try { folders = Directory.EnumerateDirectories(modeFolder).ToArray(); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
                    foreach (var folder in folders.OrderBy(static item => item, StringComparer.OrdinalIgnoreCase))
                    {
                        var name = Path.GetFileName(folder);
                        if (name.StartsWith('.') || Missum.Core.Coding.CodingWorkspaceChangeTracker.IgnoredDirectoryNames.Contains(name, StringComparer.OrdinalIgnoreCase)
                            || HarnessGuard.HiddenFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                        FileAttributes attributes;
                        try { attributes = File.GetAttributes(folder); }
                        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
                        if ((attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                        var path = Normalize(folder);
                        if (stored.Any(project => PathEquals(project.WorkspacePath, path)) || !Guard.IsUsableFolder(path)) continue;
                        result.Add((mode, path));
                    }
                }
                return result;
            }, cancellationToken).ConfigureAwait(false);
            var adopted = new List<CompanyProject>();
            var now = DateTimeOffset.UtcNow;
            foreach (var (mode, path) in found)
            {
                var name = CleanLine(Path.GetFileName(path), 80);
                if (name.Length == 0) continue;
                var project = await SaveProjectAsync(new CompanyProject(Guid.NewGuid(), company.Id, mode, path, name, true, true, null, "", now, now),
                    cancellationToken).ConfigureAwait(false);
                try { (project, _) = await EnsureProjectSessionAsync(company, project, cancellationToken).ConfigureAwait(false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // The record stays; its session is created with the next look or the first order.
                }
                adopted.Add(project);
            }
            return adopted;
        }
        finally { _adoptGate.Release(); }
    }

    /// <summary>
    /// Known projects whose folder is gone but lies, under the same folder name, in the mode folder of the company
    /// (the owner moved it there): the record follows the folder and keeps its session and orders. If the moved
    /// folder was already taken over as a second project, the two are merged into one: the record with history
    /// (messages or orders) stays; with history on both or on neither it is the older one, unless its session no
    /// longer exists. The other record goes, and its session is deleted only when it is empty.
    /// </summary>
    private async Task ReconcileMovedProjectsAsync(CompanyProfile company, CancellationToken cancellationToken)
    {
        var stored = (await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false)).ToList();
        var missing = await Task.Run(() => stored.Where(project => !Directory.Exists(project.WorkspacePath)).ToArray(), cancellationToken).ConfigureAwait(false);
        if (missing.Length == 0) return;
        var tasks = await repository.ListTasksAsync(company.Id, 1000, cancellationToken).ConfigureAwait(false);
        var changed = false;
        foreach (var lost in missing.OrderBy(static project => project.CreatedAt))
        {
            var folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(lost.WorkspacePath));
            if (folderName.Length == 0) continue;
            var target = Normalize(Path.Combine(company.WorkspacePath, ModeName(lost.Mode), folderName));
            if (!Directory.Exists(target) || !await Task.Run(() => Guard.IsUsableFolder(target), cancellationToken).ConfigureAwait(false)) continue;
            var kept = lost;
            var twin = stored.FirstOrDefault(project => project.Id != lost.Id && project.Mode == lost.Mode && PathEquals(project.WorkspacePath, target));
            if (twin is not null)
            {
                var lostHasHistory = tasks.Any(task => task.ProjectId == lost.Id) || await HasMessagesAsync(lost.SessionId, cancellationToken).ConfigureAwait(false);
                var twinHasHistory = tasks.Any(task => task.ProjectId == twin.Id) || await HasMessagesAsync(twin.SessionId, cancellationToken).ConfigureAwait(false);
                var removed = twin;
                // Without history on the old record, the one whose session still exists stays: no session is deleted
                // only to be created again.
                var lostSessionExists = lost.SessionId is { } lostSession && await Chats.GetSessionAsync(lostSession, cancellationToken).ConfigureAwait(false) is not null;
                if (!lostHasHistory && (twinHasHistory || !lostSessionExists)) (kept, removed) = (twin, lost);
                await repository.DeleteProjectAsync(removed.Id, kept.Id, cancellationToken).ConfigureAwait(false);
                stored.Remove(removed);
                if (removed.SessionId is { } spare)
                {
                    _fixedSessions.TryRemove(spare, out _);
                    if (spare != kept.SessionId && !await HasMessagesAsync(spare, cancellationToken).ConfigureAwait(false)
                        && await Chats.GetSessionAsync(spare, cancellationToken).ConfigureAwait(false) is not null)
                        await Chats.DeleteSessionAsync(spare, cancellationToken).ConfigureAwait(false);
                }
            }
            // The folder now lies in the company's own layout: the project is the company's own.
            var moved = await SaveProjectAsync(kept with { WorkspacePath = target, IsApproved = true, IsOwned = true }, cancellationToken).ConfigureAwait(false);
            stored[stored.FindIndex(project => project.Id == kept.Id)] = moved;
            try { await EnsureProjectSessionAsync(company, moved, cancellationToken).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            changed = true;
        }
        if (changed) SessionsChanged?.Invoke();
    }

    private async Task<bool> HasMessagesAsync(Guid? sessionId, CancellationToken cancellationToken) =>
        sessionId is { } id && await Chats.GetSessionAsync(id, cancellationToken).ConfigureAwait(false) is not null
        && (await Chats.ListMessagesAsync(id, cancellationToken).ConfigureAwait(false)).Count > 0;

    /// <summary>
    /// A new project of the company itself, in its folder under the mode's folder (company.createproject). Never empty:
    /// README.md with the goal and a .gitignore (the publication renderer and dependencies stay out of Git), committed at
    /// once as „Projekt angelegt“, so „Änderungen“ and the next log entry start empty.
    /// </summary>
    public async Task<CompanyProject> CreateOwnProjectAsync(CompanyProfile company, ChatMode mode, string name, string goal,
        CancellationToken cancellationToken = default)
    {
        if (!ProjectModes.Contains(mode)) throw new ArgumentException("modus muss ChatGPT, Codex oder Claude Science sein.");
        var title = CleanLine(name, 80);
        if (title.Length == 0) throw new ArgumentException("name fehlt.");
        var cleanGoal = Clean(goal, 2000);
        if (!Guard.IsUsableFolder(company.WorkspacePath)) throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
        await EnsureStructureAsync(company, cancellationToken).ConfigureAwait(false);
        var existing = (await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(project => project.Mode == mode && project.IsOwned && project.Name.Equals(title, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && Directory.Exists(existing.WorkspacePath))
            throw new InvalidOperationException($"Das eigene Projekt „{existing.Name}“ gibt es in {ModeName(mode)} schon. Beauftrage es mit company.delegate.");
        var modeFolder = Path.Combine(company.WorkspacePath, ModeName(mode));
        var folder = Path.Combine(modeFolder, UniqueFolderName(modeFolder, title));
        Guard.Demand(folder);
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "README.md"), $"# {title}\n\n"
            + (cleanGoal.Length == 0 ? "Ziel: noch offen.\n" : "Ziel:\n\n" + cleanGoal + "\n")
            + $"\nModus: {ModeName(mode)}. Eigenes Projekt des Unternehmens „{company.Name}“.\n", cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(folder, ".gitignore"), ProjectGitIgnore, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var project = await SaveProjectAsync(new CompanyProject(Guid.NewGuid(), company.Id, mode, Normalize(folder), title, true, true, null,
            cleanGoal, now, now), cancellationToken).ConfigureAwait(false);
        (project, _) = await EnsureProjectSessionAsync(company, project, cancellationToken).ConfigureAwait(false);
        await CommitPathsAsync(company.WorkspacePath, [Path.GetRelativePath(company.WorkspacePath, folder).Replace('\\', '/')],
            "Projekt angelegt: " + title, cancellationToken).ConfigureAwait(false);
        await MarkFolderSeenAsync(company.WorkspacePath, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(company.WorkspacePath);
        return project;
    }

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>A folder name for a project title: valid on Windows, without dots or spaces at the ends, unique in its folder.</summary>
    internal static string UniqueFolderName(string parent, string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var text = new StringBuilder();
        foreach (var character in title.Normalize(NormalizationForm.FormC))
            text.Append(invalid.Contains(character) || char.IsControl(character) ? '-' : character);
        var name = string.Join(' ', text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.', '-');
        if (name.Length > 60) name = name[..60].TrimEnd(' ', '.', '-');
        if (name.Length == 0) name = "Projekt";
        if (ReservedNames.Contains(name) || ReservedNames.Contains(name.Split('.')[0])) name += " Projekt";
        var candidate = name;
        for (var number = 2; Directory.Exists(Path.Combine(parent, candidate)) || File.Exists(Path.Combine(parent, candidate)); number++)
            candidate = string.Create(CultureInfo.InvariantCulture, $"{name} {number}");
        return candidate;
    }

    // ---- Orders to the projects' sessions ----

    private async Task<object> DelegateAsync(CompanyProfile company, JsonElement arguments, CancellationToken cancellationToken)
    {
        var mode = ParseMode(Text(arguments, "modus")) ?? throw new ArgumentException("modus muss ChatGPT, Codex oder Claude Science sein.");
        var wanted = Text(arguments, "projekt").Trim();
        var resume = arguments.TryGetProperty("fortsetzen", out var flag) && flag.ValueKind == JsonValueKind.True;
        var prompt = Clean(Text(arguments, "prompt"), 20_000);
        if (!resume && prompt.Length == 0) throw new ArgumentException("prompt fehlt.");
        var released = (await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false)).Where(project => project.Mode == mode).ToArray();
        var project = released.FirstOrDefault(item => item.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? released.FirstOrDefault(item => Path.GetFileName(item.WorkspacePath).Equals(wanted, StringComparison.OrdinalIgnoreCase))
            ?? released.FirstOrDefault(item => PathEquals(item.WorkspacePath, wanted));
        if (project is null)
            throw new ArgumentException(released.Length == 0
                ? $"In {ModeName(mode)} hat das Unternehmen noch kein Projekt. Lege mit company.createproject eines an."
                : $"Kein Projekt „{wanted}“ in {ModeName(mode)}. Verfügbar: {string.Join(", ", released.Select(static item => item.Name))}.");
        if (!await Task.Run(() => Guard.IsUsableFolder(project.WorkspacePath), cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
        var delegator = Delegator ?? throw new InvalidOperationException("Aufträge an Projekte sind gerade nicht möglich.");
        (project, var sessionId) = await EnsureProjectSessionAsync(company, project, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        // „fortsetzen“ takes the interrupted order of the session up again instead of adding a second one beside it:
        // the order then ends once, and the block [UNTERNEHMEN] no longer offers it for continuation.
        var interrupted = resume ? (await repository.ListTasksAsync(company.Id, 200, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(item => item.SessionId == sessionId && item.Status == CompanyTaskStatus.Interrupted) : null;
        if (resume && interrupted is null && prompt.Length == 0)
            throw new ArgumentException($"In „{project.Name}“ gibt es keinen unterbrochenen Auftrag. Gib einen neuen Auftrag mit prompt.");
        var task = await repository.SaveTaskAsync(interrupted is not null
            ? interrupted with { Status = CompanyTaskStatus.Queued, FinalAnswer = "", RequestId = null, UpdatedAt = now, FinishedAt = null }
            : new CompanyTask(Guid.NewGuid(), company.Id, project.Id, sessionId,
                prompt.Length == 0 ? "(Fortsetzen)" : prompt, CompanyTaskStatus.Queued, "", null, now, now, null), cancellationToken).ConfigureAwait(false);
        object queued;
        try { queued = await delegator(new CompanyDelegation(company, project, task, resume), cancellationToken).ConfigureAwait(false); }
        catch
        {
            // An order that could not be queued failed; one that was only to be continued stays continuable.
            await repository.SaveTaskAsync(interrupted ?? task with { Status = CompanyTaskStatus.Failed, FinishedAt = DateTimeOffset.UtcNow },
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        Changed?.Invoke(company.WorkspacePath);
        return new
        {
            queued = true, auftrag = task.Id, modus = ModeName(mode), projekt = project.Name,
            sitzung = SessionTitle(company.Name, project.Name), fortsetzen = resume, warteschlange = queued,
            note = "Der Auftrag läuft nach diesem Lauf in der festen Sitzung des Projekts, wie ein Prompt des Nutzers. "
                + "Sein Ergebnis steht im nächsten Block [UNTERNEHMEN]. Beende diesen Lauf jetzt, damit der Auftrag beginnen kann.",
        };
    }

    /// <summary>The order started in its session.</summary>
    /// <returns>False when the order ended meanwhile (stopped, dropped, done): it must not start any more.</returns>
    public async Task<bool> MarkTaskRunningAsync(Guid taskId, string requestId, CancellationToken cancellationToken = default)
    {
        if (await repository.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false) is not { } task) return false;
        if (task.Status is not (CompanyTaskStatus.Queued or CompanyTaskStatus.Running or CompanyTaskStatus.Interrupted)) return false;
        await repository.SaveTaskAsync(task with { Status = CompanyTaskStatus.Running, RequestId = requestId }, cancellationToken).ConfigureAwait(false);
        if (await repository.GetAsync(task.CompanyId, cancellationToken).ConfigureAwait(false) is { } company) Changed?.Invoke(company.WorkspacePath);
        return true;
    }

    /// <summary>
    /// The order's run ended. Its final answer (shortened) goes into the next [UNTERNEHMEN] block, and what it changed
    /// in the company's folder does not count as a change by somebody else, also when a prompt of the owner or
    /// „Unternehmen anhalten“ had already ended the order (its status then stays).
    /// </summary>
    public async Task FinishTaskAsync(Guid taskId, CompanyTaskStatus status, string finalAnswer, CancellationToken cancellationToken = default)
    {
        if (await repository.GetTaskAsync(taskId, cancellationToken).ConfigureAwait(false) is not { } task) return;
        var ended = task.Status is CompanyTaskStatus.Completed or CompanyTaskStatus.Failed or CompanyTaskStatus.Discarded
            || (task.Status is CompanyTaskStatus.Cancelled or CompanyTaskStatus.Interrupted && status is CompanyTaskStatus.Cancelled or CompanyTaskStatus.Interrupted);
        if (!ended)
            await repository.SaveTaskAsync(task with
            {
                Status = status, FinalAnswer = Clean(finalAnswer, 6_000), FinishedAt = DateTimeOffset.UtcNow,
            }, cancellationToken).ConfigureAwait(false);
        if (await repository.GetAsync(task.CompanyId, cancellationToken).ConfigureAwait(false) is { } company)
        {
            if (Directory.Exists(company.WorkspacePath)) await MarkFolderSeenAsync(company.WorkspacePath, cancellationToken).ConfigureAwait(false);
            if (!ended) Changed?.Invoke(company.WorkspacePath);
        }
    }

    /// <summary>Orders of a company still waiting or running (newest first).</summary>
    public async Task<IReadOnlyList<CompanyTask>> ListOpenTasksAsync(CompanyProfile company, CancellationToken cancellationToken = default) =>
        (await repository.ListTasksAsync(company.Id, 200, cancellationToken).ConfigureAwait(false))
            .Where(static task => task.Status is CompanyTaskStatus.Queued or CompanyTaskStatus.Running).ToArray();

    /// <summary>The newest order of a session that was interrupted and may be continued.</summary>
    public async Task<CompanyTask?> FindInterruptedTaskAsync(CompanyProfile company, Guid sessionId, CancellationToken cancellationToken = default) =>
        (await repository.ListTasksAsync(company.Id, 200, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(task => task.SessionId == sessionId && task.Status is CompanyTaskStatus.Interrupted or CompanyTaskStatus.Running);

    /// <summary>Marks every waiting order of the company with <paramref name="waiting"/> and the running one with <paramref name="running"/>.</summary>
    public async Task<IReadOnlyList<CompanyTask>> EndOpenTasksAsync(CompanyProfile company, CompanyTaskStatus running, CompanyTaskStatus waiting,
        CancellationToken cancellationToken = default)
    {
        var ended = new List<CompanyTask>();
        foreach (var task in await ListOpenTasksAsync(company, cancellationToken).ConfigureAwait(false))
        {
            var status = task.Status == CompanyTaskStatus.Running ? running : waiting;
            ended.Add(await repository.SaveTaskAsync(task with
            {
                Status = status, FinishedAt = status == CompanyTaskStatus.Interrupted ? null : DateTimeOffset.UtcNow,
            }, cancellationToken).ConfigureAwait(false));
        }
        if (ended.Count > 0) Changed?.Invoke(company.WorkspacePath);
        return ended;
    }

    /// <summary>Projects and orders for the [UNTERNEHMEN] block: what the company can steer and what came back.</summary>
    private async Task AppendProjectsAndTasksAsync(StringBuilder text, CompanyProfile company, CancellationToken cancellationToken)
    {
        var projects = await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false);
        if (projects.Count == 0)
            text.Append("Projekte: noch keine. Lege mit company.createproject eigene an (ChatGPT, Codex oder Claude Science); "
                + "der Nutzer kann in den Einstellungen vorhandene Projekte freigeben.\n");
        else
        {
            text.Append("Projekte (Aufträge mit company.delegate):\n");
            foreach (var project in projects)
                text.Append("- ").Append(ModeName(project.Mode)).Append(": ").Append(project.Name).Append(project.IsOwned ? " (eigen)" : " (freigegeben)")
                    .Append(" – Ordner ").Append(project.WorkspacePath).Append('\n');
        }
        var tasks = await repository.ListTasksAsync(company.Id, 12, cancellationToken).ConfigureAwait(false);
        if (tasks.Count == 0) return;
        var names = projects.ToDictionary(static project => project.Id, project => ModeName(project.Mode) + "/" + project.Name);
        var since = company.FolderCheckedAt;
        text.Append("Aufträge (neueste zuerst):\n");
        foreach (var task in tasks)
        {
            var where = task.ProjectId is { } id && names.TryGetValue(id, out var label) ? label : "Projekt";
            text.Append("- [").Append(task.Status switch
            {
                CompanyTaskStatus.Queued => "wartet",
                CompanyTaskStatus.Running => "läuft",
                CompanyTaskStatus.Completed => "erledigt",
                CompanyTaskStatus.Failed => "fehlgeschlagen",
                CompanyTaskStatus.Interrupted => "unterbrochen, mit fortsetzen=true weiterführbar",
                CompanyTaskStatus.Cancelled => "abgebrochen",
                _ => "verworfen",
            }).Append("] ").Append(where).Append(": ").Append(Clean(task.Prompt, 160)).Append('\n');
            // Results that arrived since the last company run come in full; older ones are known already.
            if (task.FinalAnswer.Length > 0 && (since is null || task.FinishedAt is null || task.FinishedAt >= since))
                text.Append("  Ergebnis: ").Append(Clean(task.FinalAnswer, 2_400).Replace("\n", "\n  ", StringComparison.Ordinal)).Append('\n');
        }
    }

    // ---- Git for the company's own commits (host side) ----

    /// <summary>
    /// Commits the new and changed files below <paramref name="paths"/> in the company's repository, when the company
    /// folder is its own repository. What „Änderungen“ and the project's .gitignore leave out stays out. Hooks never
    /// run, and a repository whose configuration names programs (filters, fsmonitor) is not touched: those could have
    /// been written by a command of the company.
    /// </summary>
    private static async Task CommitPathsAsync(string workspace, IReadOnlyList<string> paths, string message, CancellationToken cancellationToken)
    {
        string? list = null;
        try
        {
            await Missum.Core.Coding.CodingWorkspaceGit.EnsureRepositoryAsync(workspace, cancellationToken).ConfigureAwait(false);
            var top = await GitAsync(workspace, cancellationToken, "rev-parse", "--show-toplevel").ConfigureAwait(false);
            if (top.ExitCode != 0 || !PathEquals(Normalize(top.Output.Trim()), Normalize(workspace))) return;
            if (!await IsSafeRepositoryAsync(workspace, cancellationToken).ConfigureAwait(false)) return;
            // The files are listed first and then named one by one. Exclude pathspecs next to a folder pathspec are not
            // used: Git for Windows (2.55) then drops the files of a new folder without an error, depending on the
            // lengths of the folder names (ChatGPT/… and Claude Science/… were hit, Codex/… was not).
            var listed = await GitAsync(workspace, cancellationToken,
                ["--literal-pathspecs", "ls-files", "-z", "--others", "--modified", "--exclude-standard", "--", .. paths]).ConfigureAwait(false);
            if (listed.ExitCode != 0) return;
            var files = listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(static file => !file.Split('/').SkipLast(1).Any(static folder =>
                    Missum.Core.Coding.CodingWorkspaceChangeTracker.IgnoredDirectoryNames.Contains(folder, StringComparer.OrdinalIgnoreCase)))
                .Distinct(StringComparer.Ordinal).ToArray();
            if (files.Length == 0) return;
            list = Path.Combine(Path.GetTempPath(), "missum-unternehmen-" + Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(list, string.Concat(files.Select(static file => file + "\0")), new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            var add = await GitAsync(workspace, cancellationToken,
                "--literal-pathspecs", "add", "--pathspec-from-file=" + list, "--pathspec-file-nul").ConfigureAwait(false);
            if (add.ExitCode != 0) return;
            await GitAsync(workspace, cancellationToken, "--literal-pathspecs", "-c", "user.name=Missum Unternehmen", "-c", "user.email=unternehmen@missum.local",
                "-c", "commit.gpgsign=false", "commit", "--quiet", "--no-verify", "--allow-empty-message", "-m", message,
                "--pathspec-from-file=" + list, "--pathspec-file-nul").ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException) { }
        finally
        {
            if (list is not null)
                try { File.Delete(list); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// What „Änderungen“ leaves out (generated and dependency folders) is left out of the process entries too. Only
    /// next to the pathspec "." (see <see cref="CommitPathsAsync"/>).
    /// </summary>
    internal static readonly string[] ExcludedPathspecs = Missum.Core.Coding.CodingWorkspaceChangeTracker.IgnoredDirectoryNames
        .Select(static name => ":(exclude,glob)**/" + name + "/**").ToArray();

    /// <summary>Configuration keys that make Git start programs; a repository that sets one is left alone.</summary>
    private static async Task<bool> IsSafeRepositoryAsync(string root, CancellationToken cancellationToken)
    {
        var config = await GitAsync(root, cancellationToken, "config", "--local", "--name-only", "--list").ConfigureAwait(false);
        if (config.ExitCode != 0) return true;
        foreach (var key in config.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = key.ToLowerInvariant();
            if (name.StartsWith("filter.", StringComparison.Ordinal) || name.StartsWith("include", StringComparison.Ordinal)
                || name is "core.fsmonitor" or "core.hookspath" or "core.sshcommand" or "core.pager" or "core.editor" or "core.askpass"
                || (name.StartsWith("diff.", StringComparison.Ordinal) && (name.EndsWith(".command", StringComparison.Ordinal) || name.EndsWith(".textconv", StringComparison.Ordinal)))
                || (name.StartsWith("merge.", StringComparison.Ordinal) && name.EndsWith(".driver", StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    private static bool PathEquals(string left, string right)
    {
        try { return string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException) { return false; }
    }
}
