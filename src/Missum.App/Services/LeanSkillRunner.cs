using System.Text.Json;
using System.Text.Json.Nodes;
using Missum.Core.Research;
using Missum.Skills;

namespace Missum.App.Services;

/// <summary>
/// Runs the scripts of the skill „Lean-Beweis“ (skills/lean-beweis/scripts) unchanged in the isolated research
/// runner, which has Python, Lean 4 and Mathlib but no network:
/// lean_ehrlichkeit.py after every write of a .lean file and before every check of a final file (FEHLER withholds
/// KernelAccepted), with --publikation when Publikation.md is written, and lean_gegenprobe.py for
/// math.formalProof operation=counterCheck. The scripts are copied into work/generated/skills/lean-beweis/.
/// </summary>
internal sealed partial class LeanSkillRunner(IResearchSandboxService sandbox)
{
    internal const string SkillId = "lean-beweis";
    private static volatile bool s_requireCounterChecks = true;
    private static volatile bool s_allowStyleWarnings = true;

    /// <summary>The settings switch „Gegenprobe für jede Lean-Datei verlangen“; applied at start and after every save.</summary>
    public static void ApplySettings(Missum.Core.Models.AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        s_requireCounterChecks = settings.RequireLeanCounterChecks;
        s_allowStyleWarnings = settings.AllowLeanStyleWarnings;
    }

    /// <summary>The settings switch „Stil-Hinweise des Lean-Linters blockieren nicht“.</summary>
    public static bool AllowStyleWarnings => s_allowStyleWarnings;

    /// <summary>The style linters whose warnings are hints while <see cref="AllowStyleWarnings"/> is on (as in the check harness).</summary>
    internal static readonly string[] StyleLinters = ["linter.unusedSimpArgs", "linter.unnecessarySeqFocus", "linter.unusedTactic",
        "linter.unreachableTactic", "linter.unnecessarySimpa", "linter.deprecated"];

    /// <summary>Counter checks compile with the same strictness as the check: a file accepted with style hints must pass as the original.</summary>
    internal static string CheckCommand => "lean -DwarningAsError=true"
        + (s_allowStyleWarnings ? string.Concat(StyleLinters.Select(static linter => " -Dweak." + linter + "=false")) : "");

    public static bool RequireCounterChecks => s_requireCounterChecks;
    internal const string ScriptFolder = "generated/skills/lean-beweis/scripts";
    private const string CopyFolder = "generated/skills/lean-beweis/pruefung";

    /// <summary>Static check of one .lean file. Null when the runner is not available (the write stays valid).</summary>
    public async Task<JsonObject?> CheckFileAsync(string projectId, string workspaceRoot, string leanFile, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(cancellationToken).ConfigureAwait(false)) return null;
        var layout = await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        var target = await TargetAsync(projectId, layout, workspaceRoot, leanFile, cancellationToken).ConfigureAwait(false);
        // The Lean profile: the script reads Lean files and its own modules, never a project's Lake packages.
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_ehrlichkeit.py", [target, "--json"], 120, ".",
            ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
        return Findings(run, "lean_ehrlichkeit.py " + target);
    }

    /// <summary>The P1 comparison of the theorem names cited in Publikation.md with the Lean files under work/lean.</summary>
    public async Task<JsonObject?> CheckPublicationAsync(string projectId, string workspaceRoot, CancellationToken cancellationToken)
    {
        var publication = Path.Combine(workspaceRoot, "Publikation.md");
        if (!File.Exists(publication) || !await ReadyAsync(cancellationToken).ConfigureAwait(false)) return null;
        var layout = await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        var copy = CopyFolder + "/Publikation.md";
        await WriteIfChangedAsync(projectId, layout, copy, await File.ReadAllTextAsync(publication, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        // Every file under work/lean is read for the name index; the check itself is the publication (rule P1).
        var lean = Directory.Exists(Path.Combine(layout.WorkPath, "lean")) ? "lean" : ScriptFolder;
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_ehrlichkeit.py",
            [lean, "--json", "--publikation", copy, "--wurzel", "."], 300, ".", ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
        var findings = Findings(run, "lean_ehrlichkeit.py --publikation Publikation.md --wurzel work");
        if (findings is null) return null;
        // Only the publication comparison belongs to this check; file findings are reported when the files are written.
        if (findings["funde"] is JsonArray all)
        {
            var publicationOnly = new JsonArray([.. all.Where(static item => item?["regel"]?.GetValue<string>() == "P1").Select(static item => item!.DeepClone())]);
            findings["funde"] = publicationOnly;
            Summarize(findings);
        }
        return findings;
    }

    /// <summary>lean_gegenprobe.py with the Lean of the runner (warnings as errors) for the named theorems of a file.</summary>
    public async Task<JsonObject> CounterCheckAsync(string projectId, string workspaceRoot, string leanFile, IReadOnlyList<string> theorems,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Gegenproben brauchen den isolierten Lean-Runner (Docker); er ist derzeit nicht verfügbar.");
        var layout = await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        // A requested name that the file does not declare gets a clear answer before any Lean run.
        var declared = DeclaredTheorems(await File.ReadAllTextAsync(Path.GetFullPath(Path.Combine(workspaceRoot, leanFile)), cancellationToken).ConfigureAwait(false));
        var unknown = theorems.Where(name => !declared.Contains(LastSegment(name), StringComparer.Ordinal)).ToArray();
        if (unknown.Length > 0)
            return new JsonObject
            {
                ["success"] = false,
                ["operation"] = "counterCheck",
                ["counterCheck"] = true,
                ["path"] = leanFile,
                ["unknownTheorems"] = new JsonArray([.. unknown.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
                ["declaredTheorems"] = new JsonArray([.. declared.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
                ["message"] = (unknown.Length == 1 ? "Den Satz „" + unknown[0] + "“ gibt es" : "Die Sätze „" + string.Join("“, „", unknown) + "“ gibt es")
                    + " in " + leanFile + " nicht. "
                    + (declared.Count == 0 ? "Die Datei deklariert kein theorem oder lemma." : "Deklariert sind: " + string.Join(", ", declared) + ".")
                    + " Nenne nur Satznamen, die in der Datei stehen.",
            };
        var target = await TargetAsync(projectId, layout, workspaceRoot, leanFile, cancellationToken).ConfigureAwait(false);
        string[] arguments = [target, "--pruefbefehl", CheckCommand + " {datei}", "--parallel", "3",
            "--zeitlimit", Math.Clamp(timeoutSeconds, 60, 1800).ToString(System.Globalization.CultureInfo.InvariantCulture), "--json",
            "--satz", .. theorems];
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_gegenprobe.py", arguments,
            Math.Clamp(timeoutSeconds * 4, 300, 7200), ".", ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
        return Interpret(run, leanFile);
    }

    /// <summary>
    /// The result of lean_gegenprobe.py. A variant that survives is a finding about the theorem. An ORIGINAL that
    /// does not pass is not a finding: the counter check of that theorem is invalid and reported separately.
    /// </summary>
    internal static JsonObject Interpret(ResearchSandboxRunResult run, string leanFile)
    {
        var output = run.StandardOutput.Trim();
        JsonObject? parsed = null;
        try { parsed = JsonNode.Parse(output) as JsonObject; }
        catch (JsonException) { }
        var findings = parsed?["befunde"] as JsonArray ?? [];
        string Field(JsonNode? item, string name) => item?[name]?.GetValue<string>() ?? string.Empty;
        var survived = findings.Where(item => Field(item, "ergebnis") == "ueberlebt").ToList();
        var invalid = findings.Where(item => Field(item, "ergebnis") == "besteht nicht").Select(item => Field(item, "satz")).ToList();
        var verdicts = new List<string>();
        if (parsed is null)
            verdicts.Add(output.Length > 0 ? output[..Math.Min(output.Length, 600)] : "Die Gegenprobe lieferte kein Ergebnis.");
        if (invalid.Count > 0)
            verdicts.Add("Gegenprobe ungültig für " + string.Join(", ", invalid) + ": Schon der unveränderte Satz (ORIGINAL) besteht die Prüfung "
                + "mit Warnungen als Fehler nicht. Das ist kein Befund über den Satz; erst den Satz mit operation=check zum Bestehen bringen, "
                + "dann die Gegenprobe wiederholen.");
        if (survived.Count > 0)
            verdicts.Add("Befund: " + string.Join("; ", survived.Select(item => Field(item, "satz") + " " + Field(item, "variante") + " überlebt"))
                + ". Beheben oder ausdrücklich melden.");
        if (parsed is not null && invalid.Count == 0 && survived.Count == 0)
            verdicts.Add("ORIGINAL besteht, alle Varianten gescheitert: Gegenproben ohne Befund.");
        var result = new JsonObject
        {
            // Valid only when every requested theorem got a counter check; survivors are a result, not a failure.
            ["success"] = parsed is not null && !run.TimedOut && invalid.Count == 0,
            ["operation"] = "counterCheck",
            ["path"] = leanFile,
            ["script"] = "skills/lean-beweis/scripts/lean_gegenprobe.py",
            ["command"] = CheckCommand + " (Lean 4.30.0, Mathlib im Forschungsrunner)",
            ["counterChecks"] = findings.DeepClone(),
            ["survivors"] = survived.Count,
            ["invalidCounterChecks"] = new JsonArray([.. invalid.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
            ["verdict"] = string.Join(" ", verdicts),
        };
        if (parsed is null && run.StandardError.Length > 0) result["stderr"] = run.StandardError[..Math.Min(run.StandardError.Length, 1500)];
        if (run.TimedOut) result["timedOut"] = true;
        return result;
    }

    /// <summary>The theorem and lemma names of a Lean file (last name segment), in file order.</summary>
    internal static List<string> DeclaredTheorems(string source) =>
        [.. TheoremDeclaration().Matches(source).Select(static match => LastSegment(match.Groups[1].Value)).Where(static name => name.Length > 0).Distinct(StringComparer.Ordinal)];

    private static string LastSegment(string name) => name[(name.LastIndexOf('.') + 1)..];

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?:@\[[^\]]*\]\s*)?(?:(?:private|protected|noncomputable|nonrec)\s+)*(?:theorem|lemma)\b[ \t]*([^\s(:{\[⦃]+)", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex TheoremDeclaration();


    /// <summary>True for a FEHLER finding, which withholds formal acceptance like a compiler error.</summary>
    public static bool HasErrors(JsonObject? findings) => findings?["fehler"]?.GetValue<int>() > 0;

    private async Task<bool> ReadyAsync(CancellationToken cancellationToken) =>
        (await sandbox.PrepareRuntimeAsync(cancellationToken).ConfigureAwait(false)).IsReady;

    private async Task<ResearchSandboxLayout> PrepareAsync(string projectId, CancellationToken cancellationToken)
    {
        var layout = await sandbox.EnsureProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        var skill = SkillCatalog.Get(SkillId);
        foreach (var file in skill.Files.Where(static path => path.StartsWith("scripts/", StringComparison.Ordinal) && path.EndsWith(".py", StringComparison.Ordinal)))
            await WriteIfChangedAsync(projectId, layout, ScriptFolder + "/" + file["scripts/".Length..], SkillCatalog.ReadFile(SkillId, file),
                cancellationToken).ConfigureAwait(false);
        return layout;
    }

    /// <summary>The file as seen from work/: its own path when it lies below work/, otherwise a copy.</summary>
    private async Task<string> TargetAsync(string projectId, ResearchSandboxLayout layout, string workspaceRoot, string leanFile,
        CancellationToken cancellationToken)
    {
        var full = Path.GetFullPath(Path.Combine(workspaceRoot, leanFile));
        var relative = Path.GetRelativePath(layout.WorkPath, full).Replace('\\', '/');
        if (!relative.StartsWith("../", StringComparison.Ordinal) && relative != ".." && !Path.IsPathRooted(relative)) return relative;
        var copy = CopyFolder + "/" + Path.GetFileName(full);
        await WriteIfChangedAsync(projectId, layout, copy, await File.ReadAllTextAsync(full, cancellationToken).ConfigureAwait(false),
            cancellationToken).ConfigureAwait(false);
        return copy;
    }

    private async Task WriteIfChangedAsync(string projectId, ResearchSandboxLayout layout, string relativePath, string content,
        CancellationToken cancellationToken)
    {
        var existing = Path.Combine(layout.WorkPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(existing) && string.Equals(await File.ReadAllTextAsync(existing, cancellationToken).ConfigureAwait(false), content, StringComparison.Ordinal))
            return;
        await sandbox.WriteTextAsync(projectId, relativePath, content, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The script's findings, counted by level, with paths as the project sees them (work/…).</summary>
    private static JsonObject? Findings(ResearchSandboxRunResult run, string command)
    {
        JsonObject? parsed;
        try { parsed = JsonNode.Parse(run.StandardOutput.Trim()) as JsonObject; }
        catch (JsonException) { parsed = null; }
        if (parsed?["funde"] is not JsonArray findings) return null;
        foreach (var finding in findings.OfType<JsonObject>())
        {
            var file = finding["datei"]?.GetValue<string>() ?? string.Empty;
            finding["datei"] = file.StartsWith(CopyFolder + "/", StringComparison.Ordinal) ? file[(CopyFolder.Length + 1)..] : "work/" + file;
        }
        var result = new JsonObject { ["script"] = "skills/lean-beweis/scripts/" + command, ["funde"] = findings.DeepClone() };
        Summarize(result);
        return result;
    }

    private static void Summarize(JsonObject result)
    {
        var findings = result["funde"] as JsonArray ?? [];
        int Count(string level) => findings.Count(item => item?["stufe"]?.GetValue<string>() == level);
        result["fehler"] = Count("FEHLER");
        result["warnungen"] = Count("WARNUNG");
        result["hinweise"] = Count("HINWEIS");
        result["bedeutung"] = Count("FEHLER") > 0
            ? "FEHLER zählen wie Compilerfehler: beheben, bevor die Datei als Beleg gilt."
            : Count("WARNUNG") > 0 ? "WARNUNG verlangt eine Gegenprobe (math.formalProof operation=counterCheck)." : "Ohne Fehler und Warnungen.";
    }
}
