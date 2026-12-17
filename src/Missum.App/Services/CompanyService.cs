using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Security;

namespace Missum.App.Services;

/// <summary>
/// The mode „Unternehmen“: one company per project folder. The local AI runs it on its own as an orchestrator: it
/// reads, plans, sets goals, gives orders to its projects in ChatGPT, Codex and Claude Science and documents. This
/// service keeps the facts the app owns (name, goal, tiles, goals, projects, orders, the process log) and executes
/// the company tools.
/// </summary>
public sealed partial class CompanyService(ICompanyRepository repository, IChatRepository? chats = null) : IAsyncDisposable
{
    internal const string StartPrompt =
        "Unternehmen starten: Prüfe den Projektordner, setze dir Ziele und baue das Unternehmen eigenständig auf.";
    internal const string ContinuePrompt =
        "Weiter: Führe das Unternehmen eigenständig fort. Wähle den nächsten sinnvollen Schritt selbst.";

    private const int MaximumSnapshotFiles = 5000;
    private const int MaximumDiffCharacters = 400_000;
    private static readonly string[] IgnoredFolders = [".git", "node_modules", ".vs", ".idea", "bin", "obj", "__pycache__", ".venv"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, CompanySite> _sites = new();

    /// <summary>Ports of the companies' local websites: the only loopback addresses a company's browser may open.</summary>
    public IReadOnlyCollection<int> SitePorts => _sites.Values.Select(static site => site.Port).ToArray();
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Raised with the project folder whenever something a company view shows has changed.</summary>
    public event Action<string>? Changed;

    /// <summary>A company's or a project's folder was moved: the views of the folder at its new place are stale.</summary>
    public void FolderMoved(string workspace) => Changed?.Invoke(Normalize(workspace));

    public static string Normalize(string workspace) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.Trim()));

    public Task<CompanyProfile?> FindAsync(string workspace, CancellationToken cancellationToken = default) =>
        repository.FindByWorkspaceAsync(Normalize(workspace), cancellationToken);

    /// <summary>The company of the folder; created on first use. Name and goal only fill a new or still empty record.</summary>
    public async Task<CompanyProfile> EnsureAsync(string workspace, string? name = null, string? goal = null,
        CancellationToken cancellationToken = default)
    {
        var root = Normalize(workspace);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = await repository.FindByWorkspaceAsync(root, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                var named = existing with
                {
                    Name = string.IsNullOrWhiteSpace(name) ? existing.Name : CleanLine(name, 120),
                    Goal = string.IsNullOrWhiteSpace(goal) ? existing.Goal : Clean(goal, 4000),
                };
                return named == existing ? existing : await SaveAsync(named, cancellationToken).ConfigureAwait(false);
            }
            // A company never lives in or around Missum itself.
            if (!await Task.Run(() => HarnessGuard.Default.IsUsableFolder(root), cancellationToken).ConfigureAwait(false))
                throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
            var now = DateTimeOffset.UtcNow;
            var folderName = Path.GetFileName(root);
            return await SaveAsync(new CompanyProfile(Guid.NewGuid(), root,
                string.IsNullOrWhiteSpace(name) ? (string.IsNullOrWhiteSpace(folderName) ? "Unternehmen" : folderName) : CleanLine(name, 120),
                Clean(goal ?? "", 4000), false, "", "", "", null, now, now), cancellationToken).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    public async Task<CompanyProfile> UpdateSettingsAsync(string workspace, string name, string goal, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Das Unternehmen braucht einen Namen.");
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        var saved = await SaveAsync(company with { Name = CleanLine(name, 120), Goal = Clean(goal, 4000) }, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(saved.Name, company.Name, StringComparison.Ordinal)) await RenameProjectSessionsAsync(saved, cancellationToken).ConfigureAwait(false);
        return saved;
    }

    /// <summary>The steering prompt that hands changed settings to a running run of the company or of one of its projects.</summary>
    public static string SettingsChangedPrompt(CompanyProfile company, CompanyProject? project, IReadOnlyList<string>? projectChanges = null)
    {
        var goal = company.Goal.Length == 0 ? " (keines)" : company.Goal.Contains('\n', StringComparison.Ordinal) ? "\n" + company.Goal + "\n" : " " + company.Goal;
        var projects = projectChanges is { Count: > 0 } ? "\nProjekte:\n- " + string.Join("\n- ", projectChanges) : "";
        return project is null
            ? $"Die Einstellungen des Unternehmens wurden gerade geändert. Name: {company.Name}. Allgemeines Ziel:{goal}{projects}\nRichte deine Arbeit ab jetzt danach aus: prüfe deine Ziele (company.goals) und deinen Plan und passe sie an, bevor du weitermachst."
            : $"Das Unternehmen „{company.Name}“, für das du diesen Auftrag ausführst, hat sein allgemeines Ziel gerade geändert. Allgemeines Ziel:{goal}\nRichte den laufenden Auftrag danach aus, soweit er davon betroffen ist, und nenne in deiner Antwort, was du deshalb anders machst.";
    }

    /// <summary>Records a change of name or goal in the process log, with where it was handed on.</summary>
    public async Task LogSettingsChangeAsync(CompanyProfile? before, CompanyProfile after, IReadOnlyList<string> projectChanges, string? deliveredTo,
        CancellationToken cancellationToken = default)
    {
        var summary = new StringBuilder();
        if (before is not null && !string.Equals(before.Name, after.Name, StringComparison.Ordinal))
            summary.Append("Name: ").Append(before.Name).Append(" → ").Append(after.Name).Append('\n');
        if (before is null || !string.Equals(before.Goal, after.Goal, StringComparison.Ordinal))
            summary.Append("Allgemeines Ziel:\n").Append(after.Goal.Length == 0 ? "(keines)" : after.Goal).Append('\n');
        foreach (var change in projectChanges) summary.Append("Projekt ").Append(change).Append('\n');
        summary.Append(deliveredTo is null
            ? "Gerade lief kein AI-Lauf des Unternehmens; der nächste Lauf übernimmt die Einstellungen."
            : $"Sofort an den laufenden AI-Lauf übergeben ({deliveredTo}).");
        await repository.AppendProcessAsync(after.Id, "Einstellungen geändert", "Vom Nutzer im Tab „Einstellungen“ gespeichert.",
            Clean(summary.ToString(), 4000), "", "", null, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(after.WorkspacePath);
    }

    public async Task SetRunningAsync(string workspace, bool running, CancellationToken cancellationToken = default)
    {
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (company.IsRunning != running) await SaveAsync(company with { IsRunning = running }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Stores the folder as the AI has seen it; later checks report what changed since then. The time of the last
    /// [UNTERNEHMEN] block stays as it is: results of orders that ended after that block come in full with the next one.
    /// </summary>
    public Task MarkFolderSeenAsync(string workspace, CancellationToken cancellationToken = default) =>
        MarkFolderSeenAsync(workspace, null, cancellationToken);

    private async Task MarkFolderSeenAsync(string workspace, DateTimeOffset? reportedAt, CancellationToken cancellationToken)
    {
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        var snapshot = await Task.Run(() => Snapshot(company.WorkspacePath), cancellationToken).ConfigureAwait(false);
        await SaveAsync(company with { FolderSnapshot = snapshot, FolderCheckedAt = reportedAt ?? company.FolderCheckedAt }, cancellationToken, notify: false)
            .ConfigureAwait(false);
    }

    /// <summary>Compares the folder with what the AI last saw. Reads only names, sizes and dates.</summary>
    public static CompanyFolderCheck CheckFolder(CompanyProfile company)
    {
        var current = ParseSnapshot(Snapshot(company.WorkspacePath));
        var known = ParseSnapshot(company.FolderSnapshot);
        var first = company.FolderCheckedAt is null;
        var added = first ? [] : current.Keys.Where(path => !known.ContainsKey(path)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var removed = first ? [] : known.Keys.Where(path => !current.ContainsKey(path)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var changed = first ? [] : current.Where(entry => known.TryGetValue(entry.Key, out var stamp) && stamp != entry.Value)
            .Select(static entry => entry.Key).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(current.Count, first, added, changed, removed, Tree(company.WorkspacePath));
    }

    /// <summary>Context block every company run gets in front of its prompt.</summary>
    public async Task<string> BuildRunContextAsync(string workspace, CancellationToken cancellationToken = default)
    {
        // The block's own time, taken first: an order that ends while it is built comes again with the next one.
        var reportedAt = DateTimeOffset.UtcNow;
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!await Task.Run(() => HarnessGuard.Default.IsUsableFolder(company.WorkspacePath), cancellationToken).ConfigureAwait(false))
            throw new UnauthorizedAccessException(HarnessGuard.DeniedMessage);
        // The mode folders come back before every run. What Missum restores there is nobody else's change.
        var restored = await EnsureStructureAsync(company, cancellationToken).ConfigureAwait(false);
        // Project folders the owner added by hand join the company before the run sees its projects.
        await AdoptManualProjectsAsync(company, cancellationToken).ConfigureAwait(false);
        var check = await Task.Run(() => CheckFolder(company), cancellationToken).ConfigureAwait(false);
        if (restored.Count > 0)
            check = check with
            {
                Added = check.Added.Except(restored, StringComparer.OrdinalIgnoreCase).ToArray(),
                Changed = check.Changed.Except(restored, StringComparer.OrdinalIgnoreCase).ToArray(),
            };
        var text = new StringBuilder("[UNTERNEHMEN]\n");
        text.Append("Name: ").Append(company.Name).Append('\n');
        // A goal of several lines starts on its own line, so its paragraphs and lists read as written.
        text.Append("Allgemeines Ziel:").Append(string.IsNullOrWhiteSpace(company.Goal) ? " (noch keines festgelegt; lege selbst eines fest)"
            : company.Goal.Contains('\n', StringComparison.Ordinal) ? "\n" + company.Goal : " " + company.Goal).Append('\n');
        text.Append("Projektordner: ").Append(company.WorkspacePath).Append(" (").Append(check.FileCount.ToString(CultureInfo.InvariantCulture)).Append(" Dateien)\n");
        if (check.FileCount == 0) text.Append("Der Projektordner ist leer: Baue das Unternehmen von Grund auf.\n");
        else if (check.FirstCheck) text.Append("Erste Prüfung des Ordners. Inhalt:\n").Append(check.Tree).Append('\n');
        else if (check.HasChanges)
        {
            text.Append("Änderungen im Ordner seit dem letzten Lauf (nicht von dir oder deinen Aufträgen):\n");
            AppendPaths(text, "neu", check.Added);
            AppendPaths(text, "geändert", check.Changed);
            AppendPaths(text, "entfernt", check.Removed);
        }
        else text.Append("Der Ordner ist seit dem letzten Lauf unverändert.\n");
        var goals = ReadGoals(company);
        if (goals.Count > 0)
        {
            text.Append("Deine Ziele:\n");
            foreach (var goal in goals) text.Append("- [").Append(goal.Status).Append("] ").Append(goal.Title).Append('\n');
        }
        else text.Append("Du hast dir noch keine Ziele gesetzt (company.goals).\n");
        await AppendProjectsAndTasksAsync(text, company, cancellationToken).ConfigureAwait(false);
        text.Append("Lokale Webseite: ").Append(_sites.TryGetValue(company.Id, out var site) ? site.Url : "nicht gestartet (company.site)").Append('\n');
        text.Append("[/UNTERNEHMEN]");
        await MarkFolderSeenAsync(workspace, reportedAt, cancellationToken).ConfigureAwait(false);
        return text.ToString();
    }

    /// <summary>The Datenbank tab lists this many of the newest summaries.</summary>
    public const int ShownProcessEntries = 300;

    /// <summary>Everything the tabs Übersicht, Datenbank and Einstellungen show.</summary>
    public async Task<JsonElement> BuildStateAsync(string workspace, CancellationToken cancellationToken = default)
    {
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        // Project folders the owner added by hand show up as projects (with their session) as soon as the tabs are built.
        await AdoptManualProjectsAsync(company, cancellationToken).ConfigureAwait(false);
        var check = await Task.Run(() => CheckFolder(company), cancellationToken).ConfigureAwait(false);
        var process = await repository.ListProcessAsync(company.Id, ShownProcessEntries, cancellationToken).ConfigureAwait(false);
        _sites.TryGetValue(company.Id, out var site);
        return JsonSerializer.SerializeToElement(new
        {
            id = company.Id,
            workspacePath = company.WorkspacePath,
            name = company.Name,
            goal = company.Goal,
            isRunning = company.IsRunning,
            overview = ParseOrEmpty(company.OverviewJson, "groups"),
            goals = ReadGoals(company).Select(static goal => new { title = goal.Title, status = goal.Status, note = goal.Note }),
            siteUrl = site?.Url,
            siteRoot = site?.RelativeRoot,
            folder = new
            {
                fileCount = check.FileCount,
                checkedAt = company.FolderCheckedAt,
                added = check.Added.Take(40),
                changed = check.Changed.Take(40),
                removed = check.Removed.Take(40),
                changeCount = check.Added.Count + check.Changed.Count + check.Removed.Count,
            },
            process = process.Select(static entry => new
            {
                id = entry.Id, sequence = entry.Sequence, createdAt = entry.CreatedAt, title = entry.Title,
                summary = SummaryOf(entry), changedFiles = entry.ChangedFiles, commitId = entry.CommitId,
            }),
        }, Json);
    }

    public Task<CompanyProcessEntry?> GetProcessAsync(Guid id, CancellationToken cancellationToken = default) =>
        repository.GetProcessAsync(id, cancellationToken);

    /// <summary>The summary of an entry. Entries of the first version stored a separate reason; it reads as part of the text.</summary>
    public static string SummaryOf(CompanyProcessEntry entry) =>
        entry.Reason.Length == 0 ? entry.Summary : entry.Summary.Length == 0 ? entry.Reason : entry.Summary + "\n\n" + entry.Reason;

    /// <summary>Executes one company tool for the model and returns its JSON result.</summary>
    public async Task<object> ExecuteToolAsync(string workspace, string name, JsonElement arguments, CancellationToken cancellationToken = default)
    {
        var company = await EnsureAsync(workspace, cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (name)
        {
            case CompanyTools.CreateProject:
            {
                var mode = ParseMode(Text(arguments, "modus")) ?? throw new ArgumentException("modus muss ChatGPT, Codex oder Claude Science sein.");
                var project = await CreateOwnProjectAsync(company, mode, Text(arguments, "name"), Text(arguments, "ziel"), cancellationToken).ConfigureAwait(false);
                return new
                {
                    created = true, modus = ModeName(project.Mode), projekt = project.Name, ordner = project.WorkspacePath,
                    sitzung = SessionTitle(company.Name, project.Name),
                    note = "Projekt mit README.md und .gitignore angelegt und committet. Beauftrage es mit company.delegate.",
                };
            }
            case CompanyTools.Delegate:
                return await DelegateAsync(company, arguments, cancellationToken).ConfigureAwait(false);
            case CompanyTools.Status:
            {
                var check = await Task.Run(() => CheckFolder(company), cancellationToken).ConfigureAwait(false);
                var recent = await repository.ListProcessAsync(company.Id, 10, cancellationToken).ConfigureAwait(false);
                _sites.TryGetValue(company.Id, out var site);
                await MarkFolderSeenAsync(workspace, cancellationToken).ConfigureAwait(false);
                var projects = await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false);
                var tasks = await repository.ListTasksAsync(company.Id, 10, cancellationToken).ConfigureAwait(false);
                return new
                {
                    name = company.Name,
                    goal = company.Goal,
                    continuous = company.IsRunning,
                    projects = projects.Select(static project => new
                    {
                        modus = ModeName(project.Mode), name = project.Name, eigen = project.IsOwned, ordner = project.WorkspacePath,
                    }),
                    orders = tasks.Select(static task => new
                    {
                        id = task.Id, status = task.Status.ToString().ToLowerInvariant(), prompt = Clean(task.Prompt, 240),
                        result = Clean(task.FinalAnswer, 1200),
                    }),
                    goals = ReadGoals(company).Select(static goal => new { title = goal.Title, status = goal.Status, note = goal.Note }),
                    overview = ParseOrEmpty(company.OverviewJson, "groups"),
                    folder = new
                    {
                        path = company.WorkspacePath, fileCount = check.FileCount, tree = check.Tree,
                        added = check.Added.Take(80), changed = check.Changed.Take(80), removed = check.Removed.Take(80),
                    },
                    site = new { running = site is not null, url = site?.Url, root = site?.RelativeRoot },
                    recentProcess = recent.Select(static entry => new
                    {
                        nr = entry.Sequence, at = entry.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm", CultureInfo.InvariantCulture),
                        title = entry.Title, summary = Clean(SummaryOf(entry), 240),
                    }),
                };
            }
            case CompanyTools.Overview:
            {
                var groups = NormalizeOverview(arguments);
                await SaveAsync(company with { OverviewJson = new JsonObject { ["groups"] = groups }.ToJsonString() }, cancellationToken).ConfigureAwait(false);
                return new { saved = true, groups = groups.Count, tiles = groups.Sum(static group => ((JsonArray)group!["tiles"]!).Count),
                    note = "Die Übersicht zeigt jetzt diese Kacheln." };
            }
            case CompanyTools.Goals:
            {
                var goals = new JsonArray();
                foreach (var goal in arguments.GetProperty("goals").EnumerateArray().Take(40))
                {
                    var title = Clean(Text(goal, "title"), 160);
                    if (title.Length == 0) continue;
                    var status = Text(goal, "status");
                    goals.Add(new JsonObject
                    {
                        ["title"] = title,
                        ["status"] = status is "offen" or "aktiv" or "erreicht" or "verworfen" ? status : "offen",
                        ["note"] = Clean(Text(goal, "note"), 600),
                    });
                }
                await SaveAsync(company with { GoalsJson = goals.ToJsonString() }, cancellationToken).ConfigureAwait(false);
                return new { saved = true, goals = goals.Count };
            }
            case CompanyTools.Log:
            {
                var title = Clean(Text(arguments, "title"), 160);
                if (title.Length == 0) throw new ArgumentException("title fehlt.");
                var change = await CaptureChangeAsync(company.WorkspacePath, title, cancellationToken).ConfigureAwait(false);
                var entry = await repository.AppendProcessAsync(company.Id, title, "",
                    Clean(Text(arguments, "summary"), 4000), change.Files, change.Diff, change.CommitId, cancellationToken).ConfigureAwait(false);
                await MarkFolderSeenAsync(workspace, cancellationToken).ConfigureAwait(false);
                Changed?.Invoke(company.WorkspacePath);
                return new
                {
                    saved = true, nr = entry.Sequence, commit = change.CommitId,
                    changedFiles = change.Files.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
                    note = change.Note,
                };
            }
            case CompanyTools.Site:
                return await ExecuteSiteAsync(company, Text(arguments, "action"), Text(arguments, "root"), cancellationToken).ConfigureAwait(false);
            default:
                throw new InvalidOperationException("Unbekanntes Unternehmen-Werkzeug: " + name);
        }
    }

    private async Task<object> ExecuteSiteAsync(CompanyProfile company, string action, string root, CancellationToken cancellationToken)
    {
        _sites.TryGetValue(company.Id, out var running);
        switch (action)
        {
            case "status":
                return new { running = running is not null, url = running?.Url, root = running?.RelativeRoot };
            case "stop":
                if (_sites.TryRemove(company.Id, out var stopped)) await stopped.DisposeAsync().ConfigureAwait(false);
                Changed?.Invoke(company.WorkspacePath);
                return new { running = false };
            case "start":
            {
                var (full, relative) = await ResolveSiteRootAsync(company, root, cancellationToken).ConfigureAwait(false);
                HarnessGuard.Default.Demand(full);
                if (!Directory.Exists(full)) throw new DirectoryNotFoundException($"Der Ordner „{relative}“ existiert nicht. Lege die Webseite zuerst an.");
                if (running is not null && string.Equals(running.Root, full, StringComparison.OrdinalIgnoreCase))
                    return new { running = true, url = running.Url, root = running.RelativeRoot, note = "Die Webseite läuft bereits; geänderte Dateien sind sofort sichtbar." };
                if (_sites.TryRemove(company.Id, out var previous)) await previous.DisposeAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var site = CompanySite.Start(full, relative.Length == 0 ? "." : relative);
                _sites[company.Id] = site;
                Changed?.Invoke(company.WorkspacePath);
                return new
                {
                    running = true, url = site.Url, root = site.RelativeRoot,
                    hasIndex = File.Exists(Path.Combine(full, "index.html")),
                    note = "Nur lokal auf diesem Rechner erreichbar. Geänderte Dateien sind ohne Neustart sichtbar.",
                };
            }
            default:
                throw new ArgumentException("action muss start, stop oder status sein.");
        }
    }

    /// <summary>
    /// The diff of everything changed since the last entry. A folder that is its own repository gets one commit
    /// per entry, so each entry shows exactly its step; inside a larger repository nothing is committed.
    /// </summary>
    private static async Task<(string Files, string Diff, string? CommitId, string Note)> CaptureChangeAsync(
        string workspace, string title, CancellationToken cancellationToken)
    {
        try
        {
            await Missum.Core.Coding.CodingWorkspaceGit.EnsureRepositoryAsync(workspace, cancellationToken).ConfigureAwait(false);
            var top = await GitAsync(workspace, cancellationToken, "rev-parse", "--show-toplevel").ConfigureAwait(false);
            var ownsRepository = top.ExitCode == 0
                && string.Equals(Normalize(top.Output.Trim()), Normalize(workspace), StringComparison.OrdinalIgnoreCase);
            if (!ownsRepository)
            {
                var files = await GitAsync(workspace, cancellationToken, "status", "--short", "--", ".").ConfigureAwait(false);
                var outer = await GitAsync(workspace, cancellationToken, "diff", "HEAD", "--", ".").ConfigureAwait(false);
                return (files.Output.Trim(), Limit(outer.Output), null,
                    "Der Projektordner liegt in einem größeren Git-Repository; der Diff zeigt den Stand gegenüber dessen letztem Commit.");
            }
            // Projects with a repository of their own (the AI ran "git init" in a subfolder) are recorded in that
            // repository. Staged from outside, one without a commit fails the whole "git add" and the entry loses
            // every change; one with commits shows up as a bare link without its files.
            var nested = Missum.Core.Coding.CodingWorkspaceGit.NestedRepositories(workspace, cancellationToken);
            var names = new StringBuilder();
            var diff = new StringBuilder();
            string? id = null;
            string? failure = null;
            foreach (var repository in nested.Prepend(""))
            {
                var root = repository.Length == 0 ? workspace : Path.Combine(workspace, repository);
                var prefix = repository.Length == 0 ? "" : repository + "/";
                var inner = nested.Where(other => other.StartsWith(prefix, StringComparison.Ordinal) && other.Length > prefix.Length)
                    .Select(other => ":(top,exclude,literal)" + other[prefix.Length..]);
                // Hooks never run; a repository whose configuration starts programs is skipped (a command may have written it).
                if (!await IsSafeRepositoryAsync(root, cancellationToken).ConfigureAwait(false))
                {
                    failure ??= "Die Git-Konfiguration von „" + (repository.Length == 0 ? "." : repository) + "“ startet Programme und wird nicht verwendet.";
                    continue;
                }
                var added = await GitAsync(root, cancellationToken, ["add", "-A", "--", ".", .. inner, .. ExcludedPathspecs]).ConfigureAwait(false);
                if (added.ExitCode != 0) { failure ??= added.Error.Trim(); continue; }
                var changed = await GitAsync(root, cancellationToken, "diff", "--cached", "--name-status").ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(changed.Output)) continue;
                foreach (var line in changed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var fields = line.Split('\t');
                    names.Append(fields[0]);
                    foreach (var path in fields.Skip(1)) names.Append('\t').Append(prefix).Append(path);
                    names.Append('\n');
                }
                diff.Append((await GitAsync(root, cancellationToken, "diff", "--cached", "--src-prefix=a/" + prefix, "--dst-prefix=b/" + prefix).ConfigureAwait(false)).Output);
                var commit = await GitAsync(root, cancellationToken, "-c", "user.name=Missum Unternehmen", "-c", "user.email=unternehmen@missum.local",
                    "-c", "commit.gpgsign=false", "commit", "--quiet", "--no-verify", "-m", title).ConfigureAwait(false);
                if (commit.ExitCode != 0) failure ??= commit.Error.Trim();
                else if (repository.Length == 0)
                    id = (await GitAsync(root, cancellationToken, "rev-parse", "--short", "HEAD").ConfigureAwait(false)).Output.Trim();
            }
            if (names.Length == 0)
                return ("", "", null, failure is null ? "Seit dem letzten Eintrag wurden keine Dateien geändert."
                    : "Die Änderungen ließen sich nicht erfassen: " + failure);
            return (names.ToString().Trim(), Limit(diff.ToString()), string.IsNullOrWhiteSpace(id) ? null : id,
                failure is null ? "Änderungen wurden mit diesem Eintrag festgehalten." : "Diff gespeichert; der Git-Commit schlug fehl: " + failure);
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ("", "", null, "Eintrag ohne git diff gespeichert (Git nicht verfügbar: " + exception.Message + ").");
        }
    }

    private static async Task<(int ExitCode, string Output, string Error)> GitAsync(string root, CancellationToken cancellationToken, params string[] arguments)
    {
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe");
        var start = new ProcessStartInfo(File.Exists(installed) ? installed : "git")
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_OBJECT_DIRECTORY" }) start.Environment.Remove(name);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.quotepath=false");
        // No hook and no file system monitor ever runs from a company folder.
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.hooksPath=" + NoHooksFolder.Value);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.fsmonitor=false");
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        using var process = Process.Start(start) ?? throw new IOException("Git konnte nicht gestartet werden.");
        var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var error = process.StandardError.ReadToEndAsync(timeout.Token);
        try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            cancellationToken.ThrowIfCancellationRequested();
            throw new IOException("Git hat nicht rechtzeitig geantwortet.");
        }
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static readonly Lazy<string> NoHooksFolder = new(() =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "Missum", "keine-git-hooks");
        Directory.CreateDirectory(folder);
        return folder.Replace('\\', '/');
    });

    private async Task<CompanyProfile> SaveAsync(CompanyProfile company, CancellationToken cancellationToken, bool notify = true)
    {
        var saved = await repository.SaveAsync(company, cancellationToken).ConfigureAwait(false);
        if (notify) Changed?.Invoke(saved.WorkspacePath);
        return saved;
    }

    internal static JsonArray NormalizeOverview(JsonElement arguments)
    {
        var groups = new JsonArray();
        if (!arguments.TryGetProperty("groups", out var source) || source.ValueKind != JsonValueKind.Array) return groups;
        foreach (var group in source.EnumerateArray().Take(12))
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            var tiles = new JsonArray();
            if (group.TryGetProperty("tiles", out var tileSource) && tileSource.ValueKind == JsonValueKind.Array)
                foreach (var tile in tileSource.EnumerateArray().Take(16))
                {
                    if (tile.ValueKind != JsonValueKind.Object) continue;
                    var accent = Text(tile, "accent");
                    tiles.Add(new JsonObject
                    {
                        ["title"] = Clean(Text(tile, "title"), 80),
                        ["content"] = Clean(Text(tile, "content"), 4000),
                        ["width"] = Math.Clamp(Number(tile, "width", 1), 1, 4),
                        ["height"] = Math.Clamp(Number(tile, "height", 1), 1, 3),
                        ["accent"] = accent is "info" or "success" or "warning" or "danger" ? accent : "neutral",
                    });
                }
            if (tiles.Count > 0) groups.Add(new JsonObject { ["title"] = Clean(Text(group, "title"), 80), ["tiles"] = tiles });
        }
        return groups;
    }

    private static List<(string Title, string Status, string Note)> ReadGoals(CompanyProfile company)
    {
        var result = new List<(string, string, string)>();
        if (string.IsNullOrWhiteSpace(company.GoalsJson)) return result;
        try
        {
            using var document = JsonDocument.Parse(company.GoalsJson);
            foreach (var goal in document.RootElement.EnumerateArray())
                result.Add((Text(goal, "title"), Text(goal, "status"), Text(goal, "note")));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException) { }
        return result;
    }

    private static JsonElement ParseOrEmpty(string json, string property)
    {
        if (!string.IsNullOrWhiteSpace(json))
            try
            {
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty(property, out var value)) return value.Clone();
            }
            catch (JsonException) { }
        return JsonSerializer.SerializeToElement(Array.Empty<object>());
    }

    private static string Snapshot(string root)
    {
        var lines = new List<string>();
        if (!Directory.Exists(root)) return "";
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0 && lines.Count < MaximumSnapshotFiles)
        {
            var folder = pending.Pop();
            try
            {
                // Links are not followed: what they point to is not part of the company's folder.
                foreach (var directory in Directory.EnumerateDirectories(folder))
                    if (!IgnoredFolders.Contains(Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase) && !IsLink(directory)
                        && !HarnessGuard.HiddenFolderNames.Contains(Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase)) pending.Push(directory);
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    if (lines.Count >= MaximumSnapshotFiles) break;
                    var info = new FileInfo(file);
                    lines.Add(string.Create(CultureInfo.InvariantCulture,
                        $"{Path.GetRelativePath(root, file).Replace('\\', '/')}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        return string.Join('\n', lines);
    }

    private static bool IsLink(string path)
    {
        try { return File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return true; }
    }

    private static Dictionary<string, string> ParseSnapshot(string snapshot)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var split = line.IndexOf('|', StringComparison.Ordinal);
            if (split > 0) result[line[..split]] = line[(split + 1)..];
        }
        return result;
    }

    /// <summary>Top two levels, short enough for a prompt.</summary>
    private static string Tree(string root)
    {
        var text = new StringBuilder();
        var count = 0;
        void Add(string folder, int depth)
        {
            try
            {
                foreach (var directory in Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
                {
                    var name = Path.GetFileName(directory);
                    if (IgnoredFolders.Contains(name, StringComparer.OrdinalIgnoreCase) || count >= 120 || IsLink(directory)
                        || HarnessGuard.HiddenFolderNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                    text.Append(' ', depth * 2).Append(name).Append("/\n");
                    count++;
                    if (depth < 1) Add(directory, depth + 1);
                }
                foreach (var file in Directory.EnumerateFiles(folder).Order(StringComparer.OrdinalIgnoreCase))
                {
                    if (count >= 120) { text.Append(' ', depth * 2).Append("…\n"); return; }
                    text.Append(' ', depth * 2).Append(Path.GetFileName(file)).Append('\n');
                    count++;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
        }
        if (Directory.Exists(root)) Add(root, 0);
        return text.ToString().TrimEnd();
    }

    private static void AppendPaths(StringBuilder text, string label, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return;
        text.Append("- ").Append(label).Append(": ").Append(string.Join(", ", paths.Take(30)));
        if (paths.Count > 30) text.Append(CultureInfo.InvariantCulture, $" und {paths.Count - 30} weitere");
        text.Append('\n');
    }

    /// <summary>
    /// The folder a site is hosted from: relative to the company folder, an absolute path in the company folder or in
    /// one of its released projects (which may lie anywhere), or a released project's name with an optional subfolder.
    /// Returns the full path and the name shown for it.
    /// </summary>
    internal async Task<(string Full, string Shown)> ResolveSiteRootAsync(CompanyProfile company, string root, CancellationToken cancellationToken)
    {
        var text = root.Trim();
        var projects = await ListProjectsAsync(company, cancellationToken).ConfigureAwait(false);
        if (Path.IsPathFullyQualified(text))
        {
            var full = Path.GetFullPath(text);
            if (IsInside(company.WorkspacePath, full))
                return (full, Path.GetRelativePath(company.WorkspacePath, full).Replace('\\', '/'));
            if (projects.FirstOrDefault(project => IsInside(project.WorkspacePath, full)) is { } owner)
                return (full, Shown(owner, full));
            throw new UnauthorizedAccessException("Die Webseite muss im Unternehmensordner oder in einem freigegebenen Projekt liegen. Gib den Ordner relativ zum Unternehmensordner, als absoluten Pfad eines freigegebenen Projekts oder als „Projektname/Unterordner“ an.");
        }
        var relative = text.Replace('\\', '/').Trim('/');
        var inCompany = Path.GetFullPath(Path.Combine(company.WorkspacePath, relative));
        if (IsInside(company.WorkspacePath, inCompany) && (relative.Length == 0 || Directory.Exists(inCompany)))
            return (inCompany, relative.Length == 0 ? "." : relative);
        // „Projektname/Unterordner“ of a released project outside the company folder.
        var first = relative.Split('/', 2);
        if (projects.FirstOrDefault(project => string.Equals(project.Name, first[0], StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(project.WorkspacePath)), first[0], StringComparison.OrdinalIgnoreCase)) is { } named)
        {
            var full = Path.GetFullPath(Path.Combine(named.WorkspacePath, first.Length > 1 ? first[1] : ""));
            if (!IsInside(named.WorkspacePath, full)) throw new UnauthorizedAccessException("Der Ordner verlässt das Projekt „" + named.Name + "“.");
            return (full, Shown(named, full));
        }
        if (!IsInside(company.WorkspacePath, inCompany))
            throw new UnauthorizedAccessException("Der Ordner verlässt den Unternehmensordner. Ein freigegebenes Projekt gibst du mit seinem absoluten Pfad oder als „Projektname/Unterordner“ an.");
        return (inCompany, relative);

        static string Shown(CompanyProject project, string full)
        {
            var inner = Path.GetRelativePath(project.WorkspacePath, full).Replace('\\', '/');
            return inner == "." ? project.Name : project.Name + "/" + inner;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var full = Normalize(path);
        var normalizedRoot = Normalize(root);
        return full.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string Limit(string diff) => diff.Length <= MaximumDiffCharacters ? diff
        : diff[..MaximumDiffCharacters] + "\n… (Diff gekürzt)";

    private static string Text(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String
            ? property.GetString() ?? "" : "";

    private static int Number(JsonElement value, string name, int fallback) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number)
            ? number : fallback;

    /// <summary>Text as it is stored: line breaks as line feeds (a text box separates lines with carriage returns), no other control characters.</summary>
    private static string Clean(string value, int maximum)
    {
        var lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var text = new string([.. lines.Where(static character => !char.IsControl(character) || character is '\n' or '\t')]).Trim();
        return text.Length <= maximum ? text : text[..maximum];
    }

    /// <summary>
    /// Forgets the company of a folder: its record with overview, goals, projects, orders and process entries, and its
    /// local website. The folder and its files stay. Returned are the fixed sessions of its projects (their history
    /// belongs to the company and is deleted by the caller) and the folders whose remembered knowledge was the
    /// company's: its own folder and the projects inside it. A project the owner brought in from elsewhere keeps the
    /// knowledge of the owner's own sessions. Adding the folder again starts a new, empty company on the same files.
    /// </summary>
    public async Task<CompanyReset?> ResetAsync(string workspace, CancellationToken cancellationToken = default)
    {
        var root = Normalize(workspace);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (await repository.FindByWorkspaceAsync(root, cancellationToken).ConfigureAwait(false) is not { } company) return null;
            var projects = await repository.ListProjectsAsync(company.Id, cancellationToken).ConfigureAwait(false);
            var inside = projects.Select(static project => project.WorkspacePath)
                .Where(path => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            if (_sites.TryRemove(company.Id, out var site)) await site.DisposeAsync().ConfigureAwait(false);
            await repository.DeleteAsync(company.Id, cancellationToken).ConfigureAwait(false);
            var reset = new CompanyReset(company,
                projects.Where(static project => project.SessionId is not null).Select(static project => project.SessionId!.Value).Distinct().ToArray(),
                [root, .. inside.Distinct(StringComparer.OrdinalIgnoreCase)]);
            Changed?.Invoke(root);
            return reset;
        }
        finally { _gate.Release(); }
    }

    /// <summary>A name is one line.</summary>
    private static string CleanLine(string value, int maximum) =>
        Clean(string.Join(' ', value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), maximum);

    public async ValueTask DisposeAsync()
    {
        foreach (var site in _sites.Values) await site.DisposeAsync().ConfigureAwait(false);
        _sites.Clear();
        _gate.Dispose();
    }
}

public sealed record CompanyFolderCheck(int FileCount, bool FirstCheck, IReadOnlyList<string> Added,
    IReadOnlyList<string> Changed, IReadOnlyList<string> Removed, string Tree)
{
    public bool HasChanges => Added.Count + Changed.Count + Removed.Count > 0;
}

/// <summary>Static file server of a company website. It listens on the loopback address only.</summary>
internal sealed class CompanySite : IAsyncDisposable
{
    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".htm"] = "text/html; charset=utf-8", [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8", [".mjs"] = "text/javascript; charset=utf-8", [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".ico"] = "image/x-icon", [".txt"] = "text/plain; charset=utf-8", [".xml"] = "application/xml",
        [".woff"] = "font/woff", [".woff2"] = "font/woff2", [".ttf"] = "font/ttf", [".mp4"] = "video/mp4", [".webm"] = "video/webm",
        [".mp3"] = "audio/mpeg", [".wasm"] = "application/wasm", [".pdf"] = "application/pdf", [".map"] = "application/json",
        [".md"] = "text/markdown; charset=utf-8", [".webmanifest"] = "application/manifest+json",
    };
    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private CompanySite(string root, string relativeRoot, HttpListener listener, int port)
    {
        Root = root;
        RelativeRoot = relativeRoot;
        Url = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/");
        Port = port;
        _listener = listener;
        _loop = Task.Run(ServeAsync);
    }

    public string Root { get; }
    public string RelativeRoot { get; }
    public string Url { get; }
    public int Port { get; }

    public static CompanySite Start(string root, string relativeRoot)
    {
        for (var attempt = 0; ; attempt++)
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            var listener = new HttpListener();
            listener.Prefixes.Add(string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{port}/"));
            try
            {
                listener.Start();
                return new CompanySite(CompanyService.Normalize(root), relativeRoot, listener, port);
            }
            catch (HttpListenerException) when (attempt < 4) { listener.Close(); }
        }
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync().ConfigureAwait(false); }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => RespondAsync(context));
        }
    }

    private async Task RespondAsync(HttpListenerContext context)
    {
        try
        {
            var response = context.Response;
            response.Headers["Cache-Control"] = "no-store";
            if (context.Request.HttpMethod is not ("GET" or "HEAD")) { response.StatusCode = 405; response.Close(); return; }
            var relative = Uri.UnescapeDataString(context.Request.Url?.AbsolutePath ?? "/").TrimStart('/');
            var path = Path.GetFullPath(Path.Combine(Root, relative));
            // Missum stays out of reach: no file behind a link into it, nothing of its renderer copy.
            if (!path.Equals(Root, StringComparison.OrdinalIgnoreCase)
                && !path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || relative.Split('/').Any(static segment => segment is ".git")
                || HarnessGuard.Default.IsBlocked(path))
            {
                await WriteTextAsync(response, 403, "Nicht freigegeben.").ConfigureAwait(false);
                return;
            }
            if (Directory.Exists(path)) path = Path.Combine(path, "index.html");
            else if (!File.Exists(path) && !Path.HasExtension(path) && File.Exists(path + ".html")) path += ".html";
            if (!File.Exists(path))
            {
                await WriteTextAsync(response, 404, "Diese Seite gibt es im Projekt noch nicht.").ConfigureAwait(false);
                return;
            }
            response.ContentType = ContentTypes.GetValueOrDefault(Path.GetExtension(path), "application/octet-stream");
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            response.ContentLength64 = file.Length;
            if (context.Request.HttpMethod == "GET") await file.CopyToAsync(response.OutputStream, _stop.Token).ConfigureAwait(false);
            response.Close();
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException
            or UnauthorizedAccessException or OperationCanceledException or ArgumentException or NotSupportedException)
        {
            try { context.Response.Abort(); } catch (Exception inner) when (inner is HttpListenerException or ObjectDisposedException or InvalidOperationException) { }
        }
    }

    private static async Task WriteTextAsync(HttpListenerResponse response, int status, string text)
    {
        var bytes = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=\"utf-8\"><title>Missum Unternehmen</title><p style=\"font-family:Segoe UI,sans-serif;margin:3rem\">{WebUtility.HtmlEncode(text)}</p>");
        response.StatusCode = status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        response.Close();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { _listener.Close(); } catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException) { }
        try { await _loop.ConfigureAwait(false); } catch (Exception exception) when (exception is not OutOfMemoryException) { }
        _stop.Dispose();
    }
}
