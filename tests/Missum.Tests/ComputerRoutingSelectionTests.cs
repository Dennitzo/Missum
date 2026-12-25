using System.Text.Json;
using System.Text.Json.Serialization;
using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.Core.Extensions;
using Missum.Core.Models;

namespace Missum.Tests;

public sealed class ComputerRoutingSelectionTests
{
    [Fact]
    public void AutomaticSelectionIsLimitedToTheDefaultCodingRun()
    {
        var coding = AssistantCoordinator.CreateToolMatch("coding", "Bediene das Fenster");
        Assert.True(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding, coding, ChatMode.Coding));
        Assert.False(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding, coding, ChatMode.ClaudeScience));
        Assert.False(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding, coding with { DeepResearch = true }, ChatMode.Coding));
        Assert.False(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding,
            coding with { Trigger = coding.Trigger with { Id = Guid.NewGuid() } }, ChatMode.Coding));
        var blender = AssistantCoordinator.CreateExtensionMatch("com.missum.blender/edit", "Öffne Blender");
        Assert.False(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding, blender, ChatMode.Coding));
        var computer = AssistantCoordinator.CreateExtensionMatch(BuiltInActionIds.ComputerUse, "Öffne ein Fenster");
        Assert.False(MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.Coding, computer, ChatMode.Coding));
    }

    [Fact]
    public void PlanModeGetsTheProgramToolsItsImplementationWillGet()
    {
        var plan = AssistantCoordinator.CreateExtensionMatch(BuiltInActionIds.PlanMode, "Plane eine Blender-Szene");
        Assert.True(Routes(plan));
        Assert.True(Routes(plan with { AdditionalActionIds = [BuiltInActionIds.WebSearch] }));
        foreach (var deciding in new[] { "com.missum.blender/edit", BuiltInActionIds.ComputerUse, BuiltInActionIds.SelfImprovement })
            Assert.False(Routes(plan with { AdditionalActionIds = [deciding] }));

        var added = MissumAiAssistantService.WithIntegration(plan with { AdditionalActionIds = [BuiltInActionIds.WebSearch] },
            "com.missum.blender/edit", "Plane eine Blender-Szene", "Empfehlung");
        Assert.Equal(PromptTriggerAction.PlanMode, added.Trigger.Action);
        Assert.Equal([BuiltInActionIds.WebSearch, "com.missum.blender/edit"], added.AdditionalActionIds);
        var coding = MissumAiAssistantService.WithIntegration(AssistantCoordinator.CreateToolMatch("coding", "Baue eine Szene"),
            "com.missum.blender/edit", "Baue eine Szene", "Empfehlung");
        Assert.Equal(PromptTriggerAction.Coding, coding.Trigger.Action);
        Assert.Equal("com.missum.blender/edit", coding.Trigger.ExtensionActionId);

        static bool Routes(PromptTriggerMatch match) =>
            MissumAiAssistantService.ShouldAutoRouteComputer(PromptTriggerAction.PlanMode, match, ChatMode.Coding);
    }

    [Fact]
    public void AContinuedPlanRunKeepsTheToolsSelectedNextToIt()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new MissumAiRunRecord(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), PromptTriggerAction.PlanMode, "key", null, 0,
            "interrupted", null, null, now, now, ExtensionActionId: BuiltInActionIds.PlanMode,
            AdditionalActionIds: ToolSelectionIds.Format([BuiltInActionIds.WebSearch, "com.missum.blender/edit"]));
        var match = MissumAiAssistantService.ContinuationTrigger(null!, null!, run)!;
        Assert.Equal(PromptTriggerAction.PlanMode, match.Trigger.Action);
        Assert.Equal([BuiltInActionIds.WebSearch, "com.missum.blender/edit"], match.AdditionalActionIds);
    }

    [Theory]
    [InlineData(PromptTriggerAction.Coding)]
    [InlineData(PromptTriggerAction.PlanMode)]
    public void AContinuedRunNamesComputerUseOnlyWhenTheUserSelectedIt(PromptTriggerAction action)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ChatSession(Guid.NewGuid(), "Projekt", now, now, ChatMode.ClaudeScience);
        // As the run store returns it: Missum itself noted the permission for Computer-Use.
        var run = new MissumAiRunRecord(Guid.NewGuid(), session.Id, Guid.NewGuid(), action, "key", null, 0, "interrupted", null, null, now, now,
            ExtensionActionId: action == PromptTriggerAction.PlanMode ? BuiltInActionIds.PlanMode : PromptActionExtensionIds.CodingRun,
            AdditionalActionIds: ToolSelectionIds.Format([BuiltInActionIds.WebSearch, BuiltInActionIds.ComputerUse]));

        var offered = MissumAiAssistantService.ContinuationTrigger(session, null!, run)!;
        Assert.Equal(action, offered.Trigger.Action);
        Assert.False(offered.Selects(BuiltInActionIds.ComputerUse));
        Assert.True(offered.Selects(BuiltInActionIds.WebSearch));
        Assert.DoesNotContain("computer-use", MissumAiAssistantService.AdditionalToolsHint(offered, chatGpt: false)!, StringComparison.OrdinalIgnoreCase);

        var selected = MissumAiAssistantService.ContinuationTrigger(session with { ToolSelection = BuiltInActionIds.ComputerUse }, null!, run)!;
        Assert.True(selected.Selects(BuiltInActionIds.ComputerUse));
        // The permission itself stays with the continued run; a run without it gets it like a new run.
        Assert.Equal(run.AdditionalActionIds, MissumAiAssistantService.ContinuedRunTools(run, computerOffered: true));
        Assert.Equal(BuiltInActionIds.ComputerUse, MissumAiAssistantService.ContinuedRunTools(null, computerOffered: true));
        Assert.Null(MissumAiAssistantService.ContinuedRunTools(null, computerOffered: false));
    }

    [Fact]
    public void AComputerUseRunStaysSelectedWhenItIsContinued()
    {
        var now = DateTimeOffset.UtcNow;
        var session = new ChatSession(Guid.NewGuid(), "Chat", now, now, ChatMode.General);
        var run = new MissumAiRunRecord(Guid.NewGuid(), session.Id, Guid.NewGuid(), PromptTriggerAction.Coding, "key", null, 0, "interrupted",
            null, null, now, now, ExtensionActionId: BuiltInActionIds.ComputerUse);
        Assert.True(MissumAiAssistantService.ContinuationTrigger(session, null!, run)!.Selects(BuiltInActionIds.ComputerUse));
        // ChatGPT keeps the selection next to a run without an action.
        Assert.True(MissumAiAssistantService.ContinuationTrigger(session, null!, run with
            { Action = null, ExtensionActionId = null, AdditionalActionIds = BuiltInActionIds.ComputerUse })!.Selects(BuiltInActionIds.ComputerUse));
    }

    [Fact]
    public void EveryModelThatCanSeeGetsTheDesktopTools()
    {
        var vision = new ModelRuntimeStatus("coding/GLM-5.3-Flash~test", "coding", true, true, "loaded", 263_680,
            SupportsTools: true, SupportsVision: true);
        Assert.True(MissumAiAssistantService.OffersComputerTools(vision));
        Assert.False(MissumAiAssistantService.OffersComputerTools(vision with { SupportsVision = false }));
        Assert.False(MissumAiAssistantService.OffersComputerTools(vision with { SupportsTools = false }));
    }

    private static readonly JsonSerializerOptions ManifestOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private static ExtensionActionCatalog InstalledIntegrations(params string[] names)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Missum.slnx")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var catalog = new ExtensionActionCatalog();
        foreach (var name in names)
            catalog.Register(JsonSerializer.Deserialize<ExtensionManifest>(File.ReadAllText(
                Path.Combine(directory.FullName, "extensions", name, "manifest", "extension.json")), ManifestOptions)!);
        return catalog;
    }

    [Fact]
    public void ToolsRecommendedOnceStayWithTheSessionSoItsToolListDoesNotChange()
    {
        var catalog = InstalledIntegrations("unreal", "blender");
        var session = Guid.NewGuid();
        ChatMessage Message(ChatRole role, string text) =>
            new(Guid.NewGuid(), session, role, text, MessageStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        ChatMessage[] history =
        [
            Message(ChatRole.User, "Prüfe, ob Unreal Engine installiert ist."),
            Message(ChatRole.Assistant, "Blender 5.2 ist vorhanden."),
            Message(ChatRole.User, "Baue den Web-Slice mit three.js."),
        ];
        // The follow-up prompt names no program: the session keeps the tools of the prompt before it. What the
        // assistant wrote decides nothing.
        Assert.Equal("com.missum.unreal/edit", MissumAiAssistantService.RetainedIntegrationAction(history, catalog));
        // The newest prompt that named a program counts.
        Assert.Equal("com.missum.blender/edit", MissumAiAssistantService.RetainedIntegrationAction(
            [.. history, Message(ChatRole.User, "Modelliere die Kugel in Blender.")], catalog));
        Assert.Null(MissumAiAssistantService.RetainedIntegrationAction([Message(ChatRole.User, "Baue den Web-Slice.")], catalog));
        Assert.Null(MissumAiAssistantService.RetainedIntegrationAction(history, InstalledIntegrations()));
    }

    [Fact]
    public void AnApprovedPlanKeepsTheIntegrationOfItsPlanning()
    {
        var catalog = InstalledIntegrations("unreal", "blender");
        var session = Guid.NewGuid();
        ChatMessage User(string text) =>
            new(Guid.NewGuid(), session, ChatRole.User, text, MessageStatus.Completed, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        ChatMessage[] planning = [User("Plane eine Szene in Blender.")];
        var approval = MissumAiAssistantService.PlanApprovalPrefix + "\n\n# Plan\nSpäter nach Unreal exportieren, zuerst in Blender modellieren.";

        Assert.Equal(("com.missum.blender/edit", false), MissumAiAssistantService.RecommendIntegration(planning[0].Content, [], catalog, null));
        Assert.Equal(("com.missum.blender/edit", true), MissumAiAssistantService.RecommendIntegration(approval, planning, catalog, null));
        // Later prompts keep it as well; only an owner's prompt naming another program changes it.
        ChatMessage[] implemented = [.. planning, User(approval)];
        Assert.Equal(("com.missum.blender/edit", true), MissumAiAssistantService.RecommendIntegration("Weiter.", implemented, catalog, null));
        Assert.Equal(("com.missum.unreal/edit", false), MissumAiAssistantService.RecommendIntegration("Jetzt nach Unreal.", implemented, catalog, null));
        // Planning without a named program: the plan itself may still recommend one.
        Assert.Equal(("com.missum.unreal/edit", false), MissumAiAssistantService.RecommendIntegration(approval, [User("Plane eine Szene.")], catalog, null));
    }

    [Fact]
    public void NamedProgramIntegrationWinsOverDesktopControl()
    {
        var catalog = InstalledIntegrations("unreal", "blender");
        // The exported MissumDivided prompt went to desktop control instead of the Unreal tools.
        Assert.Equal("com.missum.unreal/edit", MissumAiAssistantService.MatchIntegrationAction(
            "Erstelle ein neues Unreal Engine Projekt namens \"Missum Divided\".", catalog));
        Assert.Equal("com.missum.unreal/edit", MissumAiAssistantService.MatchIntegrationAction("Öffne MissumDivided.uproject in UE5.8", catalog));
        Assert.Equal("com.missum.blender/edit", MissumAiAssistantService.MatchIntegrationAction("Modelliere in Blender eine Kiste", catalog));
        // Nennt der Auftrag beide Programme, beginnt die Arbeit im zuerst genannten.
        Assert.Equal("com.missum.blender/edit", MissumAiAssistantService.MatchIntegrationAction(
            "Modelliere in Blender eine Kiste und importiere sie danach in Unreal", catalog));
        Assert.Equal("com.missum.unreal/edit", MissumAiAssistantService.MatchIntegrationAction(
            "Setze in Unreal die Kiste aus Blender in die Karte", catalog));
        Assert.Null(MissumAiAssistantService.MatchIntegrationAction("Klicke im Explorer auf Dokumente", catalog));
        Assert.Null(MissumAiAssistantService.MatchIntegrationAction("Ein unrealistischer Plan", catalog));
        // Without the installed integration the classifier decides as before.
        Assert.Null(MissumAiAssistantService.MatchIntegrationAction("Öffne Unreal", InstalledIntegrations()));
    }

    [Fact]
    public void UnrealSignalsWithoutTheWordUnrealOnlyRecommendTheIntegration()
    {
        var catalog = InstalledIntegrations("unreal", "blender");
        // Epic's unreal-mcp skill treats asset prefixes, the PlayerStart and the Content Browser as Unreal context.
        foreach (var prompt in new[] { "Setze bIsLocked auf BP_DoorActor", "Mach WBP_MainMenu übersichtlicher",
                     "Stelle drei Gegner um den PlayerStart", "Räume den Content Browser auf", "NS_Fire soll weniger Funken sprühen" })
            Assert.Equal("com.missum.unreal/edit", MissumAiAssistantService.MatchIntegrationAction(prompt, catalog));
        // All-caps macros and lower-case words stay ordinary code.
        foreach (var prompt in new[] { "Nutze M_PI statt 3.14", "NS_ENUM in Swift erklären", "Benenne bp_helper um" })
            Assert.Null(MissumAiAssistantService.MatchIntegrationAction(prompt, catalog));

        // A project folder that is an Unreal project recommends the tools for every Codex prompt.
        var workspace = Directory.CreateTempSubdirectory("missum-unreal-route").FullName;
        try
        {
            Assert.Null(MissumAiAssistantService.MatchIntegrationAction("Refaktoriere die Klasse Inventory", catalog, workspace));
            File.WriteAllText(Path.Combine(workspace, "Game.uproject"), "{}");
            Assert.Equal("com.missum.unreal/edit",
                MissumAiAssistantService.MatchIntegrationAction("Refaktoriere die Klasse Inventory", catalog, workspace));
            Assert.Null(MissumAiAssistantService.MatchIntegrationAction("Refaktoriere die Klasse Inventory", InstalledIntegrations("blender"), workspace));
        }
        finally { Directory.Delete(workspace, recursive: true); }
    }

    [Fact]
    public void ObservationOutlivesASlowLocalModel()
    {
        // GLM needed about 2.5 min between computer.observe and computer.act; 60 s failed every action.
        Assert.True(ComputerDesktopBroker.ObservationLifetime >= TimeSpan.FromMinutes(10));
    }
}
