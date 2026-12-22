using System.Net;
using System.Text;
using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Missum.Ai.Server.Tests;

/// <summary>A model that computes NaN on a picture must not hold the run until every picture expires (30 minutes each).</summary>
public sealed class ComputerImageFailureTests
{
    private const string Model = "coding/qwen3.8-27b~broken-pictures";
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    [Fact]
    public void OnlyThePicturesOfThisRunBecomeText()
    {
        LmChatMessage[] messages = [new("user", "Auftrag"),
            new("user", "fremd", ComputerObservationId: "a", ComputerObservationRunId: "run-0"),
            new("user", "eigen", ComputerObservationId: "b", ComputerObservationRunId: "run-1")];
        Assert.True(ComputerPromptProjection.TryDropImages(messages, "run-1", out var result));
        Assert.Equal(messages[..2], result.Take(2));
        Assert.Equal(ComputerPromptProjection.UnprocessableImage, result[2].Content);
        Assert.Null(result[2].ComputerObservationId);
        Assert.False(ComputerPromptProjection.TryDropImages(result, "run-1", out _));
    }

    [Fact]
    public async Task ARunGoesOnWithTextAndGetsNoFurtherPicture()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://localhost:8081");
        var handler = new Handler();
        using var http = new HttpClient(handler);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance));
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var processor = provider.GetRequiredService<RunProcessor>();
        var pictures = provider.GetRequiredService<ComputerObservationStore>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        LmToolCall first = new("observe-1", "computer.observe", J("{}")), second = new("observe-2", "computer.observe", J("{}"));
        var schema = J("""{"type":"object","properties":{},"required":[],"additionalProperties":false}""");
        var parent = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", Text: "Prüfe die Seite.")])],
            ClientCapabilities: ["coding", "computer.use", "subagents"], AllowedServerTools: [], SessionId: Guid.NewGuid().ToString(),
            PreferredGeneralModelId: Model, PreferredCodingModelId: Model,
            ClientTools: [new("computer.observe", "Observe", ToolRiskClass.ReadOnly, schema, 300, 10000),
                new("computer.act", "Act", ToolRiskClass.LocalMutation, schema, 300, 10000)],
            CodingOptions: new(WorkspacePath: context.Root, ContinueSessionContext: true),
            Limits: new(TimeoutSeconds: 0), ContextProfileVersion: "compact-v1", ReasoningEffort: "high");
        var parentRun = (await repository.CreateAsync(parent, null)).Snapshot.RunId;
        var request = InlineAgentCatalog.CreateChildRequest(parent, InlineAgentCatalog.ComputerUse, "Prüfe die Seite.", parentRun,
            "computer-use-1", Guid.NewGuid().ToString(), Model, "operation-1");
        var run = (await repository.CreateAsync(request, null)).Snapshot.RunId;
        var messages = RunProcessor.CreateInitialMessages(request, "coding", [], "compact-v1").ToList();
        messages.Add(new("assistant", ToolCalls: [first, second]));
        await repository.SaveCheckpointAsync(run, new(messages, 1, 0, 0, 0, ActiveToolCalls: [first, second],
            PendingProposalId: "proposal-1", PendingToolCallId: first.Id, ActiveCallRound: 1, SelectedModelId: Model,
            SelectedReasoningEffort: "high", ContextProfileVersion: "compact-v1", SciencePlanInitialized: true));
        await repository.SaveToolProposalAsync(new("proposal-1", run, first.Name, first.Arguments, ToolRiskClass.ReadOnly, "Beobachten", DateTimeOffset.MaxValue));
        await repository.EnsureClientToolProposedEventAsync(run, "proposal-1");
        await AnswerAsync("proposal-1");
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => processor.ProcessAsync(run, timeout.Token));
        await AnswerAsync((await repository.GetCheckpointAsync(run))!.PendingProposalId!);
        await processor.ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(run))!.State);
        // One quick repetition of the picture, then the same step as text.
        Assert.Equal("Bild, Bild, Text", string.Join(", ", handler.Pictures.Select(static picture => picture ? "Bild" : "Text")));
        Assert.Contains(ComputerPromptProjection.UnprocessableImage, handler.LastPrompt);

        async Task AnswerAsync(string proposal)
        {
            var id = pictures.Put(run, proposal, Png);
            await repository.SaveClientToolResultAsync(run, new(proposal, "completed",
                JsonSerializer.SerializeToElement(new { success = true, observationTransferId = id })));
        }
    }

    private sealed class Handler : HttpMessageHandler
    {
        private static readonly string[] Tags = ["missum-context-train:32768", "missum-vision:projector",
            "missum-reasoning-mode:llama-native", "missum-reasoning-levels:none|low|high", "missum-reasoning-default:high"];
        private static readonly string[] ChildTags = [.. Tags, "missum-agent-instance:subagent", "missum-base-model:" + Model];
        internal List<bool> Pictures { get; } = [];
        internal string LastPrompt { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/models") return Response(new { data = new[] { new { id = Model, status = new { value = "loaded" }, tags = Tags },
                new { id = Model + "@subagent", status = new { value = "loaded" }, tags = ChildTags } } });
            if (path == "/props") return Response(new { default_generation_settings = new { n_ctx = 32768 } });
            if (path == "/models/load") return Response(new { success = true });
            if (path is "/agents/status" or "/agents/prepare") return Response(new { allowed = true, modelId = Model, instanceId = Model + "@subagent",
                gpuIndex = 1, contextLength = 32768, cacheStatus = "seeded", executionMode = "parallel", requiredBytes = 1_000L, freeBytes = 2_000L });
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return Response(new { status = "resident" });
            if (path == "/v1/chat/completions/input_tokens") return Response(new { input_tokens = 128 });
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected native endpoint: " + path);
            LastPrompt = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetProperty("messages")
                .EnumerateArray().Aggregate("", static (all, message) => all + Text(message) + "\n");
            Pictures.Add(LastPrompt.Contains("data:image/png", StringComparison.Ordinal));
            if (Pictures[^1]) return new(HttpStatusCode.InternalServerError) { Content = new StringContent(
                """{"error":{"code":500,"message":"the model produced non-finite logits; the slot state was reset","type":"server_error"}}""",
                Encoding.UTF8, "application/json") };
            return Response(new { choices = new[] { new { message = new { role = "assistant", content = "Die Seite ist geprüft." }, finish_reason = "stop" } },
                usage = new { prompt_tokens = 128, completion_tokens = 8 } });
        }

        private static string Text(JsonElement message) => !message.TryGetProperty("content", out var content) ? ""
            : content.ValueKind == JsonValueKind.String ? content.GetString()! : JsonSerializer.Deserialize<JsonElement>(content.GetRawText()) is var parts
                && parts.ValueKind == JsonValueKind.Array ? string.Concat(parts.EnumerateArray().Select(static part =>
                    part.TryGetProperty("text", out var text) ? text.GetString() : part.GetProperty("image_url").GetProperty("url").GetString())) : "";

        private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
