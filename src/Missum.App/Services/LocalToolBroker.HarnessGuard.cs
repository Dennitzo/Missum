using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Missum.Ai.Contracts;
using Missum.Core.Coding;
using Missum.Core.Company;
using Missum.Core.Extensions;
using Missum.Core.Models;
using Missum.Core.Security;

namespace Missum.App.Services;

/// <summary>
/// The Missum lock for everything a company starts: its orchestrator (sessions of the mode „Unternehmen“) and the
/// fixed sessions of its projects. Missum's own folders (repository, copies, worktrees, program and data folders)
/// stay unreadable, unlisted and unchanged for every tool call: each path a call names (files, folders, the program
/// of a command, paths in its arguments) is checked. Commands themselves run in the normal environment, as in the
/// other modes; that they stay away from Missum is the session's instruction and the skill's rule. Tools that act
/// on the whole machine (self-improvement, desktop control, extension hosts) are not available. Every other session
/// of the user is unaffected. Refusals are neutral.
/// </summary>
public sealed partial class LocalToolBroker
{
    // Text a tool writes or passes on (file content, an order's prompt, the company's notes) is not a path it opens.
    private static readonly HashSet<string> ContentArguments = new(StringComparer.Ordinal)
    {
        "content", "oldText", "newText", "edits", "prompt", "summary", "ziel", "goal", "goals", "groups", "note", "title", "name",
    };

    // The orchestrator reads, plans and gives orders; writing and commands belong to the projects (company.delegate).
    // The same list the server keeps a company run to (it offers nothing else besides the company tools).
    private static IReadOnlySet<string> OrchestratorTools => CompanyToolContracts.OrchestratorClientTools;

    [GeneratedRegex(@"\b(?:https?|wss?|ftp)://[^\s""'<>)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WebAddress();

    // Markdown links and images "](target)", reference definitions "[id]: target" and HTML src/href attributes.
    [GeneratedRegex(@"\]\(\s*(?:<(?<target>[^>\r\n]+)>|(?<target>(?:\\.|[^\s()\\]|\([^()\r\n]*\))+))|^[ ]{0,3}\[[^\]\r\n]+\]:\s*<?(?<target>[^\s>]+)|\b(?:src|href)\s*=\s*(?:""(?<target>[^""\r\n]*)""|'(?<target>[^'\r\n]*)'|(?<target>[^\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ManuscriptTarget();

    /// <summary>The files and addresses a manuscript refers to (links, images, HTML sources), without its prose and formulas.</summary>
    internal static string[] ManuscriptTargets(string text) =>
        [.. ManuscriptTarget().Matches(text).Select(static match => match.Groups["target"].Value.Trim())
            .Where(static target => target.Length > 0 && !target.StartsWith('#')).Distinct(StringComparer.Ordinal)];

    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<int, DateTime>> _guardedWindows = new();
    private readonly ConcurrentDictionary<string, CompanySite> _previewSites = new(StringComparer.OrdinalIgnoreCase);

    private static HarnessGuard Guard => HarnessGuard.Default;

    /// <summary>A run behind the Missum lock: the company's orchestrator or the fixed session of one of its projects.</summary>
    private sealed record GuardedRun(bool IsOrchestrator, CompanyScope? Scope, string? Workspace);

    /// <summary>The lock of a session's run, or null for every session the company did not start.</summary>
    private async Task<GuardedRun?> FindGuardedRunAsync(Guid sessionId, string? codingWorkspacePath, CancellationToken cancellationToken)
    {
        var session = await chats.GetSessionAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var supplied = string.IsNullOrWhiteSpace(codingWorkspacePath) ? null : Path.GetFullPath(codingWorkspacePath);
        if (session is null)
        {
            // A session deleted during its run: a company folder keeps the strictest lock.
            return supplied is not null && companies is not null && await companies.FindAsync(supplied, cancellationToken).ConfigureAwait(false) is not null
                ? new GuardedRun(true, null, supplied) : null;
        }
        var scope = companies is null ? null : await companies.FindScopeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (scope is null && session.ChatMode != ChatMode.Company) return null;
        var workspace = supplied ?? (string.IsNullOrWhiteSpace(session.CodingWorkspacePath) ? null : Path.GetFullPath(session.CodingWorkspacePath));
        return new GuardedRun(session.ChatMode == ChatMode.Company, scope, workspace);
    }

    /// <summary>
    /// The neutral refusal of a tool call of a company run, or null when it may run (with the isolation the executors
    /// add). Checked before anything of the tool runs.
    /// </summary>
    private async Task<ClientToolResult?> RefuseGuardedAsync(ToolProposal proposal, GuardedRun run, CancellationToken cancellationToken)
    {
        var name = proposal.Name;
        if (name.StartsWith("selfimprovement.", StringComparison.OrdinalIgnoreCase) || name.StartsWith("computer.", StringComparison.Ordinal))
            return Refused(proposal, "Dieses Werkzeug ist in Unternehmensläufen nicht verfügbar.");
        if (run.IsOrchestrator && !CompanyTools.IsCompanyTool(name) && !OrchestratorTools.Contains(name))
            return Refused(proposal, "Der Unternehmenslauf liest, plant und beauftragt nur. Schreiben, Befehle und Werkzeuge der Modi übernehmen die Projekte: "
                + "beauftrage sie mit company.delegate oder lege mit company.createproject ein eigenes an.");
        // Extension hosts (Blender, Unreal, …) act outside the project folder, where no path check reaches.
        if (extensionActions?.TryGetToolByModelName(name, out var extension) == true && extension is not null
            && !extension.ActionId.StartsWith("builtin.", StringComparison.Ordinal))
            return Refused(proposal, "Erweiterungswerkzeuge sind in Unternehmensläufen nicht verfügbar.");
        if (run.Workspace is not { } workspace || !await Task.Run(() => Guard.IsUsableFolder(workspace), cancellationToken).ConfigureAwait(false))
            return Denied(proposal);
        if (Guard.FirstBlocked(proposal.Arguments, workspace, ContentArguments) is not null) return Denied(proposal);
        if (name == BuiltInExtensionCatalog.BrowserUseToolName && proposal.Arguments.ValueKind == JsonValueKind.Object
            && (proposal.Arguments.EnumerateObject().Any(property => property.Value.ValueKind == JsonValueKind.String
                && WebAddress().Matches(property.Value.GetString()!).Any(match => !IsAllowedAddress(match.Value)))
                || StringArgument(proposal.Arguments, "startUrl") is { Length: > 0 } start && !IsAllowedAddress(start)))
            return Denied(proposal);
        if (name == WorkspaceTools.Open && StringArgument(proposal.Arguments, "path") is { } opened
            && Path.GetExtension(opened).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return Refused(proposal, "workspace.open startet in Unternehmenssitzungen keine Programme. Befehle laufen über coding.command.");
        if (name == ClientToolNames.SciencePublicationBuild)
        {
            // The renderer reads the manuscript's links on the host: none may lead into Missum.
            var manuscript = Path.Combine(workspace, "Publikation.md");
            Guard.Demand(manuscript);
            if (File.Exists(manuscript))
            {
                var text = await File.ReadAllTextAsync(manuscript, cancellationToken).ConfigureAwait(false);
                // Only what the renderer can follow counts. Prose and formulas are not paths: "$a:\mathbb{R}$"
                // reads like a drive path and refused every build of a mathematical manuscript.
                var targets = ManuscriptTargets(text);
                if (targets.Any(static target => target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    || targets.Chunk(256).Any(part => Guard.FirstBlocked(JsonSerializer.SerializeToElement(part), workspace) is not null))
                    return Denied(proposal);
            }
        }
        return null;
    }

    /// <summary>A web address a company's browser may open: the web, or the company's own local website.</summary>
    private bool IsAllowedAddress(string address)
    {
        if (address.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return !Guard.IsBlocked(address);
        if (!Uri.TryCreate(address.TrimEnd('.', ',', ';', ':'), UriKind.Absolute, out var uri)) return true;
        if (uri.Scheme is not ("http" or "https" or "ws" or "wss" or "ftp")) return false;
        if (!IsLocalHost(uri.Host)) return true;
        // Loopback reaches Missum's own services (gateway, runtime); only the company's website and previews are open.
        return (companies?.SitePorts.Contains(uri.Port) ?? false) || _previewSites.Values.Any(site => site.Port == uri.Port);
    }

    private static bool IsLocalHost(string host)
    {
        var name = host.Trim('[', ']').TrimEnd('.');
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!IPAddress.TryParse(name, out var address)) return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return true;
        try
        {
            return Dns.GetHostAddresses(Dns.GetHostName()).Any(local => local.Equals(address));
        }
        catch (System.Net.Sockets.SocketException) { return true; }
    }

    /// <summary>After browser.use: a run that visited a blocked place returns nothing of what it saw.</summary>
    private ClientToolResult GuardBrowserResult(ToolProposal proposal, ClientToolResult result)
    {
        if (result.Result is not { ValueKind: JsonValueKind.Object } payload) return result;
        var visited = new List<string>();
        if (payload.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Array)
            visited.AddRange(urls.EnumerateArray().Where(static url => url.ValueKind == JsonValueKind.String).Select(static url => url.GetString()!));
        if (payload.TryGetProperty("finalUrl", out var final) && final.ValueKind == JsonValueKind.String) visited.Add(final.GetString()!);
        return visited.All(IsAllowedAddress) ? result : Denied(proposal);
    }

    /// <summary>
    /// The coding and research executors of a company session: every path a tool call names passes the lock. Their
    /// commands run in the normal environment, like in the other modes.
    /// </summary>
    private static CodingIsolation? IsolationFor(GuardedRun? run) => run is null ? null : new CodingIsolation(Guard);

    /// <summary>
    /// Workspace tools of a project session: paths through the lock, previews from a local server of the project
    /// (a page served over http cannot load files from elsewhere), and only the windows this session opened.
    /// </summary>
    private WorkspaceToolGuard? WorkspaceGuardFor(GuardedRun? run, Guid sessionId)
    {
        if (run is null) return null;
        var opened = _guardedWindows.GetOrAdd(sessionId, static _ => new ConcurrentDictionary<int, DateTime>());
        return new WorkspaceToolGuard(Guard,
            target => target.ProcessId != 0 && target.ProcessId != Environment.ProcessId && opened.TryGetValue(target.ProcessId, out var started)
                && StartTime(target.ProcessId) == started,
            process => { if (StartTime(process.Id) is { } started) opened[process.Id] = started; },
            file => PreviewAddress(run.Workspace!, file));
    }

    private static DateTime? StartTime(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return process.StartTime;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    private string PreviewAddress(string workspace, string file)
    {
        var root = Path.TrimEndingDirectorySeparator(workspace);
        var site = _previewSites.GetOrAdd(root, static folder => CompanySite.Start(folder, "."));
        var relative = Path.GetRelativePath(site.Root, file).Replace('\\', '/');
        return site.Url + string.Join('/', relative.Split('/').Select(Uri.EscapeDataString));
    }

    /// <summary>memory.sessions.search in a company run: only the company's own sessions are searched.</summary>
    private async Task<IReadOnlySet<Guid>?> CompanySessionsAsync(GuardedRun? run, CancellationToken cancellationToken)
    {
        if (run is null) return null;
        if (companies is null || run.Scope is not { } scope) return new HashSet<Guid>();
        var sessions = (await companies.ListFixedSessionsAsync(scope.Company, cancellationToken).ConfigureAwait(false)).ToHashSet();
        foreach (var session in await chats.ListSessionsAsync(ChatMode.Company, null, cancellationToken).ConfigureAwait(false))
            if (session.CodingWorkspacePath is { Length: > 0 } folder
                && string.Equals(CompanyService.Normalize(folder), scope.Company.WorkspacePath, StringComparison.OrdinalIgnoreCase))
                sessions.Add(session.Id);
        return sessions;
    }

    private static string? StringArgument(JsonElement arguments, string name) =>
        arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static ClientToolResult Denied(ToolProposal proposal) =>
        Result(proposal, "failed", new { failed = true, available = false }, "client.tool_failed", HarnessGuard.DeniedMessage);

    private static ClientToolResult Refused(ToolProposal proposal, string message) =>
        Result(proposal, "failed", new { failed = true, available = false }, "client.tool_failed", message);
}
