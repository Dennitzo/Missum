using Missum.App.Services;

namespace Missum.Tests;

public sealed class ProjectImageStoreTests
{
    [Fact]
    public void GeneratedImagesAreSavedInTheProjectWithoutOverwriting()
    {
        var workspace = Directory.CreateTempSubdirectory("missum-project-images-").FullName;
        var source = Path.Combine(workspace, "..", Path.GetRandomFileName());
        File.WriteAllBytes(source, [1, 2, 3]);
        var metadata = new Dictionary<string, string> { ["projectPath"] = "assets/images/hafen-20261129-140509.png" };

        Assert.Equal("assets/images/hafen-20261129-140509.png", ProjectImageStore.Save(source, workspace, metadata));
        Assert.Equal("assets/images/hafen-20261129-140509-2.png", ProjectImageStore.Save(source, workspace, metadata));
        Assert.True(File.Exists(Path.Combine(workspace, "assets", "images", "hafen-20261129-140509-2.png")));
        // Generated videos have a folder of their own.
        metadata["projectPath"] = "assets/videos/hafen-20261129-140509.mp4";
        Assert.Equal("assets/videos/hafen-20261129-140509.mp4", ProjectImageStore.Save(source, workspace, metadata));
    }

    [Theory]
    [InlineData("../outside.png")]
    [InlineData("C:/Windows/evil.png")]
    [InlineData(".missum/cache.png")]
    [InlineData("assets/images/script.ps1")]
    public void UnsafePathsAreRejected(string path) =>
        Assert.Null(ProjectImageStore.Target(Path.GetTempPath(), path));

    [Fact]
    public void RunsWithoutProjectOrPathKeepTheImageOnlyInTheChat() =>
        Assert.Null(ProjectImageStore.Save("x.png", null, new Dictionary<string, string> { ["projectPath"] = "assets/images/a.png" }));

    [Fact]
    public void WindowCaptureIsNamedAfterTheWindowInsideTheProject()
    {
        var project = Directory.CreateTempSubdirectory("missum-project-images-").FullName;
        try
        {
            var target = ProjectImageStore.CaptureTarget(project, "Unreal Editor – Lichtschalter", new DateTimeOffset(2026, 12, 7, 19, 45, 12, TimeSpan.Zero));

            Assert.Equal(Path.Combine(project, "assets", "images", "unreal-editor-lichtschalter-20261207-194512.png"), target);
            Assert.Null(ProjectImageStore.CaptureTarget(null, "Fenster", DateTimeOffset.UtcNow));
            Assert.Null(ProjectImageStore.CaptureTarget(Path.Combine(project, "fehlt"), "Fenster", DateTimeOffset.UtcNow));
        }
        finally { Directory.Delete(project, recursive: true); }
    }

    [Fact]
    public void ImageFromOutsideIsCopiedOnceAndProjectImagesStayWhereTheyAre()
    {
        var root = Directory.CreateTempSubdirectory("missum-project-images-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "Projekt")).FullName;
            var outside = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "Downloads")).FullName, "szene.png");
            File.WriteAllBytes(outside, [1, 2, 3]);

            var copied = ProjectImageStore.CopyIntoProject(outside, project);
            Assert.Equal(Path.Combine(project, "assets", "images", "szene.png"), copied);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(copied!));
            Assert.True(File.Exists(outside));
            // The same image again reuses its copy; a different image with the same name gets its own file.
            Assert.Equal(copied, ProjectImageStore.CopyIntoProject(outside, project));
            File.WriteAllBytes(outside, [9, 9]);
            Assert.Equal(Path.Combine(project, "assets", "images", "szene-2.png"), ProjectImageStore.CopyIntoProject(outside, project));
            Assert.Equal([1, 2, 3], File.ReadAllBytes(copied!));

            var inside = Path.Combine(Directory.CreateDirectory(Path.Combine(project, "plots")).FullName, "plot.png");
            File.WriteAllBytes(inside, [4]);
            Assert.Null(ProjectImageStore.CopyIntoProject(inside, project));
            Assert.Null(ProjectImageStore.CopyIntoProject(outside, null));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
