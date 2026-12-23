using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Memory;

namespace Missum.App.Services;

/// <summary>
/// <c>memory.notes</c>: the model writes the memory. Project knowledge is created, corrected and deleted only
/// when the user asks for it: with trigger words the app recognises (<see cref="ProjectMemoryRequest"/>) or in
/// any other wording the model quotes in <c>request</c>. Codex and Science work on the
/// project's knowledge, ChatGPT on its own room. The rest needs no request. Lessons (a corrected reasoning error, a refuted
/// assumption of the model's training) go to the room „Gelerntes“ that every project and mode
/// recalls; the project state is one living entry per session. user_preference and user_trait add
/// to the personal profile what the model derives from the user's prompts and projects: they only
/// create, and every new chat gets them in its frozen profile.
/// </summary>
internal static class ProjectMemoryNoteTool
{
    // No limits: any length, any number of changes per run, every entry in a list. The model is only told to keep
    // entries compact.
    internal enum NoteAction { Create, Update, Delete, List }

    /// <param name="UserRequest">The user's own words that ask for a project entry.</param>
    /// <param name="General">True: the room of lessons; false: the project; null: by kind (lessons are general).</param>
    internal sealed record Request(NoteAction Action, ProjectMemoryKind? Kind, string? Text, string? Id, string? Query, bool? General = null,
        UserMemoryKind? ProfileKind = null, string? UserRequest = null)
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

    /// <summary>Kinds that go to the personal profile instead of the project knowledge.</summary>
    internal static readonly IReadOnlyDictionary<string, UserMemoryKind> ProfileKinds = new Dictionary<string, UserMemoryKind>(StringComparer.Ordinal)
    {
        ["user_preference"] = UserMemoryKind.Preference,
        ["user_trait"] = UserMemoryKind.Fact,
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
        "Pflegt das Gedächtnis: create hält Dauerhaftes fest (Gelerntes und Nutzerprofil selbstständig, Projektwissen und Projektstand nur auf Anweisung des Nutzers), update korrigiert, delete entfernt per id, list zeigt Einträge.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new
            {
                action = new { type = "string", @enum = Actions.Keys.ToArray(), description = "create, update, delete oder list." },
                id = new { type = "string", minLength = 8, maxLength = 36, description = "Für update und delete: id des Eintrags aus den Erinnerungen oder aus list." },
                kind = new { type = "string", @enum = Kinds.Keys.Concat(ProfileKinds.Keys).ToArray(),
                    description = "Für create, optional bei update: pitfall, rejected_approach, decision, verified_result, reasoning_error (korrigierter Denkfehler), false_assumption (widerlegte Annahme aus dem Training), project_state (Gesamtstand, ersetzt den vorigen; Einzelnes ist decision oder pitfall); nur create: user_preference (Vorliebe, Wunsch, Arbeitsweise des Nutzers), user_trait (Persönlichkeit, Rolle, Kenntnisse)." },
                // Some models can write the fields only in this order. The short scope stands before text, so choosing
                // it first never makes the required text unreachable.
                scope = new { type = "string", @enum = new[] { "project", "general" },
                    description = "Optional bei create: general gilt in allen Projekten (Standard für reasoning_error, false_assumption, user_preference und user_trait), project nur hier und nur auf Anweisung des Nutzers." },
                request = new { type = "string",
                    description = "Für jeden Projekteintrag (create, update, delete): wörtliches Zitat der Stelle, an der der Nutzer in diesem Chat darum bittet." },
                text = new { type = "string",
                    description = "Für create und update: kompakt formuliert, allgemein gültig und mit Grund, z. B. 'Falsch: … Richtig: … (Beleg)'. project_state: kompakter Stand für neue Sitzungen." },
                query = new { type = "string", description = "Optional bei list: Suchwort." },
            },
            required = new[] { "action" },
            additionalProperties = false,
        }),
        15,
        64 * 1024 * 1024,
        ExtensionToolRiskClass.LocalMutation);

    internal static Request Parse(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || String(arguments, "action") is not { } actionName || !Actions.TryGetValue(actionName, out var action))
            throw new InvalidDataException("memory.notes benötigt action: create, update, delete oder list.");
        ProjectMemoryKind? kind = null;
        UserMemoryKind? profileKind = null;
        if (String(arguments, "kind") is { } kindName)
        {
            if (ProfileKinds.TryGetValue(kindName, out var personal)) profileKind = personal;
            else kind = Kinds.TryGetValue(kindName, out var parsed) ? parsed
                : throw new InvalidDataException("kind muss pitfall, rejected_approach, decision, verified_result, reasoning_error, false_assumption, project_state, user_preference oder user_trait sein.");
        }
        if (profileKind is not null && action != NoteAction.Create)
            throw new InvalidDataException("user_preference und user_trait gibt es nur mit create; korrigieren kann der Nutzer sie auf der Gedächtnisseite.");
        var text = String(arguments, "text") is { } raw ? string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null;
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
            case NoteAction.Create when kind is null && profileKind is null || text is null:
                throw new InvalidDataException(MissingForCreate(kind is null && profileKind is null, text is null, query is not null));
            case NoteAction.Update when id is null || text is null && kind is null:
                throw new InvalidDataException(id is null
                    ? "update benötigt id; es fehlt: id. Die id steht in den Erinnerungen oder in action=list."
                    : "update benötigt einen neuen text oder kind; beide fehlen. " + TextOrderHint);
            case NoteAction.Delete when id is null:
                throw new InvalidDataException("delete benötigt die id des Eintrags.");
        }
        return new Request(action, kind, text, id, string.IsNullOrEmpty(query) ? null : query, general, profileKind,
            String(arguments, "request"));
    }

    // Running sessions keep the former field order (text before scope), new ones have scope before text: valid for both.
    private const string TextOrderHint =
        "Der Inhalt gehört in text. Lässt sich text nach scope nicht mehr schreiben, setze text direkt hinter kind und scope danach.";

    /// <summary>Names exactly what is missing, so the model corrects the call instead of repeating it.</summary>
    private static string MissingForCreate(bool kindMissing, bool textMissing, bool hasQuery)
    {
        var missing = kindMissing && textMissing ? "kind und text" : kindMissing ? "kind" : "text";
        var message = $"create benötigt kind und text; es fehlt: {missing}.";
        if (textMissing) message += " " + TextOrderHint;
        if (hasQuery) message += " query gilt nur für list.";
        return message;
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
