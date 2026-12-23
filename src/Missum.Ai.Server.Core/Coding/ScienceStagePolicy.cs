using System.Text.Json;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

internal sealed record PlanValidationIssue(string Code, string Field, string? StageId = null, string? CheckId = null,
    string? Kind = null, IReadOnlyList<string>? Paths = null, string? Message = null);

internal sealed class PlanValidationException(string message, params PlanValidationIssue[] issues)
    : ArgumentException(message)
{
    public IReadOnlyList<PlanValidationIssue> Issues { get; } = issues;
}

internal static class ScienceStagePolicy
{
    internal static CodingWorkingState Apply(CodingWorkingState before, CodingWorkingState updated, JsonElement args)
    {
        if (before.Science is null)
        {
            if (args.TryGetProperty("scienceStages", out _)) throw new ArgumentException("scienceStages steht ausschließlich mit aktiviertem Science-Skill zur Verfügung.");
            return updated;
        }
        var stages = before.Science.Stages.ToList();
        if (args.TryGetProperty("scienceStages", out var supplied))
        {
            if (supplied.ValueKind != JsonValueKind.Array || supplied.GetArrayLength() is < 1 or > 16) Fail("scienceStages benötigt 1–16 Änderungen.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in supplied.EnumerateArray())
            {
                Fields(item, ["id", "question", "strategy", "dependsOn", "checks", "openQuestions", "blockers", "outcome"]);
                var id = Text(item, "id", 80);
                if (!ids.Add(id) || !updated.Plan.Any(step => step.Id == id))
                    Reject($"Science-Etappe {id}: eindeutige vorhandene steps-ID erforderlich; steps darf im selben Aufruf angelegt werden.",
                        new PlanValidationIssue("invalid_stage_id", "scienceStages.id", id));
                var prior = stages.FirstOrDefault(stage => stage.Id == id);
                var question = item.TryGetProperty("question", out _) ? Text(item, "question", 800) : prior?.Question ?? "";
                var strategy = item.TryGetProperty("strategy", out _) ? Text(item, "strategy", 1200) : prior?.Strategy ?? "";
                if (prior is not null && updated.Plan.Single(step => step.Id == id).Status == "completed"
                    && before.Plan.Any(step => step.Id == id && step.Status == "completed")
                    && (prior.Question != question || prior.Strategy != strategy))
                    Reject($"Etappe {id}: geänderte Leitfrage oder Prüfstrategie benötigt zuerst einen begründeten Rücksprung.",
                        new PlanValidationIssue("stage_reopen_required", "steps.status", id));
                var checks = prior?.Checks.ToList() ?? [];
                if (item.TryGetProperty("checks", out var suppliedChecks))
                {
                    if (suppliedChecks.ValueKind != JsonValueKind.Array || suppliedChecks.GetArrayLength() > 8) Fail("checks benötigt höchstens acht Einträge.");
                    var checkIds = new HashSet<string>();
                    foreach (var check in suppliedChecks.EnumerateArray())
                    {
                        Fields(check, ["id", "kind", "required", "paths"]);
                        var checkId = Text(check, "id", 80); var kind = Text(check, "kind", 20);
                        if (!checkIds.Add(checkId) || kind is not ("source" or "analytic" or "lean" or "numeric" or "plot" or "publication")) Fail("Check benötigt eindeutige id und gültigen kind.");
                        if (!check.TryGetProperty("required", out var required) || required.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Fail("Check.required muss true oder false sein.");
                        var old = checks.FirstOrDefault(value => value.Id == checkId);
                        if (old is { Required: true } && (!required.GetBoolean() || old.Kind != kind)) Fail($"Pflichtprüfung {id}/{checkId} darf nicht stillschweigend abgeschwächt oder ersetzt werden.");
                        var paths = Strings(check, "paths", 16, 1024, old?.Paths ?? []).Select(NormalizeProjectPath).ToArray();
                        if (paths.Any(path => path is null))
                            Reject("Prüfpfade müssen relative Projektpfade ohne .. oder .git sein.",
                                new PlanValidationIssue("invalid_check_paths", "scienceStages.checks.paths", id, checkId, kind));
                        var normalizedPaths = paths.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                        checks.RemoveAll(value => value.Id == checkId);
                        checks.Add(new(checkId, kind, required.GetBoolean(), normalizedPaths));
                    }
                }
                if (checks.Count > 8) Fail("Eine Etappe darf höchstens acht gespeicherte Prüfungen enthalten.");
                var outcome = item.TryGetProperty("outcome", out _) ? Text(item, "outcome", 20) : prior?.Outcome ?? "open";
                if (outcome is not ("open" or "clarified" or "refuted"))
                    Reject("outcome muss open, clarified oder refuted sein.",
                        new PlanValidationIssue("invalid_stage_outcome", "scienceStages.outcome", id));
                if (checks.SelectMany(check => check.Paths).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 16) Fail("Eine Etappe darf höchstens 16 unterschiedliche Prüfdateien binden; in Teilaufgaben zerlegen.");
                var stage = new ScienceStage(id, question, strategy, Strings(item, "dependsOn", 16, 80, prior?.DependsOn ?? []), checks,
                    Strings(item, "openQuestions", 12, 600, prior?.OpenQuestions ?? []), Strings(item, "blockers", 12, 600, prior?.Blockers ?? []), outcome,
                    DetailsPending: string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(strategy));
                stages.RemoveAll(value => value.Id == id); stages.Add(stage);
            }
        }
        // Planning can precede investigation. Keep the complete user-facing plan
        // immediately, while explicitly recording which scientific details have
        // not yet been chosen. No question, strategy or required check is invented.
        foreach (var step in updated.Plan.Where(step => !stages.Any(stage => stage.Id == step.Id)))
            stages.Add(new(step.Id, "", "", [], [], [], [], DetailsPending: true));
        foreach (var stage in stages)
        {
            if (stage.DependsOn.Any(id => id == stage.Id || !stages.Any(other => other.Id == id))) Fail($"Etappe {stage.Id}: ungültige Abhängigkeit.");
            Visit(stage.Id, []);
        }
        void Visit(string id, HashSet<string> visited)
        {
            if (!visited.Add(id)) Fail("Etappenabhängigkeiten enthalten einen Zyklus.");
            foreach (var parent in stages.Single(stage => stage.Id == id).DependsOn) Visit(parent, new(visited));
        }
        var reopened = before.Plan.Where(old => old.Status == "completed" && updated.Plan.Any(now => now.Id == old.Id && now.Status != "completed")).Select(step => step.Id).ToHashSet();
        if (reopened.Count > 0 && !args.TryGetProperty("explanation", out _))
            Reject("Rücksprung benötigt eine konkrete explanation.",
                reopened.Select(id => new PlanValidationIssue("missing_reopen_explanation", "explanation", id)).ToArray());
        var affected = new HashSet<string>(reopened);
        bool grew;
        do { grew = false; foreach (var stage in stages) if (stage.DependsOn.Any(affected.Contains)) grew |= affected.Add(stage.Id); } while (grew);
        if (affected.Count > 0)
        {
            updated = updated with { Plan = updated.Plan.Select(step => affected.Contains(step.Id) && !reopened.Contains(step.Id) ? step with { Status = "pending" } : step).ToArray() };
            stages = stages.Select(stage => affected.Contains(stage.Id) ? stage with { Outcome = "open" } : stage).ToList();
        }
        updated = updated with { Science = before.Science with { Stages = stages } };
        var issues = new List<PlanValidationIssue>();
        foreach (var stage in stages)
        {
            var step = updated.Plan.Single(step => step.Id == stage.Id);
            if (step.Status is "in_progress" or "completed" && stage.DependsOn.Any(id => updated.Plan.Single(step => step.Id == id).Status != "completed"))
                issues.Add(new("stage_dependencies_open", "scienceStages.dependsOn", stage.Id,
                    Message: $"Etappe {stage.Id}: abhängige Etappe ist noch nicht freigegeben."));
            if (step.Status != "completed") continue;
            if (stage.DetailsPending || string.IsNullOrWhiteSpace(stage.Question) || string.IsNullOrWhiteSpace(stage.Strategy))
                issues.AddRange(new[] { (Field: "question", Value: stage.Question), (Field: "strategy", Value: stage.Strategy) }
                        .Where(item => string.IsNullOrWhiteSpace(item.Value))
                        .Select(item => new PlanValidationIssue("missing_stage_details", "scienceStages." + item.Field, stage.Id,
                            Message: $"Etappe {stage.Id}: {item.Field} fehlt ({(item.Field == "question" ? "Leitfrage" : "Prüfstrategie")}). Sende das Feld in scienceStages für diese Etappe mit.")));
            if (stage.Outcome == "open" || stage.Blockers.Count > 0)
                issues.Add(new("stage_outcome_open", stage.Blockers.Count > 0 ? "scienceStages.blockers" : "scienceStages.outcome", stage.Id,
                    Message: stage.Blockers.Count > 0
                        ? $"Etappe {stage.Id}: dokumentierte Blockaden verhindern completed. Halte die offene Etappe pending oder bearbeite die Blockaden."
                        : $"Etappe {stage.Id}: Für completed ist scienceStages.outcome ausdrücklich clarified oder refuted erforderlich. Ist das Ergebnis offen, bleibt die Etappe pending."));
        }
        if (issues.Count > 0)
            Reject(string.Join(" ", issues.Select(issue => issue.Message).Where(message => message is not null).Distinct()), issues.ToArray());
        return updated;

    }

    /// <summary>
    /// A Science stage cannot be completed while a Lean file written or edited in this session's working state
    /// has not been submitted to math.formalProof since its last change. A failed check counts as attempted:
    /// the skill then requires the statement to stay explicitly unproven, which is not enforced here.
    /// </summary>
    internal static void ThrowIfUncheckedLean(CodingWorkingState before, CodingWorkingState updated,
        IReadOnlyCollection<string>? runningChecks = null)
    {
        if (updated.Science is null) return;
        var completing = updated.Plan.Where(step => step.Status == "completed"
            && !before.Plan.Any(old => old.Id == step.Id && old.Status == "completed")).Select(static step => step.Id).ToArray();
        if (completing.Length == 0) return;
        ThrowIfPublicationNameErrors(updated, completing);
        var openFiles = UncheckedLeanFiles(updated);
        if (openFiles.Count == 0)
        {
            ThrowIfMissingCounterChecks(updated, completing, runningChecks);
            return;
        }
        var issues = completing.Select(id => new PlanValidationIssue("lean_unchecked", "steps.status", id, Kind: "lean", Paths: openFiles)).ToArray();
        if (runningChecks is { Count: > 0 } && openFiles.All(path => runningChecks.Any(running => SamePath(running, path))))
            Reject($"Die Lean-Prüfung von {string.Join(", ", openFiles)} läuft noch im Hintergrund. Warte mit process.wait auf ihr Ergebnis "
                + "und schließe die Etappe erst danach ab; starte die Prüfung nicht erneut.", issues);
        Reject($"Lean-Datei(en) {string.Join(", ", openFiles)} wurden geschrieben oder geändert, aber seitdem nicht mit math.formalProof geprüft. "
            + "Prüfe jede Datei jetzt mit math.formalProof (operation=check, path=<Datei>) und behebe Compilerdiagnosen. "
            + "Ein FEHLER der Ehrlichkeitsprüfung (lean_ehrlichkeit.py) und eine Gegenprobe zählen nicht als Prüfung. "
            + WayOut, issues);
    }

    /// <summary>
    /// Skill „Lean-Beweis“ (always on, no switch): every Lean file written
    /// or changed in this working state needs a valid counter check after its last change before a stage completes.
    /// An accepted check brings the counter checks along. A file whose last check failed cannot get a valid one:
    /// the rejection then names the way out instead of asking for a counter check that must fail.
    /// </summary>
    private static void ThrowIfMissingCounterChecks(CodingWorkingState state, string[] completing, IReadOnlyCollection<string>? runningChecks)
    {
        var open = LeanWrites(state).Where(write => !state.Evidence.Any(check => (check.CounterCheck || check.Probed) && check.Sequence > write.Sequence
                && (SamePath(check.Path, write.Path) || SamePath(check.VerificationPath, write.Path)))).ToArray();
        if (open.Length == 0) return;
        var missing = open.Select(static write => write.Path).ToArray();
        PlanValidationIssue[] Issues(string code, string[] paths) =>
            completing.Select(id => new PlanValidationIssue(code, "steps.status", id, Kind: "lean", Paths: paths)).ToArray();
        if (runningChecks is { Count: > 0 } && missing.All(path => runningChecks.Any(running => SamePath(running, path))))
            Reject($"Die Lean-Prüfung von {string.Join(", ", missing)} läuft noch im Hintergrund. Warte mit process.wait auf ihr Ergebnis "
                + "und schließe die Etappe erst danach ab; starte die Prüfung nicht erneut.", Issues("lean_counter_check_missing", missing));
        var unproved = open.Where(write => state.Evidence.Where(check => check.Tool == "math.formalProof" && !check.CounterCheck
                && check.Sequence > write.Sequence && SamePath(check.Path, write.Path))
            .OrderByDescending(static check => check.Sequence).FirstOrDefault() is { FormalVerified: false }).Select(static write => write.Path).ToArray();
        if (unproved.Length > 0)
            Reject($"{string.Join(", ", unproved)} ist nicht bewiesen: Die letzte Prüfung ist gescheitert. " + WayOut, Issues("lean_unproved", unproved));
        Reject($"Für {string.Join(", ", missing)} fehlt seit der letzten Änderung eine gültige Gegenprobe. Führe math.formalProof mit "
            + "operation=check und path=<Datei> aus; die Gegenproben laufen dabei mit (einzeln: operation=counterCheck). Einen Befund behebst du oder nennst ihn ausdrücklich.",
            Issues("lean_counter_check_missing", missing));
    }

    private const string WayOut = "Gelingt der Beweis nicht, nimm den offenen Satz aus der Datei, prüfe sie erneut und nenne die Aussage ausdrücklich "
        + "unbewiesen. Verlangt die Etappe genau diesen Beweis, bleibt sie offen.";

    /// <summary>
    /// Skill „Lean-Beweis“: a stage with a publication check cannot complete while the last write of Publikation.md
    /// reported a FEHLER of the theorem-name comparison (rule P1, e.g. a cited Lean file that does not exist).
    /// </summary>
    private static void ThrowIfPublicationNameErrors(CodingWorkingState state, string[] completing)
    {
        var publicationStages = completing.Where(id => state.Science!.Stages.FirstOrDefault(stage => stage.Id == id)?.Checks
            .Any(static check => check.Kind == "publication") == true).ToArray();
        if (publicationStages.Length == 0) return;
        var last = state.Evidence.Where(static item => item.Success && item.Tool is "coding.write" or "coding.edit"
                && item.Path is { } path && path.Replace('\\', '/').Split('/')[^1].Equals("Publikation.md", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static item => item.Sequence).FirstOrDefault();
        if (last is not { PublicationNameErrors: > 0 }) return;
        Reject($"Publikation.md nennt Lean-Belege, die es nicht gibt ({last.PublicationNameErrors} Satznamen-Fehler im Abgleich mit work/lean, Regel P1). "
            + "Korrigiere die Verweise in Publikation.md; erst danach lässt sich die Publikationsetappe abschließen.",
            publicationStages.Select(id => new PlanValidationIssue("publication_theorem_names", "steps.status", id, Kind: "publication")).ToArray());
    }

    private static IEnumerable<(string Path, long Sequence)> LeanWrites(CodingWorkingState state) => state.Evidence
        .Where(static item => item.Success && item.Tool is "coding.write" or "coding.edit"
            && item.Path is { } path && path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase))
        .GroupBy(static item => item.Path!.Replace('\\', '/').TrimStart('.', '/'), StringComparer.OrdinalIgnoreCase)
        .Select(static group => (Path: group.Key, Sequence: group.Max(static item => item.Sequence)));

    internal static IReadOnlyList<string> UncheckedLeanFiles(CodingWorkingState state)
    {
        var writes = state.Evidence
            .Where(static item => item.Success && item.Tool is "coding.write" or "coding.edit"
                && item.Path is { } path && path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase))
            .GroupBy(static item => item.Path!.Replace('\\', '/').TrimStart('.', '/'), StringComparer.OrdinalIgnoreCase)
            .Select(static group => (Path: group.Key, Sequence: group.Max(static item => item.Sequence)));
        return writes.Where(write => !state.Evidence.Any(check => check.Tool == "math.formalProof" && !check.CounterCheck && check.Sequence > write.Sequence
                && (SamePath(check.Path, write.Path) || SamePath(check.VerificationPath, write.Path))))
            .Select(static write => write.Path).ToArray();
    }

    private static bool SamePath(string? candidate, string path)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var normalized = candidate.Replace('\\', '/').TrimStart('.', '/');
        return normalized.Equals(path, StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith("/" + path, StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/" + normalized, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? NormalizeProjectPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':')) return null;
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part == ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))) return null;
        var relative = string.Join('/', parts.Where(part => part != "."));
        return relative.Length == 0 ? null : relative;
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Reject(string message, params PlanValidationIssue[] issues) => throw new PlanValidationException(
        message + " Das gesamte Planupdate wurde abgelehnt.", issues.Select(issue => issue with { Message = issue.Message ?? message }).ToArray());

    internal static CodingToolEvidence BindReceipt(CodingWorkingState state, CodingToolEvidence receipt, JsonElement result)
    {
        var proof = FindProof(result);
        var verified = proof.ValueKind == JsonValueKind.Object && TextOrNull(proof, "formalVerification") == "KernelAccepted" && TextOrNull(proof, "axiomAudit") == "passed";
        var proofPath = verified ? ResolveProofPath(result, proof) : null;
        return receipt with { Success = receipt.Success && !(receipt.Tool is "math.numeric" or "math.symbolic" or "math.smt" && HasFailedMathProcess(result)),
            FormalVerified = receipt.Tool == "math.formalProof" && verified,
            VerificationPath = proofPath,
            // Skill „Lean-Beweis“: a check withheld by a FEHLER of lean_ehrlichkeit.py leaves the file unchecked, so the
            // stage stays open until the finding is fixed. A counter check is recorded as such, never as a check; an
            // invalid one (ORIGINAL fails, unknown theorem name) reports success=false and counts as none.
            Path = receipt.Tool == "math.formalProof" && (HasFlag(result, "honestyBlocked")
                || HasFlag(result, "counterCheck") && !(receipt.Success && !IsFailed(result))) ? null : receipt.Path,
            Probed = receipt.Tool == "math.formalProof" && verified && (HasFlag(result, LeanResultProjection.ProbedField)
                || proof.TryGetProperty("gegenproben", out var probes) && probes.ValueKind == JsonValueKind.Object),
            CounterCheck = receipt.Tool == "math.formalProof" && HasFlag(result, "counterCheck") && receipt.Success
                && !IsFailed(result),
            PublicationNameErrors = receipt.Tool is "coding.write" or "coding.edit" ? PublicationErrors(result) : 0 };
    }

    private static bool IsFailed(JsonElement result) => result.ValueKind == JsonValueKind.Object
        && CodingWorkingStateReducer.IsFailedResult(CodingWorkingStateReducer.Unwrap(result));

    /// <summary>FEHLER of rule P1 that Missum reported after a write of Publikation.md (publikationsabgleich.fehler).</summary>
    private static int PublicationErrors(JsonElement value, int depth = 0)
    {
        if (depth > 4 || value.ValueKind != JsonValueKind.Object) return 0;
        if (value.TryGetProperty("publikationsabgleich", out var comparison) && comparison.ValueKind == JsonValueKind.Object
            && comparison.TryGetProperty("fehler", out var errors) && errors.ValueKind == JsonValueKind.Number && errors.TryGetInt32(out var count))
            return count;
        foreach (var nested in new[] { "result", "data" })
            if (value.TryGetProperty(nested, out var inner) && PublicationErrors(inner, depth + 1) is var found and > 0) return found;
        return 0;
    }

    private static bool HasFlag(JsonElement value, string name, int depth = 0)
    {
        if (depth > 4 || value.ValueKind != JsonValueKind.Object) return false;
        if (value.TryGetProperty(name, out var flag) && flag.ValueKind == JsonValueKind.True) return true;
        if (TextOrNull(value, "operation") == name) return true;
        foreach (var nested in new[] { "result", "data" })
            if (value.TryGetProperty(nested, out var inner) && HasFlag(inner, name, depth + 1)) return true;
        return false;
    }

    private static bool HasFailedMathProcess(JsonElement value, int depth = 0)
    {
        if (depth > 6 || value.ValueKind != JsonValueKind.Object) return false;
        if (TextOrNull(value, "verificationStatus") == "ProcessFailed"
            || value.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False
            || value.TryGetProperty("exitCode", out var exit) && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var code) && code != 0)
            return true;
        if (value.TryGetProperty("runs", out var runs) && runs.ValueKind == JsonValueKind.Array
            && runs.EnumerateArray().Any(run => HasFailedMathProcess(run, depth + 1))) return true;
        foreach (var name in new[] { "result", "data" })
            if (value.TryGetProperty(name, out var nested) && HasFailedMathProcess(nested, depth + 1)) return true;
        return false;
    }

    internal static CodingWorkingState ImportDelegatedEvidence(CodingWorkingState state, JsonElement trustedResult)
    {
        if (trustedResult.ValueKind != JsonValueKind.Object
            || !trustedResult.TryGetProperty("completionEvidence", out var list) || list.ValueKind != JsonValueKind.Array
            || !trustedResult.TryGetProperty("runId", out var run) || run.ValueKind != JsonValueKind.String) return state;
        var calls = new Dictionary<string, LmToolCall>(StringComparer.Ordinal);
        var child = CodingWorkingState.Create("Delegierte Belege") with { Science = new(ScienceSkill.Profile, []) };
        foreach (var entry in list.EnumerateArray())
        {
            var message = entry.Deserialize<LmChatMessage>(Missum.Ai.Contracts.MissumAiProtocol.CreateJsonOptions());
            if (message is null) continue;
            foreach (var call in message.ToolCalls ?? []) calls[call.Id] = call;
            if (message.Role == "tool" && message.ToolCallId is { } id && calls.TryGetValue(id, out var completed))
                child = CodingWorkingStateReducer.ObserveToolResult(child, completed, message.Content ?? "{}");
        }
        var existing = state.Evidence.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        var additions = child.Evidence.Where(item => item.Success && !existing.Contains(item.Id)).Select(item => item with
        { SourceRunId = run.GetString(), Historical = true, Sequence = state.Sequence + 1 }).ToArray();
        if (additions.Length == 0) return state;
        return state with { Evidence = CodingWorkingStateReducer.KeepEvidence(state.Evidence.Concat(additions)), Sequence = state.Sequence + 1 };

    }
    private static JsonElement FindProof(JsonElement value, int depth = 0)
    {
        if (depth > 6 || value.ValueKind != JsonValueKind.Object) return default;
        if (value.TryGetProperty("formalVerification", out _) && value.TryGetProperty("axiomAudit", out _)) return value;
        foreach (var name in new[] { "result", "lean", "proof", "data" })
            if (value.TryGetProperty(name, out var nested) && FindProof(nested, depth + 1) is { ValueKind: JsonValueKind.Object } found) return found;
        return default;
    }
    private static string? ResolveProofPath(JsonElement result, JsonElement proof, int depth = 0)
    {
        var source = TextOrNull(proof, "source")?.Replace('\\', '/');
        if (source is null || depth > 6) return source;
        if (result.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "result", "data" })
                if (result.TryGetProperty(name, out var nested)) return ResolveProofPath(nested, proof, depth + 1);
        }
        return source;
    }
    private static string? TextOrNull(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static string Text(JsonElement item, string name, int maximum) => TextOrNull(item, name) is { Length: > 0 } text && text.Length <= maximum && !string.IsNullOrWhiteSpace(text) ? text : throw new ArgumentException($"{name} benötigt 1–{maximum} Zeichen.");
    private static IReadOnlyList<string> Strings(JsonElement item, string name, int count, int length, IReadOnlyList<string> fallback)
    {
        if (!item.TryGetProperty(name, out var array)) return fallback;
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > count) throw new ArgumentException($"{name} benötigt ein Array mit höchstens {count} Einträgen.");
        var values = array.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text && text.Length <= length ? text : throw new ArgumentException($"{name} enthält ungültigen Text.")).ToArray();
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Length) Fail($"{name} enthält doppelte Einträge.");
        return values;
    }
    private static void Fields(JsonElement item, string[] allowed)
    {
        if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Any(field => !allowed.Contains(field.Name, StringComparer.Ordinal))) Fail("Unbekanntes Science-Feld oder ungültiges Objekt.");
    }
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Fail(string message) => throw new ArgumentException(message + " Das gesamte Planupdate wurde abgelehnt.");
}
