using Missum.Ai.Contracts;
using Missum.App.Services;
using Missum.App.ViewModels;
using Missum.Core.Contracts;
using Missum.Core.Extensions;
using Missum.Core.Models;
using Missum.Core.Research;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Missum.Tests;

public sealed class LongRunningScienceClientTests
{
    private const string Model = "fixture/long-running-science";
    private const int ContextTokens = 1_048_576;
    private static readonly JsonSerializerOptions Json = MissumAiProtocol.CreateJsonOptions();

    [Theory]
    [InlineData(ChatMode.General, false)]
    [InlineData(ChatMode.General, true)]
    [InlineData(ChatMode.Coding, false)]
    [InlineData(ChatMode.Coding, true)]
    [InlineData(ChatMode.ClaudeScience, false)]
    [InlineData(ChatMode.ClaudeScience, true)]
    [InlineData(ChatMode.ClaudeScience, false, true)]
    [InlineData(ChatMode.ClaudeScience, true, true)]
    public async Task NewAndContinuedRequestsHaveNoOverallDeadlineInEveryMode(ChatMode mode, bool continuing, bool planMode = false)
    {
        await using var environment = await TestEnvironment.CreateAsync();
        using var settings = new SettingsCoordinator(environment.Get<ISettingsStore>());
        await settings.InitializeAsync();
        await settings.UpdateAsync(current => current with
        {
            MissumAiServerUrl = "http://127.0.0.1:65000",
            SelectedModel = Model,
        });
        var chats = environment.Get<IChatRepository>();
        var session = await chats.CreateSessionAsync("Lang laufende Aufgabe", mode);
        var workspace = Path.Combine(environment.Directory, "workspace");
        Directory.CreateDirectory(workspace);
        await chats.SetCodingWorkspacePathAsync(session.Id, workspace);
        const string original = "Leite eine dimensionskonsistente Niedrigenergiegrenze der Gravitation her und prüfe alle Annahmen.";
        var prompt = continuing ? "Weitermachen" : original;
        if (continuing)
        {
            await chats.AddMessageAsync(session.Id, ChatRole.User, original, MessageStatus.Completed);
            await chats.AddMessageAsync(session.Id, ChatRole.Assistant,
                "Die klassische Grenze ist erarbeitet; offen bleibt die Ein-Schleifen-Korrektur.", MessageStatus.Cancelled);
        }
        var history = await chats.ListMessagesAsync(session.Id);
        var assistant = await chats.AddMessageAsync(session.Id, ChatRole.Assistant, "", MessageStatus.Streaming);
        var documents = environment.Get<IDocumentIngestor>();
        using var connection = new MissumAiConnectionService(settings, NullLogger<MissumAiConnectionService>.Instance,
            static () => new CatalogHandler());
        var broker = new LocalToolBroker(connection, documents, null!, chats);
        var recent = new RecentActivityService(settings, new ShellViewModel(), NullLogger<RecentActivityService>.Instance);
        using var publications = new ScientificPublicationService(environment.Get<IScientificResearchRepository>(), environment.Directory);
        using var service = new MissumAiAssistantService(connection, chats,
            environment.Get<IAssistantAttachmentRepository>(), environment.Get<IChatArtifactRepository>(),
            environment.Get<IMissumAiRunRepository>(), environment.Get<IClientToolExecutionRepository>(),
            environment.Get<IBinaryObjectStore>(), documents, new DocumentContextPreparationService(documents),
            new SessionContextPreparationService(chats), broker, null!, settings, recent,
            NullLogger<MissumAiAssistantService>.Instance, scientificResearch: environment.Get<IScientificResearchRepository>(),
            sciencePublications: publications);
        using var client = await connection.CreateClientAsync();
        PromptTriggerMatch? trigger = planMode ? AssistantCoordinator.CreateExtensionMatch(BuiltInActionIds.PlanMode, prompt) : mode switch
        {
            ChatMode.Coding => AssistantCoordinator.CreateToolMatch("coding", prompt),
            // An ordinary Science request: Deep Research runs only when it is chosen explicitly.
            ChatMode.ClaudeScience => AssistantCoordinator.CreateToolMatch("webSearch", prompt),
            _ => null,
        };
        // Exercise the actual request path without inference or starting a sandbox.
        var builder = typeof(MissumAiAssistantService).GetMethod("BuildRunRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var uploadedType = builder.GetParameters()[6].ParameterType.GenericTypeArguments.Single();
        var request = await (Task<RunRequest>)builder.Invoke(service,
        [
            client, session.Id, prompt, trigger, Array.Empty<AssistantAttachment>(), history,
            Array.CreateInstance(uploadedType, 0), assistant,
            (Func<MissumAiAssistantUpdate, Task>)(static _ => Task.CompletedTask), CancellationToken.None,
            null, // memoryNote: reflection does not fill optional parameters
            false, // computerTools
        ])!;

        Assert.NotNull(request.Limits);
        Assert.Equal(0, request.Limits.TimeoutSeconds);
        Assert.Null(request.Limits.MaximumOutputTokens);
        Assert.Equal(ContextTokens, request.Limits.MaximumContextTokens);
        Assert.Equal(session.Id.ToString("D"), request.SessionId);
        // ChatGPT keeps the project as grouping only; its runs never receive the workspace.
        Assert.Equal(mode == ChatMode.General ? null : workspace,
            mode is ChatMode.Coding or ChatMode.ClaudeScience ? request.CodingOptions?.WorkspacePath : request.WorkspacePath);
        if (planMode)
        {
            Assert.Equal(RunMode.Coding, request.Mode);
            Assert.Equal(ConversationProfile.PlanMode, request.ConversationProfile);
            // Planning a Science session uses the profile of its implementation (same tools and policy).
            Assert.Equal(mode == ChatMode.ClaudeScience ? "claude-science-v1" : null, request.WorkflowProfile);
            Assert.Null(request.ResearchOptions);
            // Plan and implementation share one continuous context whenever there is history.
            Assert.Equal(continuing, request.CodingOptions!.ContinueSessionContext);
            Assert.Equal(MissumAiAssistantService.GetAllowedServerTools(PromptTriggerAction.PlanMode), request.AllowedServerTools);
            var planPrompt = Assert.Single(request.Messages[^1].Content).Text;
            Assert.Contains("assistant-plan", planPrompt, StringComparison.Ordinal);
            Assert.Contains("Publikation.md", planPrompt, StringComparison.Ordinal);
            Assert.Contains("PDF-Bau und die Behebung seiner Fehler gehören zur Umsetzung nach der Freigabe", planPrompt, StringComparison.Ordinal);
            // The tool list stays identical between plan and implementation (prompt cache), so the plan
            // prompt names the writing tools once - only to forbid them. No other part may ask for a
            // command, e.g. running the PDF build while planning.
            const string visibleButRejected = "Schreibende Werkzeuge, coding.command und coding.updatePlan sind sichtbar";
            Assert.Contains(visibleButRejected, planPrompt, StringComparison.Ordinal);
            Assert.Contains("im Planmodus führt Missum sie nicht aus und speichert keinen Arbeitsplan. Rufe sie nicht auf", planPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("coding.command", planPrompt!.Replace(visibleButRejected, "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Empty(Directory.EnumerateFileSystemEntries(workspace));
        }
        else if (mode == ChatMode.ClaudeScience)
        {
            Assert.Equal(RunMode.Coding, request.Mode);
            Assert.False(request.DeepResearch);
            Assert.Null(request.ResearchOptions);
            Assert.Equal("claude-science-v1", request.WorkflowProfile);
            Assert.Equal(Model, request.PreferredCodingModelId);
            Assert.DoesNotContain(request.ClientCapabilities!, capability => capability.StartsWith("research.", StringComparison.Ordinal));
            Assert.DoesNotContain(request.Messages, message => message.Content.Any(part => part.Text?.Contains("research.update", StringComparison.Ordinal) == true));
            Assert.Contains(request.Messages, message => message.Content.Any(part =>
                part.Text?.Contains("Mathematikvorlesung", StringComparison.Ordinal) == true
                && part.Text.Contains("statt Lean-Syntax", StringComparison.Ordinal)
                && part.Text.Contains("geprüften Aussage und ihren Voraussetzungen", StringComparison.Ordinal)));
            Assert.Contains(request.Messages, message => message.Content.Any(part =>
                part.Text?.Contains("## Literatur und Daten", StringComparison.Ordinal) == true
                && part.Text.Contains("### Forschungsdaten", StringComparison.Ordinal)
                && part.Text.Contains("1, 1.1, 1.2, 2", StringComparison.Ordinal)
                && part.Text.Contains("aktive Science-Skill", StringComparison.Ordinal)));
        }
        else Assert.Null(request.WorkflowProfile);
        if (continuing)
            Assert.Contains(request.Messages, message => message.Content.Any(part => part.Text?.Contains(original, StringComparison.Ordinal) == true));

        // Zero must survive protocol serialization; omitting it would reinstate a server default.
        using var wire = JsonDocument.Parse(JsonSerializer.Serialize(request, Json));
        Assert.Equal(0, wire.RootElement.GetProperty("limits").GetProperty("timeoutSeconds").GetInt32());
        var roundTrip = JsonSerializer.Deserialize<RunRequest>(wire.RootElement.GetRawText(), Json)!;
        Assert.Equal(0, roundTrip.Limits!.TimeoutSeconds);
    }

    [Theory]
    [InlineData(32_768)]
    [InlineData(1_048_576)]
    public void ToolSelectionsCannotReintroduceAnOverallDeadline(int contextTokens)
    {
        foreach (var action in Enum.GetValues<PromptTriggerAction>())
        {
            var limits = MissumAiAssistantService.CreateGeneralChatRunLimits(contextTokens, action,
                ["coding", "research.sandbox", "workspace", "visual-tools"]);
            Assert.Equal(0, limits.TimeoutSeconds);
            Assert.Equal(contextTokens, limits.MaximumContextTokens);
            Assert.Null(limits.MaximumOutputTokens);
        }
        Assert.Equal(0, MissumAiAssistantService.CreateChatRunLimits(contextTokens).TimeoutSeconds);
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            ModelRuntimeStatus[] models =
            [
                new(Model, "general", true, true, "loaded", ContextTokens),
                new(Model, "coding", true, true, "loaded", ContextTokens),
            ];
            object value = request.RequestUri!.AbsolutePath switch
            {
                "/v1/models/status" => new ModelStatusSnapshot(true, "fixture", models, now),
                "/v1/models/coding" => new CodingModelCatalogResponse(models.Where(static model => model.Role == "coding").ToArray(),
                    "fixture", true, null, now),
                "/v1/capabilities" => new CapabilitySnapshot(MissumAiProtocol.Version, "fixture", [],
                    ["coding.updatePlan"], [ClientToolNames.CodingReadOutput, ClientToolNames.CodingSearchRunEvidence],
                    new Dictionary<string, long>(), [], true, MissumAiProtocol.UploadChunkSize, SupportsCodingSessionContext: true),
                _ => throw new InvalidOperationException("No inference is allowed in this fixture: " + request.RequestUri),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(value, Json), Encoding.UTF8, "application/json"),
            });
        }
    }
}
