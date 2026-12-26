using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Models;
using Missum.Ai.Server.Core.Runs;
using Missum.Ai.Server.Core.Workers;

namespace Missum.Ai.Server.Tests;

public sealed class VideoSettingsTests
{
    private static readonly string[] TwoFiles = ["assets/videos/a.mp4", "assets/videos/b.mp4"];
    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);
    private static VideoSettings Read(object order, (int, int)? source = null) => VideoSettings.FromArguments(Json(order), source);

    [Fact]
    public void SizesAreExactInTheFileAndRoundForTheModel()
    {
        var plain = Read(new { prompt = "x" });
        Assert.Equal((1280, 720, 5, true, null), (plain.Width, plain.Height, plain.Seconds, plain.Sound, plain.Note));
        Assert.Equal((121, (1280, 704)), (plain.Frames, plain.DrawnSize));
        Assert.Equal((1080, 1920), (Read(new { format = "9:16", resolution = 1080 }).Width, Read(new { format = "9:16", resolution = 1080 }).Height));
        Assert.Equal((1088, 1920), Read(new { format = "9:16", resolution = 1080 }).DrawnSize);
        Assert.Equal((720, 900), (Read(new { format = "4:5" }).Width, Read(new { format = "4:5" }).Height));
        Assert.False(Read(new { sound = false }).Sound);
        // A video that starts with a picture has its shape, unless the order names another one.
        Assert.Equal((960, 720), (Read(new { }, (4032, 3024)).Width, Read(new { }, (4032, 3024)).Height));
        Assert.Equal((720, 720), (Read(new { format = "1:1" }, (4032, 3024)).Width, Read(new { format = "1:1" }, (4032, 3024)).Height));
        // Every size and length the model can be asked for keeps the steps it needs.
        foreach (var format in VideoSettings.Formats)
            foreach (var resolution in VideoSettings.Resolutions)
                foreach (var seconds in new[] { 1, 2.5, 7, 20 })
                {
                    var settings = Read(new { format, resolution, seconds });
                    Assert.True(settings is { Note: null } && settings.Width % 2 == 0 && settings.Height % 2 == 0, format);
                    Assert.True(settings.DrawnSize is { Width: >= 256 and <= 2560, Height: >= 256 and <= 2560 } drawn && drawn.Width % 64 == 0 && drawn.Height % 64 == 0, format);
                    Assert.True(settings.Frames % 8 == 1 && Math.Abs(settings.Frames / 24.0 - seconds) < 0.25);
                }
    }

    [Fact]
    public void OrdersOutsideTheLimitsAreAdjustedAndSaySo()
    {
        var settings = Read(new { seconds = "45 s", resolution = "2160p", format = "Kino" });
        Assert.Equal((20, 1920, 1080), (settings.Seconds, settings.Width, settings.Height));
        foreach (var word in new[] { "45", "20 s", "join", "2160", "1080", "Kino" }) Assert.Contains(word, settings.Note, StringComparison.Ordinal);
        Assert.Equal((1, 576), (Read(new { seconds = 0, resolution = 480 }).Seconds, Read(new { seconds = 0, resolution = 480 }).Height));
        Assert.Equal((1680, 720), (Read(new { format = "32:9" }).Width, Read(new { format = "32:9" }).Height));
        Assert.Equal((1280, 720, null), (Read(new { format = "1.7778", seconds = "5" }).Width, Read(new { format = "1.7778" }).Height, Read(new { format = "1.7778" }).Note));
    }

    [Fact]
    public void AListSharesItsSettingsAndJoinNamesTheFilm()
    {
        var film = Json(new
        {
            prompt = "35 mm", resolution = 576, name = "hafen", join = true,
            videos = new object[] { new { prompt = "Dawn", name = "morgen" }, new { prompt = "Noon", name = "mittag", resolution = 720 } },
        });
        var orders = VideoSettings.Orders(film);
        Assert.Equal(["Dawn\n35 mm", "Noon\n35 mm"], orders.Select(static order => order.GetProperty("prompt").GetString()!));
        Assert.Equal([576, 720], orders.Select(static order => VideoSettings.FromArguments(order).Height));
        Assert.Equal(["morgen", "mittag"], VideoSettings.Parts(film));
        Assert.Equal("2 Videos: morgen, mittag, dazu hafen aus 2 Videos", VideoSettings.DescribeOrder(film));
        var join = Json(new { join = TwoFiles, name = "neu" });
        Assert.Empty(VideoSettings.Orders(join));
        Assert.Equal("neu aus 2 Videos", VideoSettings.DescribeOrder(join));
        Assert.Equal("fuchs, 5 s, 1280 × 720", VideoSettings.DescribeOrder(Json(new { prompt = "A fox", name = "fuchs" })));
        Assert.Equal("fuchs, 7,5 s, nach Startbild", VideoSettings.DescribeOrder(Json(new { prompt = "A fox", name = "fuchs", seconds = 7.5, startImage = "x" })));
        var now = new DateTimeOffset(2026, 11, 29, 14, 5, 9, TimeSpan.Zero);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("assets/videos/hafen-am-morgen-20261129-140509.mp4", ProjectVideoFiles.Next("Hafen am Morgen", "x", now, used));
        Assert.Equal("assets/videos/hafen-am-morgen-20261129-140509-2.mp4", ProjectVideoFiles.Next("hafen-am-morgen", "x", now, used));
    }

    [Fact]
    public void OnlyAnOrderNobodyCanUnderstandIsRefused()
    {
        var catalog = new AgentToolCatalog();
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new("user", [new("text", Text: "Mach ein Video.")])],
            ClientCapabilities: ["coding", "workspace"], AllowedServerTools: ["video.generate"]);
        var tool = catalog.Resolve("video.generate", catalog.GetAvailableTools(request));
        foreach (var order in new object[]
                 {
                     new { prompt = "A fox", seconds = 45, resolution = 2160, format = "Kino" },
                     new { videos = new object[] { new { prompt = "A fox", name = "a" }, new { prompt = "It runs", startImage = "a" } }, join = true, name = "film" },
                     new { join = TwoFiles },
                 }) catalog.Validate(tool, Json(order));
        foreach (var (order, reason) in new (object, string)[]
                 {
                     (new { name = "x" }, "video.generate braucht prompt"), (new { videos = "A fox" }, "Liste von Videoaufträgen"),
                     (new { prompt = "A fox", join = "a.mp4" }, "join muss eine Liste sein"),
                     (new { videos = new object[] { new { prompt = "A fox" }, new { prompt = "A badger", length = 5 } } }, "Video 2: Unbekannte Angabe length"),
                 }) Assert.Contains(reason, Assert.Throws<ArgumentException>(() => catalog.Validate(tool, Json(order))).Message, StringComparison.Ordinal);
        // The compact text the app's runs read names the same tool and arguments.
        var compact = ModelRuntimeClient.PrepareTransportTools("coding/qwen", [new(tool.Name, tool.Description, tool.Schema, ToolContextProfiles.Current)])[0].GetProperty("function");
        Assert.StartsWith("Videos mit Ton erzeugen", compact.GetProperty("description").GetString(), StringComparison.Ordinal);
        Assert.Equal(tool.Schema.GetProperty("properties").EnumerateObject().Select(static item => item.Name),
            compact.GetProperty("parameters").GetProperty("properties").EnumerateObject().Select(static item => item.Name));
    }

    [Fact]
    public void TheWaitingStepSaysWhatIsHappening()
    {
        static string Text(string phase, int video = 1, int count = 1, int step = 0, int steps = 0) =>
            new ImageDrawingProgress(phase, video, count, step, steps, Video: true).Describe();
        Assert.Contains("Video", Text("drawing", 2, 3, 4, 11), StringComparison.Ordinal);
        Assert.Contains("2 von 3", Text("drawing", 2, 3, 4, 11), StringComparison.Ordinal);
        foreach (var phase in new[] { "installing", "waiting", "loading", "drawing", "finishing", "encoding", "joining" })
        {
            Assert.DoesNotContain("Bild wird", Text(phase), StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(Text(phase)));
        }
    }
}
