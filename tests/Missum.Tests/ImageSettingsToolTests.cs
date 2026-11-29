using System.Text.Json;
using Missum.Ai.Contracts;
using Missum.App.Services;
using SkiaSharp;

namespace Missum.Tests;

public sealed class ImageSettingsToolTests
{
    private static string NewProjectWithImage(int width, int height, SKColor colour)
    {
        var workspace = Directory.CreateTempSubdirectory("missum-image-edit-").FullName;
        Directory.CreateDirectory(Path.Combine(workspace, "assets", "images"));
        using var bitmap = new SKBitmap(width, height);
        bitmap.Erase(colour);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Path.Combine(workspace, "assets", "images", "hafen-20261129-140509.png"), data.ToArray());
        return workspace;
    }

    /// <summary>A virus scanner may hold a freshly written image for a moment.</summary>
    private static void DeleteProject(string workspace)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { Directory.Delete(workspace, recursive: true); return; }
            catch (IOException) when (attempt < 20) { Thread.Sleep(100); }
            catch (UnauthorizedAccessException) when (attempt < 20) { Thread.Sleep(100); }
        }
    }

    [Fact]
    public void ImageEditWritesANewVersionWithFormatUpscaleAndFilter()
    {
        var workspace = NewProjectWithImage(400, 300, new SKColor(200, 40, 40));
        try
        {
            var args = JsonSerializer.SerializeToElement(new { path = "assets/images/hafen-20261129-140509.png", format = "1:1", upscale = 2, filter = "grayscale" });
            WorkspaceTools.Validate(WorkspaceTools.ImageEdit, args);
            var result = JsonSerializer.SerializeToElement(WorkspaceToolService.EditImage(args, workspace));
            Assert.Equal("assets/images/hafen-1x1-2x-grayscale.png", result.GetProperty("path").GetString());
            Assert.Equal(600, result.GetProperty("width").GetInt32());
            Assert.Equal(600, result.GetProperty("height").GetInt32());
            using var edited = SKBitmap.Decode(Path.Combine(workspace, "assets", "images", "hafen-1x1-2x-grayscale.png"));
            var pixel = edited.GetPixel(300, 300);
            Assert.Equal(pixel.Red, pixel.Green);
            Assert.Equal(pixel.Green, pixel.Blue);
            // The original stays, a second edit gets its own file.
            Assert.True(File.Exists(Path.Combine(workspace, "assets", "images", "hafen-20261129-140509.png")));
            var again = JsonSerializer.SerializeToElement(WorkspaceToolService.EditImage(args, workspace));
            Assert.Equal("assets/images/hafen-1x1-2x-grayscale-2.png", again.GetProperty("path").GetString());
        }
        finally { DeleteProject(workspace); }
    }

    [Fact]
    public void ImageEditNeedsASettingAndStaysInTheProject()
    {
        Assert.Throws<ArgumentException>(() => WorkspaceTools.Validate(WorkspaceTools.ImageEdit,
            JsonSerializer.SerializeToElement(new { path = "a.png" })));
        Assert.Throws<ArgumentException>(() => WorkspaceTools.Validate(WorkspaceTools.ImageEdit,
            JsonSerializer.SerializeToElement(new { path = "a.png", filter = "vintage" })));
        var workspace = NewProjectWithImage(10, 10, SKColors.White);
        try
        {
            Assert.ThrowsAny<Exception>(() => WorkspaceToolService.EditImage(
                JsonSerializer.SerializeToElement(new { path = "../outside.png", upscale = 2 }), workspace));
        }
        finally { DeleteProject(workspace); }
    }

    [Fact]
    public void ResolutionSetsTheLongestEdgeAndUpscaleMultipliesIt()
    {
        Assert.Equal((2048, 1152), ImageSettingsProcessor.TargetSize(1536, 864, new ImageSettings(Resolution: 2048)));
        Assert.Equal((3072, 1728), ImageSettingsProcessor.TargetSize(1536, 864, new ImageSettings(Upscale: 2)));
        Assert.Equal((8192, 4608), ImageSettingsProcessor.TargetSize(1536, 864, new ImageSettings(Resolution: 4096, Upscale: 4)));
        Assert.Equal(new SKRectI(50, 0, 350, 300), ImageSettingsProcessor.CropArea(400, 300, "1:1"));
    }

    [Fact]
    public void ImagesFromThePlusMenuGetAReadableProjectName() =>
        Assert.Equal("assets/images/leuchtturm-nacht-20261129-140509.png",
            ProjectImageStore.PathFor("Ein Leuchtturm in der Nacht", new DateTimeOffset(2026, 11, 29, 14, 5, 9, TimeSpan.Zero)));
}
