using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Missum.Skills;

/// <summary>
/// One skill of Missum: a folder under skills/ in the Agent-Skills format (SKILL.md with name/description, optional
/// further files) plus missum-skill.json, which says how Missum shows and loads it. A skill belongs to its tools:
/// a run that offers one of them lists the skill in a short index, and the full text follows with the first call of
/// one of its tools (see <see cref="SkillCatalog.Index"/>). Only skills marked „preload“ (the role of a mode) and
/// skills of a workflow profile are complete from the start.
/// </summary>
/// <param name="Id">Folder name and stable key.</param>
/// <param name="Title">Display name in the settings.</param>
/// <param name="Description">One line for the settings card.</param>
/// <param name="Icon">Icon role (see the app's icon palette).</param>
/// <param name="Marker">Versioned marker that keeps a loaded skill from being added twice to a conversation.</param>
/// <param name="Entry">Main file, normally SKILL.md.</param>
/// <param name="Tools">Tools of the skill (exact names; „tools“ in the manifest).</param>
/// <param name="ToolPrefixes">Tool name prefixes of the skill (entries such as „blender.*“ in „tools“).</param>
/// <param name="WorkflowProfile">Workflow profile that loads the skill (with its own loading rules).</param>
/// <param name="Readable">Folder prefixes the AI may read on demand with skill.read.</param>
/// <param name="Files">All files of the skill, relative and with '/'.</param>
public sealed record MissumSkill(
    string Id,
    string Title,
    string Description,
    string Icon,
    string Marker,
    string Entry,
    IReadOnlyList<string> Tools,
    IReadOnlyList<string> ToolPrefixes,
    string? WorkflowProfile,
    IReadOnlyList<string> Readable,
    IReadOnlyList<string> Files)
{
    /// <summary>Modes in which the app offers the skill's tools by itself (see <see cref="SkillCatalog.ModeKeys"/>); empty: every mode.</summary>
    public IReadOnlyList<string> Modes { get; init; } = [];

    /// <summary>File patterns in the project folder (top level, such as „*.uproject“) that recommend the skill's tools.</summary>
    public IReadOnlyList<string> Detect { get; init; } = [];

    /// <summary>The full text belongs at the start of every run with the skill's tools (the role of a mode), not to the first call.</summary>
    public bool Preload { get; init; }

    /// <summary>The tools as the index names them: exact names and prefixes with „*“.</summary>
    public string ToolList => string.Join(", ", Tools.Concat(ToolPrefixes.Select(static prefix => prefix + "*")));

    /// <summary>Whether the app may offer the skill's tools by itself in this mode.</summary>
    public bool AllowsMode(string mode) => Modes.Count == 0 || Modes.Contains(mode, StringComparer.Ordinal);

    /// <summary>
    /// Whether the project folder shows that the skill fits: a file directly in the folder matches one of the
    /// <see cref="Detect"/> patterns (no recursion, no links). Unreadable folders detect nothing.
    /// </summary>
    public bool Detects(string? folder)
    {
        if (Detect.Count == 0 || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return false;
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
        };
        try { return Detect.Any(pattern => Directory.EnumerateFiles(folder, pattern, options).Any()); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>True when a run with these tools has the skill (in the index or, preloaded, as its own system message).</summary>
    public bool AppliesTo(IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(toolNames);
        return toolNames.Any(name => Tools.Contains(name, StringComparer.Ordinal)
            || ToolPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)));
    }

    /// <summary>Whether the AI may read this file with skill.read (only text files below a readable folder).</summary>
    public bool IsReadable(string path) =>
        Files.Contains(path, StringComparer.Ordinal)
        && Readable.Any(prefix => path.StartsWith(prefix, StringComparison.Ordinal))
        && Path.GetExtension(path) is ".md" or ".lean" or ".py" or ".txt";

    /// <summary>The files the AI may read on demand.</summary>
    public IEnumerable<string> ReadableFiles => Files.Where(IsReadable);
}

/// <summary>
/// The central catalog of Missum's skills. The app lists them in the settings, the Missum AI Server loads them into
/// runs; both read the same embedded copy of skills/, so a new skill only needs its folder.
/// </summary>
public static class SkillCatalog
{
    private const string Prefix = "MissumSkill/";
    private const string ManifestName = "missum-skill.json";
    private static readonly Assembly Assembly = typeof(SkillCatalog).Assembly;
    private static readonly Lazy<Dictionary<string, string>> Resources = new(LoadResourceNames);
    private static readonly Lazy<IReadOnlyList<MissumSkill>> Skills = new(LoadSkills);

    /// <summary>All skills, in display order (by title).</summary>
    public static IReadOnlyList<MissumSkill> All => Skills.Value;

    public static MissumSkill Get(string id) =>
        All.FirstOrDefault(skill => skill.Id == id) ?? throw new KeyNotFoundException("Den Skill „" + id + "“ gibt es nicht.");

    public static MissumSkill? Find(string id) => All.FirstOrDefault(skill => string.Equals(skill.Id, id, StringComparison.Ordinal));

    /// <summary>The text of a file of a skill.</summary>
    public static string ReadFile(string id, string path)
    {
        if (!Resources.Value.TryGetValue(id + "/" + path, out var resource))
            throw new FileNotFoundException("Der Skill „" + id + "“ hat keine Datei „" + path + "“.");
        using var stream = Assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>The main file without its YAML header (name/description), as the model receives it.</summary>
    public static string Body(string id) => WithoutFrontMatter(ReadFile(id, Get(id).Entry));

    /// <summary>The system message of a skill: its marker, then the body.</summary>
    public static string Instructions(string id) => Get(id).Marker + "\n" + Body(id).TrimEnd();

    /// <summary>The skills a run with these tools loads (skills of a workflow profile load themselves).</summary>
    public static IEnumerable<MissumSkill> ForTools(IEnumerable<string> toolNames)
    {
        var names = toolNames as IReadOnlyCollection<string> ?? toolNames.ToList();
        return All.Where(skill => skill.WorkflowProfile is null && skill.AppliesTo(names));
    }

    /// <summary>The modes a manifest may name in „modes“: ChatGPT, Codex, Claude Science, Claude Meetings, Unternehmen.</summary>
    public static IReadOnlyList<string> ModeKeys { get; } = ["chatgpt", "codex", "claude-science", "claude-meetings", "unternehmen"];

    /// <summary>Marker of the skill index; it never contains the marker of a skill.</summary>
    public const string IndexMarker = "MISSUM_SKILL_INDEX_V1";

    /// <summary>
    /// The first stage: one line per skill (title, tools, purpose). The full text of a skill follows by itself with
    /// the first call of one of its tools; a changing first call waits once until the text is there. Null without skills.
    /// </summary>
    public static string? Index(IEnumerable<MissumSkill> skills)
    {
        var listed = skills.Where(static skill => skill.WorkflowProfile is null && !skill.Preload).ToList();
        if (listed.Count == 0) return null;
        var text = new StringBuilder(IndexMarker).Append('\n')
            .Append("Skills dieses Laufs. Die vollständige Anleitung eines Skills folgt automatisch mit dem ersten Aufruf eines seiner Werkzeuge; ")
            .Append("ein ändernder erster Aufruf wird dafür einmal zurückgestellt und danach wiederholt.");
        foreach (var skill in listed)
            text.Append("\n- ").Append(skill.Title).Append(" (").Append(skill.ToolList).Append("): ").Append(skill.Description);
        return text.ToString();
    }

    /// <summary>A skill file without its YAML header (name/description).</summary>
    public static string WithoutFrontMatter(string text)
    {
        var normalized = text.StartsWith('﻿') ? text[1..] : text;
        if (!normalized.StartsWith("---", StringComparison.Ordinal)) return normalized;
        var firstLineEnd = normalized.IndexOf('\n', StringComparison.Ordinal);
        if (firstLineEnd < 0 || normalized[..firstLineEnd].Trim() != "---") return normalized;
        var position = firstLineEnd + 1;
        while (position < normalized.Length)
        {
            var end = normalized.IndexOf('\n', position);
            var line = end < 0 ? normalized[position..] : normalized[position..end];
            if (line.Trim() == "---") return end < 0 ? string.Empty : normalized[(end + 1)..].TrimStart('\r', '\n');
            if (end < 0) break;
            position = end + 1;
        }
        return normalized;
    }

    private static Dictionary<string, string> LoadResourceNames() =>
        Assembly.GetManifestResourceNames()
            .Where(static name => name.StartsWith(Prefix, StringComparison.Ordinal))
            .ToDictionary(static name => name[Prefix.Length..].Replace('\\', '/'), static name => name, StringComparer.Ordinal);

    private static List<MissumSkill> LoadSkills()
    {
        var skills = new List<MissumSkill>();
        foreach (var manifestPath in Resources.Value.Keys.Where(static key => key.EndsWith("/" + ManifestName, StringComparison.Ordinal)
                     && key.Count(static character => character == '/') == 1))
        {
            var id = manifestPath[..manifestPath.IndexOf('/', StringComparison.Ordinal)];
            using var document = JsonDocument.Parse(ReadFile(id, ManifestName));
            var root = document.RootElement;
            if (root.GetProperty("id").GetString() != id)
                throw new InvalidDataException("missum-skill.json von „" + id + "“ nennt eine andere id.");
            // „tools“ names the skill's tools (an entry ending in „*“ is a prefix); „activation“ is the earlier form.
            var activation = root.TryGetProperty("activation", out var value) ? value : default;
            string[] tools = [.. List(root, "tools"), .. List(activation, "tools"), .. List(activation, "toolPrefixes").Select(static prefix => prefix + "*")];
            var modes = List(root, "modes");
            if (modes.FirstOrDefault(mode => !ModeKeys.Contains(mode, StringComparer.Ordinal)) is { } unknown)
                throw new InvalidDataException("missum-skill.json von „" + id + "“ nennt den unbekannten Modus „" + unknown + "“.");
            var detect = List(root, "detect");
            if (detect.Any(static pattern => pattern.Length == 0 || pattern.IndexOfAny(['/', '\\', ':']) >= 0 || pattern == "*" || pattern == "*.*"))
                throw new InvalidDataException("missum-skill.json von „" + id + "“ hat ein ungültiges Erkennungsmuster in detect.");
            var files = Resources.Value.Keys.Where(key => key.StartsWith(id + "/", StringComparison.Ordinal))
                .Select(key => key[(id.Length + 1)..])
                .Where(static path => path != ManifestName)
                .Order(StringComparer.Ordinal)
                .ToList();
            var entry = Text(root, "entry") ?? "SKILL.md";
            if (!files.Contains(entry, StringComparer.Ordinal))
                throw new InvalidDataException("Dem Skill „" + id + "“ fehlt " + entry + ".");
            skills.Add(new MissumSkill(id, Text(root, "title") ?? id, Text(root, "description") ?? string.Empty,
                Text(root, "icon") ?? "document", Text(root, "marker") ?? throw new InvalidDataException("Dem Skill „" + id + "“ fehlt der Marker."),
                entry, [.. tools.Where(static tool => !tool.EndsWith('*'))], [.. tools.Where(static tool => tool.EndsWith('*')).Select(static tool => tool[..^1])],
                Text(root, "workflowProfile") ?? Text(activation, "workflowProfile"), List(root, "readable"), files)
            {
                Modes = modes,
                Detect = detect,
                Preload = root.TryGetProperty("preload", out var preload) && preload.ValueKind == JsonValueKind.True,
            });
        }
        return [.. skills.OrderBy(static skill => skill.Title, StringComparer.CurrentCultureIgnoreCase)];
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static string[] List(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(static item => item.GetString()).OfType<string>()] : [];
}
