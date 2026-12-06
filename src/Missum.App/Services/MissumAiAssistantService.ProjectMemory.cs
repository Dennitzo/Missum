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
/// Project knowledge of agent runs. Codex and Science runs record rejected hypotheses with
/// coding.updatePlan; they used to vanish with the chat. They are kept per project now, once per
/// run, and a later run in the same project gets the matching ones at the end of its context, so it
/// does not walk the same dead end again. No model run is involved on either side.
/// </summary>
public sealed partial class MissumAiAssistantService
{
    internal const int MaximumHarvestPerRun = 12;
    internal const int MaximumRecalledApproaches = 5;
    internal const int MaximumRecallBytes = 1_500;
    private const int MinimumApproachCharacters = 30;
    private const int RecalledCharacters = 320;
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

    /// <summary>Collects rejected hypotheses of successful coding.updatePlan calls during one run.</summary>
    internal sealed class RejectedApproachCollector
    {
        private readonly Dictionary<string, string[]> _pending = new(StringComparer.Ordinal);
        private readonly List<string> _accepted = [];
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<string> Accepted => _accepted;

        public void Observe(RunEvent item)
        {
            if (item.Data.ValueKind != JsonValueKind.Object
                || !item.Data.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String
                || tool.GetString() != "coding.updatePlan") return;
            var callId = CallId(item.Data);
            if (callId is null) return;
            if (item.Type == RunEventTypes.ServerToolStarted)
            {
                var texts = Texts(item.Data);
                if (texts.Length > 0) _pending[callId] = texts;
                return;
            }
            if (item.Type != RunEventTypes.ServerToolCompleted || !_pending.Remove(callId, out var accepted)) return;
            if (item.Data.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) return;
            foreach (var text in accepted)
                if (_seen.Add(text)) _accepted.Add(text);
        }

        private static string? CallId(JsonElement data)
        {
            foreach (var name in new[] { "callId", "toolCallId" })
                if (data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } id) return id;
            return null;
        }

        private static string[] Texts(JsonElement data)
        {
            if (!data.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Object
                || !arguments.TryGetProperty("rejectedHypotheses", out var rejected) || rejected.ValueKind != JsonValueKind.Array)
                return [];
            var texts = new List<string>();
            foreach (var entry in rejected.EnumerateArray())
            {
                var text = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("text", out var value)
                    && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (CleanApproach(text) is { } clean) texts.Add(clean);
            }
            return [.. texts];
        }
    }

    /// <summary>Durable statements only: run receipts and fragments carry no knowledge for a later run.</summary>
    internal static string? CleanApproach(string? text)
    {
        var clean = string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length is < MinimumApproachCharacters or > 600) return null;
        if (clean.Contains("updatePlan", StringComparison.OrdinalIgnoreCase)
            || clean.Contains("Exitcode", StringComparison.OrdinalIgnoreCase)
            || clean.Contains("exit code", StringComparison.OrdinalIgnoreCase)) return null;
        return clean;
    }

    /// <summary>Stores the rejected approaches of one finished run in its project, once per run.</summary>
    private async Task HarvestRejectedApproachesAsync(Guid sessionId, string? runId, RejectedApproachCollector collector)
    {
        if (projectMemory is null || userMemory is null || UserMemoryService.Disabled
            || string.IsNullOrWhiteSpace(runId) || collector.Accepted.Count == 0) return;
        try
        {
            var session = await GetExecutionSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
            if (session is null || session.ChatMode is ChatMode.General or ChatMode.ModelHub or ChatMode.Management) return;
            var scope = await ProjectScopeAsync(session, CancellationToken.None).ConfigureAwait(false);
            if (scope is null) return;
            var source = string.Create(CultureInfo.InvariantCulture, $"Lauf {runId} · Sitzung {sessionId:D}");
            var drafts = collector.Accepted.Take(MaximumHarvestPerRun)
                .Select(text => new ProjectMemoryDraft(scope, ProjectMemoryKind.RejectedApproach, text, source, DateTimeOffset.UtcNow))
                .ToArray();
            await projectMemory.HarvestAsync(scope, "live:" + runId, drafts, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // Project memory improves later runs; it never fails the run that just finished.
            ProjectMemorySkipped(logger, exception);
        }
    }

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
            var entries = (await projectMemory.ListAsync(target.Scope, cancellationToken: cancellationToken).ConfigureAwait(false))
                .Where(static entry => ProjectMemoryNoteTool.IsRecallable(entry.Kind)).ToArray();
            if (entries.Length == 0) return null;
            var shown = _recalledBySession.GetOrAdd(session.Id, static _ => []);
            IReadOnlyList<ProjectMemoryEntry> selected;
            lock (shown)
            {
                selected = SelectRecall(entries.Where(entry => !shown.Contains(entry.Id)).ToArray(), task + "\n" + session.Title);
                foreach (var entry in selected) shown.Add(entry.Id);
            }
            return FormatRecall(selected);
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

    internal static IReadOnlyList<ProjectMemoryEntry> SelectRecall(IReadOnlyList<ProjectMemoryEntry> entries, string query)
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
            if (bytes + cost > MaximumRecallBytes) continue;
            result.Add(entry);
            bytes += cost;
            if (result.Count == MaximumRecalledApproaches) break;
        }
        return result;
    }

    internal static string? FormatRecall(IReadOnlyList<ProjectMemoryEntry> entries) =>
        entries.Count == 0 ? null : string.Join('\n', entries.Select(RecallLine));

    private static string RecallLine(ProjectMemoryEntry entry)
    {
        var text = entry.Content.Length <= RecalledCharacters ? entry.Content : entry.Content[..(RecalledCharacters - 1)].TrimEnd() + "…";
        // The id lets the model correct or delete an outdated entry with memory.notes.
        return string.Create(CultureInfo.InvariantCulture,
            $"- [{ProjectMemoryNoteTool.KindLabel(entry.Kind)} · id {ProjectMemoryNoteTool.ShortId(entry.Id)} · {entry.UpdatedAt.ToLocalTime():dd.MM.yyyy}] {text}");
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

    private async Task<ProjectMemoryScope?> ProjectScopeAsync(ChatSession session, CancellationToken cancellationToken)
    {
        var resolved = await userMemory!.ResolveScopeAsync(session, cancellationToken).ConfigureAwait(false);
        return resolved.ProjectKey is { Length: > 0 } key ? ProjectMemoryScope.Parse(key, resolved.ProjectId) : null;
    }

    /// <summary>memory.notes is offered wherever the chat has a knowledge room and memory is on; not in plan mode.</summary>
    private async Task<bool> OffersMemoryNoteAsync(ChatSession session, PromptTriggerAction? action, CancellationToken cancellationToken) =>
        projectMemory is not null && userMemory is not null && !UserMemoryService.Disabled && action != PromptTriggerAction.PlanMode
        && await userMemory.KnowledgeScopeAsync(session, cancellationToken).ConfigureAwait(false) is not null;

    private static List<ToolDescriptor>? WithMemoryNote(List<ToolDescriptor>? tools, bool offered) =>
        offered ? [.. tools ?? [], ToClientToolDescriptor(ProjectMemoryNoteTool.Descriptor)] : tools;

    /// <summary>Adds recalled entries to the personal section, creating an empty one when needed.</summary>
    internal static UserProfileSection? WithRecall(UserProfileSection? section, string? recall) =>
        string.IsNullOrWhiteSpace(recall) ? section
            : section is null ? new UserProfileSection(string.Empty, UserMemoryKey.Fingerprint(string.Empty), 0, null, recall)
            : section with { Recall = recall };
}
