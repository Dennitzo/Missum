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
}
