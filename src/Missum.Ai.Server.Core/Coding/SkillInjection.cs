using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Skills;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Loads the skills of the central catalog (skills/ in the repository) into a run, in two stages. A run that offers
/// a skill's tools lists the skill in a short index (title, tools, purpose); the full text follows as its own system
/// message with the first call of one of its tools. A changing first call waits once until the text is there (it is
/// not executed, and the model repeats it); a reading one runs, and the text follows before the next turn. Skills
/// marked „preload“ (the role of a mode, such as „Unternehmen“) are complete from the start; the Science skill loads
/// with its workflow profile. Markers keep a continued chat from getting a text twice, and appending keeps the prompt
/// prefix. A changed skill gets a new marker.
/// </summary>
internal static class SkillInjection
{
    private const string IndexStart = SkillCatalog.IndexMarker + "\n";

    /// <summary>Start of a run: the full text of every preloaded skill and the index of the others.</summary>
    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        var skills = SkillCatalog.ForTools(toolNames.ToList()).ToList();
        foreach (var skill in skills.Where(static skill => skill.Preload)) Ensure(messages, skill.Id);
        if (SkillCatalog.Index(skills) is { } index && LatestIndex(messages) != index) messages.Add(new("system", index));
    }

    /// <summary>Adds the full text of one skill unless the conversation already carries it.</summary>
    internal static void Ensure(List<LmChatMessage> messages, string skillId)
    {
        if (IsLoaded(messages, skillId)) return;
        messages.Add(new("system", Instructions(skillId)));
    }

    /// <summary>Before every model turn: the full text of each skill one of whose tools the conversation has called.</summary>
    internal static void AppendCalled(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        var skills = SkillCatalog.ForTools(toolNames.ToList()).Where(static skill => !skill.Preload).ToList();
        if (skills.Count == 0) return;
        var called = messages.SelectMany(static message => message.ToolCalls ?? []).Select(static call => call.Name)
            .ToHashSet(StringComparer.Ordinal);
        if (called.Count == 0) return;
        foreach (var skill in skills.Where(skill => skill.AppliesTo(called))) Ensure(messages, skill.Id);
    }

    /// <summary>
    /// The skills whose text has to come before this turn runs: a call that changes something (any tool but a reading
    /// one) belongs to a skill the conversation has not loaded yet.
    /// </summary>
    internal static IReadOnlyList<MissumSkill> Unread(IReadOnlyList<LmChatMessage> messages, IReadOnlyList<LmToolCall> calls,
        IReadOnlyList<AgentToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(tools);
        var changing = calls.Select(call => tools.FirstOrDefault(tool => string.Equals(tool.Name, call.Name, StringComparison.Ordinal)))
            .Where(static tool => tool is not null && tool.RiskClass != ToolRiskClass.ReadOnly)
            .Select(static tool => tool!.Name).ToList();
        return changing.Count == 0 ? []
            : [.. SkillCatalog.ForTools(changing).Where(skill => !skill.Preload && !IsLoaded(messages, skill.Id))];
    }

    /// <summary>The tool result of a call that waits for the text of its skill.</summary>
    internal static string NotExecuted(IEnumerable<MissumSkill> skills) => JsonSerializer.Serialize(new
    {
        status = "not_executed",
        message = "Noch nicht ausgeführt: Zuerst die Anleitung " + string.Join(", ", skills.Select(static skill => "„" + skill.Title + "“"))
            + " lesen; sie folgt jetzt. Prüfe den Aufruf daran und wiederhole ihn dann.",
    });

    internal static bool IsLoaded(IEnumerable<LmChatMessage> messages, string skillId)
    {
        var marker = Marker(skillId);
        return messages.Any(message => message.Content?.Contains(marker, StringComparison.Ordinal) == true);
    }

    /// <summary>The identity of a skill text or of the index, so compaction keeps the latest of each.</summary>
    internal static string? Identity(string? content)
    {
        if (content is null) return null;
        if (content.StartsWith(IndexStart, StringComparison.Ordinal)) return SkillCatalog.IndexMarker;
        return SkillCatalog.All.FirstOrDefault(skill => content.StartsWith(skill.Marker + "\n", StringComparison.Ordinal))?.Marker;
    }

    internal static string Marker(string skillId) => SkillCatalog.Get(skillId).Marker + "\n";

    internal static string Instructions(string skillId)
    {
        var text = SkillCatalog.Instructions(skillId);
        return SkillCatalog.Get(skillId).ReadableFiles.Any() ? text + "\n\n" + MissumSkillNotes.For(skillId) : text;
    }

    /// <summary>The latest index of the conversation (also in the native form „Missum-Laufanweisung:“ before it).</summary>
    private static string? LatestIndex(IEnumerable<LmChatMessage> messages)
    {
        var content = messages.Select(static message => message.Content)
            .LastOrDefault(static content => content?.Contains(IndexStart, StringComparison.Ordinal) == true);
        return content?[content.IndexOf(IndexStart, StringComparison.Ordinal)..];
    }
}
