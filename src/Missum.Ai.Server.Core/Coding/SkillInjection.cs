using Missum.Ai.Server.Core.Models;
using Missum.Skills;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// Loads the skills of the central catalog (skills/ in the repository) into a run: every skill whose tools the run
/// offers is added once, as its own system message after the base policy. The marker in missum-skill.json keeps a
/// continued chat from getting a skill twice; appending keeps the prompt prefix. A changed skill gets a new marker.
/// </summary>
internal static class SkillInjection
{
    /// <summary>Adds every applicable skill that the conversation does not carry yet.</summary>
    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        foreach (var skill in SkillCatalog.ForTools(toolNames.ToList())) Ensure(messages, skill.Id);
    }

    /// <summary>Adds one skill unless the conversation already carries it.</summary>
    internal static void Ensure(List<LmChatMessage> messages, string skillId)
    {
        var marker = Marker(skillId);
        if (messages.Any(message => message.Content?.Contains(marker, StringComparison.Ordinal) == true)) return;
        messages.Add(new("system", Instructions(skillId)));
    }

    internal static string Marker(string skillId) => SkillCatalog.Get(skillId).Marker + "\n";

    internal static string Instructions(string skillId)
    {
        var text = SkillCatalog.Instructions(skillId);
        return SkillCatalog.Get(skillId).ReadableFiles.Any() ? text + "\n\n" + MissumSkillNotes.For(skillId) : text;
    }
}
