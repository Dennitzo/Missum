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

/// <summary>image.generate: the agent that orders images draws them itself, and its language model makes room meanwhile.</summary>
public sealed class ImageOrderTests
{
    internal const string Model = "coding/qwen3.8-27b~image";
    private static readonly string[] Unknown = ["upload-unbekannt"];
    private static readonly string[] Fox = ["fuchs"];
    private static readonly string[] ProjectPicture = ["bilder/hafen.jpg"];
    private const string Painter = "image/minimax_h3_image_pruned-Q8_0~0123456789ab";

    [Fact]
    public async Task TheOrderingAgentPausesWithoutItsModelAndGoesOnWithTheFinishedImage()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport();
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
            PreferredGeneralModelId: Model, PreferredImageModelId: Painter, SessionId: "image-order", ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
        transport.Responses.Enqueue(Calls(new LmToolCall("call-image", "image.generate",
            JsonSerializer.Deserialize<JsonElement>("""{"prompt":"Ein Käfer","name":"kaefer","width":512,"height":512}"""))));
        transport.Responses.Enqueue(Text("Das Bild ist fertig."));

        await provider.GetRequiredService<RunProcessor>().ProcessAsync(run, timeout.Token);

        Assert.Equal(RunState.Completed, (await repository.GetAsync(run))!.State);
        Assert.Empty(await repository.GetSubagentRunsAsync(run));
        Assert.Equal(Painter, transport.DrawnWith);
        // Its session is saved before the model leaves the GPU, and only its next turn brings the model back.
        Assert.Equal(["turn", "save", "unload", "draw", "load", "turn"], transport.Steps);
        var events = await repository.GetEventsAfterAsync(run, 0);
        var step = Assert.Single(events, static item => item.Type == RunEventTypes.ServerToolCompleted).Data;
        Assert.Equal(("image.generate", true), (step.GetProperty("tool").GetString(), step.GetProperty("success").GetBoolean()));
        var artifact = Assert.Single(events, static item => item.Type == RunEventTypes.ArtifactCreated).Data;
        Assert.Equal(step.GetProperty("toolCallId").GetString(), artifact.GetProperty("stepId").GetString());
        Assert.Contains("kaefer", transport.LastBody, StringComparison.Ordinal);
    }

    /// <summary>"Bild erstellen" with an attached photo: the image model gets the photo itself, not only a description.</summary>
    [Fact]
    public async Task AnAttachedPictureIsWhatTheImageModelChanges()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport { WorkerDirectory = context.Options.ResolvedWorkerDataDirectory };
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
        Assert.Equal(FakeTransport.Photo, Assert.Single(transport.Order.GetProperty("images")[0].GetProperty("references").EnumerateArray()).GetBytesFromBase64());
        Assert.Equal((1536, 1152), (transport.Order.GetProperty("images")[0].GetProperty("width").GetInt32(), transport.Order.GetProperty("images")[0].GetProperty("height").GetInt32()));
        var artifact = Assert.Single(await repository.GetEventsAfterAsync(changed, 0), static item => item.Type == RunEventTypes.ArtifactCreated);
        Assert.Contains("\"imageUpscale\":\"2\"", artifact.Data.GetRawText(), StringComparison.Ordinal);

        // Without the picture nothing is drawn, and the model reads how to name one.
        var missing = await RunAsync("missing", [], new { prompt = "Turn it into night", referenceUploadIds = Unknown });
        Assert.Equal((1, 1), (transport.Drawn, transport.Steps.Count(static step => step == "unload")));
        Assert.DoesNotContain(await repository.GetEventsAfterAsync(missing, 0), static item => item.Type == RunEventTypes.ArtifactCreated);
        Assert.Contains("image.reference_missing", transport.LastBody, StringComparison.Ordinal);
        Assert.Contains("den Pfad des Bildes im Projekt", transport.LastBody, StringComparison.Ordinal);

        // A picture of the project is named by its path: the app loads it for the step that is already visible.
        var processor = provider.GetRequiredService<RunProcessor>();
        var project = (await repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", Text: "Mach Nacht daraus.")])],
            ClientCapabilities: ["visual-tools"], AllowedServerTools: ["image.generate"], PreferredGeneralModelId: Model, PreferredImageModelId: Painter,
            SessionId: "project", ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
        transport.Responses.Enqueue(Calls(new LmToolCall("call-project", "image.generate",
            JsonSerializer.SerializeToElement(new { prompt = "Turn it into night", referenceUploadIds = ProjectPicture }))));
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => processor.ProcessAsync(project, timeout.Token));
        var events = await repository.GetEventsAfterAsync(project, 0);
        Assert.Equal("image.generate", Assert.Single(events, static item => item.Type == RunEventTypes.ServerToolStarted).Data.GetProperty("tool").GetString());
        var load = Assert.Single(events, static item => item.Type == RunEventTypes.ClientToolProposed).Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
        Assert.Equal(ProjectPicture, load.Arguments.GetProperty("paths").EnumerateArray().Select(static path => path.GetString()));
        Assert.Equal(1, transport.Drawn);
        await repository.SaveClientToolResultAsync(project, new(load.ProposalId, "completed",
            JsonSerializer.SerializeToElement(new { files = new[] { new { path = ProjectPicture[0], uploadId = photo } } })));
        transport.Responses.Enqueue(Text("Fertig."));
        await processor.ProcessAsync(project, timeout.Token);
        Assert.Equal((RunState.Completed, 2), ((await repository.GetAsync(project))!.State, transport.Drawn));
        Assert.Equal(FakeTransport.Photo, Assert.Single(transport.Order.GetProperty("images")[0].GetProperty("references").EnumerateArray()).GetBytesFromBase64());
        Assert.Single(await repository.GetEventsAfterAsync(project, 0), static item => item.Type == RunEventTypes.ServerToolStarted);
    }

    /// <summary>Several images are one order: one load, each image at once in the chat, and a failure stops no other.</summary>
    [Fact]
    public async Task ABatchIsDrawnWithOneLoadOfTheModel()
    {
        using var context = new TestServerContext();
        context.Options.ModelRuntimeUri = new("http://native.test:8081");
        using var transport = new FakeTransport();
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
        var lastRun = "";
        async Task<ArtifactDescriptor[]> RunAsync(string session, object arguments, params LmToolCall[] more)
        {
            var run = (await repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General,
                [new("user", [new("text", Text: "Zeichne die Tiere.")])], ClientCapabilities: ["subagents"], AllowedServerTools: ["image.generate"], WorkspacePath: "C:/projekt",
                PreferredGeneralModelId: Model, PreferredImageModelId: Painter, SessionId: session, ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
            transport.Responses.Enqueue(Calls(new LmToolCall("call-" + session, "image.generate", JsonSerializer.SerializeToElement(arguments))));
            foreach (var call in more) transport.Responses.Enqueue(Calls(call));
            transport.Responses.Enqueue(Text("Fertig."));
            await provider.GetRequiredService<RunProcessor>().ProcessAsync(run, timeout.Token);
            Assert.Equal(RunState.Completed, (await repository.GetAsync(run))!.State);
            lastRun = run;
            return [.. (await repository.GetEventsAfterAsync(run, 0)).Where(static item => item.Type == RunEventTypes.ArtifactCreated)
                .Select(static item => item.Data.Deserialize<ArtifactDescriptor>(MissumAiProtocol.CreateJsonOptions())!)];
        }

        var images = await RunAsync("batch", new
        {
            prompt = "Aquarell",
            images = new object[]
            {
                new { prompt = "Ein Fuchs", name = "fuchs", format = "4:5" },
                new { prompt = "unmöglich", name = "fehler" },
                new { prompt = "Show <Picture 1> from behind", name = "fuchs-hinten", referenceUploadIds = Fox },
            },
        });
        Assert.Equal((1, 1), (transport.Drawn, transport.Steps.Count(static step => step == "unload")));
        var orders = transport.Order.GetProperty("images").EnumerateArray().ToArray();
        Assert.Equal(["Ein Fuchs\nAquarell", "unmöglich\nAquarell", "Show <Picture 1> from behind\nAquarell"], orders.Select(static order => order.GetProperty("prompt").GetString()!));
        Assert.Equal(0, Assert.Single(orders[2].GetProperty("references").EnumerateArray()).GetInt32());
        Assert.Equal(orders[0].GetProperty("height").GetInt32() > orders[0].GetProperty("width").GetInt32(), orders[2].GetProperty("height").GetInt32() > orders[2].GetProperty("width").GetInt32());
        Assert.Equal(2, images.Length);
        Assert.Contains("2 von 3 Bildern", transport.LastBody, StringComparison.Ordinal);
        var path = images[0].Metadata!["projectPath"];
        Assert.Contains(path, transport.LastBody, StringComparison.Ordinal);

        // Drawn again after a restart, only what is missing is ordered.
        var order = Assert.Single(await repository.GetEventsAfterAsync(lastRun, 0), static item => item.Type == RunEventTypes.ServerToolStarted).Data;
        var again = await provider.GetRequiredService<RunProcessor>().DrawImagesAsync(order.GetProperty("arguments"), lastRun,
            order.GetProperty("toolCallId").GetString()!, (await repository.GetRequestAsync(lastRun))!, [], timeout.Token);
        Assert.Equal("unmöglich\nAquarell", Assert.Single(transport.Order.GetProperty("images").EnumerateArray()).GetProperty("prompt").GetString());
        Assert.Equal(2, again.Artifacts.Count);
        Assert.Contains(images[1].Metadata!["projectPath"], again.Result.GetRawText(), StringComparison.Ordinal);

        // A generated image is a source picture under its project path; a stream that breaks keeps what is there.
        transport.BreaksAfter = 1;
        images = await RunAsync("path", new
        {
            images = new object[] { new { prompt = "Make it night", name = "nacht", referenceUploadIds = new[] { path } }, new { prompt = "Ein Dachs", name = "dachs" } },
        });
        Assert.Equal(FakeTransport.Picture, Assert.Single(transport.Order.GetProperty("images")[0].GetProperty("references").EnumerateArray()).GetBytesFromBase64());
        Assert.Single(images);
        Assert.Contains("1 von 2 Bildern", transport.LastBody, StringComparison.Ordinal);
        Assert.DoesNotContain("batchHint", transport.LastBody, StringComparison.Ordinal);
        transport.BreaksAfter = null;

        // One image after the other: the second result says how to order them, and both are drawn. A connection that drops
        // while planning is asked again.
        transport.PlanFailures = 1;
        images = await RunAsync("single", new { prompt = "Ein Reh", name = "reh" },
            new LmToolCall("next", "image.generate", JsonSerializer.SerializeToElement(new { prompt = "Ein Hase", name = "hase" })));
        Assert.Equal(2, images.Length);
        Assert.Contains("batchHint", transport.LastBody, StringComparison.Ordinal);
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

    /// <summary>The supervisor, the language model runtime and the media worker for image and video orders.</summary>
    internal sealed class FakeTransport : HttpMessageHandler
    {
        private static readonly string[] Tags = ["missum-context-train:32768", "missum-reasoning-mode:none",
            "missum-reasoning-levels:none", "missum-reasoning-default:none"];
        private bool _loaded = true;
        internal Queue<object> Responses { get; } = new();
        internal string LastBody { get; private set; } = "";
        /// <summary>What happened on the GPU, in order.</summary>
        internal List<string> Steps { get; } = [];
        internal int Drawn { get; private set; }
        internal string? DrawnWith { get; private set; }
        internal static readonly byte[] Photo = [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, 7];
        internal static readonly byte[] Picture = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52, 0, 0, 4, 0, 0, 0, 3, 0, 8];
        internal int? BreaksAfter { get; set; }
        internal int PlanFailures { get; set; }
        internal string WorkerDirectory { get; init; } = "";
        internal JsonElement Order { get; private set; }
        internal const string Filmer = "video/ltx-2.5-22b-distilled-Q8_0~0123456789ab";
        /// <summary>A raw drawn video; it arrives in two pieces.</summary>
        internal static readonly byte[] Film = [.. "RIFF-avi-of-the-video-model"u8];
        internal static readonly byte[] Mp4 = [0, 0, 0, 0x20, .. "ftypisom"u8, 0, 0, 2, 0, .. "isomiso2avc1mp41"u8];
        /// <summary>What the media worker was asked for.</summary>
        internal List<JsonElement> Encoded { get; } = [];
        internal List<JsonElement> Stills { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            switch (path)
            {
                case "/images/plan":
                    if (PlanFailures-- > 0) throw new HttpRequestException("An error occurred while sending the request.");
                    Assert.Equal(JsonValueKind.Null, JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetProperty("instance").ValueKind);
                    return Json(new { modelId = Painter, displayName = "MiniMax H3 Image", gpuIndex = 0, unload = _loaded ? new[] { Model } : [] });
                case "/images/generate":
                    Assert.False(_loaded);
                    Steps.Add("draw");
                    Drawn++;
                    Order = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    DrawnWith = Order.GetProperty("model").GetString();
                    var orders = Order.GetProperty("images").EnumerateArray().ToArray();
                    var lines = orders.Select((order, index) => order.GetProperty("prompt").GetString()!.Contains("unmöglich", StringComparison.Ordinal)
                        ? JsonSerializer.Serialize(new { failed = new { order = index, message = "stable-diffusion.cpp failed" } })
                        : JsonSerializer.Serialize(new { image = new { order = index, number = 0, seed = 7 + index, data = Convert.ToBase64String(Picture) } })).ToList();
                    // A gateway or supervisor that went away in the middle leaves the stream open-ended.
                    lines = BreaksAfter is { } count ? lines[..count] : [.. lines, "{\"finished\":true}"];
                    return new(HttpStatusCode.OK) { Content = new StringContent(string.Join('\n', lines) + "\n", Encoding.UTF8, "application/x-ndjson") };
                case "/videos/plan":
                    return Json(new { modelId = Filmer, displayName = "LTX-2.5 distilled · Q8_0", gpuIndex = 0, unload = _loaded ? new[] { Model } : [] });
                case "/videos/generate":
                    Assert.False(_loaded);
                    Steps.Add("draw");
                    Drawn++;
                    Order = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    DrawnWith = Order.GetProperty("model").GetString();
                    var videoLines = Order.GetProperty("videos").EnumerateArray().SelectMany((order, index) =>
                        order.GetProperty("prompt").GetString()!.Contains("unmöglich", StringComparison.Ordinal)
                            ? [JsonSerializer.Serialize(new { failed = new { order = index, message = "stable-diffusion.cpp failed" } })]
                            : new[]
                            {
                                JsonSerializer.Serialize(new { video = new { order = index, seed = 7 + index, length = Film.Length } }),
                                JsonSerializer.Serialize(new { data = Convert.ToBase64String(Film[..9]) }),
                                JsonSerializer.Serialize(new { data = Convert.ToBase64String(Film[9..]) }),
                            }).ToList();
                    videoLines = BreaksAfter is { } videoCount ? videoLines[..videoCount] : [.. videoLines, "{\"finished\":true}"];
                    return new(HttpStatusCode.OK) { Content = new StringContent(string.Join('\n', videoLines) + "\n", Encoding.UTF8, "application/x-ndjson") };
                case "/encode":
                    var encode = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    Encoded.Add(encode);
                    foreach (var part in encode.GetProperty("sources").EnumerateArray()) Assert.True(File.Exists(Path.Combine(WorkerDirectory, part.GetString()!)), part.GetString());
                    return Json(new
                    {
                        kind = "video", frames = Array.Empty<object>(),
                        metadata = new { durationSeconds = 5.042, width = encode.GetProperty("width").GetInt32(), height = encode.GetProperty("height").GetInt32(),
                            sound = encode.GetProperty("sound").GetBoolean(), sheetSeconds = new[] { 0, 2.5, 5 } },
                        artifacts = new[] { await WorkerFileAsync("video.mp4", Mp4, "video/mp4", "video"), await WorkerFileAsync("sheet.jpg", Photo, "image/jpeg", "sheet") },
                    });
                case "/still":
                    var still = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token));
                    Stills.Add(still);
                    Assert.True(File.Exists(Path.Combine(WorkerDirectory, still.GetProperty("source").GetString()!)));
                    int Edge(string name, int own) => still.TryGetProperty(name, out var edge) && edge.ValueKind == JsonValueKind.Number ? edge.GetInt32() : own;
                    return Json(new { kind = "image", frames = Array.Empty<object>(), metadata = new { width = Edge("width", 1200), height = Edge("height", 800) },
                        artifacts = new[] { await WorkerFileAsync("still.jpg", Photo, "image/jpeg", "still") } });
                case "/release": return Json(new { success = true });
                case "/inspect":
                    var file = Path.Combine(WorkerDirectory, "artifacts", "worker", "photo", "vision-input.jpg");
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    await File.WriteAllBytesAsync(file, Photo, token);
                    return Json(new { kind = "image", metadata = new { width = 4000, height = 3000 }, frames = Array.Empty<object>(),
                        artifacts = new[] { new { relativePath = "artifacts/worker/photo/vision-input.jpg", fileName = "vision-input.jpg", mediaType = "image/jpeg", role = "vision_input" } } });
                case "/v1/models":
                    return Json(new { data = new[] { new { id = Model, tags = Tags, status = new { value = _loaded ? "loaded" : "unloaded" } } } });
                case "/models/unload": Steps.Add("unload"); _loaded = false; return Json(new { success = true });
                case "/models/load": Steps.Add("load"); _loaded = true; return Json(new { success = true });
                case "/sessions/save":
                    if (JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetProperty("force").GetBoolean()) Steps.Add("save");
                    return Json(new { success = true });
                case "/props": return Json(new { default_generation_settings = new { n_ctx = 32768 } });
                case "/v1/chat/completions/input_tokens": return Json(new { input_tokens = 128 });
                case "/v1/chat/completions":
                    Assert.True(_loaded);
                    Steps.Add("turn");
                    LastBody = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(token)).GetRawText();
                    return Json(Responses.Count > 0 ? Responses.Dequeue() : throw new InvalidOperationException("No scripted model response left."));
                default:
                    return path.StartsWith("/sessions/", StringComparison.Ordinal) ? Json(new { status = "resident" })
                        : throw new InvalidOperationException("Unexpected endpoint: " + path);
            }
        }

        private async Task<object> WorkerFileAsync(string name, byte[] data, string mediaType, string role)
        {
            var path = $"artifacts/worker/media-{Guid.NewGuid():N}/{name}";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(WorkerDirectory, path))!);
            await File.WriteAllBytesAsync(Path.Combine(WorkerDirectory, path), data);
            return new { relativePath = path, fileName = name, mediaType, role };
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
