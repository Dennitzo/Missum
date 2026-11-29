using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class ImageSkillTests
{
    [Fact]
    public void RunsWithAnImageToolGetTheBildErstellenSkillOnce()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", "Erstelle ein Plakat.")])]);
        var messages = RunProcessor.CreateInitialMessages(request, "general", ["image.generate"]);
        var skill = Assert.Single(messages, static message => message.Content?.Contains(ImageSkill.Marker, StringComparison.Ordinal) == true);
        foreach (var phrase in new[] { "image.edit", "upscale", "assets/images/", "projectFiles", "nichts überschreiben" })
            Assert.Contains(phrase, skill.Content, StringComparison.Ordinal);

        // A continued chat gets it once; a run without image tools never.
        ImageSkill.Ensure(messages, [WorkspaceTools.ImageEdit]);
        Assert.Single(messages, static message => message.Content?.Contains(ImageSkill.Marker, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(RunProcessor.CreateInitialMessages(request, "general", ["web.search"]),
            static message => message.Content?.Contains(ImageSkill.Marker, StringComparison.Ordinal) == true);
    }
}
