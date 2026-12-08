using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// The skill "image" of the central catalog (skills/image/SKILL.md). Runs offering image.generate or image.edit get it once as its own
/// system message (see <see cref="SkillInjection"/>).
/// </summary>
internal static class ImageSkill
{
    internal static string Marker { get; } = SkillInjection.Marker("image");

    internal static string Instructions { get; } = SkillInjection.Instructions("image");

    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (Missum.Skills.SkillCatalog.Get("image").AppliesTo(toolNames)) SkillInjection.Ensure(messages, "image");
    }
}
