using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Workers;

namespace Missum.Ai.Server.Tests;

/// <summary>Images as background processes of the gateway: start, status, stop, wait, order, restart and end of run.</summary>
public sealed class ImageJobTests
{
    private static JsonElement J(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    private static readonly LmToolCall Front = new("call-front", "image.generate",
        J("""{"prompt":"Ein Käfer von vorn","name":"funkenkefer-front","width":512,"height":512}"""));
    private static readonly LmToolCall Side = new("call-side", "image.generate",
        J("""{"prompt":"Ein Käfer von der Seite","name":"funkenkefer-seite","width":256,"height":256}"""));
    private static readonly LmToolCall Status = new("call-status", BackgroundProcessPolicy.StatusTool, J("{}"));
    private static readonly LmToolCall Wait = new("call-wait", BackgroundProcessPolicy.WaitTool, J("{}"));

    [Fact]
    public async Task TheAgentWorksOnWhileTheImageIsDrawnAndReceivesItAutomatically()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        harness.Transport.Responses.Enqueue(Harness.Calls(Front));
        harness.Transport.Responses.Enqueue(Harness.Calls(Status));
        harness.Transport.Responses.Enqueue(Harness.Calls(Wait));

        // The run reaches its waiting point without a single request to the image service.
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, timeout.Token));

        Assert.Equal(0, harness.Transport.Generated);
        Assert.Equal(3, harness.Transport.MainBodies.Count);
        var job = Assert.Single(await harness.Repository.GetOpenImageJobsAsync());
        var events = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Equal(job.ProcessId, Assert.Single(events, item => item.Type == RunEventTypes.ServerToolStarted
            && item.Data.GetProperty("tool").GetString() == "image.generate").Data.GetProperty("callId").GetString());
        Assert.DoesNotContain(events, item => item.Type == RunEventTypes.ClientToolProposed);
        var receipt = J(harness.Transport.ToolMessage(1, "running"));
        Assert.Equal(job.ProcessId, receipt.GetProperty("processId").GetString());
        Assert.Equal("Bild erstellen: funkenkefer-front, 512 × 512", receipt.GetProperty("command").GetString());

        Assert.True(await harness.Jobs.RunNextAsync(timeout.Token));

        Assert.Equal(RunState.Queued, (await harness.Repository.GetAsync(run))!.State);
        events = await harness.Repository.GetEventsAfterAsync(run, 0);
        var artifact = Assert.Single(events, item => item.Type == RunEventTypes.ArtifactCreated)
            .Data.Deserialize<ArtifactDescriptor>(MissumAiProtocol.CreateJsonOptions())!;
        Assert.Equal(job.ProcessId, artifact.StepId);
        Assert.StartsWith("assets/images/funkenkefer-front-", artifact.Metadata!["projectPath"], StringComparison.Ordinal);
        Assert.True(Assert.Single(events, item => item.Type == RunEventTypes.ServerToolCompleted
            && item.Data.GetProperty("callId").GetString() == job.ProcessId).Data.GetProperty("success").GetBoolean());

        harness.Transport.Responses.Enqueue(Harness.Text("Das Bild ist eingebunden."));
        await harness.Processor.ProcessAsync(run, timeout.Token);
        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Contains(artifact.Metadata["projectPath"], harness.Transport.MainBodies[^1].GetRawText(), StringComparison.Ordinal);
        Assert.False(await harness.Jobs.RunNextAsync(timeout.Token));
    }

    [Fact]
    public async Task ImagesAreDrawnInOrderAndOneCanBeStoppedWhileTheNextWaits()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        await harness.OrderAsync(run, "side", Side);
        harness.Transport.HoldDrawing = true;

        var drawing = harness.Jobs.RunNextAsync(timeout.Token);
        await Harness.UntilAsync(async () => (await harness.Repository.GetClientToolProgressAsync(run, "side"))?.Stdout.StartsWith("wartet", StringComparison.Ordinal) == true
            && (await harness.Repository.GetClientToolProgressAsync(run, "front"))?.Stdout == "Schritt 3 von 8");
        Assert.Equal("funkenkefer-front", harness.Transport.Prompt);
        Assert.Contains((await harness.Repository.GetEventsAfterAsync(run, 0)).Where(item => item.Type == RunEventTypes.ServerToolProgress),
            item => item.Data.GetProperty("callId").GetString() == "front" && item.Data.GetProperty("detail").GetString() == "Schritt 3 von 8");
        Assert.True(await harness.Repository.RequestClientToolStopAsync(run, "front", "Falsches Motiv."));
        Assert.True(await drawing);

        Assert.True(harness.Transport.Cancelled > 0);
        var stopped = (await harness.Repository.GetClientToolResultAsync("front"))!;
        Assert.Equal(("failed", "image.stopped"), (stopped.Status, stopped.ErrorCode));
        Assert.Contains("Falsches Motiv.", stopped.Message, StringComparison.Ordinal);
        // The next image follows, and the stopped one is never drawn again.
        harness.Transport.HoldDrawing = false;
        Assert.True(await harness.Jobs.RunNextAsync(timeout.Token));
        Assert.Equal("funkenkefer-seite", harness.Transport.Prompt);
        Assert.Equal("completed", (await harness.Repository.GetClientToolResultAsync("side"))!.Status);
        Assert.Equal(2, harness.Transport.Generated);
    }

    [Fact]
    public async Task AWaitingImageIsStoppedWithoutTouchingTheOneBeingDrawn()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        await harness.OrderAsync(run, "side", Side);
        harness.Transport.HoldDrawing = true;
        var drawing = harness.Jobs.RunNextAsync(timeout.Token);
        Assert.True(await harness.Repository.RequestClientToolStopAsync(run, "side", "Nicht mehr nötig."));
        await Harness.UntilAsync(async () => await harness.Repository.GetClientToolResultAsync("side") is not null);
        Assert.False(drawing.IsCompleted);
        Assert.Equal(0, harness.Transport.Cancelled);
        harness.Transport.FinishDrawing();
        Assert.True(await drawing);
        Assert.Equal("completed", (await harness.Repository.GetClientToolResultAsync("front"))!.Status);
    }

    [Fact]
    public async Task StoppingASeriesKeepsItsFinishedImages()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "series", Front with { Arguments = J("""{"prompt":"Käfer","name":"reihe","count":3}""") });
        harness.Transport.HoldDrawing = true;
        harness.Transport.KeepFinishedOnCancel = true;
        var drawing = harness.Jobs.RunNextAsync(timeout.Token);
        await Harness.UntilAsync(() => Task.FromResult(harness.Transport.Generated == 1));
        await harness.Repository.RequestClientToolStopAsync(run, "series", "Reicht.");
        Assert.True(await drawing);

        var result = (await harness.Repository.GetClientToolResultAsync("series"))!;
        Assert.Equal("completed", result.Status);
        Assert.True(result.Result.GetProperty("stopped").GetBoolean());
        Assert.Single(result.Result.GetProperty("projectFiles").EnumerateArray());
        Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), item => item.Type == RunEventTypes.ArtifactCreated);
    }

    [Fact]
    public async Task TheEndOfTheRunEndsItsImageWithoutAResult()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        harness.Transport.HoldDrawing = true;
        var drawing = harness.Jobs.RunNextAsync(timeout.Token);
        await Harness.UntilAsync(() => Task.FromResult(harness.Transport.Generated == 1));
        Assert.True(await harness.Repository.CancelAsync(run));
        Assert.True(await drawing);

        Assert.True(harness.Transport.Cancelled > 0);
        Assert.Null(await harness.Repository.GetClientToolResultAsync("front"));
        Assert.DoesNotContain(await harness.Repository.GetEventsAfterAsync(run, 0),
            item => item.Type is RunEventTypes.ArtifactCreated or RunEventTypes.ServerToolCompleted);
        Assert.False(await harness.Jobs.RunNextAsync(timeout.Token));
    }

    [Fact]
    public async Task AnImageInterruptedByAGatewayRestartIsDrawnAgain()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        harness.Transport.HoldDrawing = true;
        using (var shutdown = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
        {
            var drawing = harness.Jobs.RunNextAsync(shutdown.Token);
            await Harness.UntilAsync(() => Task.FromResult(harness.Transport.Generated == 1));
            await shutdown.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drawing);
        }
        Assert.Null(await harness.Repository.GetClientToolResultAsync("front"));
        // The same call replayed after the restart keeps its one job, and a still busy worker is freed first.
        await harness.OrderAsync(run, "front", Front);
        Assert.Single(await harness.Repository.GetOpenImageJobsAsync());
        harness.Transport.HoldDrawing = false;
        harness.Transport.BusyAnswers = 1;
        Assert.True(await harness.Jobs.RunNextAsync(timeout.Token));
        Assert.Equal("completed", (await harness.Repository.GetClientToolResultAsync("front"))!.Status);
    }

    [Fact]
    public async Task AFailedDrawingReachesTheAgentAsAReadableError()
    {
        using var harness = new Harness();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        harness.Transport.Error = "image.timeout";
        Assert.True(await harness.Jobs.RunNextAsync(timeout.Token));
        var result = (await harness.Repository.GetClientToolResultAsync("front"))!;
        Assert.Equal(("failed", "image.timeout"), (result.Status, result.ErrorCode));
        Assert.Contains("30 Minuten", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheUserStopsAnImageByItsIdAndALongWaitIsNoTimeout()
    {
        using var harness = new Harness();
        var run = await harness.SeedAsync();
        await harness.OrderAsync(run, "front", Front);
        // Waiting for earlier images is no runtime of this one.
        var progress = await harness.Repository.SaveClientToolProgressAsync(run, new("front", 1, 5 * 3_600_000, "wartet", "", false));
        Assert.False(progress.StopRequested);
        Assert.Equal(StatusCodes.Status202Accepted, await harness.StopAsync("front"));
        Assert.True(Assert.Single(await harness.Repository.GetOpenImageJobsAsync()).StopRequested);
        Assert.Equal(StatusCodes.Status404NotFound, await harness.StopAsync("unknown"));
    }

    [Fact]
    public void TheProcessToolsComeWithTheImageToolInEveryMode()
    {
        var catalog = new AgentToolCatalog();
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", Text: "Zeichne.")])],
            AllowedServerTools: ["image.generate"]);
        var names = catalog.GetAvailableTools(request).Select(static tool => tool.Name).ToArray();
        Assert.All(BackgroundProcessPolicy.ToolNames, name => Assert.Contains(name, names));
        Assert.DoesNotContain(catalog.GetAvailableTools(request with { AllowedServerTools = ["web.search"] }),
            tool => BackgroundProcessPolicy.IsProcessTool(tool.Name));
    }

    private sealed class Harness : IDisposable
    {
        private const string Model = FakeTransport.Model;
        private readonly TestServerContext _context = new();
        private readonly ServiceProvider _services;
        private readonly HttpClient _http;
        internal FakeTransport Transport { get; }
        internal RunRepository Repository { get; }
        internal RunProcessor Processor { get; }
        internal ImageJobService Jobs { get; }
        private readonly RunRequest _request;

        internal Harness()
        {
            _context.Options.ModelRuntimeUri = new("http://native.test:8081");
            var directory = Path.Combine(_context.Options.WorkerArtifactDirectory, "image-jobs");
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, "drawn.png"), [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3]);
            Transport = new();
            _http = new(Transport);
            var services = new ServiceCollection();
            services.AddLogging().AddRouting();
            services.AddMissumAiServerServices(_context.Options, includeHostedServices: false);
            services.AddSingleton(_context.Database);
            services.AddSingleton(new ModelRuntimeClient(_http, _context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance));
            services.AddSingleton(new WorkerApiClient(_http, _context.WrappedOptions));
            _services = services.BuildServiceProvider();
            Repository = _services.GetRequiredService<RunRepository>();
            Processor = _services.GetRequiredService<RunProcessor>();
            Jobs = new(Repository, _services.GetRequiredService<RunWorkChannel>(), _services.GetRequiredService<AgentToolExecutor>(),
                _services.GetRequiredService<Missum.Ai.Server.Core.Runtime.ServerRuntimeState>()) { WatchInterval = TimeSpan.FromMilliseconds(50) };
            _request = new(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", Text: "Zeichne den Käfer.")])],
                ClientCapabilities: ["coding", "coding.process"], AllowedServerTools: ["image.generate"], SessionId: "image-jobs",
                PreferredGeneralModelId: Model, PreferredCodingModelId: Model,
                CodingOptions: new(WorkspacePath: _context.Root), Limits: new(TimeoutSeconds: 0),
                ContextProfileVersion: "compact-v1", ReasoningEffort: "high");
        }

        internal async Task<string> SeedAsync()
        {
            var run = (await Repository.CreateAsync(_request, null)).Snapshot.RunId;
            var state = CodingWorkingStateReducer.ApplyPlanUpdate(CodingWorkingState.Create("Zeichne den Käfer."),
                J("""{"steps":[{"id":"s1","title":"Phase 1: Bild","status":"in_progress"}]}"""));
            await Repository.SaveCheckpointAsync(run, new(RunProcessor.CreateInitialMessages(_request, "coding", [], "compact-v1").ToList(),
                0, 0, 0, 0, WorkingState: state, SelectedModelId: Model, SelectedReasoningEffort: "high",
                ContextProfileVersion: "compact-v1", SciencePlanInitialized: true));
            return run;
        }

        internal Task OrderAsync(string run, string id, LmToolCall call) =>
            Repository.SaveImageJobAsync(run, id, call.Arguments, BackgroundProcessPolicy.Describe(call));

        internal static async Task UntilAsync(Func<Task<bool>> condition)
        {
            using var timeout = new CancellationTokenSource(HangGuard.Limit);
            while (!await condition()) await Task.Delay(20, timeout.Token);
        }

        internal async Task<int> StopAsync(string processId)
        {
            var routes = new RouteBuilder(_services);
            GatewayEndpoints.Map(routes);
            var route = Assert.Single(routes.DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>(),
                endpoint => endpoint.RoutePattern.RawText == "/v1/processes/{processId}/stop").RequestDelegate!;
            var body = JsonSerializer.SerializeToUtf8Bytes(new ProcessStopRequest("Vom Nutzer gestoppt."), MissumAiProtocol.CreateJsonOptions());
            var http = new DefaultHttpContext { RequestServices = _services };
            http.Request.Method = "POST";
            http.Request.RouteValues["processId"] = processId;
            http.Request.ContentType = "application/json";
            http.Request.ContentLength = body.Length;
            await using var request = new MemoryStream(body);
            await using var response = new MemoryStream();
            http.Request.Body = request;
            http.Response.Body = response;
            await new ProblemDetailsMiddleware(route).InvokeAsync(http, _services.GetRequiredService<Missum.Ai.Server.Core.Runtime.ServerRuntimeState>());
            return http.Response.StatusCode;
        }

        internal static object Text(string content) => new
        {
            choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 128, completion_tokens = 8 },
        };

        internal static object Calls(params LmToolCall[] calls) => new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        role = "assistant", content = (string?)null,
                        tool_calls = calls.Select(static call => new
                        {
                            id = call.Id, type = "function",
                            function = new { name = ModelRuntimeClient.ToTransportToolName(call.Name), arguments = call.Arguments.GetRawText() },
                        }).ToArray(),
                    },
                    finish_reason = "tool_calls",
                },
            },
            usage = new { prompt_tokens = 128, completion_tokens = 8 },
        };

        public void Dispose() { Jobs.Dispose(); _services.Dispose(); _http.Dispose(); _context.Dispose(); }
    }

    /// <summary>The model runtime and the image worker behind one handler.</summary>
    private sealed class FakeTransport : HttpMessageHandler
    {
        internal const string Model = "coding/qwen3.8-27b~image-jobs";
        private static readonly string[] Tags = ["missum-context-train:32768", "missum-reasoning-mode:llama-native",
            "missum-reasoning-levels:none|low|high", "missum-reasoning-default:high"];
        private TaskCompletionSource<bool> _drawing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<JsonElement> MainBodies { get; } = [];
        internal Queue<object> Responses { get; } = new();
        internal volatile bool HoldDrawing;
        internal bool KeepFinishedOnCancel { get; set; }
        internal int BusyAnswers { get; set; }
        internal string? Error { get; set; }
        internal volatile int Generated;
        internal volatile int Cancelled;
        internal string? Prompt { get; private set; }

        internal void FinishDrawing() => _drawing.TrySetResult(false);

        internal string ToolMessage(int body, string text) => MainBodies[body].GetProperty("messages").EnumerateArray()
            .Where(static message => message.GetProperty("role").GetString() == "tool")
            .Select(static message => message.GetProperty("content").GetString()!).Last(content => content.Contains(text, StringComparison.Ordinal));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/generate":
                    if (BusyAnswers-- > 0) return Json(new { detail = new { errorCode = "image.worker_busy" } }, HttpStatusCode.Conflict);
                    if (Error is { } error) return Json(new { detail = new { errorCode = error } }, HttpStatusCode.BadGateway);
                    var order = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    Prompt = order.GetProperty("prompt").GetString()!.Contains("Seite", StringComparison.Ordinal) ? "funkenkefer-seite" : "funkenkefer-front";
                    _drawing = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    Generated++;
                    var stopped = HoldDrawing && await _drawing.Task.WaitAsync(token);
                    return Json(new
                    {
                        provider = "fixture", model = "fixture", durationMilliseconds = 1, stopped,
                        artifacts = stopped && !KeepFinishedOnCancel ? [] : new[]
                            { new { relativePath = "artifacts/worker/image-jobs/drawn.png", fileName = "drawn.png", mediaType = "image/png" } },
                    });
                case "/cancel":
                    Cancelled++;
                    _drawing.TrySetResult(true);
                    return Json(new { });
                case "/status":
                    return Json(new { busy = true, progress = new { phase = "drawing", image = 1, count = 1, step = 2, steps = 8 } });
                case "/release": return Json(new { });
                case "/v1/models": return Json(new { data = new[] { new { id = Model, tags = Tags, status = new { value = "loaded" } } } });
                case "/props": return Json(new { default_generation_settings = new { n_ctx = 32768 } });
                case "/models/load": return Json(new { success = true });
                case "/v1/chat/completions/input_tokens": return Json(new { input_tokens = 128 });
                case "/v1/chat/completions":
                    MainBodies.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)));
                    return Json(Responses.Count > 0 ? Responses.Dequeue() : throw new InvalidOperationException("No scripted model response left."));
                default:
                    return path.StartsWith("/sessions/", StringComparison.Ordinal) ? Json(new { status = "resident" })
                        : throw new InvalidOperationException("Unexpected endpoint: " + path);
            }
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed class RouteBuilder(IServiceProvider services) : IEndpointRouteBuilder
    {
        public IServiceProvider ServiceProvider { get; } = services;
        public ICollection<EndpointDataSource> DataSources { get; } = new List<EndpointDataSource>();
        public IApplicationBuilder CreateApplicationBuilder() => new ApplicationBuilder(ServiceProvider);
    }
}
