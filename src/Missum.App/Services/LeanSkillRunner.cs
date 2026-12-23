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
/// math.formalProof operation=counterCheck and lean_suche.py for operation=search. The scripts are copied into work/generated/skills/lean-beweis/.
/// </summary>
internal sealed partial class LeanSkillRunner(IResearchSandboxService sandbox)
{
    internal const string SkillId = "lean-beweis";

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
        // Only the publication comparison (rule P1): the script reads the project's own files under work/lean for
        // its name index and checks none of them one by one (their findings are reported when they are written).
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_ehrlichkeit.py",
            ["--json", "--nur-publikation", "--publikation", copy, "--wurzel", "."], 300, ".", ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Copies the skill scripts into work/. The check harness runs the counter checks and the name search from there.</summary>
    public async Task<string> EnsureScriptsAsync(string projectId, CancellationToken cancellationToken)
    {
        await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        return ScriptFolder;
    }

    /// <summary>lean_gegenprobe.py for the named theorems of a file, or for all of them.</summary>
    public async Task<JsonObject> CounterCheckAsync(string projectId, string workspaceRoot, string leanFile, IReadOnlyList<string> theorems,
        int timeoutSeconds, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Gegenproben brauchen den isolierten Lean-Runner (Docker); er ist derzeit nicht verfügbar.");
        var layout = await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        // A requested name that the file does not declare gets a clear answer before any Lean run.
        var declared = DeclaredTheorems(await File.ReadAllTextAsync(Path.GetFullPath(Path.Combine(workspaceRoot, leanFile)), cancellationToken).ConfigureAwait(false));
        var unknown = theorems.Where(name => !declared.Contains(LastSegment(name), StringComparer.Ordinal)).ToArray();
        if (unknown.Length > 0 || declared.Count == 0)
            return new JsonObject
            {
                ["success"] = false,
                ["operation"] = "counterCheck",
                ["counterCheck"] = true,
                ["path"] = leanFile,
                ["unknownTheorems"] = new JsonArray([.. unknown.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
                ["declaredTheorems"] = new JsonArray([.. declared.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
                ["message"] = (unknown.Length == 0 ? string.Empty
                    : (unknown.Length == 1 ? "Den Satz „" + unknown[0] + "“ gibt es" : "Die Sätze „" + string.Join("“, „", unknown) + "“ gibt es")
                        + " in " + leanFile + " nicht. ")
                    + (declared.Count == 0 ? "Die Datei deklariert kein theorem oder lemma." : "Deklariert sind: " + string.Join(", ", declared) + ".")
                    + " Nenne nur Satznamen, die in der Datei stehen.",
            };
        var target = await TargetAsync(projectId, layout, workspaceRoot, leanFile, cancellationToken).ConfigureAwait(false);
        var limit = Math.Clamp(timeoutSeconds, 60, 7000);
        string[] arguments = [target, "--zeitlimit", limit.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json",
            .. theorems.Count == 0 ? Array.Empty<string>() : ["--satz", .. theorems.Select(LastSegment)]];
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_gegenprobe.py", arguments, limit + 60, ".",
            ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
        return Interpret(run, leanFile);
    }

    /// <summary>lean_suche.py: the Mathlib names closest to a guessed name or to keywords, with their signatures.</summary>
    public async Task<JsonObject> SearchAsync(string projectId, IReadOnlyList<string> queries, CancellationToken cancellationToken)
    {
        if (!await ReadyAsync(cancellationToken).ConfigureAwait(false))
            throw new InvalidOperationException("Die Mathlib-Suche braucht den isolierten Lean-Runner (Docker); er ist derzeit nicht verfügbar.");
        await PrepareAsync(projectId, cancellationToken).ConfigureAwait(false);
        var run = await sandbox.RunPythonAsync(projectId, ScriptFolder + "/lean_suche.py", [.. queries], 360, ".",
            ResearchExecutionProfile.LeanProof, cancellationToken).ConfigureAwait(false);
        JsonObject? parsed = null;
        try { parsed = JsonNode.Parse(run.StandardOutput.Trim()) as JsonObject; }
        catch (JsonException) { }
        parsed ??= new JsonObject { ["treffer"] = new JsonArray(), ["fehler"] = run.StandardError[..Math.Min(run.StandardError.Length, 1500)] };
        parsed["operation"] = "search";
        // Keywords without a hit are an answer, too; only a broken search is a failure.
        parsed["success"] = parsed["fehler"] is null;
        return parsed;
    }

    /// <summary>
    /// The result of lean_gegenprobe.py. A finding is a statement about the theorem, not a failure. A theorem that
    /// does not pass itself is no finding: its counter checks are invalid and reported separately.
    /// </summary>
    internal static JsonObject Interpret(ResearchSandboxRunResult run, string leanFile)
    {
        JsonObject? parsed = null;
        try { parsed = JsonNode.Parse(run.StandardOutput.Trim()) as JsonObject; }
        catch (JsonException) { }
        var entries = parsed?["befunde"] as JsonArray ?? [];
        string Field(JsonNode? item, string name) => item?[name]?.GetValue<string>() ?? string.Empty;
        var found = entries.Where(item => Field(item, "ergebnis") == "befund").ToList();
        var unclear = entries.Where(item => Field(item, "ergebnis") == "nicht geprüft").ToList();
        var invalid = entries.Where(item => Field(item, "ergebnis") == "besteht nicht").Select(item => Field(item, "satz")).ToList();
        var timedOut = run.TimedOut || parsed?["zeitlimit"]?.GetValue<bool>() == true;
        var verdicts = new List<string>();
        if (parsed is null)
            verdicts.Add("Die Gegenproben lieferten kein Ergebnis." + (run.StandardError.Length > 0 ? " " + run.StandardError[..Math.Min(run.StandardError.Length, 600)] : string.Empty));
        else if (timedOut) verdicts.Add("Die Gegenproben brauchten zu lange. Nenne weniger Sätze oder setze timeoutSeconds höher.");
        if (invalid.Count > 0)
            verdicts.Add("Gegenprobe ungültig für " + string.Join(", ", invalid) + ": Schon der Satz selbst besteht die Prüfung nicht. "
                + "Das ist kein Befund über den Satz; bringe ihn erst mit operation=check zum Bestehen.");
        if (found.Count > 0)
            verdicts.Add("Befund: " + string.Join("; ", found.Select(item => (Field(item, "satz") + " " + Field(item, "probe") + " " + Field(item, "hypothese")).TrimEnd()))
                + ". Beheben oder ausdrücklich melden.");
        if (unclear.Count > 0 && !timedOut)
            verdicts.Add("Nicht geprüft: " + string.Join("; ", unclear.Select(item => (Field(item, "satz") + " " + Field(item, "probe") + " " + Field(item, "hypothese")).TrimEnd())) + ".");
        if (parsed is not null && !timedOut && invalid.Count == 0 && found.Count == 0 && unclear.Count == 0)
            verdicts.Add("Gegenproben ohne Befund.");
        var result = new JsonObject
        {
            // Valid only when every requested theorem got a counter check; findings are a result, not a failure.
            ["success"] = parsed is not null && !timedOut && invalid.Count == 0,
            ["operation"] = "counterCheck",
            ["path"] = leanFile,
            ["script"] = "skills/lean-beweis/scripts/lean_gegenprobe.py",
            ["counterChecks"] = entries.DeepClone(),
            ["survivors"] = found.Count,
            ["invalidCounterChecks"] = new JsonArray([.. invalid.Select(static name => (JsonNode)JsonValue.Create(name)!)]),
            ["verdict"] = string.Join(" ", verdicts),
        };
        if (timedOut) result["timedOut"] = true;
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
            : Count("WARNUNG") > 0 ? "WARNUNG: die genannte Stelle ansehen und berichtigen oder im Bericht erklären." : "Ohne Fehler und Warnungen.";
    }
}
