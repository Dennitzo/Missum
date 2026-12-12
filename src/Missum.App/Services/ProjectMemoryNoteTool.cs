using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Memory;

namespace Missum.App.Services;

/// <summary>
/// <c>memory.notes</c>: the model keeps the knowledge of its project itself. It records an insight
/// the moment it learns it ("mut ist in Lean reserviert"), corrects or deletes an entry that turned
/// out wrong or outdated, and lists entries to find one. Codex, Science and Meetings work on the
/// project's knowledge, ChatGPT on its own room. Lessons (a corrected reasoning error, a refuted
/// assumption of the model's training) go to the room „Gelerntes“ that every project and mode
/// recalls; the project state is one living entry per session. The personal profile is not
/// reachable here: it only comes from what the user says.
/// </summary>
internal static class ProjectMemoryNoteTool
{
    internal const int MinimumCharacters = 20;
    internal const int MaximumCharacters = 400;
    internal const int MaximumStateCharacters = 1_200;
    internal const int MaximumChangesPerRun = 8;
    internal const int MaximumListed = 20;

    internal enum NoteAction { Create, Update, Delete, List }

    /// <param name="General">True: the room of lessons; false: the project; null: by kind (lessons are general).</param>
    internal sealed record Request(NoteAction Action, ProjectMemoryKind? Kind, string? Text, string? Id, string? Query, bool? General = null)
    {
        /// <summary>Whether a new entry belongs to the room of lessons. The project state never does.</summary>
        internal bool IsGeneral => Kind != ProjectMemoryKind.ProjectState && (General ?? (Kind is { } kind && ProjectMemoryLessons.IsLesson(kind)));
    }

    internal static readonly IReadOnlyDictionary<string, ProjectMemoryKind> Kinds = new Dictionary<string, ProjectMemoryKind>(StringComparer.Ordinal)
    {
        ["pitfall"] = ProjectMemoryKind.ErrorResolution,
        ["rejected_approach"] = ProjectMemoryKind.RejectedApproach,
        ["decision"] = ProjectMemoryKind.Decision,
        ["verified_result"] = ProjectMemoryKind.Verification,
        ["reasoning_error"] = ProjectMemoryKind.ReasoningError,
        ["false_assumption"] = ProjectMemoryKind.Misconception,
        ["project_state"] = ProjectMemoryKind.ProjectState,
    };

    private static readonly IReadOnlyDictionary<string, NoteAction> Actions = new Dictionary<string, NoteAction>(StringComparer.Ordinal)
    {
        ["create"] = NoteAction.Create,
        ["update"] = NoteAction.Update,
        ["delete"] = NoteAction.Delete,
        ["list"] = NoteAction.List,
    };

    /// <summary>Model tool contract; the gateway requires a strict object schema and at most 300 description characters.</summary>
    internal static ExtensionToolDescriptor Descriptor { get; } = new(
        "builtin.memory/notes",
        MemoryNoteToolContract.Name,
        "Pflegt das Gedächtnis: create hält Dauerhaftes fest (Fallstrick, verworfener Ansatz, Entscheidung, geprüftes Ergebnis, korrigierter Denkfehler, widerlegte Annahme, Projektstand), update korrigiert, delete entfernt per id, list zeigt Einträge.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = Actions.Keys.ToArray(), description = "create, update, delete oder list." },
                id = new { type = "string", minLength = 8, maxLength = 36, description = "Für update und delete: id des Eintrags aus den Erinnerungen oder aus list." },
                kind = new { type = "string", @enum = Kinds.Keys.ToArray(),
                    description = "Für create, optional bei update: pitfall, rejected_approach, decision, verified_result, reasoning_error (korrigierter Denkfehler), false_assumption (widerlegte Annahme aus dem Training) oder project_state (Stand für neue Sitzungen)." },
                text = new { type = "string", minLength = MinimumCharacters, maxLength = MaximumStateCharacters,
                    description = "Für create und update: ein allgemein gültiger Satz mit Grund (bis 400 Zeichen), z. B. 'Falsch: … Richtig: … (Beleg)'. project_state: bis 1200 Zeichen." },
                scope = new { type = "string", @enum = new[] { "project", "general" },
                    description = "Optional bei create: general gilt in allen Projekten (Standard für reasoning_error und false_assumption), project nur hier." },
                query = new { type = "string", maxLength = 200, description = "Optional bei list: Suchwort." },
            },
            required = new[] { "action" },
            additionalProperties = false,
        }),
        15,
        16 * 1024,
        ExtensionToolRiskClass.LocalMutation);

    internal static Request Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || String(arguments, "action") is not { } actionName || !Actions.TryGetValue(actionName, out var action))
            throw new InvalidDataException("memory.notes benötigt action: create, update, delete oder list.");
        ProjectMemoryKind? kind = null;
        if (String(arguments, "kind") is { } kindName)
            kind = Kinds.TryGetValue(kindName, out var parsed) ? parsed
                : throw new InvalidDataException("kind muss pitfall, rejected_approach, decision, verified_result, reasoning_error, false_assumption oder project_state sein.");
        var text = String(arguments, "text") is { } raw ? string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null;
        var maximum = kind == ProjectMemoryKind.ProjectState ? MaximumStateCharacters : MaximumCharacters;
        if (text is not null && (text.Length < MinimumCharacters || text.Length > maximum))
            throw new InvalidDataException($"text muss {MinimumCharacters} bis {maximum} Zeichen enthalten.");
        bool? general = String(arguments, "scope") switch
        {
            null => null,
            "general" => true,
            "project" => false,
            _ => throw new InvalidDataException("scope muss project oder general sein."),
        };
        var id = String(arguments, "id")?.Trim().ToLowerInvariant();
        var query = String(arguments, "query")?.Trim();
        switch (action)
        {
            case NoteAction.Create when kind is null || text is null:
                throw new InvalidDataException("create benötigt kind und text.");
            case NoteAction.Update when id is null || text is null && kind is null:
                throw new InvalidDataException("update benötigt id und einen neuen text oder kind.");
            case NoteAction.Delete when id is null:
                throw new InvalidDataException("delete benötigt die id des Eintrags.");
        }
        return new Request(action, kind, text, id, string.IsNullOrEmpty(query) ? null : query, general);
    }

    /// <summary>The id shown to the model: the first eight hex digits, unique enough within one project.</summary>
    internal static string ShortId(Guid id) => id.ToString("N")[..8];

    internal static bool Matches(ProjectMemoryEntry entry, string id)
    {
        var compact = id.Replace("-", string.Empty, StringComparison.Ordinal);
        return compact.Length >= 8 && entry.Id.ToString("N").StartsWith(compact, StringComparison.Ordinal);
    }

    internal static string KindLabel(ProjectMemoryKind kind) => kind switch
    {
        ProjectMemoryKind.ErrorResolution => "Fallstrick",
        ProjectMemoryKind.RejectedApproach => "Verworfener Ansatz",
        ProjectMemoryKind.Decision => "Entscheidung",
        ProjectMemoryKind.Verification => "Geprüftes Ergebnis",
        ProjectMemoryKind.Requirement => "Anforderung",
        ProjectMemoryKind.Milestone => "Meilenstein",
        ProjectMemoryKind.ProjectState => "Projektstand",
        ProjectMemoryKind.ReasoningError => "Denkfehler",
        ProjectMemoryKind.Misconception => "Fehlannahme",
        _ => "Eintrag",
    };

    /// <summary>Kinds that are knowledge for a later run; older automatic requirement fragments are not.</summary>
    internal static bool IsRecallable(ProjectMemoryKind kind) =>
        kind is ProjectMemoryKind.ErrorResolution or ProjectMemoryKind.RejectedApproach
            or ProjectMemoryKind.Decision or ProjectMemoryKind.Verification
            or ProjectMemoryKind.ReasoningError or ProjectMemoryKind.Misconception;

    private static string? String(JsonElement arguments, string name) =>
        arguments.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}
