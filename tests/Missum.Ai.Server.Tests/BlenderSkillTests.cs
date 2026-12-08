using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class BlenderSkillTests
{
    [Fact]
    public void RunsWithABlenderToolGetTheBlenderSkillOnce()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Baue eine spielfertige Kiste.")])]);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", ["blender.status", "blender.skill", "blender.custom.run"]);
        var skill = Assert.Single(messages, static message => message.Content?.Contains(BlenderSkill.Marker, StringComparison.Ordinal) == true);
        // Routing to the vendored skills, the 5.x rules, QA and vision review and the Unreal handoff reach the model.
        foreach (var phrase in new[] { "blender.skill", "guide", "describe", "qa_check", "review", "visionReview",
                     "background", "export_asset", "Import/Blender", "api-changes-5x", "Captures/Blender", "MIT" })
            Assert.Contains(phrase, skill.Content, StringComparison.Ordinal);

        // A continued chat gets it once; a run without Blender tools never; Unreal and Blender skills stay separate.
        BlenderSkill.Ensure(messages, ["blender.scene.edit"]);
        Assert.Single(messages, static message => message.Content?.Contains(BlenderSkill.Marker, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(RunProcessor.CreateInitialMessages(request, "coding", ["unreal.status", "web.search"]),
            static message => message.Content?.Contains(BlenderSkill.Marker, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(messages, static message => message.Content?.Contains(UnrealSkill.Marker, StringComparison.Ordinal) == true);
    }
}
