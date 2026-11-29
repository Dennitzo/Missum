using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;

namespace Missum.Ai.Server.Core.Coding;

/// <summary>
/// The skill of the "Bild erstellen" tool (Skills/image/SKILL.md): how to generate with image.generate and edit with
/// image.edit (Format, Auflösung, Upscale, Filter, project paths). It is added once to every run that offers one of
/// these tools, in any mode, as its own system message after the base policy.
/// </summary>
internal static class ImageSkill
{
    internal const string Marker = "MISSUM_IMAGE_SKILL_V1\n";
    internal static readonly string[] ToolNames = ["image.generate", WorkspaceTools.ImageEdit];

    internal static string Instructions { get; } = Marker + Read().TrimEnd();

    internal static bool Applies(IEnumerable<string> toolNames) =>
        toolNames.Any(static name => ToolNames.Contains(name, StringComparer.Ordinal));

    /// <summary>
    /// Adds the skill when the run offers an image tool and the conversation does not carry it yet. Appending keeps
    /// the prompt prefix of a continued chat; a changed skill gets a new marker version.
    /// </summary>
    internal static void Ensure(List<LmChatMessage> messages, IEnumerable<string> toolNames)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(toolNames);
        if (!Applies(toolNames) || messages.Any(static message => message.Content?.Contains(Marker, StringComparison.Ordinal) == true)) return;
        messages.Add(new("system", Instructions));
    }

    private static string Read()
    {
        using var stream = typeof(ImageSkill).Assembly.GetManifestResourceStream("Missum.Image.SKILL.md")
            ?? throw new InvalidOperationException("Der Skill von „Bild erstellen“ fehlt.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
