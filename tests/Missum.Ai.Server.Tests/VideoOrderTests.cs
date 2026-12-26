using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Gateway;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Storage;
using Missum.Ai.Server.Core.Workers;
using Fake = Missum.Ai.Server.Tests.ImageOrderTests.FakeTransport;

namespace Missum.Ai.Server.Tests;

/// <summary>video.generate: the agent that orders videos makes them like its images, and the media worker turns them into MP4 files.</summary>
public sealed class VideoOrderTests : IDisposable
{
    private static readonly string[] FirstAndSecond = ["hafen-1", "hafen-2"];
    private readonly TestServerContext _context = new();
    private readonly Fake _transport;
    private readonly HttpClient _http;
    private readonly ModelRuntimeClient _runtime;
    private readonly ServiceProvider _provider;
    private readonly RunRepository _repository;
    private readonly CancellationTokenSource _timeout = new(HangGuard.Limit);
    private string _run = "";

    public VideoOrderTests()
    {
        _context.Options.ModelRuntimeUri = new("http://native.test:8081");
        _transport = new() { WorkerDirectory = _context.Options.ResolvedWorkerDataDirectory };
        _http = new(_transport);
        _runtime = new(_http, _context.WrappedOptions, NullLogger<ModelRuntimeClient>.Instance);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMissumAiServerServices(_context.Options, includeHostedServices: false);
        services.AddSingleton(_context.Database);
        services.AddSingleton(_runtime);
        services.AddSingleton(new WorkerApiClient(_http, _context.WrappedOptions));
        _provider = services.BuildServiceProvider();
        _repository = _provider.GetRequiredService<RunRepository>();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _runtime.Dispose();
        _http.Dispose();
        _transport.Dispose();
        _timeout.Dispose();
        _context.Dispose();
    }

    /// <summary>One run whose model orders videos and then answers. The first order of a chat is repeated after the guide.</summary>
    private async Task<ArtifactDescriptor[]> RunAsync(string session, object arguments, bool project = true, string[]? attached = null)
    {
        _run = (await _repository.CreateAsync(new(MissumAiProtocol.Version, RunMode.General, [new("user", [new("text", Text: "Mach ein Video.")])],
            ClientCapabilities: ["subagents"], AllowedServerTools: ["video.generate"], UploadIds: attached, WorkspacePath: project ? "C:/projekt" : null,
            PreferredGeneralModelId: ImageOrderTests.Model, PreferredVideoModelId: Fake.Filmer, SessionId: session, ContextProfileVersion: "compact-v1"), null)).Snapshot.RunId;
        var order = ImageOrderTests.Calls(new LmToolCall("call-" + session, "video.generate", JsonSerializer.SerializeToElement(arguments)));
        _transport.Responses.Enqueue(order);
        _transport.Responses.Enqueue(order);
        _transport.Responses.Enqueue(ImageOrderTests.Text("Fertig."));
        await _provider.GetRequiredService<RunProcessor>().ProcessAsync(_run, _timeout.Token);
        Assert.Equal(RunState.Completed, (await _repository.GetAsync(_run))!.State);
        // Neither raw videos nor single pictures stay behind in the folder of the media worker.
        Assert.Empty(Directory.EnumerateFiles(_context.Options.WorkerArtifactDirectory, "*", SearchOption.AllDirectories));
        return [.. (await _repository.GetEventsAfterAsync(_run, 0)).Where(static item => item.Type == RunEventTypes.ArtifactCreated)
            .Select(static item => item.Data.Deserialize<ArtifactDescriptor>(MissumAiProtocol.CreateJsonOptions())!)];
    }

    private JsonElement[] Ordered => [.. _transport.Order.GetProperty("videos").EnumerateArray()];
    private int Unloads => _transport.Steps.Count(static step => step == "unload");
    private static (int, int, int) Shape(JsonElement order) =>
        (order.GetProperty("width").GetInt32(), order.GetProperty("height").GetInt32(), order.GetProperty("frames").GetInt32());

    [Fact]
    public async Task TheGuideComesBeforeTheFirstVideoAndTheAgentGoesOnWithTheFinishedFile()
    {
        var video = Assert.Single(await RunAsync("video", new { prompt = "A fox runs through snow", name = "fuchs", seconds = 4 }, project: false));

        // The first call only brings the guide; its repetition makes the video, for which the language model makes room.
        Assert.Equal(["turn", "turn", "save", "unload", "draw", "load", "turn"], _transport.Steps);
        Assert.Contains("MISSUM_VIDEO_SKILL_V1", _transport.LastBody, StringComparison.Ordinal);
        Assert.Equal(Fake.Filmer, _transport.DrawnWith);
        var order = Assert.Single(Ordered);
        Assert.Equal((1280, 704, 97), Shape(order));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (order.GetProperty("startImage").ValueKind, order.GetProperty("seed").ValueKind));
        var encoded = Assert.Single(_transport.Encoded);
        Assert.Equal((1280, 720, true), (encoded.GetProperty("width").GetInt32(), encoded.GetProperty("height").GetInt32(), encoded.GetProperty("sound").GetBoolean()));

        var step = Assert.Single(await _repository.GetEventsAfterAsync(_run, 0), static item => item.Type == RunEventTypes.ServerToolCompleted).Data;
        Assert.Equal(("video.generate", true), (step.GetProperty("tool").GetString(), step.GetProperty("success").GetBoolean()));
        Assert.Equal((step.GetProperty("toolCallId").GetString(), "video/mp4", "fuchs.mp4"), (video.StepId, video.MediaType, video.FileName));
        Assert.Equal(("7", "5.04"), (video.Metadata!["seed"], video.Metadata["durationSeconds"]));
        // Without a project the model names the video by its id.
        Assert.Contains(video.ArtifactId, _transport.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheScenesOfAFilmAreDrawnWithOneLoadAndJoined()
    {
        var files = await RunAsync("film", new
        {
            prompt = "35 mm film look", name = "hafen-film", join = FirstAndSecond,
            videos = new object[]
            {
                new { prompt = "A harbour at dawn", name = "hafen-1", format = "9:16", seconds = 10 },
                new { prompt = "unmöglich", name = "fehler" },
                new { prompt = "The boat leaves", name = "hafen-2", startImage = "hafen-1", sound = false },
            },
        });
        Assert.Equal((1, 1), (_transport.Drawn, Unloads));
        var orders = Ordered;
        Assert.Equal(["A harbour at dawn\n35 mm film look", "unmöglich\n35 mm film look", "The boat leaves\n35 mm film look"],
            orders.Select(static order => order.GetProperty("prompt").GetString()!));
        // The continuation starts with the last frame of the first video and keeps its shape.
        Assert.Equal(0, orders[2].GetProperty("startImage").GetInt32());
        Assert.Equal([(704, 1280, 241), (1280, 704, 121), (704, 1280, 121)], orders.Select(Shape));
        Assert.Empty(_transport.Stills);
        Assert.Equal(["hafen-1.mp4", "hafen-2.mp4", "hafen-film.mp4"], files.Select(static file => file.FileName));
        Assert.Equal([1, 1, 2], _transport.Encoded.Select(static item => item.GetProperty("sources").GetArrayLength()));
        Assert.Equal([true, false, true], _transport.Encoded.Select(static item => item.GetProperty("sound").GetBoolean()));
        Assert.Contains("2 von 3 Videos", _transport.LastBody, StringComparison.Ordinal);
        foreach (var file in files) Assert.Contains(file.Metadata!["projectPath"], _transport.LastBody, StringComparison.Ordinal);
        Assert.StartsWith("assets/videos/hafen-film-", files[2].Metadata!["projectPath"], StringComparison.Ordinal);

        // Continued after a restart, only what is missing is drawn, and the film is not joined again.
        var order = Assert.Single(await _repository.GetEventsAfterAsync(_run, 0), static item => item.Type == RunEventTypes.ServerToolStarted).Data;
        var again = await _provider.GetRequiredService<RunProcessor>().DrawVideosAsync(order.GetProperty("arguments"), _run,
            order.GetProperty("toolCallId").GetString()!, (await _repository.GetRequestAsync(_run))!, 4, [], _timeout.Token);
        Assert.StartsWith("unmöglich", Assert.Single(Ordered).GetProperty("prompt").GetString(), StringComparison.Ordinal);
        Assert.Equal((3, 3), (again.Artifacts.Count, _transport.Encoded.Count));
        // A model that sees pictures gets the frames of both videos, not those of the film made of them.
        Assert.Equal(["hafen-1.mp4", "hafen-2.mp4"], again.Pictures!.Select(static picture => picture.Name));

        // Joining existing videos needs no model. A part that is not there names itself.
        var (drawn, parts) = (_transport.Drawn, files[..2].Select(static file => file.Metadata!["projectPath"]).ToArray());
        var joined = Assert.Single(await RunAsync("join", new { join = parts, name = "neu" }));
        Assert.Equal((drawn, 2), (_transport.Drawn, _transport.Encoded[^1].GetProperty("sources").GetArrayLength()));
        Assert.StartsWith("assets/videos/neu-", joined.Metadata!["projectPath"], StringComparison.Ordinal);
        Assert.Equal((720, 1280), (_transport.Encoded[^1].GetProperty("width").GetInt32(), _transport.Encoded[^1].GetProperty("height").GetInt32()));
        var single = Assert.Single(await RunAsync("incomplete", new
        {
            join = true, videos = new object[] { new { prompt = "A gull", name = "moewe" }, new { prompt = "unmöglich", name = "sturm" } },
        }));
        Assert.Equal("moewe.mp4", single.FileName);
        Assert.Contains("weil Teile fehlen: sturm", _transport.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AVideoThatBreaksOffCostsOnlyItself()
    {
        // The first video is complete, of the second one only half has arrived.
        _transport.BreaksAfter = 5;
        var kept = Assert.Single(await RunAsync("broken", new { videos = new object[] { new { prompt = "A fox", name = "fuchs" }, new { prompt = "A badger", name = "dachs" } } }));
        Assert.Equal("fuchs.mp4", kept.FileName);
        Assert.Contains("1 von 2 Videos", _transport.LastBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task APictureOrTheEndOfAVideoIsTheFirstFrame()
    {
        var uploads = _provider.GetRequiredService<UploadService>();
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Fake.Photo));
        var photo = (await uploads.CreateAsync(new("hafen.jpg", "image/jpeg", Fake.Photo.Length, hash))).UploadId;
        using (var stream = new MemoryStream(Fake.Photo, writable: false)) await uploads.PutChunkAsync(photo, 0, stream, hash);
        await uploads.CompleteAsync(photo);

        // A mistyped id means the one attached picture. The video keeps its shape (3:2).
        var video = Assert.Single(await RunAsync("photo", new { prompt = "The boat rocks", name = "boot", startImage = photo[..^1] + "?" }, attached: [photo]));
        var order = Assert.Single(Ordered);
        Assert.Equal(Fake.Photo, order.GetProperty("startImage").GetBytesFromBase64());
        Assert.Equal((1088, 704, 121), Shape(order));
        Assert.Equal((1080, 720), (_transport.Encoded[^1].GetProperty("width").GetInt32(), _transport.Encoded[^1].GetProperty("height").GetInt32()));
        Assert.Equal([false, false], _transport.Stills.Select(static still => still.GetProperty("video").GetBoolean()));
        Assert.Equal((1088, 704), (_transport.Stills[1].GetProperty("width").GetInt32(), _transport.Stills[1].GetProperty("height").GetInt32()));

        // An earlier video goes on under its project path, also in another shape.
        await RunAsync("goes-on", new { prompt = "It leaves", name = "abfahrt", startImage = video.Metadata!["projectPath"], format = "1:1", endImage = photo }, attached: [photo]);
        Assert.Equal([true, false, false, false], _transport.Stills.Skip(2).Select(static still => still.GetProperty("video").GetBoolean()));
        Assert.Equal((704, 704, 121), Shape(Assert.Single(Ordered)));
        Assert.Equal(JsonValueKind.String, Ordered[0].GetProperty("endImage").ValueKind);

        // What cannot be found costs no model change, and the model reads how to name it.
        var unloads = Unloads;
        Assert.Empty(await RunAsync("missing", new { prompt = "It moves", startImage = "assets/images/fehlt.png" }));
        Assert.Equal(unloads, Unloads);
        Assert.Contains("video.reference_missing", _transport.LastBody, StringComparison.Ordinal);
        Assert.Contains("den Pfad des Bildes oder Videos im Projekt", _transport.LastBody, StringComparison.Ordinal);
        Assert.Empty(await RunAsync("order", new { videos = new object[] { new { prompt = "b", name = "b", startImage = "a" }, new { prompt = "a", name = "a" } } }));
        Assert.Contains("video.reference_order", _transport.LastBody, StringComparison.Ordinal);
    }
}
