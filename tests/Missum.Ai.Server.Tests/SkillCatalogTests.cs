using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Runs;
using Missum.Skills;

namespace Missum.Ai.Server.Tests;

public sealed class SkillCatalogTests
{
    [Fact]
    public void EverySkillLivesInTheCentralCatalog()
    {
        Assert.Equal(["blender", "image", "lean-beweis", "science", "unreal"], SkillCatalog.All.Select(static skill => skill.Id).Order(StringComparer.Ordinal));
        foreach (var skill in SkillCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(SkillCatalog.Body(skill.Id)));
            Assert.StartsWith("MISSUM_", skill.Marker, StringComparison.Ordinal);
        }
        // Markers of skills loaded before the move stay the same, so continued chats do not get them twice.
        Assert.Equal("MISSUM_UNREAL_SKILL_V1\n", UnrealSkill.Marker);
        Assert.Equal("MISSUM_BLENDER_SKILL_V1\n", BlenderSkill.Marker);
        Assert.Equal("MISSUM_IMAGE_SKILL_V1\n", ImageSkill.Marker);
        // The integration brief in the skill folder is not part of the skill.
        Assert.DoesNotContain("INTEGRATION-PROMPT.md", SkillCatalog.Get("lean-beweis").Files);
        Assert.Contains("(h : (P) ∨ True)", SkillCatalog.ReadFile("lean-beweis", "scripts/lean_gegenprobe.py"), StringComparison.Ordinal);
        // The vendored Blender specialist skills are listed with the Blender skill.
        Assert.Equal(28, SkillCatalog.Get("blender").Files.Count(static path => path.StartsWith("fach-skills/", StringComparison.Ordinal)));
    }

    [Fact]
    public void RunsWithLeanGetTheLeanSkillOnceWithoutItsHeader()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Beweise den Satz.")])]);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", [ClientToolNames.MathFormalProof, "coding.write"]);
        var skill = Assert.Single(messages, static message => message.Content?.Contains("MISSUM_LEAN_BEWEIS_SKILL_V3\n", StringComparison.Ordinal) == true);
        Assert.Equal("system", skill.Role);
        Assert.DoesNotContain("description: Lean-4-Beweise", skill.Content, StringComparison.Ordinal);
        // The skill text stays as written; Missum only appends where its references and scripts are.
        Assert.Contains(SkillCatalog.Body("lean-beweis").Trim().Replace("\r\n", "\n", StringComparison.Ordinal),
            skill.Content!.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        foreach (var phrase in new[] { "Gegenproben A und B", "skill.read", "operation=counterCheck", "lean_ehrlichkeit.py" })
            Assert.Contains(phrase, skill.Content, StringComparison.Ordinal);

        SkillInjection.Ensure(messages, [ClientToolNames.MathFormalProof]);
        Assert.Single(messages, static message => message.Content?.Contains("MISSUM_LEAN_BEWEIS_SKILL_V3\n", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(RunProcessor.CreateInitialMessages(request, "coding", ["coding.write"]),
            static message => message.Content?.Contains("MISSUM_LEAN_BEWEIS_SKILL_V3", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void SkillReadOffersOnlyTheReferencesOfLoadedSkills()
    {
        Assert.Null(AgentToolCatalog.CreateSkillReadTool(["coding.write", "unreal.status"]));
        var tool = AgentToolCatalog.CreateSkillReadTool([ClientToolNames.MathFormalProof])!;
        var files = tool.Schema.GetProperty("properties").GetProperty("file").GetProperty("enum").EnumerateArray().Select(static item => item.GetString()).ToList();
        Assert.Contains("lean-beweis/referenzen/fehlerkatalog.md", files);
        Assert.Contains("lean-beweis/beispiele/F4_ergebnis_in_definition.lean", files);
        Assert.DoesNotContain("lean-beweis/SKILL.md", files);
        Assert.DoesNotContain(files, static file => file!.Contains("scripts/", StringComparison.Ordinal));

        var read = JsonSerializer.SerializeToElement(AgentToolCatalog.ReadSkillFile(Arguments("lean-beweis/referenzen/gegenproben.md")));
        Assert.Contains("Gegenprobe", read.GetProperty("text").GetString(), StringComparison.Ordinal);
        foreach (var refused in new[] { "lean-beweis/scripts/lean_gegenprobe.py", "lean-beweis/../science/SKILL.md", "unreal/SKILL.md", "fehlt/x.md" })
            Assert.Throws<ArgumentException>(() => AgentToolCatalog.ReadSkillFile(Arguments(refused)));
    }

    [Fact]
    public void TheFrontMatterIsRemovedOnlyAtTheStart()
    {
        Assert.Equal("# Titel\n", SkillCatalog.WithoutFrontMatter("---\nname: x\ndescription: y\n---\n\n# Titel\n"));
        Assert.Equal("# Titel\r\n", SkillCatalog.WithoutFrontMatter("---\r\nname: x\r\n---\r\n# Titel\r\n"));
        Assert.Equal("Text\n---\nmehr", SkillCatalog.WithoutFrontMatter("Text\n---\nmehr"));
    }

    private static JsonElement Arguments(string file) => JsonSerializer.SerializeToElement(new { file });
}
