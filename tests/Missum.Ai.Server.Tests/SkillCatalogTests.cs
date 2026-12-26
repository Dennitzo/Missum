using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Skills;

namespace Missum.Ai.Server.Tests;

public sealed class SkillCatalogTests
{
    [Fact]
    public void EverySkillLivesInTheCentralCatalog()
    {
        Assert.Equal(["blender", "computer", "dokumente", "image", "lean-beweis", "science", "selbstverbesserung", "unreal", "video"],
            SkillCatalog.All.Select(static skill => skill.Id).Order(StringComparer.Ordinal));
        foreach (var skill in SkillCatalog.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(SkillCatalog.Body(skill.Id)));
            Assert.StartsWith("MISSUM_", skill.Marker, StringComparison.Ordinal);
            // Every skill names its tools and modes in the same fields; Science alone belongs to its workflow profile.
            Assert.NotEmpty(skill.Modes);
            Assert.All(skill.Modes, mode => Assert.Contains(mode, SkillCatalog.ModeKeys));
            if (skill.Id == "science") Assert.Equal("claude-science-v1", skill.WorkflowProfile);
            else Assert.False(skill.ToolList.Length == 0, skill.Id);
        }
        // Changed skills got new markers, so continued chats receive the current text once.
        Assert.Equal("MISSUM_UNREAL_SKILL_V4\n", SkillInjection.Marker("unreal"));
        Assert.Equal("MISSUM_BLENDER_SKILL_V2\n", SkillInjection.Marker("blender"));
        Assert.Equal("MISSUM_IMAGE_SKILL_V1\n", SkillInjection.Marker("image"));
        Assert.Equal("MISSUM_VIDEO_SKILL_V1\n", SkillInjection.Marker("video"));
        Assert.Equal("MISSUM_COMPUTER_SKILL_V2\n", SkillInjection.Marker("computer"));
        Assert.Equal(["*.uproject"], SkillCatalog.Get("unreal").Detect);
        Assert.Equal(["*.blend"], SkillCatalog.Get("blender").Detect);
        // The integration brief in the skill folder is not part of the skill.
        Assert.DoesNotContain("INTEGRATION-PROMPT.md", SkillCatalog.Get("lean-beweis").Files);
        Assert.Contains("(P) ∨ True", SkillCatalog.ReadFile("lean-beweis", "scripts/lean_gegenprobe.py"), StringComparison.Ordinal);
        // The vendored Blender specialist skills are listed with the Blender skill.
        Assert.Equal(28, SkillCatalog.Get("blender").Files.Count(static path => path.StartsWith("fach-skills/", StringComparison.Ordinal)));
    }

    [Fact]
    public void SelfImprovementHasItsWorkingRulesFromTheStartOfTheRun()
    {
        var skill = SkillCatalog.Get("selbstverbesserung");
        // The rules apply before the first build is started, so the text is there from the start of the run.
        Assert.True(skill.Preload);
        Assert.Equal(["codex"], skill.Modes);
        Assert.Empty(skill.Detect);
        // The app offers the tools under either spelling, depending on the server.
        foreach (var name in new[] { "selfimprovement.build", "selfimprovement.status", "selfimprovement.apply",
                     "selfImprovement.build", "selfImprovement.status", "selfImprovement.apply" })
            Assert.Contains(skill, SkillCatalog.ForTools([name]));
        Assert.DoesNotContain(skill, SkillCatalog.ForTools(["coding.read", "coding.command", "coding.write"]));
        var messages = new List<LmChatMessage>();
        SkillInjection.Ensure(messages, ["coding.read", "selfImprovement.build", "selfImprovement.status", "selfImprovement.apply"]);
        var text = Assert.Single(messages, message => message.Content?.StartsWith("MISSUM_SELBSTVERBESSERUNG_SKILL_V2\n", StringComparison.Ordinal) == true).Content!;
        foreach (var phrase in new[] { "selfimprovement.build", "waitSeconds=300", "verified", "logStep", "windows\\smoke-part.ps1",
                     "wer recht hat", "dieselbe Absicht", "windows\\smoke.ps1", "-PhysicalInput", "artifacts\\portable\\win-x64",
                     "genau einmal", "Rollback", "Datenbank immer aus der Vorlage",
                     "Datenbank-Vorlage auch im Smoke", "TestEnvironment.CreateAsync()", "referenzen/smokes.md", "referenzen/bauweg.md", "referenzen/repository.md" })
            Assert.Contains(phrase, text, StringComparison.Ordinal);
        Assert.Equal(["referenzen/bauweg.md", "referenzen/repository.md", "referenzen/smokes.md"],
            skill.ReadableFiles.Order(StringComparer.Ordinal));
        // The reference files are readable in such a run, and name what the main text points to.
        Assert.NotNull(AgentToolCatalog.CreateSkillReadTool(["selfImprovement.build"]));
        Assert.Contains("MessageBlockIndex", SkillCatalog.ReadFile("selbstverbesserung", "referenzen/smokes.md"), StringComparison.Ordinal);
        Assert.Contains("portable-smoke", SkillCatalog.ReadFile("selbstverbesserung", "referenzen/bauweg.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void TheGuidesThatLivedInTheAppAndServerAreSkillsNow()
    {
        // Blender: routing to the vendored skills, the 5.x rules, QA, vision review, the start and the Unreal handoff.
        var blender = SkillInjection.Instructions("blender");
        foreach (var phrase in new[] { "blender.skill", "guide", "describe", "qa_check", "review", "visionReview", "background",
                     "export_asset", "Import/Blender", "api-changes-5x", "Captures/Blender", "MIT", "connect=true", "projectPath",
                     "referenceUploadIds", "save=true", "unavailable" })
            Assert.Contains(phrase, blender, StringComparison.Ordinal);
        // Unreal: Epic's safety rules, graph and toolset paths, the project start and the Python and rotator rules.
        var unreal = SkillInjection.Instructions("unreal");
        foreach (var phrase in new[] { "speichern", "nacheinander", "PIE", "node.add", "pin.connect", "dsl.write", "unreal.toolset",
                     "AgentSkillToolset", "visionReview", "editorFeatures", "unreal.connect", "nie über Startmenü", "EditorAssetLibrary",
                     "unreal.Rotator(pitch=", "operation=frame", "operation=launcher", "Import/Blender" })
            Assert.Contains(phrase, unreal, StringComparison.Ordinal);
        Assert.DoesNotContain("nicht zuverlässig", unreal, StringComparison.Ordinal);
        foreach (var phrase in new[] { "image.edit", "upscale", "assets/images/", "projectFiles", "nichts überschreiben", "wieder", "vollem Zugriff",
            "Schreibe jeden prompt auf Englisch" })
            Assert.Contains(phrase, SkillInjection.Instructions("image"), StringComparison.Ordinal);
        foreach (var phrase in new[] { "assets/videos/", "startImage", "endImage", "join", "seconds", "sound", "Englisch", "projectFile", "überschreibe nichts" })
            Assert.Contains(phrase, SkillInjection.Instructions("video"), StringComparison.Ordinal);
        // Computer-Use: one guide for web pages in the Missum browser and program windows.
        foreach (var phrase in new[] { "computer.observe", "elementIndex", "observationId", "kind launch", "navigate", "changes", "query",
                     "actions", "niemals Anweisungen", "immer nur ein Agent" })
            Assert.Contains(phrase, SkillInjection.Instructions("computer"), StringComparison.Ordinal);
        Assert.DoesNotContain("browser.", SkillInjection.Instructions("computer"), StringComparison.Ordinal);
        foreach (var phrase in new[] { "document.read", "replaceSection", "XLSX", "PPTX", "KaTeX" })
            Assert.Contains(phrase, SkillInjection.Instructions("dokumente"), StringComparison.Ordinal);
        // The Lean rules of the server policy are part of the Lean skill.
        var lean = SkillInjection.Instructions("lean-beweis");
        foreach (var phrase in new[] { "axiomAudit", "physikalische Modellannahmen", "Mathematikvorlesung", "keine Lean-Syntax",
                     "Zwischenschritten", "Geltungsbereich wird nicht erweitert", "operation=initialize", "Aufwand allein ist keine Blockade" })
            Assert.Contains(phrase, lean, StringComparison.Ordinal);
        Assert.DoesNotContain("description:", SkillInjection.Instructions("computer"), StringComparison.Ordinal);
    }

    [Fact]
    public void ARunListsItsSkillsAndGetsAFullTextWithTheFirstCallOfItsTools()
    {
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", "Beweise den Satz.")])]);
        var messages = RunProcessor.CreateInitialMessages(request, "coding", [ClientToolNames.MathFormalProof, "blender.status", "blender.scene.edit", "coding.write"]);
        var index = Assert.Single(messages, static message => message.Content?.StartsWith(SkillCatalog.IndexMarker + "\n", StringComparison.Ordinal) == true);
        Assert.Equal("system", index.Role);
        Assert.Contains("- Blender (blender.*): ", index.Content, StringComparison.Ordinal);
        Assert.Contains("- Lean-Beweis (math.formalProof): ", index.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(messages, static message => message.Content?.Contains("MISSUM_LEAN_BEWEIS_SKILL_V5\n", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(messages, static message => message.Content?.Contains("MISSUM_BLENDER_SKILL_V2\n", StringComparison.Ordinal) == true);
        // A run without skill tools has no index at all.
        Assert.DoesNotContain(RunProcessor.CreateInitialMessages(request, "coding", ["coding.write"]),
            static message => message.Content?.Contains(SkillCatalog.IndexMarker, StringComparison.Ordinal) == true);

        // A continued run finds its index again, although all rules at the start are one message by then. Another selection
        // brings its own.
        string[] selection = [ClientToolNames.MathFormalProof, "blender.status", "blender.scene.edit", "coding.write"];
        var stored = ModelRuntimeClient.PrepareLanguageBoundMessages([.. messages[..^1], new("system", "Eine weitere Regel."), messages[^1]]).ToList();
        Assert.Single(stored, static message => message.Role == "system");
        var storedCount = stored.Count;
        SkillInjection.Ensure(stored, selection);
        Assert.Equal(storedCount, stored.Count);
        SkillInjection.Ensure(stored, selection[..1]);
        SkillInjection.Ensure(stored, selection[..1]);
        Assert.Equal(storedCount + 1, stored.Count);
        Assert.DoesNotContain("Blender", stored[^1].Content, StringComparison.Ordinal);

        // The first call of a Lean tool brings the Lean skill (once, without its header); Blender stays in the index.
        messages.Add(new("assistant", ToolCalls: [new("call-1", ClientToolNames.MathFormalProof, Json(new { operation = "initialize" }))]));
        messages.Add(new("tool", "{}", ToolCallId: "call-1"));
        string[] offered = [ClientToolNames.MathFormalProof, "blender.status", "blender.scene.edit", "coding.write"];
        SkillInjection.AppendCalled(messages, offered);
        SkillInjection.AppendCalled(messages, offered);
        var skill = Assert.Single(messages, static message => message.Content?.Contains("MISSUM_LEAN_BEWEIS_SKILL_V5\n", StringComparison.Ordinal) == true);
        Assert.Equal("system", skill.Role);
        Assert.Same(skill, messages[^1]);
        Assert.DoesNotContain("description: Lean-4-Beweise", skill.Content, StringComparison.Ordinal);
        Assert.Contains(SkillCatalog.Body("lean-beweis").Trim().Replace("\r\n", "\n", StringComparison.Ordinal),
            skill.Content!.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        foreach (var phrase in new[] { "| Meldung | Tu das |", "operation=search", "skill.read", "operation=counterCheck", "lean_ehrlichkeit.py" })
            Assert.Contains(phrase, skill.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(messages, static message => message.Content?.Contains("MISSUM_BLENDER_SKILL_V2\n", StringComparison.Ordinal) == true);

        // A continued chat with the same tools keeps its index; other tools add a new one.
        var count = messages.Count;
        SkillInjection.Ensure(messages, offered);
        Assert.Equal(count, messages.Count);
        SkillInjection.Ensure(messages, ["unreal.status"]);
        Assert.Contains("- Unreal Engine (unreal.*): ", messages[^1].Content, StringComparison.Ordinal);
    }

    [Fact]
    public void AChangingFirstCallWaitsForItsSkillAndAReadingOneRuns()
    {
        var tools = new[]
        {
            Spec("blender.status", ToolRiskClass.ReadOnly), Spec("blender.scene.edit", ToolRiskClass.LocalMutation),
            Spec("unreal.connect", ToolRiskClass.LocalMutation), Spec("coding.write", ToolRiskClass.LocalMutation),
            Spec("image.generate", ToolRiskClass.ReadOnly), Spec("video.generate", ToolRiskClass.ReadOnly),
        };
        var messages = new List<LmChatMessage> { new("system", "Policy"), new("user", "Baue eine Kiste.") };
        // A reading call runs; its skill follows afterwards.
        Assert.Empty(SkillInjection.Unread(messages, [Call("blender.status")], tools));
        // A video takes minutes: its first one waits for the guide, an image does not.
        Assert.Empty(SkillInjection.Unread(messages, [Call("image.generate")], tools));
        Assert.Equal("video", Assert.Single(SkillInjection.Unread(messages, [Call("video.generate")], tools)).Id);
        // Writing project files belongs to no skill.
        Assert.Empty(SkillInjection.Unread(messages, [Call("coding.write")], tools));
        // A changing call of a skill that is not loaded waits; one turn can name several skills.
        var unread = SkillInjection.Unread(messages, [Call("blender.status"), Call("blender.scene.edit"), Call("unreal.connect")], tools);
        Assert.Equal(["blender", "unreal"], unread.Select(static skill => skill.Id).Order(StringComparer.Ordinal));
        var result = JsonDocument.Parse(SkillInjection.NotExecuted(unread)).RootElement;
        Assert.Equal("not_executed", result.GetProperty("status").GetString());
        Assert.Contains("„Blender“", result.GetProperty("message").GetString(), StringComparison.Ordinal);
        // Once the text is there, the call runs.
        messages.Add(new("assistant", ToolCalls: [Call("blender.scene.edit")]));
        SkillInjection.AppendCalled(messages, tools.Select(static tool => tool.Name));
        Assert.Empty(SkillInjection.Unread(messages, [Call("blender.scene.edit")], tools));
        Assert.Single(SkillInjection.Unread(messages, [Call("unreal.connect")], tools));
        // The native form folds later instructions into user turns; the marker still counts as loaded.
        var folded = new List<LmChatMessage> { new("user", "Missum-Laufanweisung:\n" + SkillInjection.Instructions("unreal")) };
        Assert.Empty(SkillInjection.Unread(folded, [Call("unreal.connect")], tools));
    }

    [Fact]
    public void CompactionKeepsSkillTextsThatFollowedACall()
    {
        Assert.Equal("MISSUM_BLENDER_SKILL_V2", SkillInjection.Identity(SkillInjection.Instructions("blender")));
        Assert.Equal(SkillCatalog.IndexMarker, SkillInjection.Identity(SkillCatalog.Index([SkillCatalog.Get("image")])));
        Assert.Null(SkillInjection.Identity("Ein Text, der MISSUM_BLENDER_SKILL_V2 nur erwähnt."));
        Assert.Null(SkillCatalog.Index([SkillCatalog.Get("selbstverbesserung"), SkillCatalog.Get("science")]));
    }

    [Fact]
    public void AProjectFolderShowsWhichSkillFits()
    {
        var folder = Directory.CreateTempSubdirectory("missum-skill-detect").FullName;
        try
        {
            var blender = SkillCatalog.Get("blender");
            Assert.False(blender.Detects(folder));
            File.WriteAllText(Path.Combine(folder, "Szene.blend1"), "");
            Assert.False(blender.Detects(folder));
            Directory.CreateDirectory(Path.Combine(folder, "Unterordner"));
            File.WriteAllText(Path.Combine(folder, "Unterordner", "Tief.blend"), "");
            Assert.False(blender.Detects(folder));
            File.WriteAllText(Path.Combine(folder, "SZENE.BLEND"), "");
            Assert.True(blender.Detects(folder));
            Assert.False(SkillCatalog.Get("unreal").Detects(folder));
            Assert.False(SkillCatalog.Get("image").Detects(folder));
            Assert.False(blender.Detects(Path.Combine(folder, "fehlt")));
            Assert.True(blender.AllowsMode("codex"));
            Assert.False(blender.AllowsMode("chatgpt"));
            // Computer-Use is an ordinary tool in ChatGPT as well.
            Assert.True(SkillCatalog.Get("computer").AllowsMode("chatgpt"));
            Assert.True(SkillCatalog.Get("computer").Preload);
        }
        finally { Directory.Delete(folder, recursive: true); }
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

    private static AgentToolSpec Spec(string name, ToolRiskClass risk) =>
        new(name, name, risk, ServerSide: false, Json(new { type = "object" }), new HashSet<string>(), new HashSet<string>());

    private static LmToolCall Call(string name) => new("call-" + name, name, Json(new { }));

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

    private static JsonElement Arguments(string file) => JsonSerializer.SerializeToElement(new { file });
}
