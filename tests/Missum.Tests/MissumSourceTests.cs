using Missum.Core;

namespace Missum.Tests;

public sealed class MissumSourceTests
{
    [Fact]
    public void TheRepositoryAroundABuildIsFoundPastTheBuildFolder()
    {
        var root = Directory.CreateTempSubdirectory("missum-source-").FullName;
        try
        {
            var missum = Path.Combine(root, "Missum");
            var other = Path.Combine(root, "Anderes");
            Directory.CreateDirectory(Path.Combine(missum, "windows"));
            File.WriteAllText(Path.Combine(missum, "windows", "build-ai-stack.ps1"), "# marker");
            Directory.CreateDirectory(other);
            // From an unpacked build as from the folder of the portable single file, the repository above it counts.
            var bin = Path.Combine(missum, "src", "Missum.App", "bin", "x64", "Release", "win-x64");
            Directory.CreateDirectory(bin);
            File.WriteAllText(Path.Combine(bin, "Missum Labs.dll"), "");
            var portable = Path.Combine(missum, "artifacts", "portable", "win-x64");
            Directory.CreateDirectory(portable);
            File.WriteAllText(Path.Combine(portable, "Missum Labs.exe"), "");

            Assert.Equal(missum, MissumSource.FindUpwards(bin));
            Assert.Equal(missum, MissumSource.FindUpwards(portable));
            Assert.Null(MissumSource.FindUpwards(other));
            Assert.Null(MissumSource.FindUpwards("ungültig\0:<>"));
            // This test runs from a build inside the repository.
            var repository = MissumSource.FindUpwards(AppContext.BaseDirectory);
            Assert.NotNull(repository);
            Assert.True(File.Exists(Path.Combine(repository, "windows", "build-ai-stack.ps1")));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
