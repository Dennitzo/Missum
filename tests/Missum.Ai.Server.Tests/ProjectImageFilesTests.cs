using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.Ai.Server.Core.Runs;

namespace Missum.Ai.Server.Tests;

public sealed class ProjectImageFilesTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 14, 5, 9, TimeSpan.Zero);

    private static ArtifactDescriptor Artifact(string file) =>
        new(Guid.NewGuid().ToString("N"), file, "image/png", 10, "abc", Now, Now.AddDays(1));

    [Theory]
    [InlineData(null, "Ein sonniges Café am Hafen mit Möwen", "sonniges-cafe-am-hafen-moewen")]
    [InlineData("Sommerfest Plakat", "egal", "sommerfest-plakat")]
    [InlineData(null, "!!!", "bild")]
    public void SlugsAreReadableAscii(string? name, string prompt, string expected) =>
        Assert.Equal(expected, ProjectImageFiles.Slug(name, prompt));

    [Fact]
    public void ImagesGetProjectPathsInTheResultAndMetadata()
    {
        var result = new AgentToolExecutionResult(JsonSerializer.SerializeToElement(new { provider = "sd" }),
            [Artifact("a1b2.png"), Artifact("c3d4.png")]);
        var arguments = JsonSerializer.SerializeToElement(new { prompt = "Leuchtturm bei Nacht", name = "leuchtturm" });

        var assigned = ProjectImageFiles.Assign(result, arguments, Now);

        Assert.Equal(["assets/images/leuchtturm-20261129-140509-1.png", "assets/images/leuchtturm-20261129-140509-2.png"],
            assigned.Artifacts.Select(static artifact => artifact.Metadata![ProjectImageFiles.MetadataKey]));
        Assert.Equal("sd", assigned.Result.GetProperty("provider").GetString());
        Assert.Equal(2, assigned.Result.GetProperty("projectFiles").GetArrayLength());
        Assert.Contains("Missum-Cache", assigned.Result.GetProperty("projectNote").GetString(), StringComparison.Ordinal);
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
        // image.edit is offered with a project folder and the client's image.edit capability.
        var withEdit = request with { ClientCapabilities = ["coding", "workspace", "image.edit"] };
        Assert.Contains(catalog.GetAvailableTools(withEdit), static spec => spec.Name == WorkspaceTools.ImageEdit);
        Assert.DoesNotContain(catalog.GetAvailableTools(request), static spec => spec.Name == WorkspaceTools.ImageEdit);
    }
}
