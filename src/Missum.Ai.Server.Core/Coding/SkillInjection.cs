using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Skills;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Loads the skills of the central catalog (skills/ in the repository) into a run, in two stages. A run that offers
/// a skill's tools lists the skill in a short index (title, tools, purpose); the full text follows as its own system
/// message with the first call of one of its tools. A changing first call and the first video (it takes minutes) wait once
/// until the text is there (not executed, and the model repeats the call); a reading one runs, and the text follows before the next turn. Skills
/// marked „preload“ (the role of a mode) are complete from the start; the Science skill loads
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
        if (SkillCatalog.Index(skills) is { } index && !IsLatestIndex(messages, index)) messages.Add(new("system", index));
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
        toolNames = [.. toolNames];
        var skills = SkillCatalog.ForTools(toolNames.ToList()).Where(static skill => !skill.Preload).ToList();
        if (skills.Count == 0) return;
        var offered = toolNames.ToHashSet(StringComparer.Ordinal);
        var called = messages.SelectMany(static message => message.ToolCalls ?? []).SelectMany(call => ToolsOf(call, offered))
            .ToHashSet(StringComparer.Ordinal);
        if (called.Count == 0) return;
        foreach (var skill in skills.Where(skill => skill.AppliesTo(called))) Ensure(messages, skill.Id);
    }

    /// <summary>
    /// The skills whose text has to come before this turn runs: a call that changes something (any tool but a reading
    /// one) or makes a video belongs to a skill the conversation has not loaded yet.
    /// </summary>
    internal static IReadOnlyList<MissumSkill> Unread(IReadOnlyList<LmChatMessage> messages, IReadOnlyList<LmToolCall> calls,
        IReadOnlyList<AgentToolSpec> tools)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(calls);
        ArgumentNullException.ThrowIfNull(tools);
        var offered = tools.Select(static tool => tool.Name).ToHashSet(StringComparer.Ordinal);
        var changing = calls.SelectMany(call => ToolsOf(call, offered))
            .Select(name => tools.FirstOrDefault(tool => string.Equals(tool.Name, name, StringComparison.Ordinal)))
            .Where(static tool => tool is not null && (tool.RiskClass != ToolRiskClass.ReadOnly || tool.Name == RunProcessor.VideoToolName))
            .Select(static tool => tool!.Name).ToList();
        return changing.Count == 0 ? []
            : [.. SkillCatalog.ForTools(changing).Where(skill => !skill.Preload && !IsLoaded(messages, skill.Id))];
    }

    /// <summary>
    /// The tools whose skills a call needs. Writing a .lean file is Lean work: the rules have to be there before the
    /// first file, not with its first check (in 4 of 14 runs the file was already written by then).
    /// </summary>
    private static IEnumerable<string> ToolsOf(LmToolCall call, HashSet<string> offered)
    {
        yield return call.Name;
        if (call.Name is ClientToolNames.CodingWrite or ClientToolNames.CodingEdit && offered.Contains(ClientToolNames.MathFormalProof)
            && call.Arguments.ValueKind == JsonValueKind.Object && call.Arguments.TryGetProperty("path", out var path)
            && path.ValueKind == JsonValueKind.String && path.GetString()!.EndsWith(".lean", StringComparison.OrdinalIgnoreCase))
            yield return ClientToolNames.MathFormalProof;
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
        return MediaToolCalls.Present(SkillCatalog.Get(skillId).ReadableFiles.Any() ? text + "\n\n" + MissumSkillNotes.For(skillId) : text);
    }

    /// <summary>
    /// Whether the conversation already works with this index. In the native form it follows „Missum-Laufanweisung:“, or it
    /// stands between the other rules that open the prompt.
    /// </summary>
    private static bool IsLatestIndex(IEnumerable<LmChatMessage> messages, string index)
    {
        if (messages.Select(static message => message.Content)
            .LastOrDefault(static content => content?.Contains(IndexStart, StringComparison.Ordinal) == true) is not { } content) return false;
        var latest = content[content.LastIndexOf(IndexStart, StringComparison.Ordinal)..];
        return latest == index || latest.StartsWith(index + "\n\n", StringComparison.Ordinal);
    }
}
