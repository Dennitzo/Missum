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
    public void SettingsShapeTheGenerationAndTravelAsPromptLineAndMetadata()
    {
        var settings = ImageSettings.FromChoices(new Dictionary<string, string>
        {
            ["format"] = "16:9", ["resolution"] = "2048 px", ["upscale"] = "2×", ["filter"] = "Sepia",
        });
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
        Assert.True(settings.NeedsPostProcessing);
        Assert.False(new ImageSettings(Resolution: 1024).NeedsPostProcessing);
        var line = settings.ToPromptLine();
        Assert.Equal("[Bild: Format 16:9 · Auflösung 2048 px · Upscale 2× · Filter Sepia]", line);
        var (parsed, prompt) = ImageSettings.FromPrompt(line + "\nLeuchtturm bei Nacht");
        Assert.Equal(settings, parsed);
        Assert.Equal("Leuchtturm bei Nacht", prompt);
        Assert.Equal((new ImageSettings(), "Nur ein Prompt"), ImageSettings.FromPrompt("Nur ein Prompt"));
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
