using System.Text.Json;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// The scientific details of the plan. Everything a plan update brings along is stored; only the completion of a stage has
/// conditions: question, strategy and a settled outcome, no documented blocker, completed prerequisites, and checked Lean
/// files. While one of them is missing, the stage stays in progress and its completion waits
/// (<see cref="ScienceStage.CompletionPending"/>) until a later update brings the missing part.
/// </summary>
internal static class ScienceStagePolicy
{
    /// <param name="runningLeanChecks">Lean files whose check still runs; null when the run has no Lean tool.</param>
    internal static ScienceState? Apply(CodingWorkingState before, CodingPlanList steps, CodingPlanList criteria, CodingPlanInput input,
        IReadOnlyCollection<string>? runningLeanChecks, List<string> notes)
    {
        if (before.Science is not { } science)
        {
            if (input.Stages is { Count: > 0 })
                notes.Add("scienceStages ist nicht gespeichert: Diese Angaben gehören zum Science-Skill, der in diesem Lauf nicht aktiv ist.");
            return null;
        }
        var stages = Keep(science, steps)!.Stages.ToList();
        var touched = new HashSet<string>(StringComparer.Ordinal);
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var outcomes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in input.Stages ?? [])
        {
            if (ResolveStep(steps, criteria, item, notes) is not { } id) continue;
            var index = stages.FindIndex(stage => stage.Id == id);
            var stage = Merge(index < 0 ? new(id, "", "", [], [], [], []) : stages[index], item,
                settled: IsCompleted(before, id) && steps.Status(id) == "completed", notes);
            if (index < 0) stages.Add(stage);
            else stages[index] = stage;
            touched.Add(id);
            if (item.DependsOn is not null) linked.Add(id);
            if (item.Outcome is not null) outcomes.Add(id);
        }
        // Planning can precede investigation. Keep the complete user-facing plan
        // immediately, while explicitly recording which scientific details have
        // not yet been chosen. No question, strategy or required check is invented.
        foreach (var step in steps.Items.Where(step => !stages.Any(stage => stage.Id == step.Id)))
            stages.Add(new(step.Id, "", "", [], [], [], [], DetailsPending: true));
        Link(stages, linked, steps, notes);
        // A stage that is worked on again has no settled outcome any more.
        for (var index = 0; index < stages.Count; index++)
            if (IsCompleted(before, stages[index].Id) && steps.Status(stages[index].Id) != "completed" && !outcomes.Contains(stages[index].Id))
                stages[index] = stages[index] with { Outcome = "open" };
        Settle(before, steps, stages, touched, runningLeanChecks, notes);
        return science with { Stages = stages };
    }

    /// <summary>The details of the steps that are in the plan; everything about removed ones goes with them.</summary>
    internal static ScienceState? Keep(ScienceState? science, CodingPlanList steps) => science is null ? null : science with
    {
        Stages = [.. science.Stages.Where(stage => steps.Status(stage.Id) is not null)
            .Select(stage => stage with { DependsOn = [.. stage.DependsOn.Where(id => steps.Status(id) is not null)] })],
    };

    /// <summary>What a stage still needs before it can be completed: question, strategy or outcome.</summary>
    internal static string[] MissingDetails(ScienceStage stage) => [.. new[]
    {
        string.IsNullOrWhiteSpace(stage.Question) ? "question" : null,
        string.IsNullOrWhiteSpace(stage.Strategy) ? "strategy" : null,
        stage.Outcome == "open" ? "outcome" : null,
    }.OfType<string>()];

    private static bool IsCompleted(CodingWorkingState state, string id) => state.Plan.Any(step => step.Id == id && step.Status == "completed");

    private static string? ResolveStep(CodingPlanList steps, CodingPlanList criteria, PlanStageInput item, List<string> notes)
    {
        if (item.Id is not { } id)
        {
            notes.Add("scienceStages: Eine Etappe ohne id ist nicht gespeichert.");
            return null;
        }
        if (steps.Locate(id) is { } known) return known;
        if (criteria.Locate(id) is { } criterion)
        {
            notes.Add($"„{criterion}“ ist ein Abnahmekriterium; scienceStages gehört zu den Etappen aus steps. Diese Angaben sind nicht gespeichert.");
            return null;
        }
        if ((item.Question ?? item.Strategy) is not { } title)
        {
            notes.Add($"scienceStages: „{id}“ steht nicht in steps; diese Angaben sind nicht gespeichert.");
            return null;
        }
        steps.Add(id, CodingPlanInput.Cut(title, CodingPlanInput.MaximumTitle), null);
        notes.Add($"„{id}“ stand nicht in steps und ist jetzt mit der Leitfrage als Titel angelegt.");
        return id;
    }

    private static ScienceStage Merge(ScienceStage stage, PlanStageInput item, bool settled, List<string> notes)
    {
        // The result of a completed stage answers its stored question; a new one needs the stage to be reopened.
        var kept = false;
        string Text(string? sent, string stored)
        {
            if (sent is null || sent == stored) return stored;
            if (!settled || string.IsNullOrWhiteSpace(stored)) return sent;
            kept = true;
            return stored;
        }
        var question = Text(item.Question, stage.Question);
        var strategy = Text(item.Strategy, stage.Strategy);
        if (kept) notes.Add($"„{stage.Id}“ ist abgeschlossen; Leitfrage und Prüfstrategie bleiben wie gespeichert. Für eine neue Prüfung setze die Etappe zuerst auf in_progress.");
        return stage with
        {
            Question = question, Strategy = strategy,
            DetailsPending = string.IsNullOrWhiteSpace(question) || string.IsNullOrWhiteSpace(strategy),
            DependsOn = item.DependsOn ?? stage.DependsOn, OpenQuestions = item.OpenQuestions ?? stage.OpenQuestions,
            Blockers = item.Blockers ?? stage.Blockers, Outcome = item.Outcome ?? stage.Outcome,
            Checks = item.Checks is null ? stage.Checks : MergeChecks(stage, item.Checks, notes),
        };
    }

    private static List<ScienceCheck> MergeChecks(ScienceStage stage, IReadOnlyList<PlanCheckInput> sent, List<string> notes)
    {
        var checks = stage.Checks.ToList();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in sent)
        {
            var id = item.Id ?? item.Kind;
            var index = checks.FindIndex(check => check.Id == id);
            if (id is null || (item.Kind ?? (index < 0 ? null : checks[index].Kind)) is not { } kind)
            {
                notes.Add($"„{stage.Id}“: Eine Prüfung ohne gültigen kind ist nicht gespeichert; gültig sind source, analytic, lean, numeric, plot und publication.");
                continue;
            }
            if (index >= 0 && seen.Contains(id) && checks[index].Kind != kind)
            {
                // One id for two kinds in the same call means two checks.
                id += "-" + kind;
                index = checks.FindIndex(check => check.Id == id);
            }
            var paths = Paths(stage.Id, item.Paths, notes);
            if (index < 0) checks.Add(new(id, kind, item.Required ?? true, paths ?? []));
            else
            {
                var stored = checks[index];
                if (stored.Required && (item.Required == false || stored.Kind != kind))
                    notes.Add($"„{stage.Id}“: Die Pflichtprüfung {id} ({stored.Kind}) bleibt unverändert Pflicht.");
                checks[index] = stored with
                {
                    Kind = stored.Required ? stored.Kind : kind, Required = stored.Required || (item.Required ?? stored.Required),
                    Paths = paths is null ? stored.Paths : seen.Contains(id) ? [.. stored.Paths.Union(paths, StringComparer.OrdinalIgnoreCase)] : paths,
                };
            }
            seen.Add(id);
        }
        return checks;
    }

    private static string[]? Paths(string stageId, IReadOnlyList<string>? sent, List<string> notes)
    {
        if (sent is null) return null;
        var outside = sent.Where(static path => NormalizeProjectPath(path) is null).ToArray();
        if (outside.Length > 0)
            notes.Add($"„{stageId}“: Prüfdateien sind relative Projektpfade; nicht gespeichert: {string.Join(", ", outside)}.");
        return [.. sent.Select(NormalizeProjectPath).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>Keeps the prerequisites that exist and do not lead back to their own stage.</summary>
    private static void Link(List<ScienceStage> stages, HashSet<string> linked, CodingPlanList steps, List<string> notes)
    {
        var parents = stages.Where(stage => !linked.Contains(stage.Id))
            .ToDictionary(static stage => stage.Id, static stage => stage.DependsOn, StringComparer.Ordinal);
        bool Reaches(string from, string to, HashSet<string> seen) => from == to
            || seen.Add(from) && parents.TryGetValue(from, out var next) && next.Any(id => Reaches(id, to, seen));
        foreach (var stage in stages.Where(stage => linked.Contains(stage.Id)))
        {
            var accepted = new List<string>();
            var dropped = new List<string>();
            foreach (var id in stage.DependsOn)
                if (steps.Locate(id) is not { } parent || Reaches(parent, stage.Id, [])) dropped.Add(id);
                else if (!accepted.Contains(parent)) accepted.Add(parent);
            parents[stage.Id] = accepted;
            if (dropped.Count > 0)
                notes.Add($"„{stage.Id}“: Diese Voraussetzungen gibt es nicht oder sie bilden einen Kreis; nicht gespeichert: {string.Join(", ", dropped)}.");
        }
        for (var index = 0; index < stages.Count; index++) stages[index] = stages[index] with { DependsOn = parents[stages[index].Id] };
    }

    private static void Settle(CodingWorkingState before, CodingPlanList steps, List<ScienceStage> stages, HashSet<string> touched,
        IReadOnlyCollection<string>? runningLeanChecks, List<string> notes)
    {
        // A completion that had to wait is taken up again unless this update gives the stage another status.
        var resumed = stages.Where(stage => stage.CompletionPending && !steps.Statuses.ContainsKey(stage.Id)).Select(static stage => stage.Id).ToArray();
        foreach (var id in resumed) steps.SetStatus(id, "completed");
        var claimed = steps.Items.Where(step => step.Status == "completed" && (touched.Contains(step.Id) || !IsCompleted(before, step.Id)))
            .Select(static step => step.Id).ToHashSet(StringComparer.Ordinal);
        var lean = runningLeanChecks is null || claimed.Count == 0 ? null : LeanBlock(before, runningLeanChecks);
        var publication = runningLeanChecks is null || claimed.Count == 0 ? null : PublicationBlock(before);
        string? Block(ScienceStage stage) => IsCompleted(before, stage.Id) ? null
            : lean ?? (stage.Checks.Any(static check => check.Kind == "publication") ? publication : null);
        string[] Open(ScienceStage stage) => [.. stage.DependsOn.Where(id => steps.Status(id) != "completed")];

        var held = new List<ScienceStage>();
        var reset = new List<string>();
        bool changed;
        do
        {
            changed = false;
            for (var index = 0; index < stages.Count; index++)
            {
                var stage = stages[index];
                if (steps.Status(stage.Id) != "completed") continue;
                var open = Open(stage);
                if (!claimed.Contains(stage.Id)) open = [.. open.Where(id => IsCompleted(before, id))];
                if (open.Length == 0 && (!claimed.Contains(stage.Id)
                    || stage.Blockers.Count == 0 && MissingDetails(stage).Length == 0 && Block(stage) is null)) continue;
                changed = true;
                if (claimed.Contains(stage.Id) || open.All(id => held.Any(other => other.Id == id)))
                {
                    held.Add(stage);
                    steps.SetStatus(stage.Id, "in_progress");
                    continue;
                }
                // A result that builds on a reopened stage has to be confirmed again.
                reset.Add(stage.Id);
                steps.SetStatus(stage.Id, "pending");
                stages[index] = stage with { Outcome = "open" };
            }
        } while (changed);

        for (var index = 0; index < stages.Count; index++)
            stages[index] = stages[index] with { CompletionPending = held.Any(stage => stage.Id == stages[index].Id) };
        var finished = resumed.Where(id => steps.Status(id) == "completed").ToArray();
        if (finished.Length > 0) notes.Add($"Jetzt abgeschlossen: {string.Join(", ", finished)}.");
        if (reset.Count > 0) notes.Add($"Auf pending zurückgesetzt, weil eine Voraussetzung wieder offen ist: {string.Join(", ", reset)}.");
        var incomplete = held.Where(static stage => MissingDetails(stage).Length > 0).ToArray();
        if (incomplete.Length > 0)
            notes.Add($"Noch nicht abgeschlossen, weil Angaben fehlen: {string.Join("; ", incomplete.Select(static stage => stage.Id + " (" + string.Join(", ", MissingDetails(stage)) + ")"))}. "
                + $"Sende nur diese nach, dann gelten die Etappen als abgeschlossen: {CompletionExample(incomplete)}. "
                + "outcome ist clarified oder refuted; ist das Ergebnis noch offen, setze die Etappe auf pending.");
        foreach (var stage in held.Where(static stage => stage.Blockers.Count > 0))
            notes.Add($"„{stage.Id}“ ist noch nicht abgeschlossen, weil eine Blockade dokumentiert ist („{CodingPlanInput.Cut(stage.Blockers[0], 160)}“). "
                + "Ist sie gelöst, sende blockers: [] für diese Etappe; sonst setze sie auf pending.");
        foreach (var group in held.Where(stage => Block(stage) is not null).GroupBy(stage => Block(stage)!, static stage => stage.Id))
            notes.Add($"Noch nicht abgeschlossen: {string.Join(", ", group)}. {group.Key} Der nächste Planaufruf danach übernimmt den Abschluss.");
        foreach (var stage in held.Where(stage => Open(stage).Length > 0))
            notes.Add($"„{stage.Id}“ wird abgeschlossen, sobald ihre Voraussetzung abgeschlossen ist: {string.Join(", ", Open(stage))}.");
        // Starting a stage early is allowed; the note only reminds of a prerequisite nobody has reported as done.
        foreach (var stage in stages.Where(stage => !stage.CompletionPending && steps.Statuses.GetValueOrDefault(stage.Id) == "in_progress"
            && !before.Plan.Any(step => step.Id == stage.Id && step.Status == "in_progress")))
            if (Open(stage).Where(id => !held.Any(other => other.Id == id)).ToArray() is { Length: > 0 } open)
                notes.Add($"„{stage.Id}“ baut auf einer noch offenen Etappe auf: {string.Join(", ", open)}.");
    }

    /// <summary>The call that brings the missing details, ready to be filled in.</summary>
    private static string CompletionExample(IEnumerable<ScienceStage> stages) => ToolResultJson.Serialize(new
    {
        scienceStages = stages.Select(static stage => new Dictionary<string, string> { ["id"] = stage.Id }
            .Concat(MissingDetails(stage).Select(static field => KeyValuePair.Create(field, field == "outcome" ? "clarified" : "…")))
            .ToDictionary(static field => field.Key, static field => field.Value)),
    });

    /// <summary>
    /// Why no stage can be completed at the moment: a Lean file written or edited in this working state has not been checked
    /// since its last change, or lacks a valid counter check (skill „Lean-Beweis“). A failed check counts as attempted; the
    /// way out is then named instead of asking for a counter check that must fail.
    /// </summary>
    private static string? LeanBlock(CodingWorkingState state, IReadOnlyCollection<string> runningChecks)
    {
        string? Running(string[] files) => files.All(path => runningChecks.Any(running => SamePath(running, path)))
            ? $"Die Lean-Prüfung von {string.Join(", ", files)} läuft noch im Hintergrund. Warte mit process.wait auf ihr Ergebnis und starte sie nicht erneut." : null;
        var writes = LeanWrites(state).ToArray();
        var untested = writes.Where(write => !state.Evidence.Any(check => check.Tool == "math.formalProof" && !check.CounterCheck
            && check.Sequence > write.Sequence && (SamePath(check.Path, write.Path) || SamePath(check.VerificationPath, write.Path))))
            .Select(static write => write.Path).ToArray();
        if (untested.Length > 0)
            return Running(untested) ?? $"Lean-Datei(en) {string.Join(", ", untested)} wurden geschrieben oder geändert, aber seitdem nicht mit math.formalProof geprüft. "
                + "Prüfe jede Datei jetzt mit math.formalProof (operation=check, path=<Datei>) und behebe Compilerdiagnosen. "
                + "Ein FEHLER der Ehrlichkeitsprüfung (lean_ehrlichkeit.py) und eine Gegenprobe zählen nicht als Prüfung. " + WayOut;
        // An accepted check brings the counter checks along.
        var open = writes.Where(write => !state.Evidence.Any(check => (check.CounterCheck || check.Probed) && check.Sequence > write.Sequence
            && (SamePath(check.Path, write.Path) || SamePath(check.VerificationPath, write.Path)))).ToArray();
        if (open.Length == 0) return null;
        var missing = open.Select(static write => write.Path).ToArray();
        if (Running(missing) is { } running) return running;
        var unproved = open.Where(write => state.Evidence.Where(check => check.Tool == "math.formalProof" && !check.CounterCheck
                && check.Sequence > write.Sequence && SamePath(check.Path, write.Path))
            .OrderByDescending(static check => check.Sequence).FirstOrDefault() is { FormalVerified: false }).Select(static write => write.Path).ToArray();
        return unproved.Length > 0
            ? $"{string.Join(", ", unproved)} ist nicht bewiesen: Die letzte Prüfung ist gescheitert. " + WayOut
            : $"Für {string.Join(", ", missing)} fehlt seit der letzten Änderung eine gültige Gegenprobe. Führe math.formalProof mit "
                + "operation=check und path=<Datei> aus; die Gegenproben laufen dabei mit (einzeln: operation=counterCheck). Einen Befund behebst du oder nennst ihn ausdrücklich.";
    }

    private const string WayOut = "Gelingt der Beweis nicht, nimm den offenen Satz aus der Datei, prüfe sie erneut und nenne die Aussage ausdrücklich "
        + "unbewiesen. Verlangt die Etappe genau diesen Beweis, bleibt sie offen.";

    /// <summary>
    /// Skill „Lean-Beweis“: a stage with a publication check stays open while the last write of Publikation.md reported a
    /// FEHLER of the theorem-name comparison (rule P1, e.g. a cited Lean file that does not exist).
    /// </summary>
    private static string? PublicationBlock(CodingWorkingState state) =>
        state.Evidence.Where(static item => item.Success && item.Tool is "coding.write" or "coding.edit"
                && item.Path is { } path && path.Replace('\\', '/').Split('/')[^1].Equals("Publikation.md", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static item => item.Sequence).FirstOrDefault() is { PublicationNameErrors: > 0 and var errors }
            ? $"Publikation.md nennt Lean-Belege, die es nicht gibt ({errors} Satznamen-Fehler im Abgleich mit work/lean, Regel P1). Korrigiere die Verweise in Publikation.md."
            : null;

    private static IEnumerable<(string Path, long Sequence)> LeanWrites(CodingWorkingState state) => state.Evidence
        .Where(static item => item.Success && item.Tool is "coding.write" or "coding.edit"
            && item.Path is { } path && path.EndsWith(".lean", StringComparison.OrdinalIgnoreCase))
        .GroupBy(static item => item.Path!.Replace('\\', '/').TrimStart('.', '/'), StringComparer.OrdinalIgnoreCase)
        .Select(static group => (Path: group.Key, Sequence: group.Max(static item => item.Sequence)));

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
}
