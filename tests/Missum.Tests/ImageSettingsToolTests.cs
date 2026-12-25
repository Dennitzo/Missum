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
    public void ImageEditTakesAnAttachedImageInsteadOfAProjectFile()
    {
        static JsonElement Call(object arguments) => JsonSerializer.SerializeToElement(arguments);
        const string upload = "upload-587dac526c9f4148b6236e946cdf2fea";
        Assert.Equal(upload, WorkspaceTools.AttachedImage(Call(new { uploadId = upload, filter = "sepia" })));
        Assert.Equal(upload, WorkspaceTools.AttachedImage(Call(new { path = upload, filter = "sepia" })));
        Assert.Null(WorkspaceTools.AttachedImage(Call(new { path = "upload-plakat.png", filter = "sepia" })));
        WorkspaceTools.Validate(WorkspaceTools.ImageEdit, Call(new { uploadId = upload, filter = "sepia" }));
        Assert.Throws<ArgumentException>(() => WorkspaceTools.Validate(WorkspaceTools.ImageEdit, Call(new { filter = "sepia" })));

        var workspace = NewProjectWithImage(400, 300, SKColors.Blue);
        try
        {
            // The downloaded original has no extension and never becomes a project file itself.
            var original = Path.Combine(workspace, "missum-edit-download");
            File.Move(Path.Combine(workspace, "assets", "images", "hafen-20261129-140509.png"), original);
            var saved = JsonSerializer.SerializeToElement(WorkspaceToolService.EditImage(
                Call(new { uploadId = upload, name = "mein hafen", format = "1:1", upscale = 2 }), workspace, original));
            Assert.Equal("assets/images/mein-hafen-1x1-2x.png", saved.GetProperty("path").GetString());
            Assert.Equal((600, 600), (saved.GetProperty("width").GetInt32(), saved.GetProperty("height").GetInt32()));
            Assert.Equal("Anhang", saved.GetProperty("source").GetString());
            Assert.Contains("uploadId", Assert.Throws<FileNotFoundException>(() => WorkspaceToolService.EditImage(
                Call(new { path = "mein-foto.png", upscale = 2 }), workspace)).Message, StringComparison.Ordinal);
        }
        finally { DeleteProject(workspace); }
    }

    [Fact]
    public void ResolutionSetsTheLongestEdgeAndUpscaleMultipliesIt()
    {
        Assert.Equal((2048, 1152), new ImageSettings(Resolution: 2048).TargetSize(1536, 864));
        Assert.Equal((3072, 1728), new ImageSettings(Upscale: 2).TargetSize(1536, 864));
        Assert.Equal((8192, 4608), new ImageSettings(Resolution: 4096, Upscale: 4).TargetSize(1536, 864));
        Assert.Equal(new SKRectI(50, 0, 350, 300), ImageSettingsProcessor.CropArea(400, 300, "1:1"));
    }

    private static SKBitmap Edited(SKBitmap source, ImageSettings settings, SKEncodedImageFormat format = SKEncodedImageFormat.Png)
    {
        var folder = Directory.CreateTempSubdirectory("missum-image-settings-").FullName;
        try
        {
            var (input, output) = (Path.Combine(folder, "in.png"), Path.Combine(folder, "out.png"));
            using (var image = SKImage.FromBitmap(source))
            using (var data = image.Encode(format, 100)) File.WriteAllBytes(input, data.ToArray());
            ImageSettingsProcessor.Apply(input, output, settings);
            return SKBitmap.Decode(File.ReadAllBytes(output));
        }
        finally { DeleteProject(folder); }
    }

    [Theory]
    [InlineData("grayscale")]
    [InlineData("sepia")]
    [InlineData("warm")]
    [InlineData("cool")]
    [InlineData("contrast")]
    [InlineData("soft")]
    public void EveryFilterKeepsTheBordersOpaqueAndGreysNearTheirBrightness(string filter)
    {
        using var source = new SKBitmap(1800, 1200);
        source.Erase(new SKColor(128, 128, 128));
        using var edited = Edited(source, new ImageSettings(Filter: filter));
        Assert.Equal((1800, 1200), (edited.Width, edited.Height));
        foreach (var pixel in new[] { edited.GetPixel(0, 0), edited.GetPixel(1799, 600), edited.GetPixel(900, 600) })
        {
            Assert.Equal(255, pixel.Alpha);
            // Sepia brightens by design (its rows add up to 1.35); the others stay close to the middle grey.
            Assert.InRange(pixel.Red, 110, filter == "sepia" ? 180 : 150);
        }
        if (filter == "contrast")
        {
            source.Erase(new SKColor(200, 60, 128));
            using var stronger = Edited(source, new ImageSettings(Filter: filter));
            var pixel = stronger.GetPixel(900, 600);
            Assert.True(pixel.Red > 210 && pixel.Green < 50, pixel.ToString());
        }
    }

    /// <summary>A phone stores a portrait photo lying on its side with a note how to turn it (EXIF orientation 6).</summary>
    [Fact]
    public void APhotoWithATurnNoteStaysUpright()
    {
        var folder = Directory.CreateTempSubdirectory("missum-image-settings-").FullName;
        try
        {
            using var lying = new SKBitmap(400, 300);
            lying.Erase(SKColors.Blue);
            using (var canvas = new SKCanvas(lying)) canvas.DrawRect(0, 0, 200, 300, new SKPaint { Color = SKColors.Red });
            using var image = SKImage.FromBitmap(lying);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 95);
            var jpeg = data.ToArray();
            byte[] turn = [0xFF, 0xE1, 0x00, 0x22, .. "Exif\0\0"u8, .. "MM"u8, 0x00, 0x2A, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, 6, 0, 0, 0, 0, 0, 0];
            var (input, output) = (Path.Combine(folder, "foto.jpg"), Path.Combine(folder, "out.png"));
            File.WriteAllBytes(input, [.. jpeg[..2], .. turn, .. jpeg[2..]]);
            Assert.Equal((600, 800), ImageSettingsProcessor.Apply(input, output, new ImageSettings(Upscale: 2)));
            using var edited = SKBitmap.Decode(File.ReadAllBytes(output));
            // Turned clockwise by 90°: the left half comes to the top.
            Assert.True(edited.GetPixel(300, 100).Red > 200 && edited.GetPixel(300, 700).Blue > 200);
        }
        finally { DeleteProject(folder); }
    }

    [Fact]
    public void ShrinkingAveragesFineDetailInsteadOfPickingSinglePixels()
    {
        using var source = new SKBitmap(4096, 512);
        for (var y = 0; y < source.Height; y++)
            for (var x = 0; x < source.Width; x++) source.SetPixel(x, y, x % 4 == 0 ? SKColors.White : SKColors.Black);
        using var edited = Edited(source, new ImageSettings(Resolution: 1024));
        Assert.Equal((1024, 128), (edited.Width, edited.Height));
        for (var x = 100; x < 900; x += 37) Assert.InRange(edited.GetPixel(x, 64).Red, 40, 90);
    }
}
