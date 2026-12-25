using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

public sealed class SessionPromptTests
{
    private static readonly JsonElement Schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { }, additionalProperties = false });

    private static RunRequest Request(RunMode mode, string? profile) => new(MissumAiProtocol.Version, mode,
        [new("user", [new("text", "Prüfe das Projekt.")])], SessionId: "chat", ClientCapabilities: ["coding", "documents", "subagents"],
        AllowedServerTools: ["web.search", "web.fetch"], WorkspacePath: "C:/work", ContextProfileVersion: profile);

    private static string Sign(RunRequest request) => SessionPrompt.Signature(request, request.Mode == RunMode.Coding ? "coding" : "general",
        new AgentToolCatalog().GetAvailableTools(request), RunProcessor.ResolveNewContextProfile(request));

    [Theory]
    [InlineData(RunMode.Coding, null)]
    [InlineData(RunMode.Coding, ToolContextProfiles.Current)]
    [InlineData(RunMode.General, null)]
    [InlineData(RunMode.General, ToolContextProfiles.Current)]
    public void OnlyRulesAndToolsDecideWhetherAChatIsUpToDate(RunMode mode, string? profile)
    {
        var request = Request(mode, profile);
        var signature = Sign(request);

        // What belongs to one message, one day or the user keeps the prompt and with it the KV cache.
        Assert.Equal(signature, Sign(request with { Messages = [new("user", [new("text", "Eine andere Frage.")])] }));
        Assert.Equal(signature, Sign(request with { UserProfile = new("Tabellen als CSV.", "fingerprint", 1) }));
        Assert.Equal(signature, Sign(request with { SessionContext = new("history", 12, 1, 1000, PreparedByAi: true) }));
        Assert.Equal(signature, Sign(request with { ReasoningEffort = "high", DeepResearch = mode == RunMode.Coding }));
        if (mode == RunMode.Coding) Assert.Equal(signature, Sign(request with { ConversationProfile = ConversationProfile.PlanMode }));
        var rules = RunProcessor.CreateInitialMessages(request, mode == RunMode.Coding ? "coding" : "general",
            new AgentToolCatalog().GetAvailableTools(request).Select(static tool => tool.Name).ToArray(), profile, today: DateOnly.MinValue);
        Assert.DoesNotContain(rules, static message => System.Text.RegularExpressions.Regex.IsMatch(message.Content!, @"\b20\d\d-\d\d-\d\d\b"));

        // What the chat works with.
        var extension = new ToolDescriptor("com.example.lookup", "Liest einen Datensatz.", ToolRiskClass.ReadOnly, Schema, 30, 16_384);
        var extended = Sign(request with { ClientTools = [extension] });
        Assert.NotEqual(signature, extended);
        Assert.NotEqual(extended, Sign(request with { ClientTools = [extension with { Description = "Liest und erklärt einen Datensatz." }] }));
        Assert.NotEqual(signature, Sign(request with { ClientCapabilities = ["coding", "documents"] }));
        Assert.NotEqual(signature, Sign(request with { ContextProfileVersion = profile is null ? ToolContextProfiles.Current : null }));
    }

    [Fact]
    public void AnOlderChatGetsThePresentRulesInFrontOfItsHistoryAndACurrentOneStaysUntouched()
    {
        LmToolDefinition[] tools = [new("coding.read", "Ältere Fassung", Schema)];
        var saved = new AgentRunCheckpoint([new("system", "OLD_RULES"), new("system", "OLD_PROFILE"), new("user", "Frage"),
                new("system", "LATER_INSTRUCTION"), new("assistant", "Antwort")], 3, 2, 100, 10, SelectedModelId: "model",
            UseStableSubagentToolCatalog: true, ContextTools: tools, LastModelTools: tools, ToolCatalogSignature: "tools", PromptSignature: "old");
        LmChatMessage[] start = [new("system", "NEW_RULES"), new("system", "NEW_PROFILE"), new("user", "Neue Frage")];

        Assert.Same(saved, SessionPrompt.Continue(saved, "old", start, contextProfileVersion: null));
        var renewed = SessionPrompt.Continue(saved, "new", start, ToolContextProfiles.Current);

        Assert.Equal(["NEW_RULES", "NEW_PROFILE", "Frage", "LATER_INSTRUCTION", "Antwort"], renewed.Messages.Select(static message => message.Content));
        Assert.Equal(JsonSerializer.Serialize(saved with { Messages = renewed.Messages, ContextTools = null, LastModelTools = null,
            ToolCatalogSignature = null, ContextProfileVersion = ToolContextProfiles.Current, PromptSignature = "new" }), JsonSerializer.Serialize(renewed));
        Assert.Same(renewed, SessionPrompt.Continue(renewed, "new", start, ToolContextProfiles.Current));
        // Plan instructions of earlier runs go along with the old rules, since every run adds the present ones itself.
        var steered = saved with { Messages = [.. saved.Messages, new("system", "MISSUM_CODING_PLAN_MILESTONES_V1\nÄltere Regel"),
            new("user", "Missum-Laufanweisung:\nMISSUM_SCIENCE_INITIAL_PLAN_V1\nÄltere Regel"), new("user", "MISSUM_SCIENCE_FOCUS_V1\nvom Nutzer zitiert")] };
        Assert.Same(steered, SessionPrompt.Continue(steered, "old", start, null));
        Assert.Equal(["NEW_RULES", "NEW_PROFILE", "Frage", "LATER_INSTRUCTION", "Antwort", "MISSUM_SCIENCE_FOCUS_V1\nvom Nutzer zitiert"],
            SessionPrompt.Continue(steered, "new", start, null).Messages.Select(static message => message.Content));
        // Chats stored before signatures existed are older ones, whatever they contain.
        Assert.NotSame(saved, SessionPrompt.Continue(saved with { PromptSignature = null }, "new", start, null));
    }
}
