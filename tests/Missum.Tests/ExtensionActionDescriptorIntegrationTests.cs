using System.Text.Json;
using Missum.App.Services;
using Missum.App.Services.Extensions;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Tests;

public sealed class ExtensionActionDescriptorIntegrationTests
{
    private const string ActionId = "com.missum.fixture/show-result";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(true, null, null, null)]
    [InlineData(false, null, null, "Der ExtensionHost ist für diese Aktion nicht verfügbar.")]
    [InlineData(true, "Das Paket ist deaktiviert.", null, "Das Paket ist deaktiviert.")]
    [InlineData(true, null, "Die Aktion ist im Katalog gesperrt.", "Die Aktion ist im Katalog gesperrt.")]
    public async Task SnapshotPreservesTheActualAvailabilityOfInstalledActions(
        bool runtimePresent, string? runtimeReason, string? catalogReason, string? expectedReason)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Extension-Aktionen", ChatMode.General);
        var workspace = Path.Combine(environment.Directory, "workspace");
        Directory.CreateDirectory(workspace);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace, activateCoding: false);
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings
        {
            ActiveSessionId = session.Id,
        });
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
        catalog.Register(new ExtensionManifest(
            ExtensionPackageFormat.CurrentSchemaVersion, "com.missum.fixture", "1.0.0", "Test-Erweiterung", "Missum Tests",
            [new(ExtensionEntrypointKind.Desktop, "fixture.dll")], [],
            [new(ActionId, "Ergebnis anzeigen", "Ergebnis der Erweiterung anzeigen", "extension", "extensions", 70, 10,
                [ExtensionChatMode.General], ExtensionActionKind.Immediate, ExtensionSelectionBehavior.None, catalogReason)], []));
        var runtime = new AvailabilityRuntime(runtimeReason);
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(),
            environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings, recent,
            extensionActions: catalog, extensionRuntime: runtimePresent ? runtime : null);

        var snapshot = JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), Json);
        var descriptor = Assert.Single(snapshot.GetProperty("actionDescriptors").EnumerateArray(),
            item => item.GetProperty("actionId").GetString() == ActionId);

        Assert.Equal("immediate", descriptor.GetProperty("actionKind").GetString());
        Assert.Equal(expectedReason, descriptor.GetProperty("disabledReason").GetString());
        if (runtimePresent && catalogReason is null)
        {
            Assert.Equal(ActionId, runtime.CheckedActionId);
            Assert.Equal(workspace, runtime.CheckedWorkspace);
        }
        else Assert.Null(runtime.CheckedActionId);
    }

    [Fact]
    public async Task AProgramIntegrationSwitchedOnStaysTheSessionsToolAcrossRestartsUntilItIsSwitchedOff()
    {
        const string tool = "com.missum.fixture/program";
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Programm", ChatMode.Coding);
        var other = await chats.CreateSessionAsync("Andere", ChatMode.Coding);
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace, activateCoding: false);
        await chats.SetCodingWorkspacePathAsync(other.Id, workspace, activateCoding: false);
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { ActiveSessionId = session.Id });
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        var runtime = new AvailabilityRuntime(null);
        AssistantCoordinator Start()
        {
            var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
            catalog.Register(new ExtensionManifest(
                ExtensionPackageFormat.CurrentSchemaVersion, "com.missum.fixture", "1.0.0", "Test-Erweiterung", "Missum Tests",
                [new(ExtensionEntrypointKind.Desktop, "fixture.dll")], [],
                [new(tool, "Testprogramm", "Programm steuern", "extension", "extensions", 70, 10,
                    [ExtensionChatMode.Coding], ExtensionActionKind.SelectableTool, ExtensionSelectionBehavior.Toggle, null)], []));
            return new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(),
                environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
                environment.Get<IConversationSnapshotRepository>(), null, settings, recent, extensionActions: catalog, extensionRuntime: runtime);
        }
        static Task Ignore(string type, object payload, string? requestId) => Task.CompletedTask;
        Task SwitchAsync(AssistantCoordinator coordinator, bool enabled) => coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion, "action.invoke",
            Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(new { sessionId = session.Id, actionId = tool, enabled })), Ignore, CancellationToken.None);
        async Task<string?> ChipAsync(AssistantCoordinator coordinator) =>
            JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), Json).GetProperty("selectedExtensionActionId").GetString();
        async Task<string?> ToolOfPromptAsync(AssistantCoordinator coordinator, Guid id) =>
            (await coordinator.ResolvePromptMatchAsync((await chats.GetSessionAsync(id))!, "Baue eine Szene.", (string?)null, CancellationToken.None))?.Trigger.ExtensionActionId;

        var first = Start();
        Assert.Null(await ChipAsync(first));
        Assert.NotEqual(tool, await ToolOfPromptAsync(first, session.Id));
        await SwitchAsync(first, true);
        Assert.Equal(tool, (await chats.GetSessionAsync(session.Id))!.PersistentExtensionActionId);

        // After a restart the snapshot names the tool (the page draws its chip from it), and a prompt that names no
        // tool still runs with it. Another session of the same project has no part in it.
        var restarted = Start();
        Assert.Equal(tool, await ChipAsync(restarted));
        Assert.Equal(tool, await ToolOfPromptAsync(restarted, session.Id));
        Assert.NotEqual(tool, await ToolOfPromptAsync(restarted, other.Id));

        // While its program is not available the tool stays stored but is left out of such a prompt without an error.
        runtime.DisabledReason = "Das Programm ist nicht installiert.";
        Assert.NotEqual(tool, await ToolOfPromptAsync(restarted, session.Id));
        Assert.Equal(tool, await ChipAsync(restarted));
        runtime.DisabledReason = null;

        // Only the user's switching off removes it, again across restarts.
        await SwitchAsync(restarted, false);
        Assert.Null((await chats.GetSessionAsync(session.Id))!.PersistentExtensionActionId);
        var afterwards = Start();
        Assert.Null(await ChipAsync(afterwards));
        Assert.NotEqual(tool, await ToolOfPromptAsync(afterwards, session.Id));
    }

    [Fact]
    public async Task SeveralToolsStaySelectedTogetherAcrossRestartsAndAllJoinTheSameRun()
    {
        const string tool = "com.missum.fixture/program";
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Mehrere Werkzeuge", ChatMode.Coding);
        var workspace = Directory.CreateDirectory(Path.Combine(environment.Directory, "workspace")).FullName;
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace, activateCoding: false);
        await environment.Get<ISettingsStore>().SaveAsync(new AppSettings { ActiveSessionId = session.Id });
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        AssistantCoordinator Start()
        {
            var catalog = ExtensionActionCatalog.CreateWithBuiltIns();
            catalog.Register(new ExtensionManifest(
                ExtensionPackageFormat.CurrentSchemaVersion, "com.missum.fixture", "1.0.0", "Test-Erweiterung", "Missum Tests",
                [new(ExtensionEntrypointKind.Desktop, "fixture.dll")], [],
                [new(tool, "Testprogramm", "Programm steuern", "extension", "extensions", 70, 10,
                    [ExtensionChatMode.Coding], ExtensionActionKind.SelectableTool, ExtensionSelectionBehavior.Toggle, null)], []));
            return new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(),
                environment.Get<IContextAssembler>(), environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
                environment.Get<IConversationSnapshotRepository>(), null, settings, recent, extensionActions: catalog,
                extensionRuntime: new AvailabilityRuntime(null));
        }
        static Task Ignore(string type, object payload, string? requestId) => Task.CompletedTask;
        Task SwitchAsync(AssistantCoordinator coordinator, string actionId, bool enabled) => coordinator.HandleAsync(new(AssistantProtocol.ProtocolVersion,
            "action.invoke", Guid.NewGuid().ToString("N"), JsonSerializer.SerializeToElement(new { sessionId = session.Id, actionId, enabled })),
            Ignore, CancellationToken.None);
        async Task<string[]> ChipsAsync(AssistantCoordinator coordinator) =>
            JsonSerializer.SerializeToElement(await coordinator.BuildSnapshotAsync(), Json).GetProperty("selectedExtensionActionIds")
                .EnumerateArray().Select(static item => item.GetString()!).ToArray();
        async Task<PromptTriggerMatch?> PromptAsync(AssistantCoordinator coordinator) =>
            await coordinator.ResolvePromptMatchAsync((await chats.GetSessionAsync(session.Id))!, "Baue eine Szene.", (string?)null, CancellationToken.None);

        var first = Start();
        await SwitchAsync(first, BuiltInActionIds.WebSearch, true);
        // A lone web search chip joins the Codex run instead of replacing it with a plain web run.
        var alone = Assert.IsType<PromptTriggerMatch>(await PromptAsync(first));
        Assert.Equal(PromptTriggerAction.Coding, alone.Trigger.Action);
        Assert.True(alone.Selects(BuiltInActionIds.WebSearch));
        Assert.Contains("web.search", MissumAiAssistantService.AdditionalToolsHint(alone, chatGpt: false), StringComparison.Ordinal);
        await SwitchAsync(first, tool, true);
        await SwitchAsync(first, BuiltInActionIds.CreateDocument, true);
        Assert.Equal([BuiltInActionIds.WebSearch, tool, BuiltInActionIds.CreateDocument], await ChipsAsync(first));

        // After a restart every chip is back, and a prompt runs with all of them: the integration makes it an agent
        // run, the built-in tools join that run.
        var restarted = Start();
        Assert.Equal([BuiltInActionIds.WebSearch, tool, BuiltInActionIds.CreateDocument], await ChipsAsync(restarted));
        var match = Assert.IsType<PromptTriggerMatch>(await PromptAsync(restarted));
        Assert.Equal(PromptTriggerAction.Coding, match.Trigger.Action);
        Assert.Equal(tool, match.Trigger.ExtensionActionId);
        Assert.Equal([BuiltInActionIds.WebSearch, BuiltInActionIds.CreateDocument], match.AdditionalActionIds);
        Assert.True(match.Selects(BuiltInActionIds.WebSearch));
        var hint = MissumAiAssistantService.AdditionalToolsHint(match, chatGpt: false);
        Assert.Contains("web.search", hint, StringComparison.Ordinal);
        Assert.Contains("Dokumente erstellen", hint, StringComparison.Ordinal);

        // No tool excludes another: desktop control and image generation join the same run.
        await SwitchAsync(restarted, BuiltInActionIds.ComputerUse, true);
        await SwitchAsync(restarted, BuiltInActionIds.GenerateImage, true);
        Assert.Equal([BuiltInActionIds.WebSearch, tool, BuiltInActionIds.CreateDocument, BuiltInActionIds.ComputerUse,
            BuiltInActionIds.GenerateImage], await ChipsAsync(restarted));
        var together = (await PromptAsync(restarted))!;
        Assert.Equal(PromptTriggerAction.Coding, together.Trigger.Action);
        Assert.True(together.Selects(BuiltInActionIds.ComputerUse) && together.Selects(BuiltInActionIds.GenerateImage));
        Assert.Contains("Computer-Use (computer.observe, computer.act)", MissumAiAssistantService.AdditionalToolsHint(together, chatGpt: false), StringComparison.Ordinal);
        foreach (var id in new[] { tool, BuiltInActionIds.CreateDocument, BuiltInActionIds.ComputerUse, BuiltInActionIds.GenerateImage })
            await SwitchAsync(restarted, id, false);
        await SwitchAsync(restarted, BuiltInActionIds.PlanMode, true);
        Assert.Equal([BuiltInActionIds.WebSearch, BuiltInActionIds.PlanMode], await ChipsAsync(restarted));
        Assert.Equal(BuiltInActionIds.PlanMode, (await PromptAsync(restarted))!.Trigger.ExtensionActionId);
        await SwitchAsync(restarted, BuiltInActionIds.PlanMode, false);
        Assert.Equal([BuiltInActionIds.WebSearch], await ChipsAsync(Start()));
    }

    /// <summary>„Medien analysieren“ joins the run it is chosen for: it neither replaces the run nor asks for an attachment.</summary>
    [Theory]
    [InlineData(ChatMode.General, PromptTriggerAction.MediaAnalysis)]
    [InlineData(ChatMode.Coding, PromptTriggerAction.Coding)]
    [InlineData(ChatMode.ClaudeScience, PromptTriggerAction.Coding)]
    public async Task MediaAnalysisJoinsTheRunOfItsMode(ChatMode mode, PromptTriggerAction expected)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Medien", mode);
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance),
            extensionActions: ExtensionActionCatalog.CreateWithBuiltIns());

        foreach (var chosen in new[] { BuiltInActionIds.MediaAnalysis, "builtin.media/video-analysis" })
        {
            var match = (await coordinator.ResolvePromptMatchAsync(session, "Was sagt die Person?", ToolSelectionIds.Current(chosen), CancellationToken.None))!;
            Assert.Equal(expected, match.Trigger.Action);
            Assert.True(match.Selects(BuiltInActionIds.MediaAnalysis));
            Assert.Contains("media.analyze", MissumAiAssistantService.GetAllowedServerTools(match.Trigger.Action, chatMode: mode));
        }
        var research = (await coordinator.ResolvePromptMatchAsync(session, "Belege das mit Quellen.",
            [BuiltInActionIds.MediaAnalysis, BuiltInActionIds.DeepResearch], CancellationToken.None))!;
        Assert.True(research.DeepResearch);
        Assert.Contains("media.analyze", MissumAiAssistantService.AdditionalToolsHint(research, chatGpt: mode == ChatMode.General), StringComparison.Ordinal);
    }

    /// <summary>
    /// "Bild erstellen" or "Video erstellen" chosen alone goes to the normal model, which orders with the settings of the prompt.
    /// </summary>
    [Theory]
    [InlineData(ChatMode.Coding, BuiltInActionIds.GenerateImage)]
    [InlineData(ChatMode.ClaudeScience, BuiltInActionIds.GenerateImage)]
    [InlineData(ChatMode.Coding, BuiltInActionIds.GenerateVideo)]
    [InlineData(ChatMode.ClaudeScience, BuiltInActionIds.GenerateVideo)]
    public async Task GenerationAloneIsAnOrdinaryRunOfTheModel(ChatMode mode, string action)
    {
        var image = action == BuiltInActionIds.GenerateImage;
        await using var environment = await TestEnvironment.CreateAsync();
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Bild", mode);
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        var coordinator = new AssistantCoordinator(chats, environment.Get<IDocumentIngestor>(), environment.Get<IContextAssembler>(),
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IConversationSnapshotRepository>(), null, settings,
            new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance),
            extensionActions: ExtensionActionCatalog.CreateWithBuiltIns());

        var match = (await coordinator.ResolvePromptMatchAsync((await chats.GetSessionAsync(session.Id))!,
            "Ein Hafen am Morgen, 16:9, Upscale 2x, Sepia", action, CancellationToken.None))!;
        Assert.Equal(PromptTriggerAction.Coding, match.Trigger.Action);
        Assert.Equal("Ein Hafen am Morgen, 16:9, Upscale 2x, Sepia", match.RemainingPrompt);
        Assert.True(match.Selects(action));
        Assert.Contains(image ? "image.generate" : "video.generate", MissumAiAssistantService.GetAllowedServerTools(match.Trigger.Action, chatMode: mode));
        var hint = MissumAiAssistantService.AdditionalToolsHint(match, chatGpt: false)!;
        foreach (var word in image ? new[] { "image.generate", "image.edit", "referenceUploadIds", "format, resolution, upscale und filter" }
                     : ["video.generate", "startImage", "join", "seconds, format, resolution und sound"])
            Assert.Contains(word, hint, StringComparison.Ordinal);

        // A stopped order continues the same way, also one that an earlier version had drawn directly.
        var now = DateTimeOffset.UtcNow;
        foreach (var (trigger, extension) in new[] { (PromptTriggerAction.Coding, PromptActionExtensionIds.CodingRun),
                     (image ? PromptTriggerAction.ImageGeneration : PromptTriggerAction.Extension, action) })
        {
            var run = new MissumAiRunRecord(Guid.NewGuid(), session.Id, Guid.NewGuid(), trigger, "key", null, 0, "interrupted", null, null, now, now,
                ExtensionActionId: extension, AdditionalActionIds: trigger == PromptTriggerAction.Coding ? action : null);
            var continued = MissumAiAssistantService.ContinuationTrigger(session, null!, run)!;
            Assert.Equal(PromptTriggerAction.Coding, continued.Trigger.Action);
            Assert.True(continued.Selects(action));
            Assert.NotNull(MissumAiAssistantService.AdditionalToolsHint(continued, chatGpt: false));
        }
    }

    [Fact]
    public void ToolSelectionKeepsOrderDropsDuplicatesAndNeverExcludesATool()
    {
        Assert.Equal("a.b.c/x;a.b.c/y", ToolSelectionIds.Format(["a.b.c/x", "a.b.c/y", "a.b.c/x"]));
        Assert.Null(ToolSelectionIds.Format([]));
        Assert.Equal(["a.b.c/x", "a.b.c/y"], ToolSelectionIds.Parse("a.b.c/x; a.b.c/y;;a.b.c/x"));
        // The three former analysis entries are one tool now, also in a selection stored earlier.
        Assert.Equal([BuiltInActionIds.MediaAnalysis, BuiltInActionIds.WebSearch],
            ToolSelectionIds.Parse("builtin.media/image-analysis;builtin.web/web-search;builtin.media/audio-analysis"));
        Assert.Equal(BuiltInActionIds.MediaAnalysis, ToolSelectionIds.Format(["builtin.media/video-analysis", BuiltInActionIds.MediaAnalysis]));
        Assert.Equal([BuiltInActionIds.WebSearch, BuiltInActionIds.ComputerUse], ToolSelectionIds.Toggle([BuiltInActionIds.WebSearch], BuiltInActionIds.ComputerUse, true));
        Assert.Equal([BuiltInActionIds.ComputerUse, BuiltInActionIds.GenerateImage], ToolSelectionIds.Toggle([BuiltInActionIds.ComputerUse], BuiltInActionIds.GenerateImage, true));
        Assert.Equal([BuiltInActionIds.GenerateImage], ToolSelectionIds.Toggle([BuiltInActionIds.ComputerUse, BuiltInActionIds.GenerateImage], BuiltInActionIds.ComputerUse, false));
        Assert.Throws<ArgumentException>(() => ToolSelectionIds.Format(["kein gültiger Name"]));
    }

    private sealed class AvailabilityRuntime(string? disabledReason) : IExtensionRuntimeService
    {
        public string? DisabledReason { get; set; } = disabledReason;
        public string? CheckedActionId { get; private set; }
        public string? CheckedWorkspace { get; private set; }

        public string? GetDisabledReason(string actionId, string? workspaceRoot)
        {
            CheckedActionId = actionId;
            CheckedWorkspace = workspaceRoot;
            return DisabledReason;
        }

        public Task<JsonElement> InvokeAsync(string actionId, JsonElement arguments, string? workspaceRoot,
            string? modelToolName = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Building a menu snapshot must never invoke an extension.");
    }
}
