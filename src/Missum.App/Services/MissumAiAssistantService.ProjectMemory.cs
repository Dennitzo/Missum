using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Core.Memory;
using Missum.Core.Models;
using Microsoft.Extensions.Logging;

namespace Missum.App.Services;

/// <summary>
/// What a run gets from the memory at the end of its context: the lessons of every project (corrected reasoning
/// errors, refuted assumptions of the model's training), the project knowledge that fits the task and the state
/// earlier sessions of the project left. Nothing is written here: project entries exist only because the user asked
/// for them (<see cref="ProjectMemoryRequest"/>), so neither a finished run nor a context compaction adds any.
/// </summary>
public sealed partial class MissumAiAssistantService
{
    internal const int MaximumRecalledApproaches = 5;
    internal const int MaximumRecallBytes = 1_500;
    internal const int MaximumRecalledLessons = 6;
    internal const int MaximumLessonBytes = 1_800;
    internal const int MaximumRecalledStates = 2;
    // The gateway accepts at most 6.000 recall characters; whole entries that do not fit wait for a later run.
    internal const int MaximumRecallCharacters = 5_000;
    private static readonly Action<ILogger, Exception?> ProjectMemorySkipped = LoggerMessage.Define(
        LogLevel.Information,
        new EventId(5313, nameof(ProjectMemorySkipped)),
        "Das Projektgedächtnis wurde für diesen Lauf übersprungen.");

    private static readonly HashSet<string> RecallStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "aber", "alle", "auch", "bitte", "dann", "dass", "dein", "deine", "dies", "diese", "diesem", "dieser", "dieses",
        "doch", "eine", "einem", "einen", "einer", "eines", "jetzt", "kann", "mach", "mache", "mehr", "noch", "nach",
        "oder", "schon", "sein", "sich", "sind", "soll", "sollte", "über", "unter", "weiter", "wenn", "werden", "wird",
        "with", "that", "this", "from", "have", "into", "were", "what", "your", "projekt", "projekts", "datei", "dateien",
    };

    // Entries a chat has already been given; a later run of the same chat gets only new ones.
    private readonly ConcurrentDictionary<Guid, HashSet<Guid>> _recalledBySession = new();

    /// <summary>
    /// The rejected approaches of this project that fit the task, for the end of a run's context.
    /// Entries the chat already received are skipped; without any matching word the newest ones are
    /// used, because a dead end of the same project is rarely irrelevant.
    /// </summary>
    internal async Task<string?> BuildProjectRecallAsync(ChatSession session, string task, CancellationToken cancellationToken)
    {
        if (projectMemory is null || userMemory is null || UserMemoryService.Disabled) return null;
        try
        {
            if (await userMemory.KnowledgeScopeAsync(session, cancellationToken).ConfigureAwait(false) is not { } target) return null;
            var all = await projectMemory.ListAsync(target.Scope, cancellationToken: cancellationToken).ConfigureAwait(false);
            // Memory follows the project folder and the mode.
            var lessons = await projectMemory.ListAsync(ProjectMemoryLessons.Room, cancellationToken: cancellationToken).ConfigureAwait(false);
            var ownState = ProjectMemoryLessons.StateSource(session.Id);
            var query = task + "\n" + session.Title;
            var shown = _recalledBySession.GetOrAdd(session.Id, static _ => []);
            List<ProjectMemoryEntry> selected;
            lock (shown)
            {
                bool Fresh(ProjectMemoryEntry entry) => !shown.Contains(entry.Id);
                selected =
                [
                    .. SelectRecall(lessons.Where(Fresh).ToArray(), query, MaximumRecalledLessons, MaximumLessonBytes),
                    .. SelectRecall(all.Where(entry => ProjectMemoryNoteTool.IsRecallable(entry.Kind) && Fresh(entry)).ToArray(), query),
                    // What earlier sessions of the project know; this session's own state is in its context already.
                    .. all.Where(entry => entry.Kind == ProjectMemoryKind.ProjectState && entry.Source != ownState && Fresh(entry))
                        .OrderByDescending(static entry => entry.IsPinned).ThenByDescending(static entry => entry.UpdatedAt).Take(MaximumRecalledStates),
                ];
                foreach (var entry in selected) shown.Add(entry.Id);
            }
            var recall = FormatRecall(selected);
            var hints = new[] { LooksLikeCorrection(task) ? CorrectionHint : null, ProjectMemoryRequest.Read(task).Named ? RequestHint : null, recall }
                .Where(static line => line is not null).ToArray();
            return hints.Length == 0 ? null : string.Join('\n', hints);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            ProjectMemorySkipped(logger, exception);
            return null;
        }
    }

    /// <summary>What the model learns when a prompt reads like a correction: a recommendation, never a restriction.</summary>
    internal const string CorrectionHint =
        "- [Hinweis der Gedächtniserkennung] Diese Nachricht korrigiert vermutlich eine frühere Aussage oder Rechnung. "
        + "Bestätigt sich der Fehler, halte ihn mit memory.notes fest (kind=reasoning_error oder false_assumption), damit er nicht wieder vorkommt.";

    /// <summary>What the model learns when a prompt reads like a request for the project memory: a recommendation, too.</summary>
    internal const string RequestHint =
        "- [Hinweis der Gedächtniserkennung] Der Nutzer bittet in dieser Nachricht vermutlich darum, etwas im Projektgedächtnis "
        + "festzuhalten, zu ändern oder zu löschen. Erledige das mit memory.notes, sofern es nicht schon als gespeichert gemeldet ist.";

    private static readonly System.Text.RegularExpressions.Regex CorrectionPattern = new(
        @"\b(das\s+(ist|stimmt|war)\s+(so\s+)?(nicht|falsch)|stimmt\s+nicht|ist\s+falsch|falsch\s+(gerechnet|berechnet|angenommen|formuliert|bewiesen)|"
        + @"(dein|ein|der|einen)\s+(denk|rechen|vorzeichen|beweis)?fehler|du\s+hast\s+(dich\s+)?(verrechnet|geirrt|falsch)|nicht\s+korrekt|inkorrekt|"
        + @"korrigiere|that('s| is)\s+(wrong|incorrect|not\s+(right|correct))|you('re| are)\s+wrong|you\s+made\s+a\s+mistake)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
        | System.Text.RegularExpressions.RegexOptions.Compiled, TimeSpan.FromMilliseconds(200));

    /// <summary>Whether a prompt reads like the user correcting an earlier statement (only the start of long prompts counts).</summary>
    internal static bool LooksLikeCorrection(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        try { return CorrectionPattern.IsMatch(prompt.Length <= 600 ? prompt : prompt[..600]); }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
    }

    internal static IReadOnlyList<ProjectMemoryEntry> SelectRecall(IReadOnlyList<ProjectMemoryEntry> entries, string query,
        int maximumEntries = MaximumRecalledApproaches, int maximumBytes = MaximumRecallBytes)
    {
        if (entries.Count == 0) return [];
        var terms = RecallTerms(query);
        var scored = entries
            .Select(entry => (Entry: entry, Score: terms.Count(term => Matches(entry.Content, term))))
            .ToArray();
        var matching = scored.Where(static item => item.Score > 0)
            .OrderByDescending(static item => item.Score).ThenByDescending(static item => item.Entry.IsPinned)
            .ThenByDescending(static item => item.Entry.UpdatedAt).ThenBy(static item => item.Entry.Id)
            .Select(static item => item.Entry).ToArray();
        var pool = matching.Length > 0
            ? matching
            : [.. entries.OrderByDescending(static entry => entry.IsPinned).ThenByDescending(static entry => entry.UpdatedAt)
                .ThenBy(static entry => entry.Id).Take(3)];
        var result = new List<ProjectMemoryEntry>();
        var bytes = 0;
        foreach (var entry in pool)
        {
            var cost = Encoding.UTF8.GetByteCount(RecallLine(entry)) + 1;
            // Entries are never cut; the first matching one is always shown, even when it is long.
            if (bytes + cost > maximumBytes && result.Count > 0) continue;
            result.Add(entry);
            bytes += cost;
            if (result.Count == maximumEntries) break;
        }
        return result;
    }

    internal static string? FormatRecall(IReadOnlyList<ProjectMemoryEntry> entries)
    {
        var lines = new List<string>();
        var characters = 0;
        foreach (var line in entries.Select(RecallLine))
        {
            if (characters + line.Length + 1 > MaximumRecallCharacters) continue;
            lines.Add(line);
            characters += line.Length + 1;
        }
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    /// <summary>
    /// Every run that may write memory gets this line at the end of its context: the model looks for lessons and
    /// for the user's profile itself, and leaves the project alone unless the user asked. It costs no extra model
    /// run and sits behind the cached prefix.
    /// </summary>
    internal const string MemoryReminder =
        "- [Hinweis Gedächtnis] Prüfe vor deiner Schlussantwort selbstständig, ob dieser Lauf einen Fehler oder eine falsche Annahme "
        + "korrigiert hat oder ob sich eine neue Vorliebe, ein Wunsch oder ein Persönlichkeitszug des Nutzers zeigt, und halte es "
        + "kompakt mit memory.notes fest. Projekteinträge und den Projektstand schreibst, änderst oder löschst du nur, wenn der "
        + "Nutzer darum gebeten hat. Ist nichts Neues dabei, speichere nichts.";

    internal static string? WithMemoryReminder(string? recall, IReadOnlyList<ToolDescriptor>? clientTools) =>
        clientTools?.Any(static tool => tool.Name == MemoryNoteToolContract.Name) == true
            ? MemoryReminder + (recall is null ? string.Empty : "\n" + recall)
            : recall;

    private static string RecallLine(ProjectMemoryEntry entry)
    {
        var text = entry.Content;
        // The id lets the model correct or delete an outdated entry with memory.notes.
        return string.Create(CultureInfo.InvariantCulture,
            $"- [{(entry.ProjectKey == ProjectMemoryLessons.Room.ProjectKey ? "Gelernt, gilt überall · " : entry.Kind == ProjectMemoryKind.ProjectState ? "Aus früherer Sitzung · " : string.Empty)}{ProjectMemoryNoteTool.KindLabel(entry.Kind)} · id {ProjectMemoryNoteTool.ShortId(entry.Id)} · {entry.UpdatedAt.ToLocalTime():dd.MM.yyyy}] {text}");
    }

    /// <summary>Distinct words of at least four letters, without filler words.</summary>
    internal static IReadOnlyList<string> RecallTerms(string query) =>
        System.Text.RegularExpressions.Regex.Matches(query ?? string.Empty, @"[\p{L}\p{N}][\p{L}\p{N}_\-]{3,}")
            .Select(static match => match.Value.ToLowerInvariant())
            .Where(static word => !RecallStopWords.Contains(word))
            .Distinct(StringComparer.Ordinal)
            .Take(40)
            .ToArray();

    // German compounds: a long word also matches by its first seven letters ("Gowdy-Reduktion",
    // "Reduktionsschritt"), short ones only as a whole.
    private static bool Matches(string content, string term) =>
        content.Contains(term, StringComparison.OrdinalIgnoreCase)
        || term.Length >= 9 && content.Contains(term[..7], StringComparison.OrdinalIgnoreCase);

    /// <summary>memory.notes is offered wherever the chat has a knowledge room and memory is on, in plan mode as well: notes never touch the project.</summary>
    private async Task<bool> OffersMemoryNoteAsync(ChatSession session, CancellationToken cancellationToken) =>
        projectMemory is not null && userMemory is not null && !UserMemoryService.Disabled
        && await userMemory.KnowledgeScopeAsync(session, cancellationToken).ConfigureAwait(false) is not null;

    // Das Gateway nimmt höchstens 16 dynamische Werkzeuge; die Notiz ist eine Zugabe und weicht, wenn eine
    // Programmintegration das Limit schon ausschöpft, statt den ganzen Lauf abzulehnen.
    private static List<ToolDescriptor>? WithMemoryNote(List<ToolDescriptor>? tools, bool offered) =>
        offered && (tools?.Count ?? 0) < 16 ? [.. tools ?? [], ToClientToolDescriptor(ProjectMemoryNoteTool.Descriptor)] : tools;

    /// <summary>Adds recalled entries to the personal section, creating an empty one when needed.</summary>
    internal static UserProfileSection? WithRecall(UserProfileSection? section, string? recall) =>
        string.IsNullOrWhiteSpace(recall) ? section
            : section is null ? new UserProfileSection(string.Empty, UserMemoryKey.Fingerprint(string.Empty), 0, null, recall)
            : section with { Recall = recall };
}
