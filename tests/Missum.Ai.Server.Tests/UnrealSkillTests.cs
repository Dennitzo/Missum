using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class UnrealSkillTests
{
    [Fact]
    public void RunsWithAnUnrealToolGetTheUnrealSkillOnce()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Baue einen Lichtschalter-Blueprint.")])]);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", ["unreal.status", "unreal.blueprint", "unreal.toolset"]);
        var skill = Assert.Single(messages, static message => message.Content?.Contains(UnrealSkill.Marker, StringComparison.Ordinal) == true);
        // Epic's safety rules and the new graph and toolset paths reach the model.
        foreach (var phrase in new[] { "speichern", "nacheinander", "PIE", "node.add", "pin.connect", "dsl.write",
                     "unreal.toolset", "AgentSkillToolset", "visionReview", "editorFeatures" })
            Assert.Contains(phrase, skill.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("nicht zuverlässig", skill.Content, StringComparison.Ordinal);

        // A continued chat gets it once; a run without Unreal tools never.
        UnrealSkill.Ensure(messages, ["unreal.actor"]);
        Assert.Single(messages, static message => message.Content?.Contains(UnrealSkill.Marker, StringComparison.Ordinal) == true);
        Assert.DoesNotContain(RunProcessor.CreateInitialMessages(request, "coding", ["blender.status", "web.search"]),
            static message => message.Content?.Contains(UnrealSkill.Marker, StringComparison.Ordinal) == true);
    }
}
