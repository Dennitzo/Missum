using System.Text.Json;

namespace Missum.Ai.Server.Core.Coding;

internal sealed record PlanEntryInput(string? Id, string? Title, string? Status);
internal sealed record PlanCheckInput(string? Id, string? Kind, bool? Required, IReadOnlyList<string>? Paths);
internal sealed record PlanStageInput(string? Id, string? Question, string? Strategy, string? Outcome,
    IReadOnlyList<string>? DependsOn, IReadOnlyList<string>? OpenQuestions, IReadOnlyList<string>? Blockers,
    IReadOnlyList<PlanCheckInput>? Checks);

/// <summary>
/// Reads the arguments of coding.updatePlan. The plan is bookkeeping, so no call is refused: any JSON is accepted, every
/// usable part counts, and <see cref="Notes"/> tells the model what was shortened, interpreted or left out.
/// </summary>
internal sealed class CodingPlanInput
{
    internal const int MaximumTitle = 400;
    private const int MaximumId = 80;
    private static readonly HashSet<string> EntryFields = new(StringComparer.Ordinal)
    {
        "id", "key", "title", "titel", "text", "content", "name", "description", "step", "task", "status", "state", "done", "completed",
    };
    private static readonly HashSet<string> StageFields = new(StringComparer.Ordinal)
    {
        "id", "question", "leitfrage", "strategy", "prüfstrategie", "outcome", "dependson", "openquestions", "blockers", "checks",
    };
    private static readonly HashSet<string> CheckFields = new(StringComparer.Ordinal) { "id", "kind", "type", "required", "paths", "path" };
    // Fields of earlier formats, and fields of the receipt a model may send back.
    private static readonly HashSet<string> SilentFields = new(StringComparer.Ordinal)
    {
        "evidenceids", "evidencequery", "review", "explanation", "detailspending", "completionpending", "reopenedatsequence",
    };
    private readonly List<string> _notes = [];
    private readonly List<string> _unknown = [];

    internal IReadOnlyList<PlanEntryInput>? Steps { get; private set; }
    internal IReadOnlyList<PlanEntryInput>? Criteria { get; private set; }
    internal IReadOnlyList<PlanStageInput>? Stages { get; private set; }
    internal IReadOnlyList<string>? Facts { get; private set; }
    internal IReadOnlyList<string>? RejectedHypotheses { get; private set; }
    internal string? Phase { get; private set; }
    /// <summary>Whether nextStep was sent; an empty one clears the stored step.</summary>
    internal bool HasNextStep { get; private set; }
    internal string? NextStep { get; private set; }
    internal IReadOnlyList<string> Notes => _notes;

    private CodingPlanInput() { }

    internal static CodingPlanInput Read(JsonElement arguments)
    {
        var input = new CodingPlanInput();
        input.ReadRoot(Unpack(arguments));
        if (input._unknown.Count > 0)
            input.Note("Nicht vorgesehene Felder sind nicht gespeichert: " + string.Join(", ", input._unknown.Distinct(StringComparer.Ordinal)) + ".");
        return input;
    }

    private void ReadRoot(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) { Steps = Entries(root, "steps"); return; }
        if (root.ValueKind != JsonValueKind.Object) return;
        var known = false;
        var other = new List<string>();
        foreach (var field in root.EnumerateObject())
        {
            var key = Key(field.Name);
            switch (key)
            {
                case "steps" or "plan" or "todos" or "storedsteps": Steps = [.. Steps ?? [], .. Entries(field.Value, "steps")]; break;
                case "acceptancecriteria" or "criteria" or "storedacceptancecriteria":
                    Criteria = [.. Criteria ?? [], .. Entries(field.Value, "acceptanceCriteria")]; break;
                case "sciencestages": Stages = [.. Items(field.Value).Where(static item => item.ValueKind == JsonValueKind.Object).Select(Stage)]; break;
                case "facts": Facts = Texts(field.Value, 600, "Ein Befund in facts"); break;
                case "rejectedhypotheses": RejectedHypotheses = Texts(field.Value, 600, "Ein Befund in rejectedHypotheses"); break;
                case "nextstep": HasNextStep = true; NextStep = Shorten(Plain(field.Value), 1000, "nextStep"); break;
                case "phase": Phase = WorkingPhase(field.Value); break;
                default: if (!SilentFields.Contains(key)) other.Add(field.Name); continue;
            }
            known = true;
        }
        // One entry without its list, for example {"id":"p1","status":"completed"}, is a step.
        if (!known && other.Any(static name => Key(name) is "id" or "title" or "status")) Steps = Entries(root, "steps");
        else _unknown.AddRange(other);
    }

    private List<PlanEntryInput> Entries(JsonElement value, string list)
    {
        var entries = new List<PlanEntryInput>();
        var empty = new List<int>();
        var position = 0;
        foreach (var item in Items(value))
        {
            position++;
            var entry = Entry(item);
            if (entry is { Id: null, Title: null }) empty.Add(position);
            else entries.Add(entry);
        }
        if (empty.Count > 0) Note($"{list}: Eintrag {string.Join(", ", empty)} hat weder id noch title und ist nicht gespeichert.");
        return entries;
    }

    private PlanEntryInput Entry(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return new(null, Shorten(Plain(item), MaximumTitle, "Ein Titel"), null);
        Known(item, EntryFields);
        var id = Id(item);
        var title = Plain(Field(item, "title", "titel", "text", "content", "name", "description", "step", "task"));
        return new(id, Shorten(title, MaximumTitle, id is null ? "Ein Titel" : $"Der Titel von „{id}“"), Status(item, id ?? title));
    }

    private string? Status(JsonElement item, string? label)
    {
        var value = Field(item, "status", "state", "done", "completed");
        if (value.ValueKind == JsonValueKind.True) return "completed";
        if (Plain(value) is not { } text) return null;
        var status = Key(text) switch
        {
            "completed" or "complete" or "done" or "finished" or "closed" or "erledigt" or "abgeschlossen" or "fertig" => "completed",
            "inprogress" or "active" or "current" or "doing" or "running" or "started" or "working" or "inarbeit" or "inbearbeitung"
                or "aktiv" or "laufend" => "in_progress",
            "pending" or "open" or "todo" or "notstarted" or "planned" or "waiting" or "blocked" or "offen" or "ausstehend"
                or "geplant" or "blockiert" => "pending",
            _ => null,
        };
        if (status is null) Note($"Der Status „{Cut(text, 40)}“ von „{Cut(label ?? "?", 80)}“ ist unbekannt und nicht übernommen; gültig sind pending, in_progress und completed.");
        return status;
    }

    private string? WorkingPhase(JsonElement value)
    {
        if (Plain(value) is not { } text) return null;
        var phase = Key(text) switch
        {
            "planning" or "exploration" or "editing" or "review" or "final" or "unknown" => Key(text),
            "errorrecovery" => "error_recovery",
            _ => null,
        };
        if (phase is null) Note($"Die Arbeitsphase „{Cut(text, 40)}“ ist unbekannt und nicht übernommen; gültig sind planning, exploration, editing, review, final, error_recovery und unknown.");
        return phase;
    }

    private PlanStageInput Stage(JsonElement item)
    {
        Known(item, StageFields);
        var id = Id(item);
        return new(id,
            Shorten(Plain(Field(item, "question", "leitfrage")), 800, $"question von „{id}“"),
            Shorten(Plain(Field(item, "strategy", "prüfstrategie")), 1200, $"strategy von „{id}“"),
            Outcome(Field(item, "outcome"), id),
            Texts(Field(item, "dependson"), MaximumId),
            Texts(Field(item, "openquestions"), 600, $"Eine offene Frage von „{id}“"),
            Texts(Field(item, "blockers"), 600, $"Eine Blockade von „{id}“"),
            Field(item, "checks") is { ValueKind: not JsonValueKind.Undefined } checks ? [.. Items(checks).Select(Check)] : null);
    }

    private string? Outcome(JsonElement value, string? id)
    {
        if (Plain(value) is not { } text) return null;
        var outcome = Key(text) switch
        {
            "clarified" or "confirmed" or "verified" or "proven" or "geklärt" or "bestätigt" or "bewiesen" => "clarified",
            "refuted" or "disproved" or "disproven" or "widerlegt" => "refuted",
            "open" or "unclear" or "unresolved" or "offen" or "ungeklärt" => "open",
            _ => null,
        };
        if (outcome is null) Note($"Das outcome „{Cut(text, 40)}“ von „{id}“ ist unbekannt und nicht übernommen; gültig sind open, clarified und refuted.");
        return outcome;
    }

    private PlanCheckInput Check(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return new(null, Kind(Plain(item)), null, null);
        Known(item, CheckFields);
        var required = Field(item, "required").ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => (bool?)null };
        return new(Id(item), Kind(Plain(Field(item, "kind", "type"))), required, Texts(Field(item, "paths", "path"), 1024));
    }

    private static string? Kind(string? text) => Key(text) switch
    {
        "source" or "sources" or "quelle" or "quellen" or "literature" => "source",
        "analytic" or "analytical" or "analytisch" or "symbolic" or "symbolisch" => "analytic",
        "lean" or "lean4" or "formal" or "formalproof" => "lean",
        "numeric" or "numerical" or "numerics" or "numerik" or "numerisch" => "numeric",
        "plot" or "figure" or "diagramm" => "plot",
        "publication" or "publikation" => "publication",
        _ => null,
    };

    private static string? Id(JsonElement item) => Plain(Field(item, "id", "key")) is { } id ? Cut(id, MaximumId) : null;

    private List<string>? Texts(JsonElement value, int maximum, string? what = null)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        var texts = new List<string>();
        foreach (var item in Items(value))
        {
            if (Plain(item.ValueKind == JsonValueKind.Object ? Field(item, "text", "title", "content", "description", "id", "path") : item)
                is not { } text) continue;
            text = what is null ? Cut(text, maximum) : Shorten(text, maximum, what)!;
            if (!texts.Contains(text, StringComparer.Ordinal)) texts.Add(text);
        }
        return texts;
    }

    private void Known(JsonElement item, HashSet<string> fields) => _unknown.AddRange(item.EnumerateObject()
        .Where(field => Key(field.Name) is var key && !fields.Contains(key) && !SilentFields.Contains(key)).Select(static field => field.Name));

    private string? Shorten(string? text, int maximum, string what)
    {
        if (text is null || text.Length <= maximum) return text;
        Note($"{what} ist auf {maximum} Zeichen gekürzt.");
        return Cut(text, maximum);
    }

    private void Note(string text)
    {
        if (!_notes.Contains(text, StringComparer.Ordinal)) _notes.Add(text);
    }

    internal static string Cut(string text, int maximum)
    {
        if (text.Length <= maximum) return text;
        var length = maximum - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length].TrimEnd() + "…";
    }

    /// <summary>The first of these fields that has a value, whatever its spelling (nextStep, next_step, Next-Step).</summary>
    private static JsonElement Field(JsonElement item, params string[] names)
    {
        foreach (var name in names)
            foreach (var field in item.EnumerateObject())
                if (field.Value.ValueKind != JsonValueKind.Null && Key(field.Name) == name) return field.Value;
        return default;
    }

    private static string Key(string? name) => name is null ? "" : string.Concat(name.Where(char.IsLetterOrDigit)).ToLowerInvariant();

    /// <summary>The entries of a list; a single value counts as a list of one.</summary>
    private static IEnumerable<JsonElement> Items(JsonElement value)
    {
        value = Unpack(value);
        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Select(Unpack),
            JsonValueKind.Undefined or JsonValueKind.Null => [],
            _ => [value],
        };
    }

    /// <summary>Some models send a list or object as JSON inside a string.</summary>
    private static JsonElement Unpack(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || String(value)?.TrimStart() is not (['{', ..] or ['[', ..])) return value;
        try { return JsonSerializer.Deserialize<JsonElement>(String(value)!); }
        catch (JsonException) { return value; }
    }

    /// <summary>Text or a number; punctuation alone („…“) says nothing and counts as left out.</summary>
    private static string? Plain(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => String(value)?.Trim() is { } text && text.Any(char.IsLetterOrDigit) ? text : null,
        JsonValueKind.Number => value.GetRawText(),
        _ => null,
    };

    private static string? String(JsonElement value)
    {
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; } // Half a surrogate pair is no text.
    }
}
