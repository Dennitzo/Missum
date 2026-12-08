using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// The skill "blender" of the central catalog (skills/blender/SKILL.md). Runs offering a blender.* tool get it once as its own
/// system message (see <see cref="SkillInjection"/>).
/// </summary>
internal static class BlenderSkill
{
    internal static string Marker { get; } = SkillInjection.Marker("blender");

    internal static string Instructions { get; } = SkillInjection.Instructions("blender");

    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (Missum.Skills.SkillCatalog.Get("blender").AppliesTo(toolNames)) SkillInjection.Ensure(messages, "blender");
    }
}
