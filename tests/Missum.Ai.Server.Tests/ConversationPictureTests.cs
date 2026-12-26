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
    private static readonly string[] ProjectFiles = ["bilder/haus.jpg", "bilder/weg.jpg"];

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

    /// <summary>Six files used to cost six loads and six analyses: however a turn names them, they are one step.</summary>
    [Fact]
    public async Task FilesATurnNamesOneByOneAreLoadedAndShownInOneStep()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        var way = await harness.UploadAsync("weg.jpg", 3);
        var window = await harness.UploadAsync("rechner.png", 4);
        harness.Native.CallsPerTurn = 4;
        // Several calls in one turn: only an agent run lets the model do that, and such a run begins with its plan.
        harness.Native.Calls.Enqueue((CodingWorkingStateTools.PlanTool, new { steps = new[] { new { title = "Phase 1: Bilder ansehen", status = "in_progress" } } }));
        // The first one as a run that began before the change still calls it.
        harness.Native.Calls.Enqueue((WorkspaceTools.ImageInput, new { operation = "file", path = "bilder/haus.jpg" }));
        harness.Native.Calls.Enqueue(("media.analyze", new { prompt = "Wohin führt der Weg?", file = "bilder/weg.jpg" }));
        harness.Native.Calls.Enqueue(("media.analyze", new { window = "Rechner" }));
        var run = (await harness.Repository.CreateAsync(Request(Message("user", "Sieh dir alles an.")) with
            { Mode = RunMode.Coding, PreferredCodingModelId = Model, CodingOptions = new(),
              ClientCapabilities = ["coding", "coding.evidence", "visual-tools"] }, null)).Snapshot.RunId;

        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));

        // The step is there before its files are loaded, and a restarted gateway goes on with the same one.
        var journal = await harness.Repository.GetEventsAfterAsync(run, 0);
        var started = Assert.Single(journal, static item => Analysis(item, RunEventTypes.ServerToolStarted));
        var proposed = Assert.Single(journal, static item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.True(started.Id < proposed.Id);
        var proposal = proposed.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
        Assert.Equal(["bilder/haus.jpg", "bilder/weg.jpg", "window:Rechner"], proposal.Arguments.GetProperty("paths").EnumerateArray().Select(static path => path.GetString()));
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal.ProposalId, "completed", JsonSerializer.SerializeToElement(new { files = new object[]
            { new { path = "bilder/haus.jpg", uploadId = house, projectPath = "bilder/haus.jpg" }, new { path = "bilder/weg.jpg", uploadId = way },
              new { path = "window:Rechner", uploadId = window, projectPath = "assets/images/rechner-20261226-120000.png" } } })));
        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(["", "2,3,4"], harness.Native.Conversations.Select(Pictures));
        journal = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Single(journal, static item => Analysis(item, RunEventTypes.ServerToolStarted));
        var completed = Assert.Single(journal, static item => Analysis(item, RunEventTypes.ServerToolCompleted)).Data;
        Assert.Equal(started.Data.GetProperty("callId").GetString(), completed.GetProperty("callId").GetString());
        Assert.Equal(3, completed.GetProperty("result").GetProperty("files").GetArrayLength());
        // Every call has its result; the first one carries all files, also where the picture of the window lies.
        var results = harness.Native.Conversations[1].GetProperty("messages").EnumerateArray()
            .Where(static message => message.GetProperty("role").GetString() == "tool").Select(Text).ToArray()[1..];
        Assert.Equal(3, results.Length);
        Assert.Contains("Wohin führt der Weg?", results[0], StringComparison.Ordinal);
        Assert.Contains("assets/images/rechner-20261226-120000.png", results[0], StringComparison.Ordinal);
        Assert.All(results[1..], static result => Assert.Contains("vorigen media.analyze-Aufruf", result, StringComparison.Ordinal));

        static bool Analysis(RunEvent item, string type) => item.Type == type && item.Data.GetProperty("tool").GetString() == "media.analyze";
    }

    [Fact]
    public async Task AMessageWhileFilesAreLoadedEndsTheVisibleStep()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        harness.Native.Calls.Enqueue(("media.analyze", new { files = ProjectFiles }));
        var request = Request(Message("user", "Sieh dir die Bilder an.")) with { ClientCapabilities = ["visual-tools"] };
        var run = (await harness.Repository.CreateAsync(request, null)).Snapshot.RunId;
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));
        var proposal = (await harness.Repository.GetCheckpointAsync(run))!.PendingProposalId!;
        await harness.Repository.AcceptSteeringAsync(run, new(request.SessionId!, "input-1", "Lass die Bilder.", "Lass die Bilder.", []));
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal, "completed",
            JsonSerializer.SerializeToElement(new { files = new[] { new { path = ProjectFiles[0], uploadId = house } } })));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        var completed = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ServerToolCompleted).Data;
        Assert.Equal((false, "run.steered"), (completed.GetProperty("success").GetBoolean(), completed.GetProperty("errorCode").GetString()));
        Assert.Equal(["", ""], harness.Native.Conversations.Select(Pictures));
        Assert.Contains("Lass die Bilder.", AllText(harness.Native.Conversations[1]), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PicturesVideosAndRecordingsAreLookedAtInOneStep()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        var film = await harness.UploadAsync("film.mp4", 7, "video/mp4");
        var sound = await harness.UploadAsync("ton.mp3", 9, "audio/mpeg");
        harness.Native.Calls.Enqueue(("media.analyze", new { prompt = "Worum geht es?", files = new object[]
            { "haus.jpg", new { file = film, prompt = "Wer spricht?" }, new { file = sound }, "fehlt.png" } }));

        var run = await harness.CompleteAsync(Request(Message("user", "Sieh dir alles an.", house)) with { UploadIds = [house, film, sound] });

        // The attached image is there from the start; frames and transcripts come in one turn, and the missing file stops nothing.
        Assert.Equal(["2", "2,70,71"], harness.Native.Conversations.Select(Pictures));
        Assert.Empty(harness.Native.SeparateAnalyses);
        var text = AllText(harness.Native.Conversations[1]);
        Assert.Contains("\"status\":\"partial\"", text, StringComparison.Ordinal);
        Assert.Contains("fehlt.png wurde nicht gefunden", text, StringComparison.Ordinal);
        Assert.Equal(2, text.Split("Der rote Apfel liegt auf dem Tisch.").Length - 1);
        Assert.Contains("Einzelbild bei 0.5 s", text, StringComparison.Ordinal);
        Assert.Contains("Wer spricht?", text, StringComparison.Ordinal);
        var journal = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ServerToolCompleted);
        var files = journal.Data.GetProperty("result").GetProperty("files").EnumerateArray().ToArray();
        Assert.Equal(["completed", "completed", "completed", "failed"], files.Select(static file => file.GetProperty("status").GetString()));
        Assert.Equal(["image", "video", "audio"], files.Take(3).Select(static file => file.GetProperty("kind").GetString()));
        // The chat gets one picture for the video, with what the app needs to open the video itself.
        var poster = await harness.ShownFileAsync(run);
        Assert.Equal(("film-vorschau.jpg", "film.mp4", "video/mp4", "11", Convert.ToHexStringLower(SHA256.HashData(NativeHandler.Jpeg(7)))),
            (poster.FileName, poster.Metadata![MediaFiles.OriginalName], poster.Metadata[MediaFiles.OriginalType],
                poster.Metadata[MediaFiles.OriginalLength], poster.Metadata[MediaFiles.OriginalSha256]));
        Assert.Equal(MediaFiles.PosterRole, poster.Metadata["role"]);
        Assert.False(poster.Metadata.ContainsKey(MediaFiles.OriginalPath));
    }

    [Fact]
    public async Task AVideoOfTheProjectIsOneFileOfTheChatThatKnowsWhereItLies()
    {
        using var harness = new Harness();
        var film = await harness.UploadAsync("film.mp4", 7, "video/mp4");
        harness.Native.Calls.Enqueue(("media.analyze", new { files = new object[] { "medien/film.mp4", new { file = "medien/film.mp4", start = 1, end = 2 } } }));
        var run = (await harness.Repository.CreateAsync(Request(Message("user", "Sieh dir den Film an."))
            with { ClientCapabilities = ["visual-tools"] }, null)).Snapshot.RunId;
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));
        var proposal = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ClientToolProposed)
            .Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
        const string place = @"D:\Projekt\medien\film.mp4";
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal.ProposalId, "completed", JsonSerializer.SerializeToElement(
            new { files = new[] { new { path = "medien/film.mp4", uploadId = film, projectPath = "medien/film.mp4", sourcePath = place } } })));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(place, (await harness.ShownFileAsync(run)).Metadata![MediaFiles.OriginalPath]);
    }

    [Fact]
    public async Task ALongTranscriptSaysWhereItGoesOn()
    {
        using var harness = new Harness();
        harness.Native.Sentences = 3_000;
        var sound = await harness.UploadAsync("ton.mp3", 9, "audio/mpeg");
        harness.Native.Calls.Enqueue(("media.analyze", new { files = new[] { sound } }));

        await harness.CompleteAsync(Request(Message("user", "Worum geht es?")) with { UploadIds = [sound] });

        var text = AllText(harness.Native.Conversations[1]);
        Assert.Matches(@"\[gekürzt; weiter mit start=\d+\]", text);
        Assert.InRange(text.Length, 20_000, 80_000);
    }

    [Fact]
    public async Task FilesOfTheProjectAreLoadedByTheAppWithinTheSameCall()
    {
        using var harness = new Harness();
        var house = await harness.UploadAsync("haus.jpg", 2);
        harness.Native.Calls.Enqueue(("media.analyze", new { files = ProjectFiles }));
        var run = (await harness.Repository.CreateAsync(Request(Message("user", "Sieh dir die Bilder an."))
            with { ClientCapabilities = ["visual-tools"] }, null)).Snapshot.RunId;
        await Assert.ThrowsAsync<RunWaitingForClientException>(() => harness.Processor.ProcessAsync(run, CancellationToken.None));
        var proposed = Assert.Single(await harness.Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ClientToolProposed);
        var proposal = proposed.Data.Deserialize<ToolProposal>(MissumAiProtocol.CreateJsonOptions())!;
        Assert.Equal(WorkspaceTools.ImageInput, proposal.Name);
        Assert.Equal(ProjectFiles, proposal.Arguments.GetProperty("paths").EnumerateArray().Select(static path => path.GetString()));
        WorkspaceTools.Validate(proposal.Name, proposal.Arguments);
        await harness.Repository.SaveClientToolResultAsync(run, new(proposal.ProposalId, "completed", JsonSerializer.SerializeToElement(new { files = new object[]
            { new { path = "bilder/haus.jpg", uploadId = house }, new { path = "bilder/weg.jpg", error = "Die Datei gibt es nicht." } } })));

        await harness.Processor.ProcessAsync(run, CancellationToken.None);

        Assert.Equal(RunState.Completed, (await harness.Repository.GetAsync(run))!.State);
        Assert.Equal(["", "2"], harness.Native.Conversations.Select(Pictures));
        Assert.Contains("Die Datei gibt es nicht.", AllText(harness.Native.Conversations[1]), StringComparison.Ordinal);
        var journal = await harness.Repository.GetEventsAfterAsync(run, 0);
        Assert.Single(journal, static item => item.Type == RunEventTypes.ClientToolProposed);
        Assert.Equal("media.analyze", Assert.Single(journal, static item => item.Type == RunEventTypes.ServerToolCompleted).Data.GetProperty("tool").GetString());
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

        internal async Task<string> UploadAsync(string name, byte number, string mediaType = "image/jpeg")
        {
            var bytes = NativeHandler.Jpeg(number);
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            var uploads = _provider.GetRequiredService<UploadService>();
            var upload = await uploads.CreateAsync(new(name, mediaType, bytes.Length, hash));
            using var stream = new MemoryStream(bytes, writable: false);
            await uploads.PutChunkAsync(upload.UploadId, 0, stream, hash);
            await uploads.CompleteAsync(upload.UploadId);
            Native.Uploads[upload.UploadId] = number;
            return upload.UploadId;
        }

        /// <summary>The only file the run brought into the chat.</summary>
        internal async Task<ArtifactDescriptor> ShownFileAsync(string run) =>
            Assert.Single(await Repository.GetEventsAfterAsync(run, 0), static item => item.Type == RunEventTypes.ArtifactCreated)
                .Data.Deserialize<ArtifactDescriptor>(MissumAiProtocol.CreateJsonOptions())!;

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
        internal int CallsPerTurn { get; set; } = 1;
        internal List<JsonElement> Conversations { get; } = [];
        internal List<JsonElement> SeparateAnalyses { get; } = [];
        internal List<JsonElement> Probes { get; } = [];
        internal bool CountsPictures { get; set; } = true;
        internal List<string> Answers { get; } = [];
        internal int Inspections { get; private set; }
        internal bool Vision { get; set; } = true;
        internal bool RefusesConversationPictures { get; set; }
        internal int RefusedPictures { get; private set; }
        internal int Sentences { get; set; } = 1;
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
            if (path is "/recognition/release" or "/load" or "/release" or "/models/load" or "/models/unload") return Json(new { success = true });
            if (path.StartsWith("/sessions/", StringComparison.Ordinal)) return Json(new { status = "prepared" });
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (path == "/transcriptions")
                return Json(new { text = "", language = "de", languageProbability = 0.99, provider = "isolated-whisper-transport",
                    segments = Enumerable.Range(0, Sentences).Select(static index => new { start = index * 11.0, end = index * 11.0 + 4, text = "Der rote Apfel liegt auf dem Tisch." }) });
            if (path == "/inspect")
            {
                Inspections++;
                var upload = body.GetProperty("uploadId").GetString()!;
                var mediaType = body.GetProperty("mediaType").GetString()!;
                if (mediaType.StartsWith("audio/", StringComparison.Ordinal))
                    return Json(new { kind = "audio", metadata = new { durationSeconds = 4.0 }, frames = Array.Empty<object>(), artifacts = Array.Empty<object>() });
                if (mediaType.StartsWith("video/", StringComparison.Ordinal))
                    return Json(new { kind = "video", metadata = new { durationSeconds = 4.0 },
                        artifacts = new[] { new { relativePath = Save("poster.jpg", Uploads[upload] * 10 + 9), fileName = "poster.jpg", mediaType = "image/jpeg", role = "poster" } },
                        frames = Enumerable.Range(0, 2).Select(index => new { relativePath = Save($"frame-{index}.jpg", Uploads[upload] * 10 + index),
                            fileName = $"frame-{index}.jpg", mediaType = "image/jpeg", role = "frame", group = "overview", timecodeSeconds = 0.5 + index }).ToArray() });
                return Json(new { kind = "image", metadata = new { width = 16, height = 16 }, frames = Array.Empty<object>(),
                    artifacts = new[] { new { relativePath = Save("vision-input.jpg", Uploads[upload]), fileName = "vision-input.jpg", mediaType = "image/jpeg", role = "vision_input" } } });

                string Save(string name, int number)
                {
                    var relative = $"artifacts/worker/{upload}/{name}";
                    var file = Path.Combine(workerDirectory, relative.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    File.WriteAllBytes(file, Jpeg((byte)number));
                    return relative;
                }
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
            if (Calls.Count > 0)
                return Json(new
                {
                    choices = new[] { new { message = new { role = "assistant", content = (string?)null, tool_calls = Enumerable
                        .Range(0, Math.Min(CallsPerTurn, Calls.Count)).Select(index => (Index: index, Call: Calls.Dequeue())).Select(item => new
                    {
                        index = item.Index, id = $"call-{Conversations.Count}-{item.Index}", type = "function",
                        function = new { name = ModelRuntimeClient.ToTransportToolName(item.Call.Tool), arguments = JsonSerializer.Serialize(item.Call.Arguments) },
                    }).ToArray() }, finish_reason = "tool_calls" } },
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
