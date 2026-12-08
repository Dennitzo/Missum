using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// The skill "unreal" of the central catalog (skills/unreal/SKILL.md). Runs offering an unreal.* tool get it once as its own
/// system message (see <see cref="SkillInjection"/>).
/// </summary>
internal static class UnrealSkill
{
    internal static string Marker { get; } = SkillInjection.Marker("unreal");

    internal static string Instructions { get; } = SkillInjection.Instructions("unreal");

    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (Missum.Skills.SkillCatalog.Get("unreal").AppliesTo(toolNames)) SkillInjection.Ensure(messages, "unreal");
    }
}
