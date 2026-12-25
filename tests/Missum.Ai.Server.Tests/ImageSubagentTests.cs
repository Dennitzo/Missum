using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Workers;
using Missum.Ai.Server.Core.Storage;

namespace Missum.Ai.Server.Tests;

/// <summary>image.generate as an image subagent: the model is loaded for the order only and language models make room.</summary>
public sealed class ImageSubagentTests
{
    private const string Model = "coding/qwen3.8-27b~image";
    private static readonly string[] Unknown = ["upload-unbekannt"];
    private const string Painter = "image/minimax_h3_image_pruned-Q8_0~0123456789ab";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSelectedImageModelDrawsInASubagentAndUnloadsTheLanguageModelOnlyWhenNeeded(bool needsUnload)
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport(needsUnload);
        using var http = new HttpClient(transport);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = (await repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General,
            [new("user", [new("text", Text: "Zeichne den Käfer.")])], AllowedServerTools: ["image.generate"],
            PreferredGeneralModelId: Model, PreferredImageModelId: Painter, SessionId: "image-subagent", ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
        transport.Responses.Enqueue(Calls(new LmToolCall("call-image", "image.generate",
            JsonSerializer.Deserialize<JsonElement>("""{"prompt":"Ein Käfer","name":"kaefer","width":512,"height":512}"""))));
        transport.Responses.Enqueue(Text("Das Bild ist fertig."));

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(run))!.State);
        var child = Assert.Single(await repository.GetSubagentRunsAsync(run));
        Assert.Equal(RunState.Completed, child.Snapshot.State);
        Assert.Equal(Painter, transport.DrawnWith);
        Assert.Equal(needsUnload, transport.Unloads > 0);
        var events = await repository.GetEventsAfterAsync(run, 0);
        Assert.Single(events, item => item.Type == RunEventTypes.ArtifactCreated);
        Assert.Contains("kaefer", transport.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondImageSubagentWaitsInTheQueueWhileTheFirstOneDraws()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport(needsUnload: false) { Mode = "parallel", CopyInTheWay = true };
        using var http = new HttpClient(transport);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        var run = (await repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General,
            [new("user", [new("text", Text: "Zeichne zwei Käfer.")])], AllowedServerTools: ["image.generate"],
            PreferredGeneralModelId: Model, PreferredImageModelId: Painter, SessionId: "image-queue", ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
        var arguments = JsonSerializer.Deserialize<JsonElement>("""{"prompt":"Ein Käfer","width":512,"height":512}""");
        transport.Responses.Enqueue(Calls(new LmToolCall("first", "image.generate", arguments)));
        transport.Responses.Enqueue(Calls(new LmToolCall("second", "image.generate",
            JsonSerializer.Deserialize<JsonElement>("""{"prompt":"Ein Käfer von hinten","width":512,"height":512}"""))));
        for (var turn = 0; turn < 4; turn++) transport.Responses.Enqueue(Text("Die Bilder entstehen."));

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(run, timeout.Token);
        var children = await repository.GetSubagentRunsAsync(run);
        while (children.Any(child => child.Snapshot.State != RunState.Completed))
        {
            await Task.Delay(20, timeout.Token);
            children = await repository.GetSubagentRunsAsync(run);
        }

        Assert.Equal(2, children.Count);
        Assert.Equal(2, transport.Drawn);
        Assert.Equal(1, transport.MostAtOnce);
        // The idle copy made room for the first image, and nothing keeps one loaded after the line has ended.
        while (transport.Released.Count < 2) await Task.Delay(20, timeout.Token);
        Assert.All(transport.Released, static model => Assert.Equal(Model, model));
        Assert.Equal(0, transport.Unloads);
    }

    /// <summary>"Bild erstellen" with an attached photo: the image model gets the photo itself, not only a description.</summary>
    [Fact]
    public async Task AnAttachedPictureIsWhatTheImageModelChanges()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport(needsUnload: false) { WorkerDirectory = context.Options.ResolvedWorkerDataDirectory };
        using var http = new HttpClient(transport);
        using var runtime = new ModelRuntimeClient(http, context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(context.Options, includeHostedServices: false);
        services.AddSingleton(context.Database);
        services.AddSingleton(runtime);
        services.AddSingleton(new WorkerApiClient(http, context.WrappedOptions));
        using var provider = services.BuildServiceProvider();
        var repository = provider.GetRequiredService<RunRepository>();
        var uploads = provider.GetRequiredService<UploadService>();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(FakeTransport.Photo));
        var photo = (await uploads.CreateAsync(new("hafen.jpg", "image/jpeg", FakeTransport.Photo.Length, hash))).UploadId;
        using (var stream = new MemoryStream(FakeTransport.Photo, writable: false)) await uploads.PutChunkAsync(photo, 0, stream, hash);
        await uploads.CompleteAsync(photo);
        using var timeout = new CancellationTokenSource(HangGuard.Limit);
        async Task<string> RunAsync(string session, string[] attached, object arguments)
        {
            var run = (await repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General,
                [new("user", [new("text", Text: "Mach Nacht daraus.")])], AllowedServerTools: ["image.generate"], UploadIds: attached,
                PreferredGeneralModelId: Model, PreferredImageModelId: Painter, SessionId: session, ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
            transport.Responses.Enqueue(Calls(new LmToolCall("call-" + session, "image.generate", JsonSerializer.SerializeToElement(arguments))));
            transport.Responses.Enqueue(Text("Fertig."));
            await provider.GetRequiredService<RunProcessor>().ProcessAsync(run, timeout.Token);
            Assert.Equal(RunState.Completed, (await repository.GetAsync(run))!.State);
            return run;
        }

        // A mistyped id means the one attached picture; the size follows the photo, the settings its order.
        var changed = await RunAsync("edit", [photo], new { prompt = "Turn it into night", name = "nacht", upscale = 2, referenceUploadIds = new[] { photo[..^1] + "?" } });
        Assert.Equal(FakeTransport.Photo, Assert.Single(transport.Order.GetProperty("references").EnumerateArray()).GetBytesFromBase64());
        Assert.Equal((1536, 1152), (transport.Order.GetProperty("width").GetInt32(), transport.Order.GetProperty("height").GetInt32()));
        var child = Assert.Single(await repository.GetSubagentRunsAsync(changed));
        Assert.Contains(photo, (await repository.GetRequestAsync(child.Snapshot.RunId))!.Messages[^1].Content[0].Text!, StringComparison.Ordinal);
        Assert.Equal("nacht, nach Vorlage", child.Request.Subagent!.AssignedTask);
        var artifact = Assert.Single(await repository.GetEventsAfterAsync(changed, 0), static item => item.Type == RunEventTypes.ArtifactCreated);
        Assert.Contains("\"imageUpscale\":\"2\"", artifact.Data.GetRawText(), StringComparison.Ordinal);

        // Without the picture nothing is drawn, and the model reads how to name one.
        var missing = await RunAsync("missing", [], new { prompt = "Turn it into night", referenceUploadIds = Unknown });
        Assert.Empty(await repository.GetSubagentRunsAsync(missing));
        Assert.Equal(1, transport.Drawn);
        Assert.Contains("image.reference_missing", transport.LastBody, StringComparison.Ordinal);
        Assert.Contains("image.input", transport.LastBody, StringComparison.Ordinal);
    }

    private static object Text(string content) => new
        {
            choices = new[] { new { message = new { role = "assistant", content }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 128, completion_tokens = 8 },
        };

    private static object Calls(params LmToolCall[] calls) => new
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

    private sealed class FakeTransport(bool needsUnload) : HttpMessageHandler
    {
        private static readonly string[] Tags = ["missum-context-train:32768", "missum-reasoning-mode:none",
            "missum-reasoning-levels:none", "missum-reasoning-default:none"];
        private bool _loaded = true;
        internal Queue<object> Responses { get; } = new();
        internal string LastBody { get; private set; } = "";
        internal string Mode { get; init; } = "sequential";
        internal bool CopyInTheWay { get; set; }
        internal System.Collections.Concurrent.ConcurrentQueue<string> Released { get; } = new();
        private int _drawing;
        internal int Drawn { get; private set; }
        internal int MostAtOnce { get; private set; }
        internal string? DrawnWith { get; private set; }
        internal static readonly byte[] Photo = [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 7];
        internal string WorkerDirectory { get; init; } = "";
        internal JsonElement Order { get; private set; }
        internal int Unloads { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/images/plan":
                    return Json(CopyInTheWay
                        ? new { modelId = Painter, displayName = "MiniMax H3 Image", mode = Mode, gpuIndex = 1, needsUnload = false, releaseCopy = Model + "@subagent" }
                        : (object)new { modelId = Painter, displayName = "MiniMax H3 Image", mode = Mode, gpuIndex = 0, needsUnload = needsUnload && _loaded });
                case "/agents/release":
                    CopyInTheWay = false;
                    Released.Enqueue(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetProperty("model").GetString()!);
                    return Json(new { released = true });
                case "/images/generate":
                    Assert.False(CopyInTheWay);
                    MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _drawing));
                    await Task.Delay(200, token);
                    Interlocked.Decrement(ref _drawing);
                    Drawn++;
                    Order = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    DrawnWith = Order.GetProperty("model").GetString();
                    var line = JsonSerializer.Serialize(new { result = new { images = new[]
                        { new { seed = 7, data = Convert.ToBase64String([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3]) } } } });
                    return new(HttpStatusCode.OK) { Content = new StringContent(line + "\n", Encoding.UTF8, "application/x-ndjson") };
                case "/release": return Json(new { success = true });
                case "/inspect":
                    var file = Path.Combine(WorkerDirectory, "artifacts", "worker", "photo", "vision-input.jpg");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    await File.WriteAllBytesAsync(file, Photo, token);
                    return Json(new { kind = "image", metadata = new { width = 4000, height = 3000 }, frames = Array.Empty<object>(),
                        artifacts = new[] { new { relativePath = "artifacts/worker/photo/vision-input.jpg", fileName = "vision-input.jpg", mediaType = "image/jpeg", role = "vision_input" } } });
                case "/v1/models":
                    return Json(new { data = new[] { new { id = Model, tags = Tags, status = new { value = _loaded ? "loaded" : "unloaded" } } } });
                case "/models/unload": Unloads++; _loaded = false; return Json(new { success = true });
                case "/models/load": _loaded = true; return Json(new { success = true });
                case "/props": return Json(new { default_generation_settings = new { n_ctx = 32768 } });
                case "/v1/chat/completions/input_tokens": return Json(new { input_tokens = 128 });
                case "/v1/chat/completions":
                    LastBody = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetRawText();
                    return Json(Responses.Count > 0 ? Responses.Dequeue() : throw new InvalidOperationException("No scripted model response left."));
                default:
                    return path.StartsWith("/sessions/", StringComparison.Ordinal) ? Json(new { status = "resident" })
                        : throw new InvalidOperationException("Unexpected endpoint: " + path);
            }
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
