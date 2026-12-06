using System.Text.Json.Nodes;
using Missum.Core.Company;
using Missum.Core.Contracts;
using Missum.Core.Models;
using Missum.Infrastructure.Company;

namespace Missum.App.Services.Company;

/// <summary>An existing Missum project (sidebar project of a mode) the owner can approve for the company.</summary>
public sealed record CompanyProjectCandidate(string Mode, string Name, string Path);

/// <summary>The owner's approval of one project: mode, folder, rights and whether Missum may commit there.</summary>
public sealed record CompanyProjectBinding(string Mode, string Path, string Name, string Rights, bool Commit);

/// <summary>
/// The company works in the owner's existing Missum projects (ChatGPT, Codex, Claude Science, Claude Meetings) at
/// their own paths. An approved project is a „Bereich“ of the company, keyed by mode and folder (a sidebar
/// project disappears with its last session; the folder stays). Missum creates nothing in the projects on its own:
/// tasks open company sessions there, and new projects come only from the company's autonomy or the owner.
/// </summary>
public static class CompanyProjects
{
    public static string ModeTitle(string mode) => mode switch
    {
        "chatgpt" => "ChatGPT",
        "codex" => "Codex",
        "science" => "Claude Science",
        "meetings" => "Claude Meetings",
        _ => mode,
    };

    public static ChatMode ChatModeOf(string mode) => mode switch
    {
        "chatgpt" => ChatMode.General,
        "codex" => ChatMode.Coding,
        "science" => ChatMode.ClaudeScience,
        "meetings" => ChatMode.ClaudeMeetings,
        _ => throw new CompanyValidationException($"Unbekannter Modus „{mode}“. Erlaubt: {string.Join(", ", CompanyKinds.ProjectModes)}."),
    };

    public static string? ModeOf(ChatMode mode) => mode switch
    {
        ChatMode.General => "chatgpt",
        ChatMode.Coding => "codex",
        ChatMode.ClaudeScience => "science",
        ChatMode.ClaudeMeetings => "meetings",
        _ => null,
    };

    private static string Symbol(string mode) => mode switch
    {
        "chatgpt" => "idee",
        "science" => "labor",
        "meetings" => "kamera",
        _ => "code",
    };

    /// <summary>Meetings are read-only for the company: it reads notes, chat and transcripts, never prompts a live room.</summary>
    public static bool IsReadOnlyMode(string mode) => mode == "meetings";

    /// <summary>The owner's existing projects per mode (sidebar projects with a folder), for the approval list.</summary>
    public static async Task<IReadOnlyList<CompanyProjectCandidate>> CandidatesAsync(IChatRepository chats, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(chats);
        var result = new List<CompanyProjectCandidate>();
        foreach (var mode in CompanyKinds.ProjectModes)
        {
            foreach (var group in await chats.ListSessionGroupsAsync(ChatModeOf(mode), cancellationToken).ConfigureAwait(false))
            {
                if (string.IsNullOrWhiteSpace(group.WorkspacePath)) continue;
                var path = CompanyDirectory.Normalize(group.WorkspacePath);
                // A sidebar project whose folder is gone (e.g. deleted or moved) cannot be approved.
                if (!Directory.Exists(path)) continue;
                if (result.Any(item => item.Mode == mode && string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
                result.Add(new CompanyProjectCandidate(mode, group.Name, path));
            }
        }
        return result;
    }

    /// <summary>The approved projects (active Bereiche), as the policy and the operation use them.</summary>
    public static async Task<IReadOnlyList<CompanyObject>> BoundAsync(ICompanyLedger ledger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return (await ledger.ListAsync(CompanyKinds.Bereich, cancellationToken: cancellationToken).ConfigureAwait(false))
            .OrderBy(static item => CompanyKinds.ProjectModes.ToList().IndexOf(item.Text("modus") ?? "codex")).ThenBy(static item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Applies the owner's approval list: new approvals are created, withdrawn ones archived, returning ones
    /// restored, changed rights updated – each as an owner change in the journal. Meetings stay read-only, and
    /// the Missum application repository is never writable or committable for the company.
    /// </summary>
    public static async Task<IReadOnlyList<string>> SetBindingsAsync(ICompanyLedger ledger, IReadOnlyList<CompanyProjectBinding> bindings, string? protectedRepository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(bindings);
        var owner = CompanyActor.Owner;
        var changes = new List<string>();
        var existing = await ledger.ListAsync(CompanyKinds.Bereich, includeArchived: true, cancellationToken: cancellationToken).ConfigureAwait(false);
        foreach (var requested in bindings)
        {
            var path = CompanyDirectory.Normalize(requested.Path);
            if (!Directory.Exists(path) || CompanyPolicy.Denied(path))
                throw new CompanyValidationException($"Den Projektordner {path} gibt es nicht oder er ist gesperrt.");
            _ = ChatModeOf(requested.Mode);
            var locked = IsReadOnlyMode(requested.Mode) || CompanyPolicy.IsUnder(path, protectedRepository);
            var rights = locked ? "lesen" : requested.Rights == "lesen" ? "lesen" : "voll";
            var commit = !locked && rights == "voll" && requested.Commit && requested.Mode is "codex" or "science";
            var current = existing.FirstOrDefault(item => item.Text("modus") == requested.Mode && string.Equals(item.Text("pfad"), path, StringComparison.OrdinalIgnoreCase));
            if (current is null)
            {
                await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Bereich, requested.Name, new JsonObject
                {
                    ["pfad"] = path, ["modus"] = requested.Mode, ["rechte"] = rights, ["commit"] = commit,
                    ["gruppe"] = ModeTitle(requested.Mode), ["symbol"] = Symbol(requested.Mode),
                }, Rationale: "Vom Inhaber für die Firma freigegeben"), owner, cancellationToken).ConfigureAwait(false);
                changes.Add(requested.Name + " freigegeben");
                continue;
            }
            var data = new JsonObject();
            if (current.Text("rechte") != rights) data["rechte"] = rights;
            if (current.Flag("commit") != commit) data["commit"] = commit;
            if (current.Archived || data.Count > 0)
            {
                await ledger.UpdateAsync(new CompanyUpdateRequest(current.Id, Restore: current.Archived, Data: data.Count > 0 ? data : null,
                    Rationale: current.Archived ? "Vom Inhaber wieder freigegeben" : "Rechte vom Inhaber geändert"), owner, cancellationToken).ConfigureAwait(false);
                changes.Add(current.Title + (current.Archived ? " wieder freigegeben" : " geändert"));
            }
        }
        foreach (var current in existing.Where(static item => !item.Archived))
        {
            if (bindings.Any(item => item.Mode == current.Text("modus") && string.Equals(CompanyDirectory.Normalize(item.Path), current.Text("pfad"), StringComparison.OrdinalIgnoreCase))) continue;
            await ledger.UpdateAsync(new CompanyUpdateRequest(current.Id, Archive: true, Rationale: "Freigabe vom Inhaber entzogen"), owner, cancellationToken).ConfigureAwait(false);
            changes.Add(current.Title + " entzogen");
        }
        return changes;
    }

    /// <summary>Folder of a mode in the company repository: „ChatGPT“, „Codex“ or „Claude Science“.</summary>
    public static string ModeFolder(string mode) => ModeTitle(mode);

    /// <summary>A folder name from a project name: the name itself without characters Windows does not allow.</summary>
    public static string FolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        cleaned = string.Join(' ', cleaned.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (cleaned.Length > 80) cleaned = cleaned[..80].TrimEnd('.', ' ');
        return cleaned.Length == 0 ? "Projekt" : cleaned;
    }

    /// <summary>
    /// Creates a new project for the company in its company repository (the folder of the mode's project):
    /// &lt;Repository&gt;\&lt;ChatGPT|Codex|Claude Science&gt;\&lt;Projektname&gt;, approved with full rights and without
    /// commits. The company session in it is created right after the approval.
    /// </summary>
    public static async Task<CompanyObject> CreateAsync(ICompanyLedger ledger, string mode, string name, string? purpose, CompanyActor actor, string rationale, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (IsReadOnlyMode(mode)) throw new CompanyValidationException("Meetings-Projekte legt nur der Inhaber an; die Firma liest Meetings nur.");
        _ = ChatModeOf(mode);
        if (string.IsNullOrWhiteSpace(name)) throw new CompanyValidationException("Ein neues Projekt braucht einen Namen.");
        var home = CompanyDirectory.ReadDescriptor(ledger.DirectoryPath)?.Headquarters
            ?? throw new CompanyValidationException("Die Firma hat kein Unternehmens-Repository.");
        if (!Directory.Exists(home)) throw new CompanyValidationException($"Das Unternehmens-Repository {home} gibt es nicht.");
        var folder = Path.Combine(home, ModeFolder(mode), FolderName(name));
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
            throw new CompanyValidationException($"Den Ordner {folder} gibt es schon und er ist nicht leer. Wähle einen anderen Namen.");
        Directory.CreateDirectory(folder);
        var data = new JsonObject
        {
            // No „commit“ field: commits stay off until the owner allows them (only the owner or Missum may set it).
            ["pfad"] = CompanyDirectory.Normalize(folder), ["modus"] = mode, ["rechte"] = "voll",
            ["gruppe"] = ModeTitle(mode), ["symbol"] = Symbol(mode),
        };
        if (!string.IsNullOrWhiteSpace(purpose)) data["zweck"] = purpose.Trim();
        var created = await ledger.CreateAsync(new CompanyCreateRequest(CompanyKinds.Bereich, name.Trim(), data, Rationale: rationale), actor, cancellationToken).ConfigureAwait(false);
        return created.Value;
    }
}
