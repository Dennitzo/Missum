using System.Text.Json;
using System.Text.Json.Nodes;

namespace Missum.Core.Company;

/// <summary>A registered work area of the company (sidebar entry with a folder).</summary>
public sealed record CompanyArea(string Id, string Name, string Path, string Rights, string? Mode);

/// <summary>Everything the policy needs to judge one tool call of a company session.</summary>
public sealed record CompanyPolicyContext(
    bool IsManagementPlanning,
    CompanyArea? Area,
    IReadOnlyList<CompanyArea> Areas,
    string? ProtectedRepository,
    bool Unattended,
    string? CompanyRecordFolder = null,
    string? ApplicationFolder = null,
    IReadOnlyCollection<string>? Grants = null,
    int Autonomy = 1);

/// <summary>
/// Why a tool call of a company run was refused. <paramref name="Permission"/> is set when the owner can allow
/// it: Missum then files a request in the owner's inbox instead of blocking for good, and the same call passes
/// once the owner agreed. Without it the rule is one the owner fixed for the mode (secrets, the Missum
/// application, the company record, the website's publication path).
/// </summary>
public sealed record CompanyPolicyRefusal(string Reason, string? Permission = null, string? Request = null);

/// <summary>
/// Enforces the governance of the mode „Unternehmensführung“ at execution time (plan section 7), independent
/// of what the prompt says. Default deny: only the listed client tools are available to company runs. The
/// management never writes files or runs programs; task runs write only in their own area, the Missum
/// application stays read-only, secrets are never read, linked folders are never followed for writing, and
/// commands are limited to a few interpreters without inline code. Returns null when the call is allowed,
/// otherwise the German reason that goes back to the model. Rules the owner can lift come with a permission key:
/// instead of blocking, Missum asks the owner (request in the inbox), and once he agreed the call passes.
/// </summary>
/// <remarks>
/// A script the model writes into its area can still do anything the user account may do when it runs. The
/// policy closes the direct routes (inline code, foreign scripts, write-capable git, hooks, links); complete
/// containment needs operating-system isolation of the run.
/// </remarks>
public static class CompanyPolicy
{
    private static readonly string[] DeniedSegments =
    [
        ".ssh", ".gnupg", ".aws", ".azure", ".docker", ".kube", "cdp-profile-", "chrome-profile", "user data",
    ];

    private static readonly string[] DeniedNames =
    [
        ".env", "id_rsa", "id_ed25519", "credentials", "credentials.json", "secrets.json", "login data", "cookies", "web data", "local state",
        "settings.local.json", ".git-credentials", ".npmrc", ".pypirc", ".netrc", "_netrc", "stored_tokens",
    ];

    private static readonly string[] DeniedExtensions = [".pem", ".pfx", ".p12", ".key", ".kdbx"];

    /// <summary>
    /// Never in a company session: Missum's own source stays read-only, the company record is the only memory, and
    /// the owner's own chats stay invisible (the company reads project files instead).
    /// </summary>
    private static readonly string[] AlwaysRefused =
    [
        "memory.notes", "memory.sessions.search", "selfimprovement.build", "selfimprovement.status", "selfimprovement.apply",
    ];

    /// <summary>Control of the owner's desktop and programs: only when the owner works in the session himself.</summary>
    private static readonly string[] OwnerPresentOnly = ["computer.observe", "computer.act", "computer.use", "browser.use", "workspace.open"];

    /// <summary>Workspace tools of Codex that company runs use automatically (documents work in the session, images in the area).</summary>
    private static readonly string[] WorkspaceTools =
    [
        "document.read", "document.create", "documents.list", "documents.search", "documents.readPages", "image.input", "image.edit", "image.generate",
    ];

    /// <summary>Client tools a company task run may use. Everything else is refused.</summary>
    private static readonly string[] TaskTools =
    [
        "coding.list", "coding.search", "coding.read", "coding.gitDiff", "coding.write", "coding.edit", "coding.undo", "coding.command",
        "coding.readOutput", "coding.evidence", "coding.searchRunEvidence", "coding.searchHistory", "coding.searchKnowledge", "coding.updatePlan",
        "coding.renderHtml", "coding.process", "math.evaluate", "math.lean", "math.formalProof", "web.search", "web.fetch", "science.buildPublication",
        .. WorkspaceTools,
    ];

    /// <summary>Client tools of the management's planning runs: reading and research only.</summary>
    private static readonly string[] PlanningTools =
    [
        "coding.list", "coding.search", "coding.read", "coding.gitDiff", "coding.evidence", "coding.searchRunEvidence", "coding.searchHistory",
        "coding.searchKnowledge", "coding.updatePlan", "math.evaluate", "web.search", "web.fetch",
        "document.read", "document.create", "documents.list", "documents.search", "documents.readPages", "image.input", "image.generate",
    ];

    private static readonly string[] AllowedExecutables = ["python", "python.exe", "py", "py.exe", "node", "node.exe", "lake", "lake.exe", "lean", "lean.exe", "git", "git.exe", "dotnet", "dotnet.exe"];

    private static readonly string[] ReadOnlyGitCommands = ["status", "diff", "log", "show", "ls-files", "rev-parse", "blame", "grep"];

    /// <summary>Git options that write files or start programs even under a read-only subcommand.</summary>
    private static readonly string[] DangerousGitOptions = ["--output", "-o", "--open-files-in-pager", "--ext-diff", "--no-index", "--exec", "--upload-pack", "--receive-pack"];

    private static readonly string[] WritingTools = ["coding.write", "coding.edit", "coding.undo", "image.edit"];

    private static readonly string[] PathTools =
        ["coding.list", "coding.search", "coding.read", "coding.gitDiff", "coding.renderHtml", "coding.write", "coding.edit", "coding.undo", "image.input", "image.edit"];

    public static string? Check(CompanyPolicyContext context, string toolName, JsonElement arguments, string? workspace) =>
        Evaluate(context, toolName, arguments, workspace)?.Reason;

    public static CompanyPolicyRefusal? Evaluate(CompanyPolicyContext context, string toolName, JsonElement arguments, string? workspace)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        // Autonomy level 2: the company decides about its tools itself. The only fixed line is Missum itself –
        // its repository and application stay read-only, and its own record is written only through company.*.
        if (context.Autonomy >= 2) return CheckFullAutonomy(context, toolName, arguments, workspace) is { } missumRule ? Hard(missumRule) : null;
        if (AlwaysRefused.Contains(toolName, StringComparer.OrdinalIgnoreCase))
            return Hard($"{toolName} ist in der Unternehmensführung nicht erlaubt: Das Missum-Repository bleibt nur lesbar, und die Firmenakte ist das einzige Gedächtnis der Firma.");
        if (toolName.StartsWith("company.", StringComparison.Ordinal) || toolName.StartsWith("site.", StringComparison.Ordinal))
            return null;
        if (!context.Unattended) return CheckOwnerPresent(context, toolName, arguments, workspace) is { } ownerRule ? Hard(ownerRule) : null;
        var ownerTool = OwnerPresentOnly.Contains(toolName, StringComparer.OrdinalIgnoreCase)
            || toolName.StartsWith("blender.", StringComparison.Ordinal) || toolName.StartsWith("unreal.", StringComparison.Ordinal);
        if (ownerTool && Ask(context, "werkzeug:" + toolName, $"{toolName} (Desktop, Browser oder Programme) im selbstständigen Betrieb verwenden",
                $"{toolName} steuert Desktop, Browser oder Programme und läuft im selbstständigen Betrieb nur mit Zustimmung des Inhabers.") is { } desktop)
            return desktop;
        if (toolName == "image.input" && arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("operation", out var operation)
            && operation.ValueKind == JsonValueKind.String && operation.GetString() is "windows" or "capture"
            && Ask(context, "werkzeug:image.input:aufnahme", "Bildschirm- und Fensteraufnahmen im selbstständigen Betrieb",
                "Bildschirm- und Fensteraufnahmen brauchen im selbstständigen Betrieb die Zustimmung des Inhabers.") is { } capture)
            return capture;

        if (context.IsManagementPlanning && !PlanningTools.Contains(toolName, StringComparer.Ordinal))
        {
            return Hard(WritingTools.Contains(toolName, StringComparer.Ordinal) || toolName is "coding.command" or "science.buildPublication"
                ? "Die Geschäftsführung schreibt keine Dateien und startet keine Programme. Lege dafür eine Aufgabe mit company.task an; Missum führt sie im passenden Bereich aus."
                : $"{toolName} steht der Geschäftsführung nicht zur Verfügung. Sie plant mit den company.*-Werkzeugen, liest und recherchiert.");
        }
        if (!context.IsManagementPlanning && !ownerTool && !TaskTools.Contains(toolName, StringComparer.Ordinal)
            && Ask(context, "werkzeug:" + toolName, $"Werkzeug {toolName} in Firmenläufen verwenden",
                $"{toolName} ist in Firmenläufen nicht vorgesehen und braucht die Zustimmung des Inhabers.") is { } tool)
            return tool;

        if (PathTools.Contains(toolName, StringComparer.Ordinal))
            return CheckPath(context, toolName, arguments, workspace);
        if (toolName is "coding.command" or "coding.process")
            return CheckCommand(context, arguments, workspace);
        if (toolName == "science.buildPublication" && !string.IsNullOrWhiteSpace(workspace)
            && (context.Area is null || !IsUnder(workspace, context.Area.Path) || context.Area.Rights == "lesen")
            && Ask(context, "schreiben:" + workspace, $"Publikation in {Display(workspace)} erzeugen",
                "Publikationen entstehen im eigenen, beschreibbaren Bereich; hier braucht es die Zustimmung des Inhabers.") is { } publication)
            return publication;
        return null;
    }

    private static CompanyPolicyRefusal Hard(string reason) => new(reason);

    /// <summary>Autonomy level 2: everything except changes to Missum (repository, application, the record's files).</summary>
    private static string? CheckFullAutonomy(CompanyPolicyContext context, string toolName, JsonElement arguments, string? workspace)
    {
        if (toolName is "selfimprovement.build" or "selfimprovement.apply")
            return $"{toolName} ändert Missum selbst; das Missum-Repository bleibt für die Unternehmensführung nur lesbar.";
        if (toolName is "coding.command" or "coding.process")
        {
            var directory = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("workingDirectory", out var cwd) && cwd.ValueKind == JsonValueKind.String
                ? Resolve(workspace, cwd.GetString()) : workspace;
            if (IsUnder(directory, context.ProtectedRepository) || IsUnder(directory, context.ApplicationFolder))
                return "Im Missum-Repository und im Anwendungsordner werden keine Befehle ausgeführt; das Missum-Repository bleibt nur lesbar.";
            return null;
        }
        if (!WritingTools.Contains(toolName, StringComparer.Ordinal)) return null;
        var raw = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        var target = Resolve(workspace, raw);
        if (IsUnder(target, context.ProtectedRepository) || IsUnder(target, context.ApplicationFolder))
            return "Das Missum-Repository und die Missum-Anwendung sind für die Unternehmensführung nur lesbar.";
        if (IsUnder(target, context.CompanyRecordFolder))
            return "Die Firmenakte gehört Missum und wird nur über die company.*-Werkzeuge geschrieben.";
        return null;
    }

    /// <summary>A rule the owner can lift: refused with a permission key unless the owner already agreed to it.</summary>
    private static CompanyPolicyRefusal? Ask(CompanyPolicyContext context, string permission, string request, string reason) =>
        Granted(context, permission) ? null : new CompanyPolicyRefusal(reason, permission, request);

    /// <summary>
    /// True when the owner agreed to this permission. Folder permissions (lesen:, schreiben:, befehle:) also
    /// cover everything below the agreed folder.
    /// </summary>
    public static bool Granted(CompanyPolicyContext context, string permission)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Grants is not { Count: > 0 } grants) return false;
        if (grants.Contains(permission, StringComparer.OrdinalIgnoreCase)) return true;
        var colon = permission.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0) return false;
        var kind = permission[..(colon + 1)];
        var folder = permission[(colon + 1)..];
        if (!System.IO.Path.IsPathFullyQualified(folder)) return false;
        return grants.Any(grant => grant.StartsWith(kind, StringComparison.OrdinalIgnoreCase) && grant.Length > kind.Length
            && System.IO.Path.IsPathFullyQualified(grant[kind.Length..]) && IsUnder(folder, grant[kind.Length..]));
    }

    /// <summary>The folder a path permission is asked for: the folder itself, or the folder of a file.</summary>
    private static string Folder(string path) =>
        Directory.Exists(path) ? System.IO.Path.TrimEndingDirectorySeparator(path) : System.IO.Path.GetDirectoryName(path) ?? path;

    /// <summary>
    /// The owner works in the session himself: Codex rules with all tools, including desktop and browser control.
    /// What stays is what the owner decided for the mode: the Missum application and the company record are never
    /// written by a run, secrets are never read, and the website's generator, design and published content are
    /// changed only through the publication path.
    /// </summary>
    private static string? CheckOwnerPresent(CompanyPolicyContext context, string toolName, JsonElement arguments, string? workspace)
    {
        if (toolName is "coding.command" or "coding.process")
        {
            var directory = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("workingDirectory", out var cwd) && cwd.ValueKind == JsonValueKind.String
                ? Resolve(workspace, cwd.GetString()) : workspace;
            if (IsUnder(directory, context.ProtectedRepository) || IsUnder(directory, context.ApplicationFolder) || IsUnder(directory, context.CompanyRecordFolder))
                return "Im Missum-Anwendungsrepository und in der Firmenakte werden keine Befehle ausgeführt.";
            return null;
        }
        if (!PathTools.Contains(toolName, StringComparer.Ordinal)) return null;
        var raw = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String ? path.GetString() : null;
        var target = Resolve(workspace, raw);
        if (target is null) return raw is null ? null : "Der Pfad ist ungültig.";
        if (Denied(target)) return $"Zugriff auf {Display(target)} ist gesperrt (Zugangsdaten, Browserprofile oder Schlüssel).";
        if (IsUnder(target, context.CompanyRecordFolder)) return "Die Firmenakte ist nur über die company.*-Werkzeuge zugänglich.";
        if (!WritingTools.Contains(toolName, StringComparer.Ordinal)) return null;
        if (IsUnder(target, context.ProtectedRepository) || IsUnder(target, context.ApplicationFolder))
            return "Die Missum-Anwendung und ihr Repository sind für die Unternehmensführung nur lesbar.";
        var area = context.Areas.FirstOrDefault(item => IsUnder(target, item.Path));
        if (area is not null && area.Rights == "lesen") return $"Der Bereich {area.Name} ist nur lesbar.";
        return area is null ? null : SiteFileProblem(target, area.Path, toolName, arguments);
    }

    private static CompanyPolicyRefusal? CheckPath(CompanyPolicyContext context, string toolName, JsonElement arguments, string? workspace)
    {
        var raw = arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
            ? path.GetString() : null;
        var target = Resolve(workspace, raw);
        if (target is null) return raw is null ? null : Hard("Der Pfad ist ungültig.");
        if (Denied(target)) return Hard($"Zugriff auf {Display(target)} ist gesperrt (Zugangsdaten, Browserprofile oder Schlüssel).");
        if (IsUnder(target, context.CompanyRecordFolder))
            return Hard("Die Firmenakte ist nur über die company.*-Werkzeuge zugänglich.");
        var writing = WritingTools.Contains(toolName, StringComparer.Ordinal);
        if (!writing)
        {
            var root = context.Areas.FirstOrDefault(item => IsUnder(target, item.Path))?.Path
                ?? (IsUnder(target, workspace) ? workspace : IsUnder(target, context.ProtectedRepository) ? context.ProtectedRepository : null);
            if (root is null)
                return Ask(context, "lesen:" + Folder(target), $"Lesen in {Display(Folder(target))} (außerhalb der freigegebenen Projekte)",
                    $"Lesen außerhalb der registrierten Bereiche braucht die Zustimmung des Inhabers: {Display(target)}.");
            if (CrossesLink(target, root)) return Hard("Verknüpfte Ordner (Junctions, symbolische Links) werden in Firmenläufen nicht verfolgt.");
            return null;
        }

        if (IsUnder(target, context.ProtectedRepository) || IsUnder(target, context.ApplicationFolder))
            return Hard("Die Missum-Anwendung und ihr Repository sind für die Unternehmensführung nur lesbar.");
        var area = context.Area;
        var own = area is not null && IsUnder(target, area.Path);
        var home = own ? area : context.Areas.FirstOrDefault(item => IsUnder(target, item.Path));
        if (!own && Ask(context, "schreiben:" + Folder(target), $"Schreiben in {Display(Folder(target))} (außerhalb des eigenen Bereichs)",
                $"Schreiben außerhalb des zugewiesenen Bereichs{(area is null ? string.Empty : " (" + area.Name + ")")} braucht die Zustimmung des Inhabers.") is { } outside)
            return outside;
        if (home is { Rights: "lesen" } && Ask(context, "schreiben:" + home.Path, $"Schreiben im nur lesbaren Bereich {home.Name}",
                $"Der Bereich {home.Name} ist nur lesbar; Schreiben braucht die Zustimmung des Inhabers.") is { } readOnly)
            return readOnly;
        if (CrossesLink(target, home?.Path ?? Folder(target))) return Hard("In verknüpfte Ordner (Junctions, symbolische Links) wird nicht geschrieben.");
        if (target.Replace('/', '\\').Split('\\').Any(static segment => segment.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return Hard("Das Git-Verzeichnis gehört Missum; Hooks und Konfiguration werden nicht verändert.");
        return home is not null && SiteFileProblem(target, home.Path, toolName, arguments) is { } site ? Hard(site) : null;
    }

    private static CompanyPolicyRefusal? CheckCommand(CompanyPolicyContext context, JsonElement arguments, string? workspace)
    {
        if (context.IsManagementPlanning) return Hard("Die Geschäftsführung startet keine Programme. Lege dafür eine Aufgabe mit company.task an.");
        var area = context.Area;
        if (area is null) return Hard("Befehle laufen nur in Aufgabenläufen mit zugewiesenem Bereich.");
        var executable = arguments.TryGetProperty("executable", out var exe) && exe.ValueKind == JsonValueKind.String ? exe.GetString()! : string.Empty;
        var args = arguments.TryGetProperty("arguments", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(static item => item.GetString() ?? string.Empty).ToArray() : [];
        var directory = arguments.TryGetProperty("workingDirectory", out var cwd) && cwd.ValueKind == JsonValueKind.String ? Resolve(workspace, cwd.GetString()) : workspace;
        if (directory is null) return Hard("Der Arbeitsordner ist ungültig.");
        if (IsUnder(directory, context.ProtectedRepository) || IsUnder(directory, context.ApplicationFolder) || IsUnder(directory, context.CompanyRecordFolder))
            return Hard("Im Missum-Anwendungsrepository und in der Firmenakte werden keine Befehle ausgeführt.");
        var inArea = IsUnder(directory, area.Path);
        if (!inArea && Ask(context, "befehle:" + directory, $"Befehle in {Display(directory)} ausführen (außerhalb des Bereichs {area.Name})",
                $"Befehle laufen im zugewiesenen Bereich {area.Name}; in {Display(directory)} braucht es die Zustimmung des Inhabers.") is { } elsewhere)
            return elsewhere;
        if (inArea && CrossesLink(directory, area.Path)) return Hard("Befehle laufen nicht in verknüpften Ordnern.");
        var name = Path.GetFileName(executable.Replace('/', '\\')).ToLowerInvariant();
        if (!AllowedExecutables.Contains(name, StringComparer.Ordinal)
            && Ask(context, "programm:" + name, $"Programm {executable} in Firmenläufen starten",
                $"{executable} gehört nicht zu den freigegebenen Programmen (Python, Node, Lean/Lake, .NET, lesendes Git) und braucht die Zustimmung des Inhabers.") is { } program)
            return program;
        var executableInArea = Path.IsPathFullyQualified(executable) && IsUnder(executable, area.Path);
        if (Path.IsPathFullyQualified(executable) && !executableInArea && Denied(executable))
            return Hard($"{executable} ist gesperrt.");

        foreach (var argument in args)
        {
            if (argument.Contains("://", StringComparison.Ordinal) && !argument.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                && Ask(context, "netzwerk", "Befehle mit Netzwerkadressen ausführen",
                    "Befehle mit Netzwerkadressen brauchen die Zustimmung des Inhabers. Für Recherche gibt es web.search und web.fetch.") is { } network)
                return network;
            if (Resolve(directory, argument) is { } candidate && LooksLikePath(argument) && Denied(candidate))
                return Hard($"Zugriff auf {Display(candidate)} ist gesperrt.");
        }

        switch (name)
        {
            case "git" or "git.exe":
            {
                // The subcommand comes first: no global options (-c, -C, --git-dir) that change configuration or location.
                var sub = args.FirstOrDefault()?.ToLowerInvariant() ?? string.Empty;
                if (!ReadOnlyGitCommands.Contains(sub, StringComparer.Ordinal)
                    && Ask(context, "git:" + sub, $"git {sub} (schreibend oder mit globalen Optionen)",
                        "Git ist in Firmenläufen lesend freigegeben (status, diff, log, show, ls-files, rev-parse, blame, grep; Unterbefehl zuerst). "
                        + $"git {sub} braucht die Zustimmung des Inhabers; Missum committet selbst.") is { } gitWrite)
                    return gitWrite;
                if (args.Skip(1).FirstOrDefault(static item => DangerousGitOptions.Any(option =>
                        item.Equals(option, StringComparison.OrdinalIgnoreCase) || item.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase)
                        || (option == "-o" && item.StartsWith("-O", StringComparison.Ordinal)))) is { } option
                    && Ask(context, "git-option:" + option.Split('=')[0].ToLowerInvariant(), $"Git-Option {option.Split('=')[0]}",
                        $"Die Git-Option {option} schreibt Dateien oder startet Programme und braucht die Zustimmung des Inhabers.") is { } gitOption)
                    return gitOption;
                break;
            }
            case "python" or "python.exe" or "py" or "py.exe":
            {
                if (InterpreterOptions(args).Any(static item => item == "-c" || (item.StartsWith("-c", StringComparison.Ordinal) && !item.StartsWith("--", StringComparison.Ordinal)))
                    && Ask(context, "inline-code", "Code direkt auf der Befehlszeile ausführen (python -c, node -e)",
                        "Python-Code direkt auf der Befehlszeile (-c) braucht die Zustimmung des Inhabers. Bis dahin: Skript in deinen Bereich schreiben und ausführen.") is { } inline)
                    return inline;
                if (ModuleArgument(args) is "pip" && args.Any(static item => item is "install" or "uninstall") && !executableInArea
                    && Ask(context, "pip-global", "Python-Pakete außerhalb einer virtuellen Umgebung installieren",
                        "Pakete gehören in eine virtuelle Umgebung im eigenen Bereich (z. B. .venv\\Scripts\\python.exe -m pip install …); global braucht es die Zustimmung des Inhabers.") is { } pip)
                    return pip;
                break;
            }
            case "node" or "node.exe":
            {
                if (InterpreterOptions(args).Any(static item => item is "-e" or "--eval" or "-p" or "--print" or "-i" or "--interactive"
                        || item.StartsWith("--eval=", StringComparison.Ordinal) || item.StartsWith("--print=", StringComparison.Ordinal))
                    && Ask(context, "inline-code", "Code direkt auf der Befehlszeile ausführen (python -c, node -e)",
                        "JavaScript direkt auf der Befehlszeile (-e, -p) braucht die Zustimmung des Inhabers. Bis dahin: Skript in deinen Bereich schreiben und ausführen.") is { } inline)
                    return inline;
                break;
            }
            case "lake" or "lake.exe":
                if (args.FirstOrDefault() is "env" && Ask(context, "lake-env", "lake env (startet beliebige Programme)",
                        "lake env startet beliebige Programme und braucht die Zustimmung des Inhabers.") is { } lakeEnv)
                    return lakeEnv;
                break;
            case "dotnet" or "dotnet.exe":
                if (args.Any(static item => item is "nuget" or "tool" or "workload") && Ask(context, "dotnet-pakete", "Paketquellen und globale .NET-Werkzeuge ändern",
                        "Paketquellen und globale .NET-Werkzeuge zu ändern braucht die Zustimmung des Inhabers.") is { } dotnetTools)
                    return dotnetTools;
                break;
        }
        // Scripts, projects and assemblies an interpreter runs come from the own area – also behind options
        // that take a value (python -W x script.py, node -r module script.js, dotnet run --project …).
        if (name is not ("git" or "git.exe")
            && args.FirstOrDefault(item => !item.StartsWith('-')
                && (RunnableExtensions.Contains(System.IO.Path.GetExtension(item).ToLowerInvariant(), StringComparer.Ordinal) || LooksLikePath(item))
                && !InArea(directory, item, area)) is { } foreign)
        {
            var full = Resolve(directory, foreign);
            if (full is null) return Hard($"{Display(foreign)} ist kein gültiger Pfad.");
            if (IsUnder(full, context.ProtectedRepository) || IsUnder(full, context.ApplicationFolder) || IsUnder(full, context.CompanyRecordFolder))
                return Hard("Programme aus dem Missum-Anwendungsrepository oder der Firmenakte werden nicht ausgeführt.");
            if (IsUnder(full, area.Path)) return Hard("Programme in verknüpften Ordnern (Junctions, symbolische Links) werden nicht ausgeführt.");
            if (Ask(context, "befehle:" + Folder(full), $"{Display(foreign)} ausführen (außerhalb des Bereichs {area.Name})",
                    $"Ausgeführt wird aus dem eigenen Bereich; {Display(foreign)} liegt außerhalb und braucht die Zustimmung des Inhabers.") is { } foreignRun)
                return foreignRun;
        }
        return null;
    }

    private static readonly string[] RunnableExtensions =
        [".py", ".pyw", ".js", ".mjs", ".cjs", ".ts", ".dll", ".exe", ".csproj", ".fsproj", ".vbproj", ".sln", ".slnx", ".lean", ".bat", ".cmd", ".ps1"];

    private static readonly string[] OptionsWithValue =
        ["-W", "-X", "--check-hash-based-pycs", "-r", "--require", "--import", "--loader", "--experimental-loader", "-C", "--conditions", "--input-type", "--env-file", "--title"];

    /// <summary>The interpreter's own options: everything before the script or module, skipping option values.</summary>
    private static IEnumerable<string> InterpreterOptions(string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var item = args[index];
            if (!item.StartsWith('-') || item is "-m" or "-") yield break;
            yield return item;
            if (OptionsWithValue.Contains(item, StringComparer.Ordinal)) index++;
        }
    }

    /// <summary>
    /// Rules of a website area that follows the Missum website contract (tools/build-site.mjs): generator, templates
    /// and design are frozen, generated pages are build output, published content is changed only through a new
    /// review (company.publish_request with ueberarbeiten), and only the host sets a publication status.
    /// </summary>
    private static string? SiteFileProblem(string target, string areaRoot, string toolName, JsonElement arguments)
    {
        if (!File.Exists(System.IO.Path.Combine(areaRoot, "tools", "build-site.mjs"))) return null;
        var relative = System.IO.Path.GetRelativePath(areaRoot, target).Replace('/', '\\');
        var first = relative.Split('\\')[0].ToLowerInvariant();
        var extension = System.IO.Path.GetExtension(target).ToLowerInvariant();
        if (first is "tools" or "templates")
            return "Generator und Designvorlage der Webseite sind eingefroren. Inhalte gehören nach content/.";
        if (first != "content")
        {
            if (extension is ".html" or ".htm")
                return "Generierte Webseitendateien werden nicht von Hand bearbeitet. Ändere content/ und rufe site.build und site.check auf.";
            if (extension is ".css" or ".js" or ".mjs")
                return "Das Design der Webseite bleibt unverändert. Inhalte gehören nach content/.";
            return null;
        }
        var parts = relative.Split('\\');
        if (parts.Length < 3 || parts[1].StartsWith('_'))
            return "Dateien direkt unter content/ und in Ordnern mit _ verwaltet der Generator. Lege Inhalte als content/<art>/<slug>/ an.";
        var folder = System.IO.Path.Combine(areaRoot, parts[0], parts[1], parts[2]);
        var status = ReadStatus(System.IO.Path.Combine(folder, "meta.json"));
        if (status is "veroeffentlicht" or "zurueckgenommen" or "geprueft")
            return $"Dieser Inhalt ist {status}. Zum Überarbeiten company.publish_request mit inhalt=<ID> und ueberarbeiten=true aufrufen; er geht dann bis zur erneuten Freigabe offline.";
        if (parts.Length == 4 && parts[3].Equals("meta.json", StringComparison.OrdinalIgnoreCase))
        {
            if (toolName == "coding.write")
            {
                var content = arguments.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;
                var written = ParseStatus(content);
                if (written is not null and not "entwurf")
                    return "In meta.json steht immer status \"entwurf\". Veröffentlichen und Zurücknehmen erledigt Missum.";
            }
            else if (toolName == "coding.edit" && arguments.GetRawText() is { } raw
                && (raw.Contains("veroeffentlicht", StringComparison.Ordinal) || raw.Contains("zurueckgenommen", StringComparison.Ordinal) || raw.Contains("geprueft", StringComparison.Ordinal)))
            {
                return "Den Veröffentlichungsstatus in meta.json setzt nur Missum.";
            }
        }
        return null;
    }

    private static string? ReadStatus(string metaPath)
    {
        try { return File.Exists(metaPath) ? ParseStatus(File.ReadAllText(metaPath)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static string? ParseStatus(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json) is JsonObject meta && meta["status"] is JsonValue value && value.TryGetValue<string>(out var status) ? status : null; }
        catch (JsonException) { return "ungueltig"; }
    }

    private static string? ModuleArgument(string[] args)
    {
        for (var index = 0; index < args.Length - 1; index++) if (args[index] == "-m") return args[index + 1];
        return null;
    }


    private static bool InArea(string directory, string file, CompanyArea area) =>
        Resolve(directory, file) is { } full && IsUnder(full, area.Path) && !CrossesLink(full, area.Path);

    public static bool IsUnder(string? path, string? root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root)) return false;
        try
        {
            var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
            var parent = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
            return full.Equals(parent, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(parent + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>True when an existing folder between root (exclusive) and target is a junction or symbolic link.</summary>
    public static bool CrossesLink(string target, string root)
    {
        try
        {
            var stop = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(root));
            var current = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(target));
            while (current.Length > stop.Length && IsUnder(current, stop))
            {
                if ((Directory.Exists(current) || File.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint)) return true;
                current = System.IO.Path.GetDirectoryName(current) ?? stop;
            }
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return true;
        }
    }

    public static bool Denied(string path)
    {
        var normalized = path.Replace('/', '\\');
        var segments = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            var lower = segment.ToLowerInvariant();
            if (DeniedSegments.Any(denied => lower.StartsWith(denied, StringComparison.Ordinal))) return true;
        }
        for (var index = 0; index < segments.Length - 1; index++)
        {
            // Remote URLs with tokens live in .git\config; the Hugging Face token next to the model cache.
            if (segments[index].Equals(".git", StringComparison.OrdinalIgnoreCase) && segments[index + 1].Equals("config", StringComparison.OrdinalIgnoreCase)) return true;
            if (segments[index].Equals("huggingface", StringComparison.OrdinalIgnoreCase) && segments[index + 1].Equals("token", StringComparison.OrdinalIgnoreCase)) return true;
        }
        var name = System.IO.Path.GetFileName(normalized).ToLowerInvariant();
        return DeniedNames.Contains(name, StringComparer.Ordinal) || name.StartsWith(".env.", StringComparison.Ordinal)
            || DeniedExtensions.Contains(System.IO.Path.GetExtension(name), StringComparer.Ordinal);
    }

    /// <summary>HTML pages of a website area that has the company's generator are build output, not sources.</summary>
    public static bool IsGeneratedSiteFile(string path, string areaRoot)
    {
        if (!File.Exists(System.IO.Path.Combine(areaRoot, "tools", "build-site.mjs"))) return false;
        if (!path.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return false;
        var first = System.IO.Path.GetRelativePath(areaRoot, path).Replace('/', '\\').Split('\\')[0];
        return !first.Equals("content", StringComparison.OrdinalIgnoreCase) && !first.Equals("tools", StringComparison.OrdinalIgnoreCase)
            && !first.Equals("templates", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Resolve(string? workspace, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return workspace;
        try
        {
            return System.IO.Path.IsPathFullyQualified(path) ? System.IO.Path.GetFullPath(path)
                : string.IsNullOrWhiteSpace(workspace) ? null : System.IO.Path.GetFullPath(System.IO.Path.Combine(workspace, path));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static bool LooksLikePath(string argument) =>
        argument.Contains('\\', StringComparison.Ordinal) || argument.Contains('/', StringComparison.Ordinal) || argument.StartsWith('.');

    private static string Display(string path) => path.Length > 120 ? "…" + path[^118..] : path;
}
