using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class ProjectImageFilesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 14, 5, 9, TimeSpan.Zero);

    [Theory]
    [InlineData(null, "Ein sonniges Café am Hafen mit Möwen", "sonniges-cafe-am-hafen-moewen")]
    [InlineData("Sommerfest Plakat", "egal", "sommerfest-plakat")]
    [InlineData(null, "!!!", "bild")]
    public void SlugsAreReadableAscii(string? name, string prompt, string expected) =>
        Assert.Equal(expected, ProjectImageFiles.Slug(name, prompt));

    [Fact]
    public void EveryImageGetsItsOwnReadableProjectPath()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string Next(object order, int number) => ProjectImageFiles.Next(JsonSerializer.SerializeToElement(order), number, Now, used);

        Assert.Equal("assets/images/fuchs-20261129-140509.png", Next(new { prompt = "Ein Fuchs", name = "fuchs" }, 0));
        Assert.Equal("assets/images/fuchs-20261129-140509-2.png", Next(new { prompt = "Noch ein Fuchs", name = "Fuchs" }, 0));
        Assert.Equal("assets/images/turm-20261129-140509-1.png", Next(new { prompt = "x", name = "turm", count = 2 }, 0));
        Assert.Equal("assets/images/turm-20261129-140509-2.png", Next(new { prompt = "x", name = "turm", count = 2 }, 1));
    }

    [Fact]
    public void ABatchSharesItsSettingsAndStyle()
    {
        var batch = JsonSerializer.SerializeToElement(new
        {
            prompt = "Aquarell", format = "1:1", filter = "warm",
            images = new object[] { new { prompt = "Ein Fuchs", name = "fuchs" }, new { prompt = "Ein Dachs", name = "dachs", format = "16:9", count = 2 } },
        });
        var orders = ImageSettings.Orders(batch);
        Assert.Equal(["Ein Fuchs\nAquarell", "Ein Dachs\nAquarell"], orders.Select(static order => order.GetProperty("prompt").GetString()!));
        Assert.Equal([new("1:1", Filter: "warm"), new("16:9", Filter: "warm")], orders.Select(ImageSettings.FromArguments));
        Assert.Equal("3 Bilder: fuchs, dachs", ImageSettings.DescribeOrder(batch));
        var single = JsonSerializer.SerializeToElement(new { prompt = "Ein Fuchs" });
        Assert.Equal(single.GetRawText(), Assert.Single(ImageSettings.Orders(single)).GetRawText());
    }

    [Fact]
    public void SettingsShapeTheGenerationAndTravelAsMetadata()
    {
        var settings = ImageSettings.FromArguments(JsonSerializer.SerializeToElement(
            new { prompt = "Ein Hafen", format = "16:9", resolution = 2048, upscale = 2, filter = "sepia" }));
        Assert.Equal(new ImageSettings("16:9", 2048, 2, "sepia"), settings);
        Assert.Equal((1536, 896), settings.GenerationSize());
        Assert.Equal((576, 1024), new ImageSettings("9:16").GenerationSize());
        Assert.Equal((1024, 1024), new ImageSettings().GenerationSize());
        static (int, int) Ordered(object arguments) => ImageSettings.GenerationSizeOf(JsonSerializer.SerializeToElement(arguments));
        // A small size stays small when the model also names the format.
        Assert.Equal((256, 256), Ordered(new { width = 256, height = 256, format = "1:1" }));
        Assert.Equal((768, 448), Ordered(new { width = 768, height = 768, format = "16:9" }));
        Assert.Equal((512, 320), Ordered(new { width = 512, height = 320 }));
        Assert.Equal((1024, 1024), Ordered(new { width = 256, height = 256, resolution = 1024 }));
        Assert.Equal((1024, 1024), Ordered(new { format = "1:1" }));
        // An edit keeps the aspect ratio of its source picture, as large as the image model draws.
        static (int, int) Edited(int width, int height, object arguments) =>
            ImageSettings.GenerationSizeOf(JsonSerializer.SerializeToElement(arguments), (width, height));
        Assert.Equal((1536, 1152), Edited(4032, 3024, new { }));
        Assert.Equal((1472, 832), Edited(3840, 2160, new { }));
        Assert.Equal((832, 1472), Edited(1080, 1920, new { }));
        Assert.Equal((1024, 1024), Edited(300, 300, new { }));
        Assert.Equal((1536, 1536), Edited(3840, 2160, new { format = "1:1" }));
        Assert.Equal((512, 320), Edited(3840, 2160, new { width = 512, height = 320 }));
        // What the model and the user read is the size of the saved file, not the size the image model draws.
        Assert.Equal((4096, 2304), settings.SavedSize(1536, 896));
        Assert.Equal((4096, 4096), new ImageSettings("1:1", 4096).SavedSize(1536, 1536));
        Assert.Equal((819, 1024), new ImageSettings("4:5").SavedSize(832, 1024));
        Assert.Equal((512, 320), new ImageSettings().SavedSize(512, 320));
        Assert.Equal("hafen, 4096 × 2304", ImageSettings.DescribeOrder(JsonSerializer.SerializeToElement(
            new { prompt = "Ein Hafen", name = "hafen", format = "16:9", resolution = 2048, upscale = 2 })));
        Assert.True(settings.NeedsPostProcessing);
        Assert.False(new ImageSettings(Resolution: 1024).NeedsPostProcessing);
        Assert.Equal("Format 16:9 · Auflösung 2048 px · Upscale 2× · Filter Sepia", settings.Describe());
        Assert.Equal(settings, ImageSettings.FromMetadata(settings.Metadata()));
    }

    [Fact]
    public void ImageToolAcceptsAName()
    {
        var catalog = new AgentToolCatalog();
        var request = new RunRequest(MissumAiProtocol.Version, RunMode.Coding, [new RunMessage("user", [new ContentPart("text", "Test")])],
            ClientCapabilities: ["coding", "workspace"]) with { AllowedServerTools = ["image.generate"] };
        var tool = catalog.Resolve("image.generate", catalog.GetAvailableTools(request));
        catalog.Validate(tool, JsonSerializer.SerializeToElement(new { prompt = "Leuchtturm", name = "leuchtturm" }));
        Assert.Throws<ArgumentException>(() => catalog.Validate(tool, JsonSerializer.SerializeToElement(new { prompt = "x", name = "" })));
        catalog.Validate(tool, JsonSerializer.SerializeToElement(new { prompt = "x", format = "16:9", resolution = 4096, upscale = 2, filter = "warm" }));
        Assert.Throws<ArgumentException>(() => catalog.Validate(tool, JsonSerializer.SerializeToElement(new { prompt = "x", format = "5:4" })));
        // Several images are one order, and the tool says so before the model calls it.
        catalog.Validate(tool, JsonSerializer.SerializeToElement(new { filter = "warm", images = new[] { new { prompt = "Fuchs", name = "fuchs" }, new { prompt = "Dachs", name = "dachs" } } }));
        var wrong = Assert.Throws<ArgumentException>(() => catalog.Validate(tool, JsonSerializer.SerializeToElement(
            new { images = new object[] { new { prompt = "Fuchs", name = "fuchs" }, new { name = "dachs" } } })));
        Assert.Contains("Bild 2", wrong.Message, StringComparison.Ordinal);
        Assert.Contains("Die Modelle wechseln dann nur einmal", tool.Description, StringComparison.Ordinal);
        // Image models only understand German in part: a German "Igel" does not become a hedgehog.
        Assert.Contains("Schreibe jeden prompt auf Englisch", tool.Description, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Object, tool.Schema.GetProperty("properties").GetProperty("images").GetProperty("items").ValueKind);
        // image.edit is offered with a project folder and the client's image.edit capability.
        var withEdit = request with { ClientCapabilities = ["coding", "workspace", "image.edit"] };
        Assert.Contains(catalog.GetAvailableTools(withEdit), static spec => spec.Name == WorkspaceTools.ImageEdit);
        Assert.DoesNotContain(catalog.GetAvailableTools(request), static spec => spec.Name == WorkspaceTools.ImageEdit);
    }
}
