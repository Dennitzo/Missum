using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Coding;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Storage;
using Missum.Ai.Server.Core.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Missum.Ai.Server.Tests;

/// <summary>Pictures the conversation's model looks at itself, through the real run, tool, worker and model paths.</summary>
public sealed class ConversationPictureTests
{
    private const string Model = "coding/Qwen3-Vision-Fixture~pictures";
    private const string Finding = "Ein Haus mit rotem Dach.";

    [Fact]
    public async Task PicturesStayInTheConversationWithoutARequestOfTheirOwn()
    {
        using var harness = new Harness();
        var tree = await harness.UploadAsync("baum.jpg", 1);
        var house = await harness.UploadAsync("haus.jpg", 2);
        harness.Native.Calls.Enqueue(("media.analyze", new { uploadId = house, prompt = "Was steht vor dem Haus?" }));
        harness.Native.Calls.Enqueue(("media.analyze", new { uploadId = tree, prompt = "Trägt der Baum Blätter?" }));
        var request = Request(Message("user", "Was zeigt das Bild?", tree)) with { UploadIds = [tree] };

        var run = await harness.CompleteAsync(request);

        // Attached: visible in the very first turn. Analyzed: right after its result. Already shown: not a second time.
        Assert.Equal(["1", "1,2", "1,2"], harness.Native.Conversations.Select(Pictures));
        Assert.Empty(harness.Native.SeparateAnalyses);
        Assert.Equal(2, harness.Native.Inspections);
        AssertExtends(harness.Native.Conversations[0], harness.Native.Conversations[1]);
        AssertExtends(harness.Native.Conversations[1], harness.Native.Conversations[2]);
        var messages = harness.Native.Conversations[2].GetProperty("messages").EnumerateArray().ToArray();
        var picture = Array.FindIndex(messages, static message => Text(message).StartsWith(ConversationPictures.ToolPictures, StringComparison.Ordinal));
        Assert.Equal("tool", messages[picture - 1].GetProperty("role").GetString());
        Assert.Contains($"baum.jpg ({tree})", Text(messages[^1]), StringComparison.Ordinal);
        Assert.Contains("alreadyShownAs", Text(messages[^1]), StringComparison.Ordinal);
        var journal = (await harness.Repository.GetEventsAfterAsync(run, 0)).Where(static item => item.Type == RunEventTypes.ServerToolCompleted).ToArray();
        Assert.Equal(2, journal.Length);
        Assert.All(journal, static item => Assert.True(item.Data.GetProperty("result").GetProperty("directVision").GetBoolean()));

        // The next message of the chat: the client repeats the history as text, the pictures are still there.
        await harness.CompleteAsync(Request(Message("user", "Was zeigt das Bild?"), Message("assistant", harness.Native.Answers[^1]),
            Message("user", "Welche Farbe hat das Dach?")));
        Assert.Equal("1,2", Pictures(harness.Native.Conversations[3]));
        Assert.Equal(2, harness.Native.Inspections);
        AssertExtends(harness.Native.Conversations[2], harness.Native.Conversations[3]);
    }

    [Fact]
    public async Task AModelThatFailsOnPicturesGoesOnWithTextAndTheSeparateAnalysis()
    {
        using var harness = new Harness();
        harness.Native.RefusesConversationPictures = true;
        var house = await harness.UploadAsync("haus.jpg", 2);
        harness.Native.Calls.Enqueue(("media.analyze", new { uploadId = house, prompt = "Was steht vor dem Haus?" }));

        await harness.CompleteAsync(Request(Message("user", "Was zeigt das Bild?", house)) with { UploadIds = [house] });

        Assert.Equal(["", ""], harness.Native.Conversations.Select(Pictures));
        Assert.Contains(ConversationPictures.NotShown, AllText(harness.Native.Conversations[0]), StringComparison.Ordinal);
        Assert.Contains(Finding, AllText(harness.Native.Conversations[1]), StringComparison.Ordinal);
        Assert.Equal("2", Pictures(Assert.Single(harness.Native.SeparateAnalyses)));
        // The refused picture is gone for good: it would block every later message of this chat as well.
        var refused = harness.Native.RefusedPictures;
        await harness.CompleteAsync(Request(Message("user", "Was zeigt das Bild?"), Message("assistant", harness.Native.Answers[^1]),
            Message("user", "Welche Farbe hat das Dach?")));
        Assert.Equal(3, harness.Native.Conversations.Count);
        Assert.Equal(refused, harness.Native.RefusedPictures);
    }

    [Fact]
    public async Task AModelWithoutVisionStillGetsTheSeparateAnalysisPath()
    {
        using var harness = new Harness();
        harness.Native.Vision = false;
        var house = await harness.UploadAsync("haus.jpg", 2);

        await harness.CompleteAsync(Request(Message("user", "Was zeigt das Bild?", house)) with { UploadIds = [house] });

        Assert.Equal("", Pictures(Assert.Single(harness.Native.Conversations)));
        Assert.Contains(house, harness.Native.Conversations[0].GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, harness.Native.Inspections);
    }

    [Fact]
    public async Task AModelThatCannotCountPicturesInAdvanceEvaluatesTheSamePromptOnceMore()
    {
        using var harness = new Harness();
        harness.Native.CountsPictures = false;
        var house = await harness.UploadAsync("haus.jpg", 2);

        await harness.CompleteAsync(Request(Message("user", "Was zeigt das Bild?", house)) with { UploadIds = [house] });

        var probe = Assert.Single(harness.Native.Probes);
        Assert.Equal("2", Pictures(probe));
        Assert.True(probe.GetProperty("cache_prompt").GetBoolean());
        Assert.Equal(probe.GetProperty("messages").GetRawText(), Assert.Single(harness.Native.Conversations).GetProperty("messages").GetRawText());
    }

    [Fact]
    public async Task ImageInputBringsItsPictureAndJournalsTheLook()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        harness.Native.Calls.Enqueue((WorkspaceTools.ImageInput, new { operation = "file", path = "haus.jpg" }));
        var run = (await harness.Repository.CreateAsync(Request(Message("user", "Sieh dir haus.jpg an."))
            with { ClientCapabilities = ["visual-tools"] }, null)).Snapshot.RunId;
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));
        var proposal = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal, "completed",
            JsonSerializer.SerializeToElement(new { success = true, uploadId = house, instruction = "Prüfe das Bild mit media.analyze." })));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(["", "2"], harness.Native.Conversations.Select(Pictures));
        Assert.DoesNotContain("Prüfe das Bild mit media.analyze.", AllText(harness.Native.Conversations[1]), StringComparison.Ordinal);
        Assert.Empty(harness.Native.SeparateAnalyses);
        var journal = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ServerToolCompleted);
        Assert.Equal("media.analyze", journal.Data.GetProperty("tool").GetString());
        Assert.Equal(house, journal.Data.GetProperty("result").GetProperty("primaryUpload").GetProperty("uploadId").GetString());
    }

    [Fact]
    public async Task APictureSentDuringTheRunBelongsToThatMessage()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        var request = Request(Message("user", "Warte auf mein Bild."));
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await harness.Repository.AcceptSteeringAsync(run, new(request.SessionId!, "input-1", "Hier ist es.", "Upload " + house, [house]));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        var last = harness.Native.Conversations[^1].GetProperty("messages").EnumerateArray().Last(static message => message.GetProperty("role").GetString() == "user");
        Assert.StartsWith("Hier ist es.", Text(last), StringComparison.Ordinal);
        Assert.Equal("2", Pictures(harness.Native.Conversations[^1]));
    }

    [Theory]
    [InlineData("stop", Finding, Finding)]
    [InlineData("length", "Ein Haus mit", "Ein Haus mit\n\n" + ModelRuntimeClient.VisionOutputLimitNote)]
    [InlineData("length", "", null)]
    public async Task ASeparateAnalysisHasRoomForItsAnswerAndKeepsAStartedOne(string finish, string answer, string? expected)
    {
        using var harness = new Harness();
        (harness.Native.AnalysisFinish, harness.Native.AnalysisAnswer) = (finish, answer);
        var path = Path.Combine(Directory.CreateDirectory(harness.Context.Root).FullName, "haus.jpg");
        await File.WriteAllBytesAsync(path, NativeHandler.Jpeg(2));

        var analysis = harness.Runtime.AnalyzeImagesAsync(Model, "Was zeigt das Bild?", [path], "high");

        if (expected is null) await Assert.ThrowsAsync<ModelGenerationTerminatedException>(() => analysis);
        else Assert.Equal(expected, await analysis);
        var body = Assert.Single(harness.Native.SeparateAnalyses);
        Assert.Equal(512, body.GetProperty("reasoning_budget_tokens").GetInt32());
        Assert.Equal(2048, body.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public void AFullContextGivesUpItsOldestAnsweredPicturesOnly()
    {
        static ConversationPicture Picture(string id) => new("artifact-" + id, "upload-" + id, id + ".png", id);
        LmChatMessage[] messages =
        [
            new("user", "alt") { Pictures = [Picture("a"), Picture("b")] }, new("assistant", "Befund a und b"),
            new("user", "neuer") { Pictures = [Picture("c")] }, new("assistant", "Befund c"),
            new("user", "aktuell") { Pictures = [Picture("d")] }, new("assistant", "Ich prüfe."),
            new("tool", "{}", ToolCallId: "call-1") { Pictures = [Picture("e")] },
        ];
        Assert.True(ContextPlanner.EstimateTokens(messages) > 5 * ConversationPictures.EstimatedTokens);

        Assert.True(ConversationPictures.TryDropOldest(messages, 100, promptIndex: 4));
        Assert.Equal(["c", "d", "e"], ConversationPictures.Shown(messages).Select(static picture => picture.Sha256));
        // The current prompt's picture and one nobody has answered yet stay, however full the context is.
        Assert.True(ConversationPictures.TryDropOldest(messages, long.MaxValue, promptIndex: 4));
        Assert.Equal(["d", "e"], ConversationPictures.Shown(messages).Select(static picture => picture.Sha256));
        Assert.False(ConversationPictures.TryDropOldest(messages, long.MaxValue, promptIndex: 4));
    }

    [Fact]
    public void CompactionKeepsAPictureNobodyHasLookedAtYet()
    {
        static LmToolCall Call(string id) => new(id, "media.analyze", JsonSerializer.SerializeToElement(new { uploadId = "upload-" + id }));
        static ConversationPicture Picture(string id) => new("artifact-" + id, "upload-" + id, id + ".png", id);
        LmChatMessage[] messages =
        [
            new("system", "Regeln"), new("user", "Prüfe beide Bilder."),
            new("assistant", ToolCalls: [Call("alt")]), new("tool", "{}", ToolCallId: "alt") { Pictures = [Picture("alt")] },
            new("assistant", "Das erste Bild zeigt einen Baum.", ToolCalls: [Call("neu")]), new("tool", "{}", ToolCallId: "neu") { Pictures = [Picture("neu")] },
        ];

        var plan = CodingContextCompactor.Plan(messages, 131_072, force: true)!;

        var kept = CodingContextCompactor.Complete(plan, "Bisher: ein Baum.");
        Assert.Equal("neu", Assert.Single(ConversationPictures.Shown(kept)).Sha256);
        Assert.Equal("neu", kept[^1].ToolCallId);
        Assert.Contains(plan.SummaryRequest, static message => message.Content!.Contains("[Bild: alt.png (upload-alt)", StringComparison.Ordinal));
    }

    private static RunMessage Message(string role, string text, string? uploadId = null) => new(role, uploadId is null ? [new("text", text)]
        : [new("text", text), new("upload", UploadId: uploadId, MediaType: "image/jpeg", FileName: "bild.jpg")]);

    /// <summary>What the app sends for a normal chat.</summary>
    private static RunRequest Request(params RunMessage[] messages) => new(MissumAiProtocol.Version, RunMode.Auto, messages,
        ClientCapabilities: [], AllowedServerTools: ["media.analyze"], SessionId: "pictures", PreferredGeneralModelId: Model,
        ConversationProfile: ConversationProfile.General, ReasoningEffort: "high", ContextProfileVersion: "compact-v1");

    /// <summary>The numbers of the pictures in a request, in order.</summary>
    private static string Pictures(JsonElement body) => string.Join(',', body.GetProperty("messages").EnumerateArray()
        .Where(static message => message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        .SelectMany(static message => message.GetProperty("content").EnumerateArray())
        .Where(static part => part.TryGetProperty("image_url", out _))
        .Select(static part => Convert.FromBase64String(part.GetProperty("image_url").GetProperty("url").GetString()!["data:image/jpeg;base64,".Length..])[^1]));

    private static string Text(JsonElement message) => !message.TryGetProperty("content", out var content) ? ""
        : content.ValueKind == JsonValueKind.String ? content.GetString()!
        : content.ValueKind != JsonValueKind.Array ? ""
        : string.Concat(content.EnumerateArray().Select(static part => part.TryGetProperty("text", out var text) ? text.GetString() : ""));

    private static string AllText(JsonElement body) => string.Join('\n', body.GetProperty("messages").EnumerateArray().Select(Text));

    /// <summary>Everything already evaluated is sent again unchanged; only the end grows.</summary>
    private static void AssertExtends(JsonElement previous, JsonElement next)
    {
        var evaluated = previous.GetProperty("messages").EnumerateArray().Select(static message => message.GetRawText()).ToArray();
        var continued = next.GetProperty("messages").EnumerateArray().Select(static message => message.GetRawText()).ToArray();
        Assert.True(continued.Length > evaluated.Length);
        Assert.Equal(evaluated, continued.Take(evaluated.Length));
        Assert.Equal(previous.GetProperty("tools").GetRawText(), next.GetProperty("tools").GetRawText());
    }

    private sealed class Harness : IDisposable
    {
        private readonly HttpClient _http;
        private readonly ServiceProvider _provider;
        internal TestServerContext Context { get; } = new();
        internal NativeHandler Native { get; }
        internal ModelRuntimeClient Runtime { get; }
        internal RunRepository Repository => _provider.GetRequiredService<RunRepository>();
        internal RunProcessor Processor => _provider.GetRequiredService<RunProcessor>();

        internal Harness()
        {
            Context.Options.ModelRuntimeUri = new("http://native.test:19090");
            Context.Options.GeneralModelId = Model;
            Native = new(Context.Options.ResolvedWorkerDataDirectory);
            _http = new(Native);
            Runtime = new(_http, Context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance,
                new ArtifactService(Context.Database, Context.WrappedOptions));
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMissumAiServerServices(Context.Options, includeHostedServices: false);
            services.AddSingleton(Context.Database);
            services.AddSingleton(Runtime);
            services.AddSingleton(new WorkerApiClient(_http, Context.WrappedOptions));
            _provider = services.BuildServiceProvider();
        }

        internal async Task<string> UploadAsync(string name, byte number)
        {
            var bytes = NativeHandler.Jpeg(number);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var uploads = _provider.GetRequiredService<UploadService>();
            var upload = await uploads.CreateAsync(new(name, "image/jpeg", bytes.Length, hash));
            using var stream = new MemoryStream(bytes, writable: false);
            await uploads.PutChunkAsync(upload.UploadId, 0, stream, hash);
            await uploads.CompleteAsync(upload.UploadId);
            Native.Uploads[upload.UploadId] = number;
            return upload.UploadId;
        }

        internal async Task<string> CompleteAsync(RunRequest request)
        {
            var run = (await Repository.CreateAsync(request, null)).Snapshot.RunId;
            await Processor.ProcessAsync(run, CancellationToken.None);
            Assert.Equal(RunState.Completed, (await Repository.GetAsync(run))!.State);
            return run;
        }

        public void Dispose()
        {
            _provider.Dispose();
            Runtime.Dispose();
            _http.Dispose();
            Context.Dispose();
        }
    }

    private sealed class NativeHandler(string workerDirectory) : HttpMessageHandler
    {
        internal Dictionary<string, byte> Uploads { get; } = new(StringComparer.Ordinal);
        internal Queue<(string Tool, object Arguments)> Calls { get; } = new();
        internal List<JsonElement> Conversations { get; } = [];
        internal List<JsonElement> SeparateAnalyses { get; } = [];
        internal List<JsonElement> Probes { get; } = [];
        internal bool CountsPictures { get; set; } = true;
        internal List<string> Answers { get; } = [];
        internal int Inspections { get; private set; }
        internal bool Vision { get; set; } = true;
        internal bool RefusesConversationPictures { get; set; }
        internal int RefusedPictures { get; private set; }
        internal string AnalysisFinish { get; set; } = "stop";
        internal string AnalysisAnswer { get; set; } = Finding;

        internal static byte[] Jpeg(byte number) => [0xff, 0xd8, 0xff, 0xe0, 0x00, 0x10, 0x4a, 0x46, 0x49, 0x46, number];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            string[] tags = [.. Vision ? ["missum-vision:projector"] : Array.Empty<string>(), "missum-context-train:65536",
                "missum-reasoning-mode:llama-native", "missum-reasoning-levels:none|low|high", "missum-reasoning-default:high"];
            if (path == "/v1/models") return Json(new { data = new[] { new { id = Model, tags, status = new { value = "loaded" } } } });
            if (path == "/props") return Json(new { default_generation_settings = new { n_ctx = 65536 } });
            if (path is "/release" or "/models/load" or "/models/unload") return Json(new { success = true });
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return Json(new { status = "prepared" });
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (path == "/inspect")
            {
                Inspections++;
                var upload = body.GetProperty("uploadId").GetString()!;
                var relative = $"artifacts/worker/{upload}/vision-input.jpg";
                var file = Path.Combine(workerDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, Jpeg(Uploads[upload]), cancellationToken);
                return Json(new { kind = "image", metadata = new { width = 16, height = 16 }, frames = Array.Empty<object>(),
                    artifacts = new[] { new { relativePath = relative, fileName = "vision-input.jpg", mediaType = "image/jpeg", role = "vision_input" } } });
            }
            if (path == "/v1/chat/completions/input_tokens")
                return CountsPictures || Pictures(body).Length == 0 ? Json(new { input_tokens = 256 }) : new(HttpStatusCode.InternalServerError)
                { Content = new StringContent("""{"error":{"message":"Failed to tokenize prompt"}}""", Encoding.UTF8, "application/json") };
            if (path != "/v1/chat/completions") throw new InvalidOperationException("Unexpected endpoint: " + path);
            if (body.GetProperty("max_tokens").GetInt32() == 1)
            {
                Probes.Add(body);
                return Json(new { choices = new[] { new { message = new { role = "assistant", content = "E" }, finish_reason = "length" } },
                    usage = new { prompt_tokens = 256, completion_tokens = 1 } });
            }
            if (!body.TryGetProperty("tools", out _))
            {
                SeparateAnalyses.Add(body);
                return Answer(AnalysisAnswer, AnalysisFinish);
            }
            if (RefusesConversationPictures && Pictures(body).Length > 0)
            {
                RefusedPictures++;
                return new(HttpStatusCode.InternalServerError) { Content = new StringContent(
                    """{"error":{"code":500,"message":"failed to process image","type":"server_error"}}""", Encoding.UTF8, "application/json") };
            }
            Conversations.Add(body);
            if (Calls.TryDequeue(out var call))
                return Json(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = (string?)null, tool_calls = new[] { new
                    {
                        id = "call-" + Conversations.Count, type = "function",
                        function = new { name = ModelRuntimeClient.ToTransportToolName(call.Tool), arguments = JsonSerializer.Serialize(call.Arguments) },
                    } } }, finish_reason = "tool_calls" } },
                    usage = new { prompt_tokens = 256, completion_tokens = 16 },
                });
            Answers.Add($"Das Bild ist geprüft (Schritt {Conversations.Count}).");
            return Answer(Answers[^1], "stop");
        }

        private static HttpResponseMessage Answer(string text, string finish) => Json(new
        {
            choices = new[] { new { message = new { role = "assistant", content = text }, finish_reason = finish } },
            usage = new { prompt_tokens = 256, completion_tokens = 16 },
        });

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    }
}
